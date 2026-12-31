// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Agent.Sdk;
using Agent.Sdk.Knob;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Microsoft.VisualStudio.Services.WebApi;
using Microsoft.TeamFoundation.DistributedTask.WebApi;
using Pipelines = Microsoft.TeamFoundation.DistributedTask.Pipelines;
using Microsoft.VisualStudio.Services.Agent.Util;
using Microsoft.VisualStudio.Services.Agent.Worker.Telemetry;
using Newtonsoft.Json;

namespace Microsoft.VisualStudio.Services.Agent.Worker
{
    public class ExecutionContextType
    {
        public static string Job = "Job";
        public static string Task = "Task";
    }

    [ServiceLocator(Default = typeof(ExecutionContext))]
    public interface IExecutionContext : IAgentService, IKnobValueContext
    {
        Guid Id { get; }
        Task ForceCompleted { get; }
        TaskResult? Result { get; set; }
        string ResultCode { get; set; }
        TaskResult? CommandResult { get; set; }
        CancellationToken CancellationToken { get; }
        List<ServiceEndpoint> Endpoints { get; }
        List<SecureFile> SecureFiles { get; }
        List<Pipelines.RepositoryResource> Repositories { get; }
        Dictionary<string, string> JobSettings { get; }

        PlanFeatures Features { get; }
        Variables Variables { get; }
        Variables TaskVariables { get; }
        HashSet<string> OutputVariables { get; }
        List<IAsyncCommandContext> AsyncCommands { get; }
        List<string> PrependPath { get; }
        List<ContainerInfo> Containers { get; }
        List<ContainerInfo> SidecarContainers { get; }
        List<TaskRestrictions> Restrictions { get; }

        // Initialize
        void InitializeJob(Pipelines.AgentJobRequestMessage message, CancellationToken token);
        void CancelToken();
        IExecutionContext CreateChild(Guid recordId, string displayName, string refName, Variables taskVariables = null, bool outputForward = false, List<TaskRestrictions> taskRestrictions = null);

        // logging
        bool WriteDebug { get; }
        long Write(string tag, string message, bool canMaskSecrets = true);
        void QueueAttachFile(string type, string name, string filePath);
        ITraceWriter GetTraceWriter();

        // correlation context for enhanced tracing
        void SetCorrelationStep(string stepId);
        void ClearCorrelationStep();
        void SetCorrelationTask(string taskId);
        void ClearCorrelationTask();
        string BuildCorrelationId();

        // timeline record update methods
        void Start(string currentOperation = null);
        TaskResult Complete(TaskResult? result = null, string currentOperation = null, string resultCode = null);
        void SetVariable(string name, string value, bool isSecret = false, bool isOutput = false, bool isFilePath = false, bool isReadOnly = false, bool preserveCase = false);
        void SetTimeout(TimeSpan? timeout);
        void AddIssue(Issue issue);
        void Progress(int percentage, string currentOperation = null);
        void UpdateDetailTimelineRecord(TimelineRecord record);

        // others
        void ForceTaskComplete();
        /// <summary>
        /// Translates a logging-command path using its source-specific policy.
        /// </summary>
        string TranslateToHostPath(string path, VsoPathTranslationSource source);
        /// <summary>
        /// Validates that a host path stays inside the work directory after resolving all links.
        /// Returns the canonical path.
        /// </summary>
        string ValidateContainerPath(string originalPath, string resolvedPath);
        /// <summary>
        /// Returns a function that resolves a path and throws if it is outside the work directory,
        /// or null when the current step is not a container step (or either EnforceContainerVsoPathValidation or EnforceContainerDirectoryContentValidation is off).
        /// Consumers that walk a directory use it on link entries only.
        /// </summary>
        Func<string, string> CreateContainmentValidator();
        /// <summary>
        /// Same containment check as <see cref="CreateContainmentValidator"/>, for attachment paths read from result files
        /// published by results.publish. Null when the current step is not a container step or EnforceContainerResultAttachmentValidation is off.
        /// </summary>
        Func<string, string> CreateResultAttachmentValidator();
        ExecutionTargetInfo StepTarget();
        void SetStepTarget(Pipelines.StepTarget target);
        string TranslatePathForStepTarget(string val);
        IHostContext GetHostContext();
        /// <summary>
        /// Re-initializes force completed - between next retry attempt
        /// </summary>
        /// <returns></returns>
        void ReInitializeForceCompleted();
        /// <summary>
        /// Cancel force task completion between retry attempts
        /// </summary>
        /// <returns></returns>
        void CancelForceTaskCompletion();
        void EmitHostNode20FallbackTelemetry(bool node20ResultsInGlibCErrorHost);
        void EmitHostNode24FallbackTelemetry(bool node24ResultsInGlibCErrorHost);
        void PublishTaskRunnerTelemetry(Dictionary<string, string> taskRunnerData);
    }

    public sealed class ExecutionContext : AgentService, IExecutionContext, ICorrelationContext, IDisposable
    {
        private const int _maxIssueCount = 10;
        private const int MaxLinkResolutionDepth = 40;

        private readonly TimelineRecord _record = new TimelineRecord();
        private readonly Dictionary<Guid, TimelineRecord> _detailRecords = new Dictionary<Guid, TimelineRecord>();
        private readonly object _loggerLock = new object();
        private readonly List<IAsyncCommandContext> _asyncCommands = new List<IAsyncCommandContext>();
        private readonly HashSet<string> _outputvariables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<TaskRestrictions> _restrictions = new List<TaskRestrictions>();
        private readonly string _buildLogsFolderName = "buildlogs";
        private readonly AsyncLocal<string> _correlationStep = new AsyncLocal<string>();
        private readonly AsyncLocal<string> _correlationTask = new AsyncLocal<string>();
        private IAgentLogPlugin _logPlugin;
        private IPagingLogger _logger;
        private IJobServerQueue _jobServerQueue;
        private IExecutionContext _parentExecutionContext;
        private bool _outputForward = false;
        private Guid _mainTimelineId;
        private Guid _detailTimelineId;
        private int _childTimelineRecordOrder = 0;
        private CancellationTokenSource _cancellationTokenSource;
        private CancellationTokenSource _forceCompleteCancellationTokenSource = new CancellationTokenSource();
        private TaskCompletionSource<int> _forceCompleted = new TaskCompletionSource<int>();
        private bool _throttlingReported = false;
        private ExecutionTargetInfo _defaultStepTarget;
        private ExecutionTargetInfo _currentStepTarget;
        private LogsStreamingOptions _logsStreamingOptions;
        private string _buildLogsFolderPath;
        private string _buildLogsFile;
        private FileStream _buildLogsData;
        private StreamWriter _buildLogsWriter;
        private bool emittedHostNode20FallbackTelemetry = false;
        private bool emittedHostNode24FallbackTelemetry = false;

        // only job level ExecutionContext will track throttling delay.
        private long _totalThrottlingDelayInMilliseconds = 0;

        // Job-level accumulator for VsoPathTranslation telemetry — published once at job Complete().
        private readonly VsoPathTranslationTelemetryAccumulator _vsoPathTelemetry = new VsoPathTranslationTelemetryAccumulator();

