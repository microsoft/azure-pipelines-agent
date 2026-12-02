// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Dataflow;
using Agent.Plugins.PipelineArtifact.Telemetry;
using Agent.Sdk;
using Agent.Sdk.Knob;
using BuildXL.Cache.ContentStore.Hashing;
using Microsoft.TeamFoundation.Build.WebApi;
using Microsoft.VisualStudio.Services.Agent.Blob;
using Microsoft.VisualStudio.Services.Agent.Util;
using Microsoft.VisualStudio.Services.BlobStore.Common;
using Microsoft.VisualStudio.Services.BlobStore.Common.Telemetry;
using Microsoft.VisualStudio.Services.BlobStore.WebApi;
using Microsoft.VisualStudio.Services.Content.Common;
using Microsoft.VisualStudio.Services.Content.Common.Tracing;
using Microsoft.VisualStudio.Services.WebApi;
using Minimatch;

namespace Agent.Plugins
{
    internal class FileShareProvider : IArtifactProvider
    {
        private readonly AgentTaskPluginExecutionContext context;
        private readonly IAppTraceSource tracer;
        private const int defaultParallelCount = 1;
        private readonly VssConnection connection;
        private readonly IDedupManifestArtifactClientFactory factory;

        // Default stream buffer size set in the existing file share implementation https://github.com/microsoft/azure-pipelines-agent/blob/ffb3a9b3e2eb5a1f34a0f45d0f2b8639740d37d3/src/Agent.Worker/Release/Artifacts/FileShareArtifact.cs#L154
        private const int DefaultStreamBufferSize = 8192;

        private static readonly Lazy<HashSet<IPAddress>> s_thisMachineAddresses = new Lazy<HashSet<IPAddress>>(GetThisMachineAddresses);

        public FileShareProvider(AgentTaskPluginExecutionContext context, VssConnection connection, IAppTraceSource tracer, IDedupManifestArtifactClientFactory factory)
        {
            this.factory = factory;
            this.context = context;
            this.tracer = tracer;
            this.connection = connection;
        }

        public async Task DownloadSingleArtifactAsync(
            ArtifactDownloadParameters downloadParameters,
            BuildArtifact buildArtifact,
            CancellationToken cancellationToken,
            AgentTaskPluginExecutionContext context)
        {
            await DownloadMultipleArtifactsAsync(downloadParameters, new List<BuildArtifact> { buildArtifact }, cancellationToken, context);
        }

        public async Task DownloadMultipleArtifactsAsync(
            ArtifactDownloadParameters downloadParameters,
            IEnumerable<BuildArtifact> buildArtifacts,
            CancellationToken cancellationToken,
            AgentTaskPluginExecutionContext context)
        {
            context.Warning(StringUtil.Loc("DownloadArtifactWarning", "UNC"));
            var (dedupManifestClient, clientTelemetry) = await this.factory.CreateDedupManifestClientAsync(
                context.IsSystemDebugTrue(),
                (str) => context.OutputExternal(str),
                connection,
                WellKnownDomainIds.DefaultDomainId,
                Microsoft.VisualStudio.Services.BlobStore.WebApi.Contracts.Client.FileShare,
                context,
                cancellationToken);

            using (clientTelemetry)
            {
                FileShareActionRecord downloadRecord = clientTelemetry.CreateRecord<FileShareActionRecord>((level, uri, type) =>
                    new FileShareActionRecord(level, uri, type, nameof(DownloadArtifactsAsync), context));

                await clientTelemetry.MeasureActionAsync(
                    record: downloadRecord,
                    actionAsync: async () =>
                    {
                        return await DownloadArtifactsAsync(downloadParameters, buildArtifacts, cancellationToken);
                    }
                );

                // Send results to CustomerIntelligence
                context.PublishTelemetry(area: PipelineArtifactConstants.AzurePipelinesAgent, feature: PipelineArtifactConstants.PipelineArtifact, record: downloadRecord);
            }
        }

