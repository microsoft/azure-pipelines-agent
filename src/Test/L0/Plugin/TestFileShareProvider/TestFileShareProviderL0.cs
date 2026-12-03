// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Agent.Plugins;
using Agent.Plugins.PipelineArtifact;
using Agent.Sdk;
using Microsoft.TeamFoundation.Build.WebApi;
using Microsoft.TeamFoundation.DistributedTask.WebApi;
using Microsoft.VisualStudio.Services.Agent.Blob;
using Microsoft.VisualStudio.Services.Agent.Tests;
using Microsoft.VisualStudio.Services.Agent.Util;
using Microsoft.VisualStudio.Services.BlobStore.Common;
using Microsoft.VisualStudio.Services.Content.Common.Tracing;
using Microsoft.VisualStudio.Services.WebApi;
using Moq;
using Xunit;
using Pipelines = Microsoft.TeamFoundation.DistributedTask.Pipelines;

namespace Microsoft.VisualStudio.Services.Agent.Tests
{
    public class TestFileShareProviderL0
    {
        private const string TestSourceFolder = "sourceFolder";
        private const string TestDestFolder = "destFolder";
        private const string TestDownloadSourceFolder = "sourceDownloadFolder";

        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task FactoryTraceOutputRespectsExternalOutputFiltering(bool publish, bool filteringEnabled)
        {
            const string externalMessage = "Artifact client message containing an incomplete marker: ##vso[";
            List<string> messages = new List<string>();
            Mock<ITraceWriter> trace = new Mock<ITraceWriter>();
            trace
                .Setup(writer => writer.Info(It.IsAny<string>(), It.IsAny<string>()))
                .Callback((string message, string operation) => messages.Add(message));
            AgentTaskPluginExecutionContext context = new AgentTaskPluginExecutionContext(trace.Object);
            context.Variables["AZP_AGENT_ENABLE_PLUGIN_EXTERNAL_OUTPUT_FILTERING"] =
                new VariableValue(filteringEnabled.ToString());

            Mock<IDedupManifestArtifactClientFactory> factory = new Mock<IDedupManifestArtifactClientFactory>();
            factory
                .Setup(clientFactory => clientFactory.CreateDedupManifestClientAsync(
                    It.IsAny<bool>(),
                    It.IsAny<Action<string>>(),
                    It.IsAny<VssConnection>(),
                    It.IsAny<IDomainId>(),
                    It.IsAny<BlobStore.WebApi.Contracts.Client>(),
                    It.IsAny<AgentTaskPluginExecutionContext>(),
                    It.IsAny<CancellationToken>()))
                .Callback((bool verbose, Action<string> output, VssConnection connection, IDomainId domainId,
                    BlobStore.WebApi.Contracts.Client client, AgentTaskPluginExecutionContext executionContext,
                    CancellationToken cancellationToken) => output(externalMessage))
                .ThrowsAsync(new OperationCanceledException());

            FileShareProvider provider = new FileShareProvider(context, null, context.CreateArtifactsTracer(), factory.Object);

            await Assert.ThrowsAsync<OperationCanceledException>(() => publish
                ? provider.PublishArtifactAsync("source", "destination", 1, CancellationToken.None)
                : provider.DownloadMultipleArtifactsAsync(
                    new ArtifactDownloadParameters(), Array.Empty<BuildArtifact>(), CancellationToken.None, context));

            string expectedMessage = filteringEnabled
                ? externalMessage.Replace("##vso[", "##_vso[")
                : externalMessage;
            Assert.Contains(expectedMessage, messages);
            if (filteringEnabled)
            {
                Assert.DoesNotContain(externalMessage, messages);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task TestPublishArtifactAsync()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // Robocopy only works in Windows and since agent is using Xunit, Assert.Inconclusive doesn't exist. 
                return;
            }

            byte[] sourceContent = GenerateRandomData();
            TestFile sourceFile = new TestFile(sourceContent);

            sourceFile.PlaceItem(Path.Combine(Directory.GetCurrentDirectory(), Path.Combine(TestSourceFolder, "test1.txt")));

            using (var hostContext = new TestHostContext(this))
            {
                var context = new AgentTaskPluginExecutionContext(hostContext.GetTrace());
                context.Variables.Add("system.hosttype", "build");
                var provider = new FileShareProvider(context, null, context.CreateArtifactsTracer(), new MockDedupManifestArtifactClientFactory());

                // Get source directory path and destination directory path
                string sourcePath = Path.Combine(Directory.GetCurrentDirectory(), TestSourceFolder);
                string destPath = Path.Combine(Directory.GetCurrentDirectory(), TestDestFolder);
                await provider.PublishArtifactAsync(sourcePath, destPath, 1, CancellationToken.None);
                var sourceFiles = Directory.GetFiles(sourcePath);
                var destFiles = Directory.GetFiles(destPath);
                Assert.Equal(sourceFiles.Length, destFiles.Length);
                foreach (var file in sourceFiles)
                {
                    string destFile = destFiles.FirstOrDefault(f => Path.GetFileName(f).Equals(Path.GetFileName(file)));
                    Assert.True(StructuralComparisons.StructuralEqualityComparer.Equals(ComputeHash(file), ComputeHash(destFile)));
                }
                TestCleanup();
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task TestDownloadArtifactAsync()
        {
            byte[] sourceContent1 = GenerateRandomData();
            byte[] sourceContent2 = GenerateRandomData();
            TestFile sourceFile1 = new TestFile(sourceContent1);
            TestFile sourceFile2 = new TestFile(sourceContent2);

            sourceFile1.PlaceItem(Path.Combine(Directory.GetCurrentDirectory(), Path.Combine(TestDownloadSourceFolder, "drop/test2.txt")));
            sourceFile2.PlaceItem(Path.Combine(Directory.GetCurrentDirectory(), Path.Combine(TestDownloadSourceFolder, "drop/test3.txt")));

            using (var hostContext = new TestHostContext(this))
            {
                var context = new AgentTaskPluginExecutionContext(hostContext.GetTrace());
                var provider = new FileShareProvider(context, null, context.CreateArtifactsTracer(), new MockDedupManifestArtifactClientFactory());

                string sourcePath = Path.Combine(Directory.GetCurrentDirectory(), TestDownloadSourceFolder);
                string destPath = Path.Combine(Directory.GetCurrentDirectory(), TestDestFolder);
                ArtifactDownloadParameters downloadParameters = new ArtifactDownloadParameters();
                downloadParameters.TargetDirectory = destPath;
                downloadParameters.MinimatchFilters = new string[] { "**" };
                BuildArtifact buildArtifact = new BuildArtifact();
                buildArtifact.Name = "drop";
                buildArtifact.Resource = new ArtifactResource();
                buildArtifact.Resource.Data = sourcePath;

                await provider.DownloadMultipleArtifactsAsync(downloadParameters, new List<BuildArtifact> { buildArtifact }, CancellationToken.None, context);
                var sourceFiles = Directory.GetFiles(sourcePath);
                var destFiles = Directory.GetFiles(destPath);

                Assert.Equal(sourceFiles.Length, destFiles.Length);
                foreach (var file in sourceFiles)
                {
                    string destFile = destFiles.FirstOrDefault(f => Path.GetFileName(f).Equals(Path.GetFileName(file)));
                    Assert.True(StructuralComparisons.StructuralEqualityComparer.Equals(ComputeHash(file), ComputeHash(destFile)));
                }
                TestCleanup();
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task TestDownloadArtifactAsyncWithMinimatchPattern()
        {
            byte[] sourceContent1 = GenerateRandomData();
            byte[] sourceContent2 = GenerateRandomData();
            TestFile sourceFile1 = new TestFile(sourceContent1);
            TestFile sourceFile2 = new TestFile(sourceContent2);

            sourceFile1.PlaceItem(Path.Combine(Directory.GetCurrentDirectory(), Path.Combine(TestDownloadSourceFolder, "drop/test2.txt")));
            sourceFile2.PlaceItem(Path.Combine(Directory.GetCurrentDirectory(), Path.Combine(TestDownloadSourceFolder, "drop/test3.txt")));

            using (var hostContext = new TestHostContext(this))
            {
                var context = new AgentTaskPluginExecutionContext(hostContext.GetTrace());
                var provider = new FileShareProvider(context, null, context.CreateArtifactsTracer(), new MockDedupManifestArtifactClientFactory());

                string sourcePath = Path.Combine(Directory.GetCurrentDirectory(), TestDownloadSourceFolder);
                string destPath = Path.Combine(Directory.GetCurrentDirectory(), TestDestFolder);
                ArtifactDownloadParameters downloadParameters = new ArtifactDownloadParameters();
                downloadParameters.TargetDirectory = destPath;
                downloadParameters.MinimatchFilters = new string[] { "drop/test2.txt" };
                BuildArtifact buildArtifact = new BuildArtifact();
                buildArtifact.Name = "drop";
                buildArtifact.Resource = new ArtifactResource();
                buildArtifact.Resource.Data = sourcePath;

                await provider.DownloadMultipleArtifactsAsync(downloadParameters, new List<BuildArtifact> { buildArtifact }, CancellationToken.None, context);
                var sourceFiles = Directory.GetFiles(sourcePath);
                var destFiles = Directory.GetFiles(Path.Combine(destPath, buildArtifact.Name));
                Assert.Equal(1, destFiles.Length);
                foreach (var file in sourceFiles)
                {
                    string destFile = destFiles.FirstOrDefault(f => Path.GetFileName(f).Equals(Path.GetFileName(file)));
                    Assert.True(StructuralComparisons.StructuralEqualityComparer.Equals(ComputeHash(file), ComputeHash(destFile)));
                }
                TestCleanup();
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task DownloadDoesNotWriteThroughLinkOutOfContainerMounts()
        {
            string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            try
            {
                string source = Path.Combine(root, "source");
                new TestFile(GenerateRandomData()).PlaceItem(Path.Combine(source, "drop", "test.txt"));
                string mount = Directory.CreateDirectory(Path.Combine(root, "mount")).FullName;
                string outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
                Util.PluginFileAccessGuardL0.CreateDirectoryLink(Path.Combine(mount, "drop"), outside);

                using (var hostContext = new TestHostContext(this))
                {
                    AgentTaskPluginExecutionContext context = CreateContainerContext(hostContext, mount, source);
                    var provider = new FileShareProvider(context, null, context.CreateArtifactsTracer(), new MockDedupManifestArtifactClientFactory());

                    Exception ex = await Assert.ThrowsAnyAsync<Exception>(() => provider.DownloadMultipleArtifactsAsync(
                        CreateDownloadParameters(mount), new List<BuildArtifact> { CreateArtifact(source) }, CancellationToken.None, context));

                    Assert.Contains("outside the mounts of the container", ex.ToString());
                    Assert.Empty(Directory.GetFiles(outside));
                }
            }
            finally
            {
                IOUtil.DeleteDirectory(root, CancellationToken.None);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task DownloadDoesNotReadSourceOutsideContainerMounts()
        {
            string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            try
            {
                string source = Path.Combine(root, "source");
                new TestFile(GenerateRandomData()).PlaceItem(Path.Combine(source, "drop", "test.txt"));
                string mount = Directory.CreateDirectory(Path.Combine(root, "mount")).FullName;

                using (var hostContext = new TestHostContext(this))
                {
                    AgentTaskPluginExecutionContext context = CreateContainerContext(hostContext, mount);
                    var provider = new FileShareProvider(context, null, context.CreateArtifactsTracer(), new MockDedupManifestArtifactClientFactory());

                    Exception ex = await Assert.ThrowsAnyAsync<Exception>(() => provider.DownloadMultipleArtifactsAsync(
                        CreateDownloadParameters(mount), new List<BuildArtifact> { CreateArtifact(source) }, CancellationToken.None, context));

                    Assert.Contains("outside the mounts of the container", ex.ToString());
                    Assert.False(Directory.Exists(Path.Combine(mount, "drop")));
                }
            }
            finally
            {
                IOUtil.DeleteDirectory(root, CancellationToken.None);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void IsRemoteShareOnlyForSharesOnOtherMachines()
        {
            bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            Assert.Equal(windows, FileShareProvider.IsRemoteShare(@"\\192.0.2.1\share\drop"));
            Assert.Equal(windows, FileShareProvider.IsRemoteShare(@"\\?\UNC\192.0.2.1\share\drop"));
            Assert.False(FileShareProvider.IsRemoteShare(@"\\localhost\c$\drop"));
            Assert.False(FileShareProvider.IsRemoteShare(@"\\127.0.0.1\c$\drop"));
            Assert.False(FileShareProvider.IsRemoteShare(@"\\0--1.ipv6-literal.net\c$\drop"));
            Assert.False(FileShareProvider.IsRemoteShare($@"\\{Environment.MachineName}\c$\drop"));
            Assert.False(FileShareProvider.IsRemoteShare(@"\\?\C:\drop"));
            Assert.False(FileShareProvider.IsRemoteShare(@"C:\drop"));
            Assert.False(FileShareProvider.IsRemoteShare("/mnt/drops/drop"));
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task DownloadInsideContainerMountsStillWorksWithBoundaryEnforced()
        {
            string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            try
            {
                string source = Path.Combine(root, "source");
                byte[] content = GenerateRandomData();
                new TestFile(content).PlaceItem(Path.Combine(source, "drop", "nested", "test.txt"));
                string mount = Directory.CreateDirectory(Path.Combine(root, "mount")).FullName;

                using (var hostContext = new TestHostContext(this))
                {
                    AgentTaskPluginExecutionContext context = CreateContainerContext(hostContext, mount, source);
                    var provider = new FileShareProvider(context, null, context.CreateArtifactsTracer(), new MockDedupManifestArtifactClientFactory());

                    await provider.DownloadMultipleArtifactsAsync(
                        CreateDownloadParameters(mount), new List<BuildArtifact> { CreateArtifact(source) }, CancellationToken.None, context);

                    Assert.Equal(content, File.ReadAllBytes(Path.Combine(mount, "drop", "nested", "test.txt")));
                }
            }
            finally
            {
                IOUtil.DeleteDirectory(root, CancellationToken.None);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task DownloadWithOnlyTelemetryOnCopiesLikeBeforeAndRecordsSourceOutsideMounts()
        {
            string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            try
            {
                string source = Path.Combine(root, "source");
                byte[] content = GenerateRandomData();
                new TestFile(content).PlaceItem(Path.Combine(source, "drop", "test.txt"));
                string mount = Directory.CreateDirectory(Path.Combine(root, "mount")).FullName;

                var output = new List<string>();
                Mock<ITraceWriter> trace = new Mock<ITraceWriter>();
                trace
                    .Setup(writer => writer.Info(It.IsAny<string>(), It.IsAny<string>()))
                    .Callback((string message, string operation) => output.Add(message));
                var context = new AgentTaskPluginExecutionContext(trace.Object);
                context.Variables["DistributedTask.Agent.ContainerBoundaryTelemetry"] = new VariableValue("true");
                context.Container = new ContainerInfo(new Pipelines.ContainerResource() { Alias = "container", Image = "foo" }, isJobContainer: false);
                context.Container.MountVolumes.Add(new MountVolume(mount, "/mount"));
                var provider = new FileShareProvider(context, null, context.CreateArtifactsTracer(), new MockDedupManifestArtifactClientFactory());

                await provider.DownloadMultipleArtifactsAsync(
                    CreateDownloadParameters(mount), new List<BuildArtifact> { CreateArtifact(source) }, CancellationToken.None, context);
                PluginFileAccessGuard.PublishTelemetry(context, "DownloadBuildArtifactTaskV1_0_0", taskCompleted: true);

                Assert.Equal(content, File.ReadAllBytes(Path.Combine(mount, "drop", "test.txt")));
                Assert.Contains("\"MountCheck\":\"OutsideMounts\"", Assert.Single(Util.PluginFileAccessGuardL0.GetTelemetryEvents(output)));
            }
            finally
            {
                IOUtil.DeleteDirectory(root, CancellationToken.None);
            }
        }

        private static AgentTaskPluginExecutionContext CreateContainerContext(TestHostContext hostContext, string mount, string readOnlySourceMount = null)
        {
            var context = new AgentTaskPluginExecutionContext(hostContext.GetTrace());
            context.Variables["DistributedTask.Agent.EnforceContainerBoundary"] = new VariableValue("true");
            context.Container = new ContainerInfo(new Pipelines.ContainerResource() { Alias = "container", Image = "foo" }, isJobContainer: false);
            context.Container.MountVolumes.Add(new MountVolume(mount, "/mount"));
            if (readOnlySourceMount != null)
            {
                context.Container.MountVolumes.Add(new MountVolume(readOnlySourceMount, "/source", readOnly: true));
            }

            return context;
        }

        private static ArtifactDownloadParameters CreateDownloadParameters(string targetDirectory)
        {
            return new ArtifactDownloadParameters { TargetDirectory = targetDirectory, MinimatchFilters = new[] { "**" } };
        }

        private static BuildArtifact CreateArtifact(string source)
        {
            return new BuildArtifact { Name = "drop", Resource = new ArtifactResource { Data = source } };
        }

        private void TestCleanup()
        {
            DirectoryInfo destDir = new DirectoryInfo(TestDestFolder);

            foreach (FileInfo file in destDir.GetFiles("*", SearchOption.AllDirectories))
            {
                file.Delete();
            }

            foreach (DirectoryInfo dir in destDir.EnumerateDirectories())
            {
                dir.Delete(true);
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Security", "CA5394:Do not use insecure randomness")]
        private byte[] GenerateRandomData()
        {
            byte[] data = new byte[1024];
            Random rng = new Random();
            rng.NextBytes(data);
            return data;
        }

        private byte[] ComputeHash(string filePath)
        {
            using (SHA256 sha256Hash = SHA256.Create())
            {
                return sha256Hash.ComputeHash(File.ReadAllBytes(filePath));
            }
        }
    }

    public class TestFile
    {
        public byte[] Content { get; protected set; }
        protected internal TestFile(byte[] content)
        {
            this.Content = content;
        }

        internal void PlaceItem(string path)
        {
            var dir = Path.GetDirectoryName(path);
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            // If the file path ends in a directory (empty dir), don't attempt opening a file handle on it.
            if (!string.IsNullOrEmpty(Path.GetFileName(path)))
            {
                File.WriteAllBytes(path, this.Content);
            }
        }
    }
}