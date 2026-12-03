// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using Agent.Plugins.PipelineCache;
using Agent.Sdk;
using BuildXL.Cache.ContentStore.Interfaces.Utils;
using Microsoft.TeamFoundation.DistributedTask.WebApi;
using Microsoft.VisualStudio.Services.Agent.Util;
using Microsoft.VisualStudio.Services.PipelineCache.WebApi;
using Moq;
using Xunit;
using Pipelines = Microsoft.TeamFoundation.DistributedTask.Pipelines;

namespace Microsoft.VisualStudio.Services.Agent.Tests.PipelineCache
{
    public class FingerprintCreatorTests
    {
        private static readonly byte[] content1;
        private static readonly byte[] content2;

        private static readonly byte[] hash1;
        private static readonly byte[] hash2;

        private static readonly string directory;
        private static readonly string path1;
        private static readonly string path2;

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Security", "CA5394:Do not use insecure randomness")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Performance", "CA1810:Initialize all static fields")]
        static FingerprintCreatorTests()
        {
            var r = new Random(0);
            content1 = new byte[100 + r.Next(100)]; r.NextBytes(content1);
            content2 = new byte[100 + r.Next(100)]; r.NextBytes(content2);

            path1 = Path.GetTempFileName();
            path2 = Path.GetTempFileName();

            directory = Path.GetDirectoryName(path1);
            Assert.Equal(directory, Path.GetDirectoryName(path2));

            File.WriteAllBytes(path1, content1);
            File.WriteAllBytes(path2, content2);

            using (var hasher = SHA256.Create())
            {
                hash1 = hasher.ComputeHash(content1);
                hash2 = hasher.ComputeHash(content2);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void Fingerprint_ReservedFails()
        {
            using (var hostContext = new TestHostContext(this))
            {
                var context = new AgentTaskPluginExecutionContext(hostContext.GetTrace());
                Assert.Throws<ArgumentException>(
                    () => FingerprintCreator.EvaluateKeyToFingerprint(context, directory, new[] { "*" })
                );
                Assert.Throws<ArgumentException>(
                    () => FingerprintCreator.EvaluateKeyToFingerprint(context, directory, new[] { "**" })
                );
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void Fingerprint_ExcludeExactMatches()
        {
            using (var hostContext = new TestHostContext(this))
            {
                var context = new AgentTaskPluginExecutionContext(hostContext.GetTrace());
                var segments = new[]
                {
                    $"{Path.GetDirectoryName(path1)},!{path1}",
                };
                Assert.Throws<AggregateException>(
                    () => FingerprintCreator.EvaluateKeyToFingerprint(context, directory, segments)
                );
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void Fingerprint_ExcludeExactMisses()
        {
            using (var hostContext = new TestHostContext(this))
            {
                var context = new AgentTaskPluginExecutionContext(hostContext.GetTrace());
                var segments = new[]
                {
                    $"{path1},!{path2}",
                };
                Fingerprint f = FingerprintCreator.EvaluateKeyToFingerprint(context, directory, segments);

                Assert.Equal(1, f.Segments.Length);

                var matchedFile = new FingerprintCreator.MatchedFile(Path.GetFileName(path1), content1.Length, hash1.ToHex());
                Assert.Equal(matchedFile.GetHash(), f.Segments[0]);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void Fingerprint_FileAbsolute()
        {
            using (var hostContext = new TestHostContext(this))
            {
                var context = new AgentTaskPluginExecutionContext(hostContext.GetTrace());
                var segments = new[]
                {
                    $"{path1}",
                    $"{path2}",
                };
                Fingerprint f = FingerprintCreator.EvaluateKeyToFingerprint(context, directory, segments);

                var file1 = new FingerprintCreator.MatchedFile(Path.GetFileName(path1), content1.Length, hash1.ToHex());
                var file2 = new FingerprintCreator.MatchedFile(Path.GetFileName(path2), content2.Length, hash2.ToHex());

                Assert.Equal(2, f.Segments.Length);
                Assert.Equal(file1.GetHash(), f.Segments[0]);
                Assert.Equal(file2.GetHash(), f.Segments[1]);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void Fingerprint_FileRelative()
        {
            string workingDir = Path.GetDirectoryName(path1);
            string relPath1 = Path.GetFileName(path1);
            string relPath2 = Path.GetFileName(path2);

            using (var hostContext = new TestHostContext(this))
            {
                var context = new AgentTaskPluginExecutionContext(hostContext.GetTrace());
                context.SetVariable(
                    "system.defaultworkingdirectory", // Constants.Variables.System.DefaultWorkingDirectory
                    workingDir,
                    isSecret: false);

                var segments = new[]
                {
                    $"{relPath1}",
                    $"{relPath2}",
                };

                Fingerprint f = FingerprintCreator.EvaluateKeyToFingerprint(context, directory, segments);

                var file1 = new FingerprintCreator.MatchedFile(relPath1, content1.Length, hash1.ToHex());
                var file2 = new FingerprintCreator.MatchedFile(relPath2, content2.Length, hash2.ToHex());

                Assert.Equal(2, f.Segments.Length);
                Assert.Equal(file1.GetHash(), f.Segments[0]);
                Assert.Equal(file2.GetHash(), f.Segments[1]);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void Fingerprint_Str()
        {
            using (var hostContext = new TestHostContext(this))
            {
                var context = new AgentTaskPluginExecutionContext(hostContext.GetTrace());
                var segments = new[]
                {
                    $"hello",
                };

                Fingerprint f = FingerprintCreator.EvaluateKeyToFingerprint(context, directory, segments);

                Assert.Equal(1, f.Segments.Length);
                Assert.Equal($"hello", f.Segments[0]);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void Fingerprint_DoesNotReadThroughLinkOutOfContainerMounts()
        {
            string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            try
            {
                string mount = Directory.CreateDirectory(Path.Combine(root, "mount")).FullName;
                string outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
                File.WriteAllText(Path.Combine(outside, "file.txt"), "content");
                string keyFiles = Path.Combine(mount, "keyfiles");
                Util.PluginFileAccessGuardL0.CreateDirectoryLink(keyFiles, outside);

                using (var hostContext = new TestHostContext(this))
                {
                    var context = new AgentTaskPluginExecutionContext(hostContext.GetTrace());
                    context.Variables["DistributedTask.Agent.EnforceContainerBoundary"] = new VariableValue("true");
                    context.Container = new ContainerInfo(new Pipelines.ContainerResource() { Alias = "container", Image = "foo" }, isJobContainer: false);
                    context.Container.MountVolumes.Add(new MountVolume(mount, "/mount"));

                    Assert.Throws<InvalidOperationException>(() =>
                        FingerprintCreator.EvaluateKeyToFingerprint(context, mount, new[] { $"{keyFiles}/**" }));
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
        public void Fingerprint_DoesNotListFilesBehindLinkOutOfContainerMounts()
        {
            string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            try
            {
                string mount = Directory.CreateDirectory(Path.Combine(root, "mount")).FullName;
                string outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
                File.WriteAllText(Path.Combine(mount, "inside.lock"), "content");
                File.WriteAllText(Path.Combine(outside, "hostonly.lock"), "content");
                Util.PluginFileAccessGuardL0.CreateDirectoryLink(Path.Combine(mount, "peek"), outside);

                using (var hostContext = new TestHostContext(this))
                {
                    var context = new AgentTaskPluginExecutionContext(hostContext.GetTrace());
                    context.Variables["DistributedTask.Agent.EnforceContainerBoundary"] = new VariableValue("true");
                    context.Container = new ContainerInfo(new Pipelines.ContainerResource() { Alias = "container", Image = "foo" }, isJobContainer: false);
                    context.Container.MountVolumes.Add(new MountVolume(mount, "/mount"));

                    // The search stops at the link, before the names behind it are listed.
                    InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
                        FingerprintCreator.EvaluateKeyToFingerprint(context, mount, new[] { $"{mount}/**/*.lock" }));
                    Assert.Contains("peek", ex.Message);
                    Assert.DoesNotContain("hostonly", ex.Message);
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
        public void Fingerprint_WithOnlyTelemetryOn_GivesSameKeyAsFlagsOffAndRecordsLinkOutOfContainerMounts()
        {
            string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            try
            {
                string mount = Directory.CreateDirectory(Path.Combine(root, "mount")).FullName;
                string outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
                File.WriteAllText(Path.Combine(mount, "inside.lock"), "content");
                File.WriteAllText(Path.Combine(outside, "hostonly.lock"), "content");
                Util.PluginFileAccessGuardL0.CreateDirectoryLink(Path.Combine(mount, "peek"), outside);

                var offOutput = new List<string>();
                var telemetryOutput = new List<string>();
                AgentTaskPluginExecutionContext offContext = CreateContainerContext(mount, telemetry: false, offOutput);
                AgentTaskPluginExecutionContext telemetryContext = CreateContainerContext(mount, telemetry: true, telemetryOutput);

                Fingerprint off = FingerprintCreator.EvaluateKeyToFingerprint(offContext, mount, new[] { $"{mount}/**/*.lock" });
                Fingerprint withTelemetry = FingerprintCreator.EvaluateKeyToFingerprint(telemetryContext, mount, new[] { $"{mount}/**/*.lock" });
                PluginFileAccessGuard.PublishTelemetry(offContext, "SavePipelineCacheV0", taskCompleted: true);
                PluginFileAccessGuard.PublishTelemetry(telemetryContext, "SavePipelineCacheV0", taskCompleted: true);

                Assert.Equal(off.Segments, withTelemetry.Segments);
                Assert.Contains(offOutput, message => message.Contains("hostonly.lock"));
                Assert.Contains(telemetryOutput, message => message.Contains("hostonly.lock"));
                Assert.Empty(Util.PluginFileAccessGuardL0.GetTelemetryEvents(offOutput));
                Assert.Contains("\"MountCheck\":\"OutsideMounts\"", Assert.Single(Util.PluginFileAccessGuardL0.GetTelemetryEvents(telemetryOutput)));
            }
            finally
            {
                IOUtil.DeleteDirectory(root, CancellationToken.None);
            }
        }

        private static AgentTaskPluginExecutionContext CreateContainerContext(string mount, bool telemetry, List<string> output)
        {
            var trace = new Mock<ITraceWriter>();
            trace
                .Setup(writer => writer.Info(It.IsAny<string>(), It.IsAny<string>()))
                .Callback((string message, string operation) => output.Add(message));
            var context = new AgentTaskPluginExecutionContext(trace.Object);
            context.Variables["DistributedTask.Agent.ContainerBoundaryTelemetry"] = new VariableValue(telemetry.ToString());
            context.Container = new ContainerInfo(new Pipelines.ContainerResource() { Alias = "container", Image = "foo" }, isJobContainer: false);
            context.Container.MountVolumes.Add(new MountVolume(mount, "/mount"));
            return context;
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void ParseMultilineKeyAsOld()
        {
            (bool isOldFormat, string[] keySegments, IEnumerable<string[]> restoreKeys) = PipelineCacheTaskPluginBase.ParseIntoSegments(
                string.Empty,
                "gems\n$(Agent.OS)\n$(Build.SourcesDirectory)/my.gemspec",
                string.Empty);
            Assert.True(isOldFormat);
            Assert.Equal(new[] { "gems", "$(Agent.OS)", "$(Build.SourcesDirectory)/my.gemspec" }, keySegments);
            Assert.Equal(0, restoreKeys.Count());
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void ParseSingleLineAsNew()
        {
            (bool isOldFormat, string[] keySegments, IEnumerable<string[]> restoreKeys) = PipelineCacheTaskPluginBase.ParseIntoSegments(
                string.Empty,
                "$(Agent.OS)",
                string.Empty);
            Assert.False(isOldFormat);
            Assert.Equal(new[] { "$(Agent.OS)" }, keySegments);
            Assert.Equal(0, restoreKeys.Count());
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void ParseMultilineWithRestoreKeys()
        {
            (bool isOldFormat, string[] keySegments, IEnumerable<string[]> restoreKeys) = PipelineCacheTaskPluginBase.ParseIntoSegments(
                string.Empty,
                "$(Agent.OS) | Gemfile.lock | **/*.gemspec,!./junk/**",
                "$(Agent.OS) | Gemfile.lock\n$(Agent.OS)");
            Assert.False(isOldFormat);
            Assert.Equal(new[] { "$(Agent.OS)", "Gemfile.lock", "**/*.gemspec,!./junk/**" }, keySegments);
            Assert.Equal(new[] { new[] { "$(Agent.OS)", "Gemfile.lock" }, new[] { "$(Agent.OS)" } }, restoreKeys);
        }
    }
}