        public Guid Id => _record.Id;
        public Task ForceCompleted => _forceCompleted.Task;
        public CancellationToken CancellationToken => _cancellationTokenSource.Token;
        public CancellationToken ForceCompleteCancellationToken => _forceCompleteCancellationTokenSource.Token;
        public List<ServiceEndpoint> Endpoints { get; private set; }
        public List<SecureFile> SecureFiles { get; private set; }
        public List<Pipelines.RepositoryResource> Repositories { get; private set; }
        public Dictionary<string, string> JobSettings { get; private set; }
        public Variables Variables { get; private set; }
        public Variables TaskVariables { get; private set; }
        public HashSet<string> OutputVariables => _outputvariables;
        public bool WriteDebug { get; private set; }
        public List<string> PrependPath { get; private set; }
        public List<ContainerInfo> Containers { get; private set; }
        public List<ContainerInfo> SidecarContainers { get; private set; }
        public List<TaskRestrictions> Restrictions => _restrictions;
        public List<IAsyncCommandContext> AsyncCommands => _asyncCommands;

        public TaskResult? Result
        {
            get
            {
                return _record.Result;
            }
            set
            {
                _record.Result = value;
            }
        }

        public TaskResult? CommandResult { get; set; }

        private string ContextType => _record.RecordType;

        public string ResultCode
        {
            get
            {
                return _record.ResultCode;
            }
            set
            {
                _record.ResultCode = value;
            }
        }

        public PlanFeatures Features { get; private set; }

        public override void Initialize(IHostContext hostContext)
        {
            base.Initialize(hostContext);

            var agentSettings = HostContext.GetService<IConfigurationStore>().GetSettings();


            _logsStreamingOptions = LogsStreamingOptions.StreamToServer;
            if (agentSettings.ReStreamLogsToFiles)
            {
                _logsStreamingOptions |= LogsStreamingOptions.StreamToFiles;
            }
            else if (agentSettings.DisableLogUploads)
            {
                _logsStreamingOptions = LogsStreamingOptions.StreamToFiles;
            }
            Trace.Info($"Logs streaming mode: {_logsStreamingOptions}");

            if (_logsStreamingOptions.HasFlag(LogsStreamingOptions.StreamToFiles))
            {
                _buildLogsFolderPath = Path.Combine(hostContext.GetDiagDirectory(), _buildLogsFolderName);
                Directory.CreateDirectory(_buildLogsFolderPath);
            }

            _jobServerQueue = HostContext.GetService<IJobServerQueue>();

            // Register this ExecutionContext for enhanced correlation
            HostContext.CorrelationContextManager.SetCurrentExecutionContext(this);
        }

        public void CancelToken()
        {
            _cancellationTokenSource.Cancel();
        }

