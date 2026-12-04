// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.TeamFoundation.DistributedTask.WebApi;
using Microsoft.VisualStudio.Services.Agent.Worker;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Xunit;
using System.Threading;
using System.Collections.ObjectModel;
using Pipelines = Microsoft.TeamFoundation.DistributedTask.Pipelines;

namespace Microsoft.VisualStudio.Services.Agent.Tests.Worker
{
    public sealed class JobRunnerL0
    {
        private IExecutionContext _jobEc;
        private JobRunner _jobRunner;
        private List<IStep> _initResult = new List<IStep>();
        private Pipelines.AgentJobRequestMessage _message;
        private Mock<IJobServer> _jobServer;
        private Mock<IJobServerQueue> _jobServerQueue;
        private Mock<IVstsAgentWebProxy> _proxyConfig;
        private Mock<IAgentCertificateManager> _cert;
        private Mock<IConfigurationStore> _config;
        private Mock<ITaskServer> _taskServer;
        private Mock<IExtensionManager> _extensions;
        private Mock<IStepsRunner> _stepRunner;

        private Mock<IJobExtension> _jobExtension;
        private Mock<IPagingLogger> _logger;
        private Mock<ITempDirectoryManager> _temp;
        private Mock<IDiagnosticLogManager> _diagnosticLogManager;
        private Mock<IAsyncCommandContext> _asyncCommandContext;
        private Mock<IResourceMetricsManager> _resourceMetricManager;

        private TestHostContext CreateTestContext([CallerMemberName] String testName = "")
        {
            var hc = new TestHostContext(this, testName);

            _jobEc = new Agent.Worker.ExecutionContext();
            _config = new Mock<IConfigurationStore>();
            _extensions = new Mock<IExtensionManager>();
            _jobExtension = new Mock<IJobExtension>();
            _jobServer = new Mock<IJobServer>();
            _jobServerQueue = new Mock<IJobServerQueue>();
            _proxyConfig = new Mock<IVstsAgentWebProxy>();
            _cert = new Mock<IAgentCertificateManager>();
            _taskServer = new Mock<ITaskServer>();
            _stepRunner = new Mock<IStepsRunner>();
            _logger = new Mock<IPagingLogger>();
            _temp = new Mock<ITempDirectoryManager>();
            _diagnosticLogManager = new Mock<IDiagnosticLogManager>();
            _asyncCommandContext = new Mock<IAsyncCommandContext>();
            _resourceMetricManager = new Mock<IResourceMetricsManager>();

            var expressionManager = new ExpressionManager();
            expressionManager.Initialize(hc);
            hc.SetSingleton<IExpressionManager>(expressionManager);

            _jobRunner = new JobRunner();
            _jobRunner.Initialize(hc);

            TaskOrchestrationPlanReference plan = new TaskOrchestrationPlanReference();
            TimelineReference timeline = new Timeline(Guid.NewGuid());
            JobEnvironment environment = new JobEnvironment();
            environment.Variables[Constants.Variables.System.Culture] = "en-US";
            environment.SystemConnection = new ServiceEndpoint()
            {
                Name = WellKnownServiceEndpointNames.SystemVssConnection,
                Url = new Uri("https://test.visualstudio.com"),
                Authorization = new EndpointAuthorization()
                {
                    Scheme = "Test",
                }
            };
            environment.SystemConnection.Authorization.Parameters["AccessToken"] = "token";

            List<TaskInstance> tasks = new List<TaskInstance>();
            Guid JobId = Guid.NewGuid();
            _message = Pipelines.AgentJobRequestMessageUtil.Convert(new AgentJobRequestMessage(plan, timeline, JobId, testName, testName, environment, tasks));

            _extensions.Setup(x => x.GetExtensions<IJobExtension>()).
                Returns(new[] { _jobExtension.Object }.ToList());

            _initResult.Clear();

            _jobExtension.Setup(x => x.InitializeJob(It.IsAny<IExecutionContext>(), It.IsAny<Pipelines.AgentJobRequestMessage>())).
                Returns(Task.FromResult(_initResult));
            _jobExtension.Setup(x => x.HostType)
                .Returns<string>(null);

            _proxyConfig.Setup(x => x.ProxyAddress)
                .Returns(string.Empty);

            var settings = new AgentSettings
            {
                AgentId = 1,
                AgentName = "agent1",
                ServerUrl = "https://test.visualstudio.com",
                WorkFolder = "_work",
            };

            _config.Setup(x => x.GetSettings())
                .Returns(settings);

            _logger.Setup(x => x.Setup(It.IsAny<Guid>(), It.IsAny<Guid>()));

            hc.SetSingleton(_config.Object);
            hc.SetSingleton(_jobServer.Object);
            hc.SetSingleton(_jobServerQueue.Object);
            hc.SetSingleton(_proxyConfig.Object);
            hc.SetSingleton(_cert.Object);
            hc.SetSingleton(_taskServer.Object);
            hc.SetSingleton(_stepRunner.Object);
            hc.SetSingleton(_extensions.Object);
            hc.SetSingleton(_temp.Object);
            hc.SetSingleton(_diagnosticLogManager.Object);
            hc.EnqueueInstance<IExecutionContext>(_jobEc);
            hc.EnqueueInstance<IPagingLogger>(_logger.Object);
            hc.SetSingleton(_asyncCommandContext.Object);
            hc.SetSingleton(_resourceMetricManager.Object);
            return hc;
        }

