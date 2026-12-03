// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Threading;
using System.Threading.Tasks;
using Agent.Plugins.BuildArtifacts;
using Agent.Sdk;
using Agent.Sdk.Knob;
using Microsoft.VisualStudio.Services.Agent.Util;
using Minimatch;
using Moq;
using Xunit;

namespace Microsoft.VisualStudio.Services.Agent.Tests
{
    public sealed class BuildArtifactPluginV1L0
    {
        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task RunAsync_ReleaseHost_PrefersTriggeringBuildOverConfiguredBuild()
        {
            var selectionCompleted = new InvalidOperationException("Stop after build selection.");
            var trace = new Mock<ITraceWriter>();
            // Stop at the selection output, before directory creation or service access.
            trace.Setup(x => x.Info(
                    It.Is<string>(message => message.StartsWith("##vso[task.setvariable variable=BuildNumber;", StringComparison.Ordinal)),
                    It.IsAny<string>()))
                .Throws(selectionCompleted);

            var context = new AgentTaskPluginExecutionContext(trace.Object);
            context.Inputs["buildType"] = "specific";
            context.Inputs["project"] = "a18e37b2-50a6-4d86-b765-23bd4f742293";
            context.Inputs["definition"] = "42";
            context.Inputs["specificBuildWithTriggering"] = "true";
            context.Inputs["buildVersionToDownload"] = "specific";
            context.Inputs["buildId"] = "2002";
            context.Inputs["downloadType"] = "single";
            context.Inputs["artifactName"] = "drop";
            context.Inputs["downloadPath"] = TestUtil.GetSrcPath();
            context.Inputs["tags"] = "";
            context.Variables["system.defaultworkingdirectory"] = TestUtil.GetSrcPath();
            context.Variables["Agent.TempDirectory"] = TestUtil.GetSrcPath();
            context.Variables["system.hostType"] = "Release";
            context.Variables["release.triggeringartifact.alias"] = "_ci";
            context.Variables["release.artifacts._ci.definitionId"] = "42";
            context.Variables["release.artifacts._ci.buildId"] = "1001";

            var exception = await Record.ExceptionAsync(() =>
                new DownloadBuildArtifactTaskV1_0_0().RunAsync(context, CancellationToken.None));

            Assert.Same(selectionCompleted, exception);
            Assert.Equal("1001", context.Variables["BuildNumber"].Value);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void CreateMinimatchOptionsWithFlagOffDoesNotDetectFileSystemCaseSensitivity()
        {
            Mock<IKnobValueContext> knobContext = CreateKnobContext(isEnabled: false);
            int detectionCallCount = 0;

            Options options = DownloadBuildArtifactTaskV1_0_0.CreateMinimatchOptions(
                knobContext.Object,
                "unused",
                _ =>
                {
                    detectionCallCount++;
                    return false;
                },
                runningOnWindows: true,
                runningOnMacOS: false);

            Assert.False(options.NoCase);
            Assert.Equal(0, detectionCallCount);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void CreateMinimatchOptionsUsesNoCaseOnWindowsWithoutDetection()
        {
            Mock<IKnobValueContext> knobContext = CreateKnobContext(isEnabled: true);
            int detectionCallCount = 0;

            Options options = DownloadBuildArtifactTaskV1_0_0.CreateMinimatchOptions(
                knobContext.Object,
                "unused",
                _ =>
                {
                    detectionCallCount++;
                    return null;
                },
                runningOnWindows: true,
                runningOnMacOS: false);

            Assert.True(options.NoCase);
            Assert.Equal(0, detectionCallCount);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void CreateMinimatchOptionsUsesNoCaseWhenMacFileSystemIsCaseInsensitive()
        {
            Mock<IKnobValueContext> knobContext = CreateKnobContext(isEnabled: true);

            Options options = DownloadBuildArtifactTaskV1_0_0.CreateMinimatchOptions(
                knobContext.Object,
                "unused",
                _ => false,
                runningOnWindows: false,
                runningOnMacOS: true);

            Assert.True(options.NoCase);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void CreateMinimatchOptionsUsesCaseSensitiveMatchingWhenMacFileSystemIsCaseSensitive()
        {
            Mock<IKnobValueContext> knobContext = CreateKnobContext(isEnabled: true);

            Options options = DownloadBuildArtifactTaskV1_0_0.CreateMinimatchOptions(
                knobContext.Object,
                "unused",
                _ => true,
                runningOnWindows: false,
                runningOnMacOS: true);

            Assert.False(options.NoCase);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void CreateMinimatchOptionsUsesCaseSensitiveMatchingWhenDetectionIsIndeterminate()
        {
            Mock<IKnobValueContext> knobContext = CreateKnobContext(isEnabled: true);

            Options options = DownloadBuildArtifactTaskV1_0_0.CreateMinimatchOptions(
                knobContext.Object,
                "unused",
                _ => null,
                runningOnWindows: false,
                runningOnMacOS: true);

            Assert.False(options.NoCase);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void CreateMinimatchOptionsPreservesCaseSensitiveMatchingOnUnsupportedPlatforms()
        {
            Mock<IKnobValueContext> knobContext = CreateKnobContext(isEnabled: true);
            int detectionCallCount = 0;

            Options options = DownloadBuildArtifactTaskV1_0_0.CreateMinimatchOptions(
                knobContext.Object,
                "unused",
                _ =>
                {
                    detectionCallCount++;
                    return false;
                },
                runningOnWindows: false,
                runningOnMacOS: false);

            Assert.False(options.NoCase);
            Assert.Equal(0, detectionCallCount);
        }

        private static Mock<IKnobValueContext> CreateKnobContext(bool isEnabled)
        {
            Mock<IKnobValueContext> knobContext = new Mock<IKnobValueContext>();
            knobContext
                .Setup(x => x.GetVariableValueOrDefault(
                    "DistributedTask.Agent.CaseInsensitiveArtifactMatchingFixEnabled"))
                .Returns(isEnabled ? "true" : null);
            knobContext
                .Setup(x => x.GetScopedEnvironment())
                .Returns(new LocalEnvironment());

            return knobContext;
        }
    }
}