        private async Task<FileShareDownloadResult> DownloadArtifactsAsync(ArtifactDownloadParameters downloadParameters, IEnumerable<BuildArtifact> buildArtifacts, CancellationToken cancellationToken)
        {
            var records = new List<ArtifactRecord>();
            long totalContentSize = 0;
            int totalFileCount = 0;
            foreach (var buildArtifact in buildArtifacts)
            {
                var downloadRootPath = Path.Combine(buildArtifact.Resource.Data, buildArtifact.Name);
                var minimatchPatterns = downloadParameters.MinimatchFilters.Select(pattern => Path.Combine(buildArtifact.Resource.Data, pattern));
                var customMinimatchOptions = downloadParameters.CustomMinimatchOptions;
                var record = await this.DownloadFileShareArtifactAsync(downloadRootPath, Path.Combine(downloadParameters.TargetDirectory, buildArtifact.Name), defaultParallelCount, downloadParameters, cancellationToken, minimatchPatterns);
                totalContentSize += record.ContentSize;
                totalFileCount += record.FileCount;
                records.Add(record);
            }

            return new FileShareDownloadResult(records, totalFileCount, totalContentSize);
        }

        public async Task PublishArtifactAsync(
            string sourcePath,
            string destPath,
            int parallelCount,
            CancellationToken cancellationToken)
        {
            var (dedupManifestClient, clientTelemetry) = await this.factory.CreateDedupManifestClientAsync(
                context.IsSystemDebugTrue(),
                (str) => context.OutputExternal(str),
                connection,
                WellKnownDomainIds.DefaultDomainId,
                Microsoft.VisualStudio.Services.BlobStore.WebApi.Contracts.Client.FileShare,
                context,
                cancellationToken);

            using (clientTelemetry)
            {
                FileShareActionRecord publishRecord = clientTelemetry.CreateRecord<FileShareActionRecord>((level, uri, type) =>
                    new FileShareActionRecord(level, uri, type, nameof(PublishArtifactAsync), context));

                await clientTelemetry.MeasureActionAsync(
                    record: publishRecord,
                    actionAsync: async () =>
                    {
                        return await PublishArtifactUsingRobocopyAsync(this.context, sourcePath, destPath, parallelCount, cancellationToken);
                    }
                );

                // Send results to CustomerIntelligence
                context.PublishTelemetry(area: PipelineArtifactConstants.AzurePipelinesAgent, feature: PipelineArtifactConstants.PipelineArtifact, record: publishRecord);
            }
        }

        private async Task<FileSharePublishResult> PublishArtifactUsingRobocopyAsync(
            AgentTaskPluginExecutionContext executionContext,
            string dropLocation,
            string downloadFolderPath,
            int parallelCount,
            CancellationToken cancellationToken)
        {
            executionContext.Output(StringUtil.Loc("PublishingArtifactUsingRobocopy"));
            using (var processInvoker = new ProcessInvoker(this.context, disableWorkerCommands: true))
            {
                // Save STDOUT from worker, worker will use STDOUT report unhandle exception.
                processInvoker.OutputDataReceived += delegate (object sender, ProcessDataReceivedEventArgs stdout)
                {
                    if (!string.IsNullOrEmpty(stdout.Data))
                    {
                        executionContext.Output(stdout.Data);
                    }
                };

                // Save STDERR from worker, worker will use STDERR on crash.
                processInvoker.ErrorDataReceived += delegate (object sender, ProcessDataReceivedEventArgs stderr)
                {
                    if (!string.IsNullOrEmpty(stderr.Data))
                    {
                        executionContext.Error(stderr.Data);
                    }
                };

                var trimChars = new[] { '\\', '/' };

                dropLocation = Path.Combine(dropLocation.TrimEnd(trimChars));
                downloadFolderPath = downloadFolderPath.TrimEnd(trimChars);

                string robocopyArguments = "\"" + dropLocation + "\" \"" + downloadFolderPath + "\" * /E /COPY:DA /NP /R:3";

                robocopyArguments += " /MT:" + parallelCount;

                int exitCode = await processInvoker.ExecuteAsync(
                        workingDirectory: "",
                        fileName: "robocopy",
                        arguments: robocopyArguments,
                        environment: null,
                        requireExitCodeZero: false,
                        outputEncoding: null,
                        killProcessOnCancel: true,
                        cancellationToken: cancellationToken);

                executionContext.Output(StringUtil.Loc("RobocopyBasedPublishArtifactTaskExitCode", exitCode));
                // Exit code returned from robocopy. For more info https://blogs.technet.microsoft.com/deploymentguys/2008/06/16/robocopy-exit-codes/
                if (exitCode >= 8)
                {
                    throw new Exception(StringUtil.Loc("RobocopyBasedPublishArtifactTaskFailed", exitCode));
                }

                return new FileSharePublishResult(exitCode);
            }
        }