        public void ForceTaskComplete()
        {
            Trace.Info("Force finish current task in 5 sec.");
            Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ForceCompleteCancellationToken);
                if (!ForceCompleteCancellationToken.IsCancellationRequested)
                {
                    _forceCompleted?.TrySetResult(1);
                }
            });
        }

        public void CancelForceTaskCompletion()
        {
            Trace.Info($"Forced completion canceled");
            this._forceCompleteCancellationTokenSource.Cancel();
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Naming", "CA1721: Property names should not match get methods")]
        public IHostContext GetHostContext()
        {
            return HostContext;
        }

        public IExecutionContext CreateChild(Guid recordId, string displayName, string refName, Variables taskVariables = null, bool outputForward = false, List<TaskRestrictions> taskRestrictions = null)
        {
            Trace.Entering();

            var child = new ExecutionContext();
            child.Initialize(HostContext);
            child.Features = Features;
            child.Variables = Variables;
            child.Endpoints = Endpoints;
            child.Repositories = Repositories;
            child.JobSettings = JobSettings;
            child.SecureFiles = SecureFiles;
            child.TaskVariables = taskVariables;
            child._cancellationTokenSource = new CancellationTokenSource();
            child.WriteDebug = WriteDebug;
            child._parentExecutionContext = this;
            child.PrependPath = PrependPath;
            child.Containers = Containers;
            child.SidecarContainers = SidecarContainers;
            child._outputForward = outputForward;
            child._defaultStepTarget = _defaultStepTarget;
            child._currentStepTarget = _currentStepTarget;

            if (taskRestrictions != null)
            {
                child.Restrictions.AddRange(taskRestrictions);
            }

            child.InitializeTimelineRecord(_mainTimelineId, recordId, _record.Id, ExecutionContextType.Task, displayName, refName, ++_childTimelineRecordOrder);

            child._logger = HostContext.CreateService<IPagingLogger>();
            child._logger.Setup(_mainTimelineId, recordId);

            return child;
        }


        public void Start(string currentOperation = null)
        {
            _record.CurrentOperation = currentOperation ?? _record.CurrentOperation;
            _record.StartTime = DateTime.UtcNow;
            _record.State = TimelineRecordState.InProgress;

            if (AgentKnobs.EnableImmediateTimelineRecordUpdates.GetValue(this).AsBoolean())
            {
                //update the state immediately on server
                _jobServerQueue.UpdateStateOnServer(_mainTimelineId, _record);
            }
            else
            {
                _jobServerQueue.QueueTimelineRecordUpdate(_mainTimelineId, _record);
            }

            if (_logsStreamingOptions.HasFlag(LogsStreamingOptions.StreamToFiles))
            {
                var buildLogsJobFolder = Path.Combine(_buildLogsFolderPath, _mainTimelineId.ToString());
                Directory.CreateDirectory(buildLogsJobFolder);
                string pattern = new string(Path.GetInvalidFileNameChars()) + new string(Path.GetInvalidPathChars());
                Regex regex = new Regex(string.Format("[{0}]", Regex.Escape(pattern)));
                var recordName = regex.Replace(_record.Name, string.Empty);

                _buildLogsFile = Path.Combine(buildLogsJobFolder, $"{recordName}-{_record.Id.ToString()}.log");
                _buildLogsData = new FileStream(_buildLogsFile, FileMode.CreateNew);
                _buildLogsWriter = new StreamWriter(_buildLogsData, System.Text.Encoding.UTF8);

                if (_logsStreamingOptions.HasFlag(LogsStreamingOptions.StreamToServerAndFiles))
                {
                    _logger.Write(StringUtil.Loc("LogOutputMessage", _buildLogsFile));
                }
                else
                {
                    _logger.Write(StringUtil.Loc("BuildLogsMessage", _buildLogsFile));
                }
            }
        }

        public TaskResult Complete(TaskResult? result = null, string currentOperation = null, string resultCode = null)
        {
            if (result != null)
            {
                Result = result;
            }

            if (_logsStreamingOptions.HasFlag(LogsStreamingOptions.StreamToFiles))
            {
                _buildLogsWriter.Flush();
                _buildLogsData.Flush();
                //The StreamWriter object calls Dispose() on the provided Stream object when StreamWriter.Dispose is called.
                _buildLogsWriter.Dispose();
                _buildLogsWriter = null;
                _buildLogsData.Dispose();
                _buildLogsData = null;
            }

            // report total delay caused by server throttling.
            if (_totalThrottlingDelayInMilliseconds > 0)
            {
                this.Warning(StringUtil.Loc("TotalThrottlingDelay", TimeSpan.FromMilliseconds(_totalThrottlingDelayInMilliseconds).TotalSeconds));
            }

            // Publish accumulated VsoPathTranslation telemetry once per job.
            if (ContextType == ExecutionContextType.Job)
            {
                FlushVsoPathTranslationTelemetry();
            }

            if (!AgentKnobs.DisableDrainQueuesAfterTask.GetValue(this).AsBoolean())
            {
                _jobServerQueue.ForceDrainWebConsoleQueue = true;
                _jobServerQueue.ForceDrainTimelineQueue = true;
            }

            _record.CurrentOperation = currentOperation ?? _record.CurrentOperation;
            _record.ResultCode = resultCode ?? _record.ResultCode;
            _record.FinishTime = DateTime.UtcNow;
            _record.PercentComplete = 100;
            _record.Result = _record.Result ?? TaskResult.Succeeded;
            _record.State = TimelineRecordState.Completed;

            _jobServerQueue.QueueTimelineRecordUpdate(_mainTimelineId, _record);

            // complete all detail timeline records.
            if (_detailTimelineId != Guid.Empty && _detailRecords.Count > 0)
            {
                foreach (var record in _detailRecords)
                {
                    record.Value.FinishTime = record.Value.FinishTime ?? DateTime.UtcNow;
                    record.Value.PercentComplete = record.Value.PercentComplete ?? 100;
                    record.Value.Result = record.Value.Result ?? TaskResult.Succeeded;
                    record.Value.State = TimelineRecordState.Completed;

                    _jobServerQueue.QueueTimelineRecordUpdate(_detailTimelineId, record.Value);
                }
            }

            _cancellationTokenSource?.Dispose();

            _logger.End();

            return Result.Value;
        }

        public void SetVariable(string name, string value, bool isSecret = false, bool isOutput = false, bool isFilePath = false, bool isReadOnly = false, bool preserveCase = false)
        {
            ArgUtil.NotNullOrEmpty(name, nameof(name));

            if (isOutput || OutputVariables.Contains(name))
            {
                _record.Variables[name] = new VariableValue()
                {
                    Value = value,
                    IsSecret = isSecret
                };
                _jobServerQueue.QueueTimelineRecordUpdate(_mainTimelineId, _record);

                ArgUtil.NotNullOrEmpty(_record.RefName, nameof(_record.RefName));
                Variables.Set($"{_record.RefName}.{name}", value, secret: isSecret, readOnly: (isOutput || isReadOnly), preserveCase: preserveCase);
            }
            else
            {
                Variables.Set(name, value, secret: isSecret, readOnly: isReadOnly, preserveCase: preserveCase);
            }
        }

        public void SetTimeout(TimeSpan? timeout)
        {
            if (timeout != null)
            {
                _cancellationTokenSource.CancelAfter(timeout.Value);
            }
        }

        public void Progress(int percentage, string currentOperation = null)
        {
            if (percentage > 100 || percentage < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(percentage));
            }

            _record.CurrentOperation = currentOperation ?? _record.CurrentOperation;
            _record.PercentComplete = Math.Max(percentage, _record.PercentComplete.Value);

            _jobServerQueue.QueueTimelineRecordUpdate(_mainTimelineId, _record);
        }

        // This is not thread safe, the caller need to take lock before calling issue()
        public void AddIssue(Issue issue)
        {
            ArgUtil.NotNull(issue, nameof(issue));
            issue.Message = HostContext.SecretMasker.MaskSecrets(issue.Message);

            if (issue.Type == IssueType.Error)
            {
                // tracking line number for each issue in log file
                // log UI use this to navigate from issue to log
                if (!string.IsNullOrEmpty(issue.Message))
                {
                    long logLineNumber = Write(WellKnownTags.Error, issue.Message);
                    issue.Data["logFileLineNumber"] = logLineNumber.ToString();
                }

                if (_record.ErrorCount < _maxIssueCount)
                {
                    _record.Issues.Add(issue);
                }

                _record.ErrorCount++;
            }
            else if (issue.Type == IssueType.Warning)
            {
                // tracking line number for each issue in log file
                // log UI use this to navigate from issue to log
                if (!string.IsNullOrEmpty(issue.Message))
                {
                    long logLineNumber = Write(WellKnownTags.Warning, issue.Message);
                    issue.Data["logFileLineNumber"] = logLineNumber.ToString();
                }

                if (_record.WarningCount < _maxIssueCount)
                {
                    _record.Issues.Add(issue);
                }

                _record.WarningCount++;
            }

            _jobServerQueue.QueueTimelineRecordUpdate(_mainTimelineId, _record);
        }

        public void UpdateDetailTimelineRecord(TimelineRecord record)
        {
            ArgUtil.NotNull(record, nameof(record));

            if (record.RecordType == ExecutionContextType.Job)
            {
                throw new ArgumentOutOfRangeException(nameof(record));
            }

            if (_detailTimelineId == Guid.Empty)
            {
                // create detail timeline
                _detailTimelineId = Guid.NewGuid();
                _record.Details = new Timeline(_detailTimelineId);

                _jobServerQueue.QueueTimelineRecordUpdate(_mainTimelineId, _record);
            }

            TimelineRecord existRecord;
            if (_detailRecords.TryGetValue(record.Id, out existRecord))
            {
                existRecord.Name = record.Name ?? existRecord.Name;
                existRecord.RecordType = record.RecordType ?? existRecord.RecordType;
                existRecord.Order = record.Order ?? existRecord.Order;
                existRecord.ParentId = record.ParentId ?? existRecord.ParentId;
                existRecord.StartTime = record.StartTime ?? existRecord.StartTime;
                existRecord.FinishTime = record.FinishTime ?? existRecord.FinishTime;
                existRecord.PercentComplete = record.PercentComplete ?? existRecord.PercentComplete;
                existRecord.CurrentOperation = record.CurrentOperation ?? existRecord.CurrentOperation;
                existRecord.Result = record.Result ?? existRecord.Result;
                existRecord.ResultCode = record.ResultCode ?? existRecord.ResultCode;
                existRecord.State = record.State ?? existRecord.State;

                _jobServerQueue.QueueTimelineRecordUpdate(_detailTimelineId, existRecord);
            }
            else
            {
                _detailRecords[record.Id] = record;
                _jobServerQueue.QueueTimelineRecordUpdate(_detailTimelineId, record);
            }
        }

        public void InitializeJob(Pipelines.AgentJobRequestMessage message, CancellationToken token)
        {
            // Validation
            Trace.Entering();
            ArgUtil.NotNull(message, nameof(message));
            ArgUtil.NotNull(message.Resources, nameof(message.Resources));
            ArgUtil.NotNull(message.Variables, nameof(message.Variables));
            ArgUtil.NotNull(message.Plan, nameof(message.Plan));

            _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(token);

            // Features
            Features = PlanUtil.GetFeatures(message.Plan);

            // Endpoints
            Endpoints = message.Resources.Endpoints;

            // SecureFiles
            SecureFiles = message.Resources.SecureFiles;

            // Repositories
            Repositories = message.Resources.Repositories;

            // JobSettings
            var checkouts = message.Steps?.Where(x => Pipelines.PipelineConstants.IsCheckoutTask(x)).ToList();
            JobSettings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            JobSettings[WellKnownJobSettings.HasMultipleCheckouts] = Boolean.FalseString;
            JobSettings[WellKnownJobSettings.CommandCorrelationId] = Guid.NewGuid().ToString();
            if (checkouts != null && checkouts.Count > 0)
            {
                JobSettings[WellKnownJobSettings.HasMultipleCheckouts] = checkouts.Count > 1 ? Boolean.TrueString : Boolean.FalseString;
                var firstCheckout = checkouts.First() as Pipelines.TaskStep;
                if (firstCheckout != null && Repositories != null && firstCheckout.Inputs.TryGetValue(Pipelines.PipelineConstants.CheckoutTaskInputs.Repository, out string repoAlias))
                {
                    JobSettings[WellKnownJobSettings.FirstRepositoryCheckedOut] = repoAlias;
                    var repo = Repositories.Find(r => String.Equals(r.Alias, repoAlias, StringComparison.OrdinalIgnoreCase));
                    if (repo != null)
                    {
                        repo.Properties.Set<bool>(RepositoryUtil.IsPrimaryRepository, true);
                    }
                }

                var defaultWorkingDirectoryCheckout = Build.BuildJobExtension.GetDefaultWorkingDirectoryCheckoutTask(message.Steps);
                if (Repositories != null && defaultWorkingDirectoryCheckout != null && defaultWorkingDirectoryCheckout.Inputs.TryGetValue(Pipelines.PipelineConstants.CheckoutTaskInputs.Repository, out string defaultWorkingDirectoryRepoAlias))
                {
                    var defaultWorkingDirectoryRepo = Repositories.Find(r => String.Equals(r.Alias, defaultWorkingDirectoryRepoAlias, StringComparison.OrdinalIgnoreCase));
                    if (defaultWorkingDirectoryRepo != null)
                    {
                        defaultWorkingDirectoryRepo.Properties.Set<bool>(RepositoryUtil.IsDefaultWorkingDirectoryRepository, true);
                        JobSettings[WellKnownJobSettings.DefaultWorkingDirectoryRepository] = defaultWorkingDirectoryRepoAlias;

                        Trace.Info($"Will set the path of the following repository to be the System.DefaultWorkingDirectory: {defaultWorkingDirectoryRepoAlias}");
                    }
                }
            }

            // Variables (constructor performs initial recursive expansion)
            List<string> warnings;
            Variables = new Variables(HostContext, message.Variables, out warnings);
            Variables.StringTranslator = TranslatePathForStepTarget;

            if (Variables.GetBoolean("agent.useWorkspaceId") == true)
            {
                try
                {
                    // We need an identifier that represents which repos make up the workspace.
                    // This allows similar jobs in the same definition to reuse that workspace and other jobs to have their own.
                    JobSettings[WellKnownJobSettings.WorkspaceIdentifier] = GetWorkspaceIdentifier(message);
                }
                catch (Exception ex)
                {
                    Trace.Warning($"Unable to generate workspace ID: {ex.Message}");
                    Trace.Warning(ex.ToString());
                }
            }

            // Prepend Path
            PrependPath = new List<string>();

            var minSecretLen = AgentKnobs.MaskedSecretMinLength.GetValue(this).AsInt();
            HostContext.SecretMasker.MinSecretLength = minSecretLen;

            if (HostContext.SecretMasker.MinSecretLength < minSecretLen)
            {
                warnings.Add(StringUtil.Loc("MinSecretsLengtLimitWarning", HostContext.SecretMasker.MinSecretLength));
            }

            HostContext.SecretMasker.RemoveShortSecretsFromDictionary();

            // Docker (JobContainer)
            string imageName = Variables.Get("_PREVIEW_VSTS_DOCKER_IMAGE");
            if (string.IsNullOrEmpty(imageName))
            {
                imageName = Environment.GetEnvironmentVariable("_PREVIEW_VSTS_DOCKER_IMAGE");
            }

            Containers = new List<ContainerInfo>();
            _defaultStepTarget = null;
            _currentStepTarget = null;
            var mapDockerSocketDefault = !AgentKnobs.DefaultMapDockerSocketToFalse.GetValue(this).AsBoolean() && !PlatformUtil.RunningOnWindows;
            if (!string.IsNullOrEmpty(imageName) &&
                string.IsNullOrEmpty(message.JobContainer))
            {
                var dockerContainer = new Pipelines.ContainerResource()
                {
                    Alias = "vsts_container_preview"
                };
                dockerContainer.Properties.Set("image", imageName);
                var defaultJobContainer = HostContext.CreateContainerInfo(dockerContainer, mapDockerSocketDefault: mapDockerSocketDefault);
                _defaultStepTarget = defaultJobContainer;
                Containers.Add(defaultJobContainer);
            }
            else if (!string.IsNullOrEmpty(message.JobContainer))
            {
                var defaultJobContainer = HostContext.CreateContainerInfo(
                    message.Resources.Containers.Single(x => string.Equals(x.Alias, message.JobContainer, StringComparison.OrdinalIgnoreCase)),
                    mapDockerSocketDefault: mapDockerSocketDefault);
                _defaultStepTarget = defaultJobContainer;
                Containers.Add(defaultJobContainer);
            }
            else
            {
                _defaultStepTarget = new HostInfo();
            }
            // Include other step containers
            var sidecarContainers = new HashSet<string>(message.JobSidecarContainers.Values, StringComparer.OrdinalIgnoreCase);
            foreach (var container in message.Resources.Containers.Where(x =>
                !string.Equals(x.Alias, message.JobContainer, StringComparison.OrdinalIgnoreCase) && !sidecarContainers.Contains(x.Alias)))
            {
                Containers.Add(HostContext.CreateContainerInfo(container, mapDockerSocketDefault: mapDockerSocketDefault));
            }

            // Docker (Sidecar Containers)
            SidecarContainers = new List<ContainerInfo>();
            foreach (var sidecar in message.JobSidecarContainers)
            {
                var networkAlias = sidecar.Key;
                var containerResourceAlias = sidecar.Value;
                var containerResource = message.Resources.Containers.Single(c => string.Equals(c.Alias, containerResourceAlias, StringComparison.OrdinalIgnoreCase));
                ContainerInfo containerInfo = HostContext.CreateContainerInfo(containerResource, isJobContainer: false, mapDockerSocketDefault: mapDockerSocketDefault);
                containerInfo.ContainerNetworkAlias = networkAlias;
                SidecarContainers.Add(containerInfo);
            }

            // Proxy variables
            var agentWebProxy = HostContext.GetService<IVstsAgentWebProxy>();
            if (!string.IsNullOrEmpty(agentWebProxy.ProxyAddress))
            {
                Variables.Set(Constants.Variables.Agent.ProxyUrl, agentWebProxy.ProxyAddress);
                Environment.SetEnvironmentVariable("VSTS_HTTP_PROXY", string.Empty);

                if (!string.IsNullOrEmpty(agentWebProxy.ProxyUsername))
                {
                    Variables.Set(Constants.Variables.Agent.ProxyUsername, agentWebProxy.ProxyUsername);
                    Environment.SetEnvironmentVariable("VSTS_HTTP_PROXY_USERNAME", string.Empty);
                }

                if (!string.IsNullOrEmpty(agentWebProxy.ProxyPassword))
                {
                    Variables.Set(Constants.Variables.Agent.ProxyPassword, agentWebProxy.ProxyPassword, true);
                    Environment.SetEnvironmentVariable("VSTS_HTTP_PROXY_PASSWORD", string.Empty);
                }

                if (agentWebProxy.ProxyBypassList.Count > 0)
                {
                    Variables.Set(Constants.Variables.Agent.ProxyBypassList, JsonUtility.ToString(agentWebProxy.ProxyBypassList));
                }

                // Set UseBasicAuthForProxy flag
                Variables.Set(Constants.Variables.Agent.UseBasicAuthForProxy, agentWebProxy.UseBasicAuthForProxy.ToString());
            }

            // Certificate variables
            var agentCert = HostContext.GetService<IAgentCertificateManager>();
            if (agentCert.SkipServerCertificateValidation)
            {
                Variables.Set(Constants.Variables.Agent.SslSkipCertValidation, bool.TrueString);
            }

            if (!string.IsNullOrEmpty(agentCert.CACertificateFile))
            {
                Variables.Set(Constants.Variables.Agent.SslCAInfo, agentCert.CACertificateFile);
            }

            if (!string.IsNullOrEmpty(agentCert.ClientCertificateFile) &&
                !string.IsNullOrEmpty(agentCert.ClientCertificatePrivateKeyFile) &&
                !string.IsNullOrEmpty(agentCert.ClientCertificateArchiveFile))
            {
                Variables.Set(Constants.Variables.Agent.SslClientCert, agentCert.ClientCertificateFile);
                Variables.Set(Constants.Variables.Agent.SslClientCertKey, agentCert.ClientCertificatePrivateKeyFile);
                Variables.Set(Constants.Variables.Agent.SslClientCertArchive, agentCert.ClientCertificateArchiveFile);

                if (!string.IsNullOrEmpty(agentCert.ClientCertificatePassword))
                {
                    Variables.Set(Constants.Variables.Agent.SslClientCertPassword, agentCert.ClientCertificatePassword, true);
                }
            }

            // Runtime option variables
            var runtimeOptions = HostContext.GetService<IConfigurationStore>().GetAgentRuntimeOptions();
            if (runtimeOptions != null)
            {
                if (PlatformUtil.RunningOnWindows && runtimeOptions.GitUseSecureChannel)
                {
                    Variables.Set(Constants.Variables.Agent.GitUseSChannel, runtimeOptions.GitUseSecureChannel.ToString());
                }
            }

            // Job timeline record.
            InitializeTimelineRecord(
                timelineId: message.Timeline.Id,
                timelineRecordId: message.JobId,
                parentTimelineRecordId: null,
                recordType: ExecutionContextType.Job,
                displayName: message.JobDisplayName,
                refName: message.JobName,
                order: null); // The job timeline record's order is set by server.

            // Logger (must be initialized before writing warnings).
            _logger = HostContext.CreateService<IPagingLogger>();
            _logger.Setup(_mainTimelineId, _record.Id);

            // Log warnings from recursive variable expansion.
            warnings?.ForEach(x => this.Warning(x));

            // Verbosity (from system.debug).
            WriteDebug = Variables.System_Debug ?? false;

            // Hook up JobServerQueueThrottling event, we will log warning on server tarpit.
            _jobServerQueue.JobServerQueueThrottling += JobServerQueueThrottling_EventReceived;
        }

        private string GetWorkspaceIdentifier(Pipelines.AgentJobRequestMessage message)
        {
            Variables.TryGetValue(Constants.Variables.System.CollectionId, out string collectionId);
            Variables.TryGetValue(Constants.Variables.System.DefinitionId, out string definitionId);
            var repoTrackingInfos = message.Resources.Repositories.Select(repo => new Build.RepositoryTrackingInfo(repo, "/")).ToList();
            var workspaceIdentifier = Build.TrackingConfigHashAlgorithm.ComputeHash(collectionId, definitionId, repoTrackingInfos);

            Trace.Info($"WorkspaceIdentifier '{workspaceIdentifier}' created for repos {String.Join(',', repoTrackingInfos)}");
            return workspaceIdentifier;
        }

        // Do not add a format string overload. In general, execution context messages are user facing and
        // therefore should be localized. Use the Loc methods from the StringUtil class. The exception to
        // the rule is command messages - which should be crafted using strongly typed wrapper methods.
        public long Write(string tag, string inputMessage, bool canMaskSecrets = true)
        {
            string message = $"{tag}{inputMessage}";
            if (canMaskSecrets)
            {
                message = HostContext.SecretMasker.MaskSecrets(message);
            }

            long totalLines;
            lock (_loggerLock)
            {
                totalLines = _logger.TotalLines + 1;

                if (_logsStreamingOptions.HasFlag(LogsStreamingOptions.StreamToServer))
                {
                    _logger.Write(message);
                }
                if (_logsStreamingOptions.HasFlag(LogsStreamingOptions.StreamToFiles))
                {
                    //Add date time stamp to log line
                    _buildLogsWriter.WriteLine("{0:O} {1}", DateTime.UtcNow, message);
                }
            }

            if (_logsStreamingOptions.HasFlag(LogsStreamingOptions.StreamToServer))
            {
                // write to job level execution context's log file.
                if (_parentExecutionContext is ExecutionContext parentContext)
                {
                    lock (parentContext._loggerLock)
                    {
                        parentContext._logger.Write(message);
                    }
                }

                _jobServerQueue.QueueWebConsoleLine(_record.Id, message, totalLines);
            }

            // write to plugin daemon,
            if (_outputForward)
            {
                if (_logPlugin == null)
                {
                    _logPlugin = HostContext.GetService<IAgentLogPlugin>();
                }

                _logPlugin.Write(_record.Id, message);
            }

            return totalLines;
        }

        public void QueueAttachFile(string type, string name, string filePath)
        {
            ArgUtil.NotNullOrEmpty(type, nameof(type));
            ArgUtil.NotNullOrEmpty(name, nameof(name));
            ArgUtil.NotNullOrEmpty(filePath, nameof(filePath));

            if (!File.Exists(filePath))
            {
                throw new FileNotFoundException(StringUtil.Loc("AttachFileNotExist", type, name, filePath));
            }

            _jobServerQueue.QueueFileUpload(_mainTimelineId, _record.Id, type, name, filePath, deleteSource: false);
        }

        public ITraceWriter GetTraceWriter()
        {
            return Trace;
        }

        private void InitializeTimelineRecord(Guid timelineId, Guid timelineRecordId, Guid? parentTimelineRecordId, string recordType, string displayName, string refName, int? order)
        {
            _mainTimelineId = timelineId;
            _record.Id = timelineRecordId;
            _record.RecordType = recordType;
            _record.Name = displayName;
            _record.RefName = refName;
            _record.Order = order;
            _record.PercentComplete = 0;
            _record.State = TimelineRecordState.Pending;
            _record.ErrorCount = 0;
            _record.WarningCount = 0;

            if (parentTimelineRecordId != null && parentTimelineRecordId.Value != Guid.Empty)
            {
                _record.ParentId = parentTimelineRecordId;
            }

            var configuration = HostContext.GetService<IConfigurationStore>();
            _record.WorkerName = configuration.GetSettings().AgentName;
            _record.Variables.Add(TaskWellKnownItems.AgentVersionTimelineVariable, BuildConstants.AgentPackage.Version);

            if (AgentKnobs.EnableImmediateTimelineRecordUpdates.GetValue(this).AsBoolean())
            {
                //update the state immediately on server
                _jobServerQueue.UpdateStateOnServer(_mainTimelineId, _record);
            }
            else
            {
                _jobServerQueue.QueueTimelineRecordUpdate(_mainTimelineId, _record);
            }
        }

        private void JobServerQueueThrottling_EventReceived(object sender, ThrottlingEventArgs data)
        {
            Interlocked.Add(ref _totalThrottlingDelayInMilliseconds, Convert.ToInt64(data.Delay.TotalMilliseconds));

            if (!_throttlingReported)
            {
                this.Warning(StringUtil.Loc("ServerTarpit"));

                if (!String.IsNullOrEmpty(this.Variables.System_TFCollectionUrl))
                {
                    // Construct a URL to the resource utilization page, to aid the user debug throttling issues
                    UriBuilder uriBuilder = new UriBuilder(Variables.System_TFCollectionUrl);
                    NameValueCollection query = HttpUtility.ParseQueryString(uriBuilder.Query);
                    DateTime endTime = DateTime.UtcNow;
                    string queryDate = endTime.AddHours(-1).ToString("s") + "," + endTime.ToString("s");

                    uriBuilder.Path += (Variables.System_TFCollectionUrl.EndsWith("/") ? "" : "/") + "_usersSettings/usage";
                    query["tab"] = "pipelines";
                    query["queryDate"] = queryDate;

                    // Global RU link
                    uriBuilder.Query = query.ToString();
                    string global = StringUtil.Loc("ServerTarpitUrl", uriBuilder.ToString());

                    if (!String.IsNullOrEmpty(this.Variables.Build_DefinitionName))
                    {
                        query["keywords"] = this.Variables.Build_Number;
                        query["definition"] = this.Variables.Build_DefinitionName;
                    }
                    else if (!String.IsNullOrEmpty(this.Variables.Release_ReleaseName))
                    {
                        query["keywords"] = this.Variables.Release_ReleaseId;
                        query["definition"] = this.Variables.Release_ReleaseName;
                    }

                    // RU link scoped for the build/release
                    uriBuilder.Query = query.ToString();
                    this.Warning($"{global}\n{StringUtil.Loc("ServerTarpitUrlScoped", uriBuilder.ToString())}");
                }

                _throttlingReported = true;
            }
        }

        /// <inheritdoc />
        public string TranslateToHostPath(string path, VsoPathTranslationSource source)
        {
            // Unknown sources retain Work validation.
            bool validateContainerPath = source != VsoPathTranslationSource.TaskLogIssueSourcePath;
            var stepTarget = StepTarget();
            Trace.Info($"TranslateToHostPath: target={stepTarget?.GetType().Name ?? "None"}");
            if (stepTarget == null)
            {
                return path;
            }

            // Preserve the existing translation behavior when the feature is disabled.
            if (!AgentKnobs.EnforceContainerVsoPathValidation.GetValue(this).AsBoolean())
            {
                var legacyResolved = stepTarget.TranslateToHostPath(path);
                PublishVsoPathTranslationTelemetry(path, legacyResolved, stepTarget, validationEnabled: false, source: source);
                return legacyResolved;
            }

            var resolved = stepTarget.TranslateToHostPath(path);
            PublishVsoPathTranslationTelemetry(path, resolved, stepTarget, validationEnabled: true, source: source);

            Trace.Info($"TranslateToHostPath: path='{path}' resolved='{resolved}' target={stepTarget.GetType().Name}");

            if (validateContainerPath && stepTarget is ContainerInfo)
            {
                Trace.Info($"TranslateToHostPath: validating container path — original='{path}' preValidation='{resolved}'");
                resolved = ValidateContainerPath(path, resolved);
                Trace.Info($"TranslateToHostPath: validation passed — canonical='{resolved}'");
            }

            return resolved;
        }

        private void PublishVsoPathTranslationTelemetry(
            string pathBeforeTranslation,
            string pathAfterTranslation,
            ExecutionTargetInfo stepTarget,
            bool validationEnabled,
            VsoPathTranslationSource source)
        {
            // Use the job-level context — tasks have a direct parent, job context has none.
            var jobContext = (_parentExecutionContext as ExecutionContext) ?? this;

            Trace.Info($"VsoPathTranslation: before='{pathBeforeTranslation}' after='{pathAfterTranslation}' target={stepTarget.GetType().Name} validationEnabled={validationEnabled}");

            jobContext._vsoPathTelemetry.Record(
                pathBefore: pathBeforeTranslation,
                pathAfter: pathAfterTranslation,
                stepTargetType: stepTarget.GetType().Name,
                validationEnabled: validationEnabled,
                source: source);
        }

        private void FlushVsoPathTranslationTelemetry()
        {
            if (!_vsoPathTelemetry.HasData) return;

            Trace.Info($"VsoPathTranslation: flushing telemetry — TotalCalls={_vsoPathTelemetry.TotalCalls} TranslatedCount={_vsoPathTelemetry.TranslatedCount} ValidationEnabled={_vsoPathTelemetry.ValidationEnabled}");

            PublishTelemetry(
                _vsoPathTelemetry.ToTelemetryProperties(
                    Variables.System_DefinitionId,
                    Variables.Build_BuildId?.ToString()),
                feature: "VsoPathTranslation",
                IsAgentTelemetry: true);
        }

        public string ValidateContainerPath(string originalPath, string resolvedPath)
        {
            if (string.IsNullOrEmpty(resolvedPath))
            {
                Trace.Info("ValidateContainerPath: skipping — resolvedPath is null or empty.");
                return resolvedPath;
            }

            string workDir = GetHostContext().GetDirectory(WellKnownDirectory.Work);
            Trace.Info($"ValidateContainerPath: resolving links — path='{resolvedPath}' workDir='{workDir}'");

            // ResolveAllLinks handles ".." after each symlink hop (filesystem semantics).
            // Calling Path.GetFullPath first would strip ".." lexically, bypassing symlink detection.
            string fullResolved = ResolveAllLinks(resolvedPath);
            string fullWork = ResolveAllLinks(workDir);

            Trace.Info($"ValidateContainerPath: canonical — fullResolved='{fullResolved}' fullWork='{fullWork}'");

            // Platform-aware comparison: Ordinal on Linux, OrdinalIgnoreCase on Windows/macOS.
            // Allow exact match or anything strictly inside work dir.
            bool underWork = IsUnderDirectory(fullResolved, fullWork);

            if (!underWork)
            {
                Trace.Info($"ValidateContainerPath: BLOCKED — original='{originalPath}' canonical='{fullResolved}' is outside work='{fullWork}'");
                throw new InvalidOperationException(StringUtil.Loc("ContainerPathOutsideWorkDirectory", originalPath, fullResolved, workDir));
            }

            // A directory's contents are validated by the consumer during its own walk (see CreateContainmentValidator).
            Trace.Info($"ValidateContainerPath: allowed — '{fullResolved}' is inside work dir.");
            // Return canonical path so the sink opens exactly what was validated.
            return fullResolved;
        }

        public Func<string, string> CreateContainmentValidator()
        {
            bool isContainerStep = StepTarget() is ContainerInfo;
            bool directoryContentValidation = AgentKnobs.EnforceContainerDirectoryContentValidation.GetValue(this).AsBoolean();
            bool vsoPathValidation = AgentKnobs.EnforceContainerVsoPathValidation.GetValue(this).AsBoolean();

            if (!isContainerStep || !directoryContentValidation || !vsoPathValidation)
            {
                return null;
            }

            return BuildContainmentValidator();
        }

        public Func<string, string> CreateResultAttachmentValidator()
        {
            bool isContainerStep = StepTarget() is ContainerInfo;
            bool resultAttachmentValidation = AgentKnobs.EnforceContainerResultAttachmentValidation.GetValue(this).AsBoolean();

            if (!isContainerStep || !resultAttachmentValidation)
            {
                return null;
            }

            return BuildContainmentValidator();
        }

        private Func<string, string> BuildContainmentValidator()
        {
            string workDir = GetHostContext().GetDirectory(WellKnownDirectory.Work);
            string fullWork = ResolveAllLinks(workDir, verbose: false);

            // Called once per link entry, so keep it quiet except for a blocked entry.
            return path =>
            {
                string fullPath = ResolveAllLinks(path, verbose: false);
                if (!IsUnderDirectory(fullPath, fullWork))
                {
                    Trace.Info($"ContainmentValidator: BLOCKED — path='{path}' canonical='{fullPath}' is outside work='{fullWork}'");
                    throw new InvalidOperationException(StringUtil.Loc("ContainerPathOutsideWorkDirectory", path, fullPath, workDir));
                }

                return fullPath;
            };
        }

        // Platform-aware comparison: Ordinal on Linux, OrdinalIgnoreCase on Windows/macOS.
        // Allow exact match or anything strictly inside the directory.
        private static bool IsUnderDirectory(string path, string directory)
        {
            return path.Equals(directory, IOUtil.FilePathStringComparison) ||
                path.StartsWith(directory + Path.DirectorySeparatorChar, IOUtil.FilePathStringComparison);
        }


        /// <summary>
        /// Walks each path segment resolving symlinks/junctions after each hop,
        /// then applies ".." — matching OS filesystem semantics.
        /// Non-existent segments are appended verbatim.
        /// </summary>
        private string ResolveAllLinks(string path, int depth = 0, bool verbose = true)
        {
            // verbose is false for per-entry calls so trace volume does not scale with directory size.
            void Log(string message)
            {
                if (verbose)
                {
                    Trace.Info(message);
                }
            }

            // Use Path.Combine (not Path.GetFullPath) to make relative paths absolute
            // without lexically resolving ".." before symlinks are followed.
            if (!Path.IsPathRooted(path))
            {
                string abs = Path.Combine(Directory.GetCurrentDirectory(), path);
                Log($"ResolveAllLinks: relative path '{path}' made absolute '{abs}'");
                path = abs;
            }

            string root = Path.GetPathRoot(path) ?? string.Empty;
            string relative = path.Substring(root.Length);
            string[] segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // Use root as-is — Path.Combine handles trailing separators correctly on all platforms.
            // ("/" on Linux, "C:\" on Windows — both work with Path.Combine without trimming.)
            string current = root;

            foreach (string segment in segments)
            {
                if (string.IsNullOrEmpty(segment) || segment == ".") continue;

                if (segment == "..")
                {
                    // Move up after symlink resolution — not lexically before.
                    string parent = Path.GetDirectoryName(current);
                    if (parent != null)
                    {
                        Log($"ResolveAllLinks: '..' at '{current}' -> '{parent}'");
                        current = parent;
                    }
                    continue;
                }

                current = Path.Combine(current, segment);

                if (!Directory.Exists(current) && !File.Exists(current))
                {
                    Log($"ResolveAllLinks: '{current}' does not exist, appending verbatim.");
                    continue;
                }

                string targetPath = null;
                try
                {
                    FileSystemInfo linkTarget = Directory.Exists(current)
                        ? Directory.ResolveLinkTarget(current, returnFinalTarget: true)
                        : File.ResolveLinkTarget(current, returnFinalTarget: true);

                    if (linkTarget != null)
                    {
                        Log($"ResolveAllLinks: symlink/junction '{current}' -> '{linkTarget.FullName}'");
                        targetPath = Path.GetFullPath(linkTarget.FullName);
                    }
                }
                catch (Exception ex)
                {
                    Trace.Warning($"ResolveAllLinks: ResolveLinkTarget failed for '{current}': {ex.Message}");
                }

                if (targetPath != null)
                {
                    // The target is stored as written, so symlinked ancestors inside it (e.g. /var on macOS) still need resolving.
                    if (depth >= MaxLinkResolutionDepth)
                    {
                        throw new InvalidOperationException(StringUtil.Loc("TooManyNestedSymbolicLinks", path));
                    }

                    current = ResolveAllLinks(targetPath, depth + 1, verbose);
                }
            }

            Log($"ResolveAllLinks: result '{current}'");
            return current;
        }

        public string TranslatePathForStepTarget(string val)
        {
            var stepTarget = StepTarget();
            var isCheckoutType = Convert.ToBoolean(this.Variables.Get(Constants.Variables.Task.SkipTranslatorForCheckout, true));
            if (stepTarget == null || (isCheckoutType && (_currentStepTarget == null || stepTarget is HostInfo)))
            {
                return val;
            }
            return stepTarget.TranslateContainerPathForImageOS(PlatformUtil.HostOS, stepTarget.TranslateToContainerPath(val));
        }

        public ExecutionTargetInfo StepTarget()
        {
            if (_currentStepTarget != null)
            {
                return _currentStepTarget;
            }

            return _defaultStepTarget;
        }

        public void SetStepTarget(Pipelines.StepTarget target)
        {
            // When step targets are set, we need to take over control for translating paths
            // from the job execution context
            Variables.StringTranslator = TranslatePathForStepTarget;

            if (string.Equals(WellKnownStepTargetStrings.Host, target?.Target, StringComparison.OrdinalIgnoreCase))
            {
                _currentStepTarget = new HostInfo();
            }
            else
            {
                _currentStepTarget = Containers.FirstOrDefault(x => string.Equals(x.ContainerName, target?.Target, StringComparison.OrdinalIgnoreCase));
            }
        }

        public string GetVariableValueOrDefault(string variableName)
        {
            string value = null;
            Variables.TryGetValue(variableName, out value);
            return value;
        }

        public IScopedEnvironment GetScopedEnvironment()
        {
            return new SystemEnvironment();
        }

        public void ReInitializeForceCompleted()
        {
            this._forceCompleted = new TaskCompletionSource<int>();
            this._forceCompleteCancellationTokenSource = new CancellationTokenSource();
        }

        public void EmitHostNode20FallbackTelemetry(bool node20ResultsInGlibCErrorHost)
        {
            if (!emittedHostNode20FallbackTelemetry)
            {
                PublishTelemetry(new Dictionary<string, string>
                        {
                            {  "HostNode20to16Fallback", node20ResultsInGlibCErrorHost.ToString() }
                        });

                emittedHostNode20FallbackTelemetry = true;
            }
        }
        public void EmitHostNode24FallbackTelemetry(bool node24ResultsInGlibCErrorHost)
        {
            if (!emittedHostNode24FallbackTelemetry)
            {
                PublishTelemetry(new Dictionary<string, string>
                        {
                            {  "HostNode24to20Fallback", node24ResultsInGlibCErrorHost.ToString() }
                        });

                emittedHostNode24FallbackTelemetry = true;
            }
        }

        // This overload is to handle specific types some other way.
        private void PublishTelemetry<T>(
            Dictionary<string, T> telemetryData,
            string feature = "TaskHandler",
            bool IsAgentTelemetry = false
        )
        {
            // JsonConvert.SerializeObject always converts to base object.
            PublishTelemetry((object)telemetryData, feature, IsAgentTelemetry);
        }

        private void PublishTelemetry(
            object telemetryData,
            string feature = "TaskHandler",
            bool IsAgentTelemetry = false
        )
        {
            var cmd = new Command("telemetry", "publish")
            {
                Data = JsonConvert.SerializeObject(telemetryData, Formatting.None)
            };
            cmd.Properties.Add("area", "PipelinesTasks");
            cmd.Properties.Add("feature", feature);

            var publishTelemetryCmd = new TelemetryCommandExtension(IsAgentTelemetry);
            publishTelemetryCmd.Initialize(HostContext);
            publishTelemetryCmd.ProcessCommand(this, cmd);
        }

        public void PublishTaskRunnerTelemetry(Dictionary<string, string> taskRunnerData)
        {
            PublishTelemetry(taskRunnerData, IsAgentTelemetry: true);
        }

        // Correlation context methods for enhanced tracing
        public void SetCorrelationStep(string stepId)
        {
            _correlationStep.Value = stepId;
        }

        public void ClearCorrelationStep()
        {
            _correlationStep.Value = null;
        }

        public void SetCorrelationTask(string taskId)
        {
            _correlationTask.Value = taskId;
        }

        public void ClearCorrelationTask()
        {
            _correlationTask.Value = null;
        }

        public string BuildCorrelationId()
        {
            var step = _correlationStep.Value;
            var task = _correlationTask.Value;

            if (string.IsNullOrEmpty(step))
            {
                return string.IsNullOrEmpty(task) ? string.Empty : $"TASK-{ShortenGuid(task)}";
            }

            return string.IsNullOrEmpty(task) ? $"STEP-{ShortenGuid(step)}" : $"STEP-{ShortenGuid(step)}|TASK-{ShortenGuid(task)}";
        }

        /// <summary>
        /// Shorten a GUID to first 12 characters for more readable logs while maintaining uniqueness
        /// </summary>
        private static string ShortenGuid(string guid)
        {
            if (string.IsNullOrEmpty(guid))
                return guid;
            
            // Use first 12 characters total: 8 from first segment + 4 from second segment
            // This ensures consistent output length regardless of input length
            // e.g., "verylongstring-1234..." becomes "verylong1234" (12 chars)
            // e.g., "60cf5508-70a7-..." becomes "60cf550870a7" (12 chars)
            var parts = guid.Split('-');
            if (parts.Length >= 2 && parts[0].Length >= 8 && parts[1].Length >= 4)
            {
                return parts[0].Substring(0, 8) + parts[1].Substring(0, 4);
            }
            
            // Fallback: remove hyphens and take first 12 chars
            var cleaned = guid.Replace("-", "");
            return cleaned.Length > 12 ? cleaned.Substring(0, 12) : cleaned;
        }

        public void Dispose()
        {
            // Clear the correlation context registration
            HostContext.CorrelationContextManager.ClearCurrentExecutionContext();
            
            _cancellationTokenSource?.Dispose();
            _forceCompleteCancellationTokenSource?.Dispose();

            _buildLogsWriter?.Dispose();
            _buildLogsWriter = null;
            _buildLogsData?.Dispose();
            _buildLogsData = null;
        }

        [Flags]
        private enum LogsStreamingOptions
        {
            None = 0,
            StreamToServer = 1,
            StreamToFiles = 2,
            StreamToServerAndFiles = StreamToServer | StreamToFiles
        }
    }

    // The Error/Warning/etc methods are created as extension methods to simplify unit testing.
    // Otherwise individual overloads would need to be implemented (depending on the unit test).
    public static class ExecutionContextExtension
    {
        public static void Error(this IExecutionContext context, Exception ex)
        {
            ArgUtil.NotNull(context, nameof(context));
            ArgUtil.NotNull(ex, nameof(ex));

            context.Error(ex.Message, new Dictionary<string, string> { { TaskWellKnownItems.IssueSourceProperty, Constants.TaskInternalIssueSource } });
            context.Debug(ex.ToString());
        }

        // Do not add a format string overload. See comment on ExecutionContext.Write().
        public static void Error(this IExecutionContext context, string message)
        {
            ArgUtil.NotNull(context, nameof(context));
            context.AddIssue(new Issue() { Type = IssueType.Error, Message = message });
        }

        public static void Error(this IExecutionContext context, string message, Dictionary<string, string> properties)
        {
            ArgUtil.NotNull(context, nameof(context));
            ArgUtil.NotNull(properties, nameof(properties));

            var issue = new Issue() { Type = IssueType.Error, Message = message };

            foreach (var property in properties.Keys)
            {
                issue.Data[property] = properties[property];
            }

            context.AddIssue(issue);
        }

        // Do not add a format string overload. See comment on ExecutionContext.Write().
        public static void Warning(this IExecutionContext context, string message)
        {
            ArgUtil.NotNull(context, nameof(context));
            context.AddIssue(new Issue() { Type = IssueType.Warning, Message = message });
        }

        // Do not add a format string overload. See comment on ExecutionContext.Write().
        public static void Output(this IExecutionContext context, string message, bool canMaskSecrets = true)
        {
            ArgUtil.NotNull(context, nameof(context));
            context.Write(null, message, canMaskSecrets);
        }

        // Do not add a format string overload. See comment on ExecutionContext.Write().
        public static void Command(this IExecutionContext context, string message)
        {
            ArgUtil.NotNull(context, nameof(context));
            context.Write(WellKnownTags.Command, message);
        }

        // Do not add a format string overload. See comment on ExecutionContext.Write().
        public static void Section(this IExecutionContext context, string message)
        {
            ArgUtil.NotNull(context, nameof(context));
            context.Write(WellKnownTags.Section, message);
        }

        //
        // Verbose output is enabled by setting System.Debug
        // It's meant to help the end user debug their definitions.
        // Why are my inputs not working?  It's not meant for dev debugging which is diag
        //
        // Do not add a format string overload. See comment on ExecutionContext.Write().
        public static void Debug(this IExecutionContext context, string message)
        {
            ArgUtil.NotNull(context, nameof(context));
            if (context.WriteDebug)
            {
                context.Write(WellKnownTags.Debug, message);
            }
        }
    }

    public static class WellKnownTags
    {
        public static readonly string Section = "##[section]";
        public static readonly string Command = "##[command]";
        public static readonly string Error = "##[error]";
        public static readonly string Warning = "##[warning]";
        public static readonly string Debug = "##[debug]";
    }

    public static class WellKnownStepTargetStrings
    {
        public static readonly string Host = "host";
        public static readonly string Restricted = "restricted";
    }
}
