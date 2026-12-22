// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Agent.Plugins;
using Agent.Sdk;
using Microsoft.TeamFoundation.Build.WebApi;
using Microsoft.TeamFoundation.DistributedTask.WebApi;
using Microsoft.VisualStudio.Services.Agent.Util;
using Microsoft.VisualStudio.Services.FileContainer;
using Minimatch;
using Xunit;
using Pipelines = Microsoft.TeamFoundation.DistributedTask.Pipelines;

namespace Microsoft.VisualStudio.Services.Agent.Tests
{
    public class TestFileContainerProviderL0
    {
        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        [InlineData(new string[] { "**" }, 7,
            new string[] { "ArtifactForTest", "ArtifactForTest/File1.txt", "ArtifactForTest/Folder1", "ArtifactForTest/Folder1/File2.txt",
                "ArtifactForTest/Folder1/File21.txt", "ArtifactForTest/Folder1/Folder2", "ArtifactForTest/Folder1/Folder2/File3.txt" })]
        [InlineData(new string[] { "**", "!**/File2.txt" }, 6,
            new string[] { "ArtifactForTest", "ArtifactForTest/File1.txt", "ArtifactForTest/Folder1", "ArtifactForTest/Folder1/File21.txt",
                "ArtifactForTest/Folder1/Folder2", "ArtifactForTest/Folder1/Folder2/File3.txt" })]
        [InlineData(new string[] { "**", "!**/File2*" }, 5,
            new string[] { "ArtifactForTest", "ArtifactForTest/File1.txt", "ArtifactForTest/Folder1", "ArtifactForTest/Folder1/Folder2",
                "ArtifactForTest/Folder1/Folder2/File3.txt" })]
        [InlineData(new string[] { "**", "!**/Folder2/**" }, 6,
            new string[] { "ArtifactForTest", "ArtifactForTest/File1.txt", "ArtifactForTest/Folder1", "ArtifactForTest/Folder1/File2.txt",
                "ArtifactForTest/Folder1/File21.txt", "ArtifactForTest/Folder1/Folder2" })]
        [InlineData(new string[] { "**/Folder1/**", "!**/File3.txt" }, 3,
            new string[] { "ArtifactForTest/Folder1/File2.txt", "ArtifactForTest/Folder1/File21.txt", "ArtifactForTest/Folder1/Folder2" })]
        [InlineData(new string[] { "**/File*.txt", "!**/File3.txt" }, 3,
            new string[] { "ArtifactForTest/File1.txt", "ArtifactForTest/Folder1/File2.txt", "ArtifactForTest/Folder1/File21.txt" })]
        [InlineData(new string[] { "**", "!**/Folder1/**", "!!**/File3.txt" }, 4,
            new string[] { "ArtifactForTest", "ArtifactForTest/File1.txt", "ArtifactForTest/Folder1", "ArtifactForTest/Folder1/Folder2/File3.txt" })]
        [InlineData(new string[] { "**", "   !**/Folder1/**  ", "!!**/File3.txt" }, 4,
            new string[] { "ArtifactForTest", "ArtifactForTest/File1.txt", "ArtifactForTest/Folder1", "ArtifactForTest/Folder1/Folder2/File3.txt" })]
        [InlineData(new string[] { "**", "!**/Folder1/**", "#!**/Folder2/**", "!!**/File3.txt" }, 4,
            new string[] { "ArtifactForTest", "ArtifactForTest/File1.txt", "ArtifactForTest/Folder1", "ArtifactForTest/Folder1/Folder2/File3.txt" })]
        [InlineData(new string[] { "**", "!**/Folder1/**", " ", "!!**/File3.txt" }, 4,
            new string[] { "ArtifactForTest", "ArtifactForTest/File1.txt", "ArtifactForTest/Folder1", "ArtifactForTest/Folder1/Folder2/File3.txt" })]
        [InlineData(new string[] { "ArtifactForTest/File1.txt" }, 1, new string[] { "ArtifactForTest/File1.txt" })]
        public void TestGettingArtifactItemsWithMinimatchPattern(string[] pttrn, int count, string[] expectedPaths)
        {
            using (TestHostContext hostContext = new TestHostContext(this))
            {
                AgentTaskPluginExecutionContext context = new AgentTaskPluginExecutionContext(hostContext.GetTrace());
                ArtifactItemFilters filters = new ArtifactItemFilters(null, context.CreateArtifactsTracer());

                List<FileContainerItem> items = new List<FileContainerItem>
                {
                    new FileContainerItem() { ItemType = ContainerItemType.Folder, Path = "ArtifactForTest" },
                    new FileContainerItem() { ItemType = ContainerItemType.File, Path = "ArtifactForTest/File1.txt" },
                    new FileContainerItem() { ItemType = ContainerItemType.Folder, Path = "ArtifactForTest/Folder1" },
                    new FileContainerItem() { ItemType = ContainerItemType.File, Path = "ArtifactForTest/Folder1/File2.txt" },
                    new FileContainerItem() { ItemType = ContainerItemType.File, Path = "ArtifactForTest/Folder1/File21.txt" },
                    new FileContainerItem() { ItemType = ContainerItemType.Folder, Path = "ArtifactForTest/Folder1/Folder2" },
                    new FileContainerItem() { ItemType = ContainerItemType.File, Path = "ArtifactForTest/Folder1/Folder2/File3.txt" }
                };

                List<string> paths = new List<string>();
                foreach (FileContainerItem item in items)
                {
                    paths.Add(item.Path);
                }

                string[] minimatchPatterns = pttrn;

                Options customMinimatchOptions = new Options()
                {
                    Dot = true,
                    NoBrace = true,
                    AllowWindowsPaths = PlatformUtil.RunningOnWindows
                };

                Hashtable map = filters.GetMapToFilterItems(paths, minimatchPatterns, customMinimatchOptions);
                List<FileContainerItem> resultItems = filters.ApplyPatternsMapToContainerItems(items, map);

                Assert.Equal(count, resultItems.Count);

                string listPaths = string.Join(", ", expectedPaths);
                List<string> resultPathsList = new List<string>();
                foreach (FileContainerItem item in resultItems)
                {
                    resultPathsList.Add(item.Path);
                }
                string resultPaths = string.Join(", ", resultPathsList);

                Assert.Equal(listPaths, resultPaths);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        [Trait("SkipOn", "windows")]
        public void ValidateSymbolicLinks_AllowsLinkInsideRoot()
        {
            if (PlatformUtil.RunningOnWindows)
            {
                return;
            }

            using (var fixture = new TarValidatorFixture())
            {
                string target = fixture.CreateDirectory("real");
                File.WriteAllText(Path.Combine(target, "file.txt"), "inside");
                fixture.CreateDirectorySymlink("link", target);

                FileContainerProvider.ValidateSymbolicLinks(fixture.Root, fixture.Root);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        [Trait("SkipOn", "windows")]
        public void ValidateSymbolicLinks_RejectsDirectoryLinkOutsideRoot()
        {
            if (PlatformUtil.RunningOnWindows)
            {
                return;
            }

            using (var fixture = new TarValidatorFixture())
            {
                string outside = fixture.CreateOutsideDirectory("outside");
                fixture.CreateDirectorySymlink("pivot", outside);

                Assert.Throws<Exception>(
                    () => FileContainerProvider.ValidateSymbolicLinks(fixture.Root, fixture.Root));
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        [Trait("SkipOn", "windows")]
        public void ValidateSymbolicLinks_RejectsFileLinkOutsideRoot()
        {
            if (PlatformUtil.RunningOnWindows)
            {
                return;
            }

            using (var fixture = new TarValidatorFixture())
            {
                string outsideFile = fixture.CreateOutsideFile("secret.txt", "content");
                fixture.CreateFileSymlink("link.txt", outsideFile);

                Assert.Throws<Exception>(
                    () => FileContainerProvider.ValidateSymbolicLinks(fixture.Root, fixture.Root));
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        [Trait("SkipOn", "windows")]
        public void ValidateSymbolicLinks_RejectsBrokenLink()
        {
            if (PlatformUtil.RunningOnWindows)
            {
                return;
            }

            using (var fixture = new TarValidatorFixture())
            {
                string nonExistentTarget = Path.Combine(fixture.Root, "does-not-exist");
                fixture.CreateFileSymlink("broken", nonExistentTarget);

                Assert.Throws<Exception>(
                    () => FileContainerProvider.ValidateSymbolicLinks(fixture.Root, fixture.Root));
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        [Trait("SkipOn", "windows")]
        public void ValidateSymbolicLinks_FindsLinkNestedInsideRealSubdirectories()
        {
            if (PlatformUtil.RunningOnWindows)
            {
                return;
            }

            using (var fixture = new TarValidatorFixture())
            {
                string outside = fixture.CreateOutsideDirectory("outside");
                fixture.CreateDirectory(Path.Combine("a", "b", "c"));
                fixture.CreateDirectorySymlink(Path.Combine("a", "b", "c", "pivot"), outside);

                Assert.Throws<Exception>(
                    () => FileContainerProvider.ValidateSymbolicLinks(fixture.Root, fixture.Root));
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        [Trait("SkipOn", "windows")]
        public void ValidateSymbolicLinks_RejectsChainedRelativeSymlinkClimbAboveRoot()
        {
            if (PlatformUtil.RunningOnWindows)
            {
                return;
            }

            using (var fixture = new TarValidatorFixture())
            {
                fixture.CreateDirectory(Path.Combine("x", "y", "z"));
                fixture.CreateRawSymlink("s", ".");
                fixture.CreateRawSymlink("l", Path.Combine("s", "s", "s", "x", "y", "z", "..", "..", "..", "..", "..", ".."));

                Assert.Throws<Exception>(
                    () => FileContainerProvider.ValidateSymbolicLinks(fixture.Root, fixture.Root));
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        [Trait("SkipOn", "windows")]
        public void ValidateSymbolicLinks_RejectsSymlinkLoop()
        {
            if (PlatformUtil.RunningOnWindows)
            {
                return;
            }

            using (var fixture = new TarValidatorFixture())
            {
                fixture.CreateRawSymlink("loopA", "loopB");
                fixture.CreateRawSymlink("loopB", "loopA");

                Assert.Throws<Exception>(
                    () => FileContainerProvider.ValidateSymbolicLinks(fixture.Root, fixture.Root));
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        [Trait("SkipOn", "windows")]
        public void ValidateSymbolicLinks_AllowsTreeWithNoSymlinksAtAll()
        {
            if (PlatformUtil.RunningOnWindows)
            {
                return;
            }

            using (var fixture = new TarValidatorFixture())
            {
                string nested = fixture.CreateDirectory(Path.Combine("a", "b"));
                File.WriteAllText(Path.Combine(nested, "file.txt"), "plain");

                FileContainerProvider.ValidateSymbolicLinks(fixture.Root, fixture.Root);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        [Trait("SkipOn", "windows")]
        public void ExtractTarsIfPresent_RejectsAndCleansUpOnSymlinkEscape()
        {
            if (PlatformUtil.RunningOnWindows)
            {
                return;
            }

            using (TestHostContext hostContext = new TestHostContext(this))
            using (var fixture = new ExtractTarsFixture())
            {
                AgentTaskPluginExecutionContext context = new AgentTaskPluginExecutionContext(hostContext.GetTrace());
                context.Variables["DistributedTask.Agent.EnableTarSymlinkValidation"] = new VariableValue("true");

                string tarArtifactPath = fixture.CreateTarWithOutsideSymlink();
                var provider = new FileContainerProvider(null, context.CreateArtifactsTracer());

                Assert.Throws<Exception>(() =>
                    provider.ExtractTarsIfPresent(
                        context,
                        new[] { tarArtifactPath },
                        fixture.RootPath,
                        fixture.ExtractedTarsTempPath,
                        CancellationToken.None));

                Assert.False(File.Exists(tarArtifactPath));
                Assert.False(Directory.Exists(fixture.ExpectedExtractedFilesDir));
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        [Trait("SkipOn", "windows")]
        public void ExtractTarsIfPresent_TelemetryOnlyDoesNotRejectOrCleanUp()
        {
            if (PlatformUtil.RunningOnWindows)
            {
                return;
            }

            using (TestHostContext hostContext = new TestHostContext(this))
            using (var fixture = new ExtractTarsFixture())
            {
                AgentTaskPluginExecutionContext context = new AgentTaskPluginExecutionContext(hostContext.GetTrace());
                context.Variables["DistributedTask.Agent.EnableTarSymlinkValidationTelemetry"] = new VariableValue("true");

                string tarArtifactPath = fixture.CreateTarWithOutsideSymlink();
                var provider = new FileContainerProvider(null, context.CreateArtifactsTracer());

                provider.ExtractTarsIfPresent(
                    context,
                    new[] { tarArtifactPath },
                    fixture.RootPath,
                    fixture.ExtractedTarsTempPath,
                    CancellationToken.None);

                Assert.True(Directory.Exists(fixture.ExpectedFinalExtractedDir));
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        [Trait("SkipOn", "windows")]
        public void ExtractTarsIfPresent_TelemetryAndValidationBothRejectAndCleanUp()
        {
            if (PlatformUtil.RunningOnWindows)
            {
                return;
            }

            using (TestHostContext hostContext = new TestHostContext(this))
            using (var fixture = new ExtractTarsFixture())
            {
                AgentTaskPluginExecutionContext context = new AgentTaskPluginExecutionContext(hostContext.GetTrace());
                context.Variables["DistributedTask.Agent.EnableTarSymlinkValidation"] = new VariableValue("true");
                context.Variables["DistributedTask.Agent.EnableTarSymlinkValidationTelemetry"] = new VariableValue("true");

                string tarArtifactPath = fixture.CreateTarWithOutsideSymlink();
                var provider = new FileContainerProvider(null, context.CreateArtifactsTracer());

                Assert.Throws<Exception>(() =>
                    provider.ExtractTarsIfPresent(
                        context,
                        new[] { tarArtifactPath },
                        fixture.RootPath,
                        fixture.ExtractedTarsTempPath,
                        CancellationToken.None));

                Assert.False(File.Exists(tarArtifactPath));
                Assert.False(Directory.Exists(fixture.ExpectedExtractedFilesDir));
            }
        }

        private sealed class ExtractTarsFixture : IDisposable
        {
            public string RootPath { get; }
            public string ExtractedTarsTempPath { get; }
            public string ExpectedExtractedFilesDir => $"{ExtractedTarsTempPath}/ArtifactForTest";
            public string ExpectedFinalExtractedDir => $"{RootPath}/extracted_tars/ArtifactForTest";

            private readonly string _outsideRoot;

            public ExtractTarsFixture()
            {
                string baseDir = Path.GetTempPath().Replace('\\', '/').TrimEnd('/');
                string id = Guid.NewGuid().ToString("N");
                RootPath = $"{baseDir}/fcp-extract-l0-{id}";
                ExtractedTarsTempPath = $"{baseDir}/fcp-extract-l0-{id}-temp";
                _outsideRoot = $"{baseDir}/fcp-extract-l0-{id}-outside";

                Directory.CreateDirectory(RootPath);
                Directory.CreateDirectory(ExtractedTarsTempPath);
                Directory.CreateDirectory(_outsideRoot);
            }

            public string CreateTarWithOutsideSymlink()
            {
                string artifactDir = $"{RootPath}/ArtifactForTest";
                Directory.CreateDirectory(artifactDir);

                string stagingDir = $"{_outsideRoot}/staging";
                Directory.CreateDirectory(stagingDir);
                Directory.CreateSymbolicLink($"{stagingDir}/evil", _outsideRoot);

                string tarPath = $"{artifactDir}/bad.tar";
                RunTar(tarPath, stagingDir);
                return tarPath;
            }

            private static void RunTar(string tarPath, string sourceDir)
            {
                var psi = new ProcessStartInfo("tar")
                {
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    WorkingDirectory = sourceDir,
                };
                psi.ArgumentList.Add("cf");
                psi.ArgumentList.Add(tarPath);
                psi.ArgumentList.Add(".");

                Process process = Process.Start(psi);
                process.WaitForExit();
                if (process.ExitCode != 0)
                {
                    throw new Exception("tar create failed: " + process.StandardError.ReadToEnd());
                }
            }

            public void Dispose()
            {
                try { Directory.Delete(RootPath, recursive: true); } catch { }
                try { Directory.Delete(ExtractedTarsTempPath, recursive: true); } catch { }
                try { Directory.Delete(_outsideRoot, recursive: true); } catch { }
            }
        }

        private sealed class TarValidatorFixture : IDisposable
        {
            public string Root { get; }

            private readonly string _outsideRoot;

            public TarValidatorFixture()
            {
                Root = Path.Combine(Path.GetTempPath(), "fcp-validator-l0-" + Guid.NewGuid().ToString("N"));
                _outsideRoot = Path.Combine(Path.GetTempPath(), "fcp-validator-l0-outside-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Root);
                Directory.CreateDirectory(_outsideRoot);
            }

            public string CreateDirectory(string relativePath)
            {
                string fullPath = Path.Combine(Root, relativePath);
                Directory.CreateDirectory(fullPath);
                return fullPath;
            }

            public string CreateOutsideDirectory(string name)
            {
                string fullPath = Path.Combine(_outsideRoot, name);
                Directory.CreateDirectory(fullPath);
                return fullPath;
            }

            public string CreateOutsideFile(string name, string content)
            {
                string fullPath = Path.Combine(_outsideRoot, name);
                File.WriteAllText(fullPath, content);
                return fullPath;
            }

            public void CreateDirectorySymlink(string relativeLinkPath, string target)
            {
                Directory.CreateSymbolicLink(Path.Combine(Root, relativeLinkPath), target);
            }

            public void CreateFileSymlink(string relativeLinkPath, string target)
            {
                File.CreateSymbolicLink(Path.Combine(Root, relativeLinkPath), target);
            }

            public void CreateRawSymlink(string relativeLinkPath, string rawTarget)
            {
                Directory.CreateSymbolicLink(Path.Combine(Root, relativeLinkPath), rawTarget);
            }

            public void Dispose()
            {
                try { Directory.Delete(Root, recursive: true); } catch { }
                try { Directory.Delete(_outsideRoot, recursive: true); } catch { }
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task DownloadDoesNotWriteThroughFileLinkOutOfContainerMounts()
        {
            string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            try
            {
                string mount = Directory.CreateDirectory(Path.Combine(root, "mount")).FullName;
                string outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
                string outsideFile = Path.Combine(outside, "file.txt");
                File.WriteAllText(outsideFile, "content");
                Directory.CreateDirectory(Path.Combine(mount, "drop"));
                File.CreateSymbolicLink(Path.Combine(mount, "drop", "file.txt"), outsideFile);

                using (TestHostContext hostContext = new TestHostContext(this))
                {
                    AgentTaskPluginExecutionContext context = new AgentTaskPluginExecutionContext(hostContext.GetTrace());
                    context.Variables["DistributedTask.Agent.EnforceContainerBoundary"] = new VariableValue("true");
                    context.Container = new ContainerInfo(new Pipelines.ContainerResource() { Alias = "container", Image = "foo" }, isJobContainer: false);
                    context.Container.MountVolumes.Add(new MountVolume(mount, "/mount"));
                    var provider = new FileContainerProvider(null, context.CreateArtifactsTracer());
                    var items = new List<FileContainerItem>
                    {
                        new FileContainerItem() { ItemType = ContainerItemType.Folder, Path = "drop" },
                        new FileContainerItem() { ItemType = ContainerItemType.File, Path = "drop/file.txt" }
                    };
                    var downloadParameters = new ArtifactDownloadParameters() { ParallelizationLimit = 1, IncludeArtifactNameInPath = true };
                    var artifact = new BuildArtifact() { Name = "drop", Resource = new ArtifactResource() { Data = "#/1/drop" } };

                    Exception ex = await Assert.ThrowsAnyAsync<Exception>(() =>
                        provider.DownloadFileContainerAsync(items, downloadParameters, artifact, mount, context, CancellationToken.None));

                    Assert.Contains("outside the mounts of the container", ex.ToString());
                    Assert.Equal("content", File.ReadAllText(outsideFile));
                }
            }
            finally
            {
                IOUtil.DeleteDirectory(root, CancellationToken.None);
            }
        }
    }
}