        private async Task<ArtifactRecord> DownloadFileShareArtifactAsync(
            string sourcePath,
            string destPath,
            int parallelCount,
            ArtifactDownloadParameters downloadParameters,
            CancellationToken cancellationToken,
            IEnumerable<string> minimatchPatterns = null)
        {
            Stopwatch watch = Stopwatch.StartNew();

            bool enforceContainerBoundary = AgentKnobs.EnforceContainerBoundary.GetValue(context).AsBoolean();

            IEnumerable<Func<string, bool>> minimatchFuncs = MinimatchHelper.GetMinimatchFuncs(minimatchPatterns, this.tracer);

            var trimChars = new[] { '\\', '/' };

            sourcePath = sourcePath.TrimEnd(trimChars);

            var artifactName = new DirectoryInfo(sourcePath).Name;

            bool localSourceInContainer = context.Container != null && !IsRemoteShare(sourcePath);
            if (localSourceInContainer)
            {
                PluginFileAccessGuard.PublishAudit(context, "DownloadArtifact", "FileShareSource", sourcePath, write: false);
            }

            bool checkSource = enforceContainerBoundary && localSourceInContainer;

            List<FileInfo> files = (checkSource
                ? PluginFileAccessGuard.EnumerateFileInfosWithinMounts(context.Container, sourcePath, "*", SearchOption.AllDirectories)
                : new DirectoryInfo(sourcePath).EnumerateFiles("*", SearchOption.AllDirectories)).ToList();

            ArtifactItemFilters filters = new ArtifactItemFilters(connection, tracer);

            // Getting list of file paths. It is useful to handle list of paths instead of files.
            // Also it allows to use the same methods for FileContainerProvider and FileShareProvider.
            List<string> paths = new List<string>();
            foreach (FileInfo file in files)
            {
                string pathInArtifact = filters.RemoveSourceDirFromPath(file, sourcePath);
                paths.Add(Path.Combine(artifactName, pathInArtifact));
            }

            Options customMinimatchOptions;
            if (downloadParameters.CustomMinimatchOptions != null)
            {
                customMinimatchOptions = downloadParameters.CustomMinimatchOptions;
            }
            else
            {
                customMinimatchOptions = new Options()
                {
                    Dot = true,
                    NoBrace = true,
                    AllowWindowsPaths = PlatformUtil.RunningOnWindows
                };
            }

            Hashtable map = filters.GetMapToFilterItems(paths, downloadParameters.MinimatchFilters, customMinimatchOptions);

            // Returns filtered list of artifact items. Uses minimatch filters specified in downloadParameters.
            IEnumerable<FileInfo> filteredFiles = filters.ApplyPatternsMapToFileShareItems(files, map, sourcePath);

            tracer.Info($"{filteredFiles.ToList().Count} final results");

            IEnumerable<FileInfo> excludedItems = files.Except(filteredFiles);
            foreach (FileInfo item in excludedItems)
            {
                tracer.Info($"File excluded: {item.FullName}");
            }

            var parallelism = new ExecutionDataflowBlockOptions()
            {
                MaxDegreeOfParallelism = parallelCount,
                BoundedCapacity = 2 * parallelCount,
                CancellationToken = cancellationToken
            };

            var contentSize = 0;
            var fileCount = 0;

            var actionBlock = NonSwallowingActionBlock.Create<FileInfo>(
               action: async file =>
                {
                    if (minimatchFuncs == null || minimatchFuncs.Any(match => match(file.FullName)))
                    {
                        string tempPath = Path.Combine(destPath, Path.GetRelativePath(sourcePath, file.FullName));
                        context.OutputExternal(StringUtil.Loc("CopyFileToDestination", file, tempPath));
                        string writePath = tempPath;
                        if (enforceContainerBoundary)
                        {
                            // Also covers the folder created for this file.
                            writePath = PluginFileAccessGuard.EnsureWithinMounts(context.Container, tempPath, write: true);
                        }
                        FileInfo tempFile = new System.IO.FileInfo(writePath);
                        string readPath = file.FullName;
                        if (checkSource)
                        {
                            readPath = PluginFileAccessGuard.EnsureWithinMounts(context.Container, readPath, write: false);
                        }
                        using (StreamReader fileReader = GetFileReader(readPath))
                        {
                            await WriteStreamToFile(
                                fileReader.BaseStream,
                                tempFile.FullName,
                                DefaultStreamBufferSize,
                                cancellationToken);
                        }
                        Interlocked.Add(ref contentSize, tempPath.Length);
                        Interlocked.Increment(ref fileCount);
                    }
                },
                dataflowBlockOptions: parallelism);

            await actionBlock.SendAllAndCompleteAsync(filteredFiles, actionBlock, cancellationToken);

            watch.Stop();

            return new ArtifactRecord(artifactName,
                                      fileCount,
                                      contentSize,
                                      watch.ElapsedMilliseconds);
        }