        private TestHostContext CreateMSITestContext([CallerMemberName] String testName = "")
        {
            var hc = new TestHostContext(this, testName);
            _jobEc = new Agent.Worker.ExecutionContext();
            _config = new Mock<IConfigurationStore>();
            _extensions = new Mock<IExtensionManager>();
            _jobExtension = new Mock<IJobExtension>();
            _jobServer = new Mock<IJobServer>();
            _jobServerQueue = new Mock<IJobServerQueue>();
            _proxyConfig = new Mock<IVstsAgentWebProxy>();
            _cert = new Mock<IAgentCertificateManager>();
            _taskServer = new Mock<ITaskServer>();
            _stepRunner = new Mock<IStepsRunner>();
            _logger = new Mock<IPagingLogger>();
            _temp = new Mock<ITempDirectoryManager>();
            _diagnosticLogManager = new Mock<IDiagnosticLogManager>();
            _asyncCommandContext = new Mock<IAsyncCommandContext>();
            _resourceMetricManager = new Mock<IResourceMetricsManager>();


            var expressionManager = new ExpressionManager();
            expressionManager.Initialize(hc);
            hc.SetSingleton<IExpressionManager>(expressionManager);

            _jobRunner = new JobRunner();
            _jobRunner.Initialize(hc);

            TaskOrchestrationPlanReference plan = new TaskOrchestrationPlanReference();
            TimelineReference timeline = new Timeline(Guid.NewGuid());
            JobEnvironment environment = new JobEnvironment();
            environment.Variables[Constants.Variables.System.Culture] = "en-US";
            environment.SystemConnection = new ServiceEndpoint()
            {
                Name = WellKnownServiceEndpointNames.SystemVssConnection,
                Url = new Uri("https://test.visualstudio.com"),
                Authorization = new EndpointAuthorization()
                {
                    Scheme = "ManagedServiceIdentity",
                }
            };
            environment.SystemConnection.Authorization.Parameters["AccessToken"] = "token";

            List<TaskInstance> tasks = new List<TaskInstance>();
            Guid JobId = Guid.NewGuid();
            _message = Pipelines.AgentJobRequestMessageUtil.Convert(new AgentJobRequestMessage(plan, timeline, JobId, testName, testName, environment, tasks));

            _extensions.Setup(x => x.GetExtensions<IJobExtension>()).
                Returns(new[] { _jobExtension.Object }.ToList());

            _initResult.Clear();

            _jobExtension.Setup(x => x.InitializeJob(It.IsAny<IExecutionContext>(), It.IsAny<Pipelines.AgentJobRequestMessage>())).
                Returns(Task.FromResult(_initResult));
            _jobExtension.Setup(x => x.HostType)
                .Returns<string>(null);

            _proxyConfig.Setup(x => x.ProxyAddress)
                .Returns(string.Empty);

            var settings = new AgentSettings
            {
                AgentId = 1,
                AgentName = "agent1",
                ServerUrl = "https://test.visualstudio.com",
                WorkFolder = "_work",
            };

            _config.Setup(x => x.GetSettings())
                .Returns(settings);

            _logger.Setup(x => x.Setup(It.IsAny<Guid>(), It.IsAny<Guid>()));

            hc.SetSingleton(_config.Object);
            hc.SetSingleton(_jobServer.Object);
            hc.SetSingleton(_jobServerQueue.Object);
            hc.SetSingleton(_proxyConfig.Object);
            hc.SetSingleton(_cert.Object);
            hc.SetSingleton(_taskServer.Object);
            hc.SetSingleton(_stepRunner.Object);
            hc.SetSingleton(_extensions.Object);
            hc.SetSingleton(_temp.Object);
            hc.SetSingleton(_diagnosticLogManager.Object);
            hc.EnqueueInstance<IExecutionContext>(_jobEc);
            hc.EnqueueInstance<IPagingLogger>(_logger.Object);
            hc.SetSingleton(_asyncCommandContext.Object);
            hc.SetSingleton(_resourceMetricManager.Object);
            return hc;
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task JobExtensionInitializeFailure()
        {
            using (var _tokenSource = new CancellationTokenSource())
            using (TestHostContext hc = CreateTestContext())
            {
                _jobExtension.Setup(x => x.InitializeJob(It.IsAny<IExecutionContext>(), It.IsAny<Pipelines.AgentJobRequestMessage>()))
                    .Throws(new Exception());

                await _jobRunner.RunAsync(_message, _tokenSource.Token);

                Assert.Equal(TaskResult.Failed, _jobEc.Result);
                _stepRunner.Verify(x => x.RunAsync(It.IsAny<IExecutionContext>(), It.IsAny<IList<IStep>>()), Times.Never);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task JobExtensionInitializeFailureMSI()
        {
            using (var _tokenSource = new CancellationTokenSource())
            using (TestHostContext hc = CreateMSITestContext())
            {
                _jobExtension.Setup(x => x.InitializeJob(It.IsAny<IExecutionContext>(), It.IsAny<Pipelines.AgentJobRequestMessage>()))
                    .Throws(new Exception());

                await _jobRunner.RunAsync(_message, _tokenSource.Token);

                Assert.Equal(TaskResult.Failed, _jobEc.Result);
                _stepRunner.Verify(x => x.RunAsync(It.IsAny<IExecutionContext>(), It.IsAny<IList<IStep>>()), Times.Never);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task JobExtensionInitializeCancelled()
        {
            using (var _tokenSource = new CancellationTokenSource())
            using (TestHostContext hc = CreateTestContext())
            {
                _jobExtension.Setup(x => x.InitializeJob(It.IsAny<IExecutionContext>(), It.IsAny<Pipelines.AgentJobRequestMessage>()))
                    .Throws(new OperationCanceledException());
                _tokenSource.Cancel();

                await _jobRunner.RunAsync(_message, _tokenSource.Token);

                Assert.Equal(TaskResult.Canceled, _jobEc.Result);
                _stepRunner.Verify(x => x.RunAsync(It.IsAny<IExecutionContext>(), It.IsAny<IList<IStep>>()), Times.Never);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task JobExtensionInitializeMSICancelled()
        {
            using (var _tokenSource = new CancellationTokenSource())
            using (TestHostContext hc = CreateMSITestContext())
            {
                _jobExtension.Setup(x => x.InitializeJob(It.IsAny<IExecutionContext>(), It.IsAny<Pipelines.AgentJobRequestMessage>()))
                    .Throws(new OperationCanceledException());
                _tokenSource.Cancel();

                await _jobRunner.RunAsync(_message, _tokenSource.Token);

                Assert.Equal(TaskResult.Canceled, _jobEc.Result);
                _stepRunner.Verify(x => x.RunAsync(It.IsAny<IExecutionContext>(), It.IsAny<IList<IStep>>()), Times.Never);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task EnableVerboseLoggingViaPipelineVariable()
        {
            using (var _tokenSource = new CancellationTokenSource())
            using (TestHostContext hc = CreateTestContext())
            {
                // Set the pipeline variable to enable verbose trace
                _message.Variables["VSTSAGENT_TRACE"] = "true";

                await _jobRunner.RunAsync(_message, _tokenSource.Token);

                var traceManager = hc.GetService<ITraceManager>();
                Assert.NotNull(traceManager);
                Assert.Equal(System.Diagnostics.SourceLevels.Verbose, traceManager.Switch.Level);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task UploadDiganosticLogIfEnvironmentVariableSet()
        {
            using (var _tokenSource = new CancellationTokenSource())
            using (TestHostContext hc = CreateTestContext())
            {
                _message.Variables[Constants.Variables.Agent.Diagnostic] = "true";

                await _jobRunner.RunAsync(_message, _tokenSource.Token);

                _diagnosticLogManager.Verify(x => x.UploadDiagnosticLogsAsync(It.IsAny<IExecutionContext>(),
                                                                         It.IsAny<Pipelines.AgentJobRequestMessage>(),
                                                                         It.IsAny<DateTime>()),
                                             Times.Once);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task UploadDiganosticLogIfEnvironmentVariableSetMSI()
        {
            using (var _tokenSource = new CancellationTokenSource())
            using (TestHostContext hc = CreateMSITestContext())
            {
                _message.Variables[Constants.Variables.Agent.Diagnostic] = "true";

                await _jobRunner.RunAsync(_message, _tokenSource.Token);

                _diagnosticLogManager.Verify(x => x.UploadDiagnosticLogsAsync(It.IsAny<IExecutionContext>(),
                                                                         It.IsAny<Pipelines.AgentJobRequestMessage>(),
                                                                         It.IsAny<DateTime>()),
                                             Times.Once);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task DontUploadDiagnosticLogIfEnvironmentVariableFalse()
        {
            using (var _tokenSource = new CancellationTokenSource())
            using (TestHostContext hc = CreateTestContext())
            {
                _message.Variables[Constants.Variables.Agent.Diagnostic] = "false";

                await _jobRunner.RunAsync(_message, _tokenSource.Token);

                _diagnosticLogManager.Verify(x => x.UploadDiagnosticLogsAsync(It.IsAny<IExecutionContext>(),
                                                                         It.IsAny<Pipelines.AgentJobRequestMessage>(),
                                                                         It.IsAny<DateTime>()),
                                             Times.Never);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task DontUploadDiagnosticLogIfEnvironmentVariableFalseMSI()
        {
            using (var _tokenSource = new CancellationTokenSource())
            using (TestHostContext hc = CreateTestContext())
            {
                _message.Variables[Constants.Variables.Agent.Diagnostic] = "false";

                await _jobRunner.RunAsync(_message, _tokenSource.Token);

                _diagnosticLogManager.Verify(x => x.UploadDiagnosticLogsAsync(It.IsAny<IExecutionContext>(),
                                                                         It.IsAny<Pipelines.AgentJobRequestMessage>(),
                                                                         It.IsAny<DateTime>()),
                                             Times.Never);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task DontUploadDiagnosticLogIfEnvironmentVariableMissing()
        {
            using (var _tokenSource = new CancellationTokenSource())
            using (TestHostContext hc = CreateTestContext())
            {
                await _jobRunner.RunAsync(_message, _tokenSource.Token);

                _diagnosticLogManager.Verify(x => x.UploadDiagnosticLogsAsync(It.IsAny<IExecutionContext>(),
                                                                         It.IsAny<Pipelines.AgentJobRequestMessage>(),
                                                                         It.IsAny<DateTime>()),
                                             Times.Never);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void DontUpdateWebConsoleLineRateIfJobServerQueueIsNull()
        {
            using (var _tokenSource = new CancellationTokenSource())
            using (TestHostContext hc = CreateTestContext())
            {
                _jobRunner.JobServerQueue = null;
                _jobRunner.UpdateMetadata(new JobMetadataMessage(It.IsAny<Guid>(), It.IsAny<Int32>()));
                _jobServerQueue.Verify(x => x.UpdateWebConsoleLineRate(It.IsAny<Int32>()), Times.Never());
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void DontUpdateWebConsoleLineRateIfJobServerQueueIsNullMSI()
        {
            using (var _tokenSource = new CancellationTokenSource())
            using (TestHostContext hc = CreateMSITestContext())
            {
                _jobRunner.JobServerQueue = null;
                _jobRunner.UpdateMetadata(new JobMetadataMessage(It.IsAny<Guid>(), It.IsAny<Int32>()));
                _jobServerQueue.Verify(x => x.UpdateWebConsoleLineRate(It.IsAny<Int32>()), Times.Never());
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void UpdateWebConsoleLineRateIfJobServerQueueIsNotNull()
        {
            using (var _tokenSource = new CancellationTokenSource())
            using (TestHostContext hc = CreateTestContext())
            {
                _jobRunner.JobServerQueue = hc.GetService<IJobServerQueue>();
                _jobRunner.UpdateMetadata(new JobMetadataMessage(It.IsAny<Guid>(), It.IsAny<Int32>()));
                _jobServerQueue.Verify(x => x.UpdateWebConsoleLineRate(It.IsAny<Int32>()), Times.Once());
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void UpdateWebConsoleLineRateIfJobServerQueueIsNotNullMSI()
        {
            using (var _tokenSource = new CancellationTokenSource())
            using (TestHostContext hc = CreateMSITestContext())
            {
                _jobRunner.JobServerQueue = hc.GetService<IJobServerQueue>();
                _jobRunner.UpdateMetadata(new JobMetadataMessage(It.IsAny<Guid>(), It.IsAny<Int32>()));
                _jobServerQueue.Verify(x => x.UpdateWebConsoleLineRate(It.IsAny<Int32>()), Times.Once());
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        [Trait("SkipOn", "linux")]
        [Trait("SkipOn", "freebsd")]
        [Trait("SkipOn", "darwin")]
        public async Task ServerOMDirectoryVariableSetCorrectlyOnWindows()
        {
            using (var _tokenSource = new CancellationTokenSource())
            using (TestHostContext hc = CreateTestContext())
            {
                await _jobRunner.RunAsync(_message, _tokenSource.Token);
                
                Assert.True(_jobEc.Variables.TryGetValue("Agent.ServerOMDirectory", out _),
                           "ServerOM directory variable should be set on Windows platform");
            }
        }

        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        // The final update is tried up to 5 times, 5 seconds apart; the job fails only when every try fails.
        [InlineData(false, 1, 2, TaskResult.Succeeded)]
        [InlineData(false, int.MaxValue, 5, TaskResult.Failed)]
        // A job with a failed step stays failed, whether or not the final update gets through.
        [InlineData(true, int.MaxValue, 5, TaskResult.Failed)]
        [InlineData(true, 1, 2, TaskResult.Failed)]
        public async Task FinalTimelineUpdateFailureAtJobEnd(bool stepFailed, int failedFinalUpdates, int expectedFinalUpdates, TaskResult expectedJobResult)
        {
            using (var tokenSource = new CancellationTokenSource())
            using (TestHostContext hc = CreateTestContext())
            {
                // Run through the real JobServerQueue; only the server is faked.
                var jobServer = new FakeTimelineJobServer();
                var jobServerQueue = new JobServerQueue();
                hc.SetSingleton<IJobServer>(jobServer.Object);
                hc.SetSingleton<IJobServerQueue>(jobServerQueue);
                _message.Plan.Version = 8;

                // Like PagingLogger.End(), queue the last job log page for upload when the job context completes.
                Guid logTimelineId = Guid.Empty;
                Guid logRecordId = Guid.Empty;
                _logger.Setup(x => x.Setup(It.IsAny<Guid>(), It.IsAny<Guid>()))
                    .Callback((Guid timelineId, Guid recordId) => { logTimelineId = timelineId; logRecordId = recordId; });
                _logger.Setup(x => x.End())
                    .Callback(() =>
                    {
                        string page = System.IO.Path.Combine(hc.GetDirectory(WellKnownDirectory.Work), $"{Guid.NewGuid()}.log");
                        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(page));
                        System.IO.File.WriteAllText(page, "Finishing: job");
                        jobServerQueue.QueueFileUpload(logTimelineId, logRecordId, "DistributedTask.Core.Log", "CustomToolLog", page, deleteSource: true);
                    });

                // Timeline updates succeed while the steps run; the final update (the one linking the job log) fails.
                _stepRunner.Setup(x => x.RunAsync(It.IsAny<IExecutionContext>(), It.IsAny<IList<IStep>>()))
                    .Returns(async (IExecutionContext jobContext, IList<IStep> steps) =>
                    {
                        await jobServer.WaitForSucceededTimelineUpdateAsync(r => r.Id == _message.JobId);
                        if (stepFailed)
                        {
                            jobContext.Result = TaskResult.Failed;
                        }
                    });
                jobServer.FailFinalTimelineUpdates(failedFinalUpdates);

                JobCompletedEvent jobCompletedEvent = null;
                jobServer.Mock.Setup(x => x.RaisePlanEventAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<JobCompletedEvent>(), It.IsAny<CancellationToken>()))
                    .Callback((Guid scopeIdentifier, string hubName, Guid planId, JobCompletedEvent jobEvent, CancellationToken token) => jobCompletedEvent = jobEvent)
                    .Returns(Task.CompletedTask);

                TaskResult result = await _jobRunner.RunAsync(_message, tokenSource.Token);

                Assert.Equal(stepFailed ? TaskResult.Failed : TaskResult.Succeeded, _jobEc.Result);
                Assert.Equal(expectedJobResult, result);
                Assert.NotNull(jobCompletedEvent);
                Assert.Equal(expectedJobResult, jobCompletedEvent.Result);
                List<TimelineUpdateCall> finalUpdates = jobServer.FinalTimelineUpdates();
                Assert.Equal(expectedFinalUpdates, finalUpdates.Count);
                Assert.Equal(failedFinalUpdates < expectedFinalUpdates, finalUpdates.Last().Succeeded);
                Assert.Equal(Enumerable.Repeat(TimeSpan.FromSeconds(5), expectedFinalUpdates - 1), hc.CapturedDelays);
            }
        }
    }
}