        private async Task WriteStreamToFile(Stream stream, string filePath, int bufferSize, CancellationToken cancellationToken)
        {
            ArgUtil.NotNull(stream, nameof(stream));
            ArgUtil.NotNullOrEmpty(filePath, nameof(filePath));

            EnsureDirectoryExists(Path.GetDirectoryName(filePath));
            using (var targetStream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize, useAsync: true))
            {
                await stream.CopyToAsync(targetStream, bufferSize, cancellationToken);
            }
        }

        private StreamReader GetFileReader(string filePath)
        {
            string path = Path.Combine(ValidatePath(filePath));
            if (!File.Exists(path))
            {
                throw new FileNotFoundException(StringUtil.Loc("FileNotFound", path));
            }

            return new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, DefaultStreamBufferSize, true));
        }

        private void EnsureDirectoryExists(string directoryPath)
        {
            string path = ValidatePath(directoryPath);
            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
            }
        }

        private string ValidatePath(string path)
        {
            ArgUtil.NotNullOrEmpty(path, nameof(path));
            return Path.GetFullPath(path);
        }

        /// <summary>
        /// True for a Windows share on another machine, such as \\server\share. Paths that lead
        /// back to this machine, like \\localhost\c$, \\?\C:\ or this machine's own name, are local.
        /// On Linux and macOS a share is mounted as a normal folder, so it's always local here.
        /// </summary>
        internal static bool IsRemoteShare(string path)
        {
            if (!PlatformUtil.RunningOnWindows || string.IsNullOrEmpty(path))
            {
                return false;
            }

            string normalized = path.Replace('/', '\\');
            string rest;
            if (normalized.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                rest = normalized.Substring(@"\\?\UNC\".Length);
            }
            else if (normalized.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                normalized.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                return false;
            }
            else if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
            {
                rest = normalized.Substring(2);
            }
            else
            {
                return false;
            }

            int end = rest.IndexOf('\\');
            return !IsThisMachine(end < 0 ? rest : rest.Substring(0, end));
        }

        private static bool IsThisMachine(string server)
        {
            // WebDAV form, like server@SSL@8443.
            int at = server.IndexOf('@');
            if (at >= 0)
            {
                server = server.Substring(0, at);
            }

            if (server.Length == 0 || server == "." || server == "?" ||
                server.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                server.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            const string Ipv6LiteralSuffix = ".ipv6-literal.net";
            string address = server.EndsWith(Ipv6LiteralSuffix, StringComparison.OrdinalIgnoreCase)
                ? server.Substring(0, server.Length - Ipv6LiteralSuffix.Length).Replace('-', ':').Replace('s', '%')
                : server;

            IPAddress[] addresses;
            if (IPAddress.TryParse(address, out IPAddress parsed))
            {
                addresses = new[] { parsed };
            }
            else
            {
                try
                {
                    if (server.Equals(Dns.GetHostName(), StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    addresses = Dns.GetHostAddresses(server);
                }
                catch (Exception)
                {
                    // The name can't be resolved, so it can't lead back to this machine.
                    return false;
                }
            }

            return addresses.Select(Normalize).Any(ip =>
                IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || s_thisMachineAddresses.Value.Contains(ip));
        }

        private static HashSet<IPAddress> GetThisMachineAddresses()
        {
            IEnumerable<IPAddress> addresses;
            try
            {
                // Every address this machine can use as a source address, and much faster than
                // listing the network adapters.
                addresses = Dns.GetHostAddresses(Dns.GetHostName());
            }
            catch (Exception)
            {
                addresses = NetworkInterface.GetAllNetworkInterfaces()
                    .SelectMany(networkInterface => networkInterface.GetIPProperties().UnicastAddresses)
                    .Select(unicast => unicast.Address);
            }

            return new HashSet<IPAddress>(addresses.Select(Normalize));
        }

        private static IPAddress Normalize(IPAddress address)
        {
            return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        }
    }
}