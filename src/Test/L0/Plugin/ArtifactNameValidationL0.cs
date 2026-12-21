// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Agent.Plugins;
using Agent.Plugins.BuildArtifacts;
using Agent.Plugins.PipelineArtifact;
using Agent.Sdk;
using Microsoft.TeamFoundation.Build.WebApi;
using Microsoft.VisualStudio.Services.Agent.Util;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.FileContainer;
using Microsoft.VisualStudio.Services.WebApi;
using Moq;
using Moq.Protected;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Microsoft.VisualStudio.Services.Agent.Tests.Plugin
{
    public sealed class ArtifactNameValidationL0 : IDisposable
    {
        private const string KnobVariable = "DistributedTask.Agent.EnableArtifactNameValidation";
        private const string TelemetryKnobVariable = "DistributedTask.Agent.EnableArtifactNameValidationTelemetry";
        private const string TelemetryCommand = "##vso[telemetry.publish area=AzurePipelinesAgent;feature=ArtifactNameValidation]";
        private const string StrictError = "ArtifactNameIsNotValidWithStrictValidation";
        private const string TestJobId = "11111111-2222-3333-4444-555555555555";
        private const string TestPlanId = "66666666-7777-8888-9999-000000000000";
        private readonly string target = Path.Combine(TestUtil.GetSrcPath(), "Test", "TestResults", Guid.NewGuid().ToString("N"));
        private readonly ConcurrentQueue<string> output = new ConcurrentQueue<string>();
        private readonly Mock<BuildHttpClient> client;
        private readonly VssHttpMessageHandler handler = new VssHttpMessageHandler(new VssCredentials(), VssClientHttpRequestSettings.Default);
        private readonly VssConnection connection;
        private List<BuildArtifact> artifacts = new List<BuildArtifact> { Artifact("../outside", "Unsupported") };

        public ArtifactNameValidationL0() : this(new Uri("https://example.invalid")) { }

        internal ArtifactNameValidationL0(Uri buildAddress)
        {
            client = new Mock<BuildHttpClient>(MockBehavior.Strict, buildAddress, new VssCredentials());
            var http = new Mock<DelegatingHandler>();
            http.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .ThrowsAsync(new InvalidOperationException("Unexpected HTTP request in unit test."));
            connection = new VssConnection(new Uri("https://example.invalid"), handler, new[] { http.Object });
            var cache = (IDictionary)typeof(VssConnection).GetField("m_cachedTypes", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(connection);
            object serviceId = typeof(VssConnection).GetMethod("GetServiceIdentifier", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(connection, new object[] { typeof(BuildHttpClient) });
            object key = Activator.CreateInstance(cache.GetType().GenericTypeArguments[0], typeof(BuildHttpClient), serviceId);
            cache.Add(key, client.Object);
            Assert.Same(client.Object, connection.GetClient<BuildHttpClient>());
            client.Setup(x => x.GetArtifactsAsync(It.IsAny<Guid>(), 1, null, It.IsAny<CancellationToken>())).ReturnsAsync(() => artifacts);
            client.Setup(x => x.GetArtifactsAsync(It.IsAny<string>(), 1, null, It.IsAny<CancellationToken>())).ReturnsAsync(() => artifacts);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void SharedValidatorOnlyAddsStrictRulesWhenEnabled()
        {
            Assert.Throws<ArgumentNullException>(() => PipelineArtifactPathHelper.IsValidArtifactName(null));
            Assert.False(PipelineArtifactPathHelper.IsValidArtifactName(null, true));
            foreach (string name in new[] { "", ".", "..", "...", " ", " . ", ". . " })
            {
                Assert.True(PipelineArtifactPathHelper.IsValidArtifactName(name), $"Legacy name rejected: '{name}'");
                Assert.False(PipelineArtifactPathHelper.IsValidArtifactName(name, true), $"Strict alias accepted: '{name}'");
            }
            foreach (string name in new[] { "drop", "release-1.2", ".build", "\u53d1\u5e03", "../outside", @"..\outside", @"C:\root", @"\\server\share", "a\0b", "a:b" })
            {
                Assert.Equal(PipelineArtifactPathHelper.IsValidArtifactName(name), PipelineArtifactPathHelper.IsValidArtifactName(name, true));
            }
        }

        [Theory]
        [InlineData("current", null)]
        [InlineData("specific", "false")]
        [InlineData("current", "true")]
        [InlineData("specific", "true")]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task DownloadAllUsesFlagForBothSourcesAndKeepsOriginalTargetCreation(string source, string flag)
        {
            bool enabled = flag == "true";
            var context = Context(flag, source);
            if (enabled)
            {
                artifacts = new List<BuildArtifact>
                {
                    Artifact("../outside", "Container"), Artifact("..", "PipelineArtifact"),
                    Artifact("", "FilePath"), Artifact(null, "container"), Artifact("bad/symbol", "SymbolRequest")
                };
            }

            await new DownloadPipelineArtifactTaskV2_0_0().RunAsync(context, CancellationToken.None);

            Assert.True(Directory.Exists(target));
            Assert.Empty(Directory.GetFileSystemEntries(target));
            Assert.Equal(enabled ? 4 : 0, Errors().Count);
            Assert.Equal(enabled ? 4 : 0, FailureCommands());
            Assert.Equal("", context.Variables["DownloadPipelineArtifactResourceTypes"].Value);
            Assert.Empty(Warnings());
            client.Verify(x => x.GetArtifactsAsync(It.IsAny<Guid>(), 1, null, It.IsAny<CancellationToken>()),
                source == "current" ? Times.Once() : Times.Never());
            client.Verify(x => x.GetArtifactsAsync(It.IsAny<string>(), 1, null, It.IsAny<CancellationToken>()),
                source == "specific" ? Times.Once() : Times.Never());
        }

        [Theory]
        [InlineData("latest", null)]
        [InlineData("latestFromBranch", "refs/heads/main")]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task DownloadV2RequestsOnlyLatestMatchingRun(string runVersion, string expectedBranch)
        {
            const int selectedRunId = 123;
            var context = Context("true", "specific");
            context.Inputs["pipeline"] = "42";
            context.Inputs["runVersion"] = runVersion;
            context.Inputs["runBranch"] = "refs/heads/main";
            context.Inputs.Remove("runId");
            context.Inputs["tags"] = "stable";
            context.Inputs["allowPartiallySucceededBuilds"] = "true";
            string project = context.Inputs["project"];

            Expression<Func<BuildHttpClient, Task<List<Build>>>> lookup = x => x.GetBuildsAsync(
                project,
                It.Is<IEnumerable<int>>(definitions => definitions.SequenceEqual(new[] { 42 })),
                null, null, null, null, null, null, null,
                BuildResult.Succeeded | BuildResult.PartiallySucceeded,
                It.Is<IEnumerable<string>>(tags => tags.SequenceEqual(new[] { "stable" })),
                null, 1, null, null, null,
                BuildQueryOrder.FinishTimeDescending,
                expectedBranch,
                null, null, null, null, It.IsAny<CancellationToken>());
            client.Setup(lookup).ReturnsAsync(new List<Build> { new Build { Id = selectedRunId } });
            client.Setup(x => x.GetArtifactsAsync(project, selectedRunId, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<BuildArtifact>());

            await new DownloadPipelineArtifactTaskV2_0_0().RunAsync(context, CancellationToken.None);

            client.Verify(lookup, Times.Once());
            client.Verify(x => x.GetArtifactsAsync(project, selectedRunId, null, It.IsAny<CancellationToken>()), Times.Once());
        }

        [Theory]
        [InlineData(false, "false", "../outside")]
        [InlineData(false, "true", "../outside")]
        [InlineData(false, "true", "..")]
        [InlineData(true, "false", "../outside")]
        [InlineData(true, "true", "../outside")]
        [InlineData(true, "true", " . . ")]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task SharedValidatorCallersUseFlaggedRulesAndMessages(bool publish, string flag, string name)
        {
            var context = publish ? PublishContext(name, flag) : Context(flag);
            context.Inputs["artifact"] = name;
            context.Variables[TelemetryKnobVariable] = "true";
            IAgentTaskPlugin task = publish ? new PublishPipelineArtifactTaskV1() : new DownloadPipelineArtifactTaskV2_0_0();
            var error = await Assert.ThrowsAsync<ArgumentException>(() =>
                task.RunAsync(context, CancellationToken.None));
            Assert.Equal(StringUtil.Loc(flag == "true" ? StrictError : "ArtifactNameIsNotValid", name), error.Message);
            AssertValidationEvent(Assert.Single(ValidationTelemetry()),
                publish ? "PublishPipelineArtifact@1" : "DownloadPipelineArtifact@2",
                name == "../outside" ? "/" : new string(name.Distinct().ToArray()), flag == "true");
            Assert.Empty(Warnings());
            Assert.False(Directory.Exists(target));
            client.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData(null, "true")]
        [InlineData("", "true")]
        [InlineData(" ", "true")]
        [InlineData(" . . ", "false")]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task PublishPreservesAutomaticNamingAndLegacyAliases(string name, string flag)
        {
            await Assert.ThrowsAsync<FileNotFoundException>(() =>
                new PublishPipelineArtifactTaskV1().RunAsync(PublishContext(name, flag), CancellationToken.None));
            Assert.Empty(Errors());
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task RetrievalFailurePropagatesAfterOriginalTargetCreation()
        {
            var failure = new IOException("Artifact retrieval failed");
            client.Setup(x => x.GetArtifactsAsync(It.IsAny<Guid>(), 1, null, It.IsAny<CancellationToken>())).ThrowsAsync(failure);
            Assert.Same(failure, await Record.ExceptionAsync(() =>
                new DownloadPipelineArtifactTaskV2_0_0().RunAsync(Context("true"), CancellationToken.None)));
            Assert.True(Directory.Exists(target));
            Assert.Empty(Warnings());
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task MissingSelectorStillDownloadsAllWithStrictValidation()
        {
            artifacts = new List<BuildArtifact> { Artifact("invalid/name", "Container") };
            var context = Context("true");
            context.Inputs.Remove("artifact");
            await new DownloadPipelineArtifactTaskV2_0_0().RunAsync(context, CancellationToken.None);
            Assert.Single(Errors());
            Assert.Equal(1, FailureCommands());
            Assert.True(Directory.Exists(target));
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task ValidArtifactIoFailureStillPropagatesAfterInvalidNameErrors()
        {
            await using var server = new ContainerServer();
            using var fixture = new ArtifactNameValidationL0(server.Address);
            var context = fixture.Context("true");
            fixture.artifacts = new List<BuildArtifact> { Artifact("../outside", "Container"), Artifact("release-1.2", "Container") };
            Directory.CreateDirectory(fixture.target);
            File.WriteAllText(Path.Combine(fixture.target, "release-1.2"), "inert blocking file");

            await Assert.ThrowsAsync<IOException>(() => new DownloadPipelineArtifactTaskV2_0_0().RunAsync(context, CancellationToken.None));
            Assert.Single(fixture.Errors());
            Assert.Equal(1, fixture.FailureCommands());
            Assert.Equal(0, server.Downloads);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task NamedDownloadDoesNotFilterReturnedMetadataOrChangeLegacySelector()
        {
            var context = Context("false");
            context.Inputs["artifact"] = " . ";
            client.Setup(x => x.GetArtifactAsync(It.IsAny<Guid>(), 1, " . ", null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(Artifact("../outside", "Unsupported"));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new DownloadPipelineArtifactTaskV2_0_0().RunAsync(context, CancellationToken.None));
            client.Verify(x => x.GetArtifactAsync(It.IsAny<Guid>(), 1, " . ", null, It.IsAny<CancellationToken>()), Times.Once());
            Assert.True(Directory.Exists(target));
            Assert.Empty(Warnings());
            Assert.Empty(Errors());
        }

        [Theory]
        [InlineData("..")]
        [InlineData(" . . ")]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task DownloadPipelineArtifactV1RejectsInvalidSingleArtifactNameWhenFlagEnabled(string name)
        {
            var context = Context("true");
            context.Inputs["buildType"] = "current";
            context.Inputs["artifactName"] = name;
            context.Inputs["downloadPath"] = target;

            var error = await Assert.ThrowsAsync<ArgumentException>(() =>
                new DownloadPipelineArtifactTaskV1_1_0().RunAsync(context, CancellationToken.None));

            Assert.Equal(StringUtil.Loc(StrictError, name), error.Message);
            Assert.False(Directory.Exists(target));
            client.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task DownloadAllEnforcementAndTelemetryOnlyApplyToSupportedTypes(bool enforce, bool telemetry)
        {
            await using var server = new ContainerServer();
            using var fixture = new ArtifactNameValidationL0(server.Address);
            var context = fixture.Context(enforce.ToString());
            context.Variables[TelemetryKnobVariable] = telemetry.ToString();
            context.Variables["DISABLE_BUILD_ARTIFACTS_TO_BLOB"] = "true";
            fixture.artifacts = new List<BuildArtifact>
            {
                Artifact("nested/drop", "cOnTaInEr"),
                Artifact("invalid<symbol", "SymbolRequest"),
                Artifact("valid", "Container")
            };
            server.BeforeDownload = () => Assert.Equal(enforce ? 1 : 0, fixture.Errors().Count);

            await new DownloadPipelineArtifactTaskV2_0_0().RunAsync(context, CancellationToken.None);

            Assert.Equal(enforce ? 1 : 0, fixture.Errors().Count);
            Assert.Equal(enforce ? 1 : 0, fixture.FailureCommands());
            Assert.Equal(enforce ? 1 : 2, server.Downloads);
            Assert.True(File.Exists(Path.Combine(fixture.target, "valid", "marker.txt")));
            var events = fixture.ValidationTelemetry();
            if (telemetry)
            {
                AssertValidationEvent(Assert.Single(events), "DownloadPipelineArtifact@2", "/", enforce);
            }
            else
            {
                Assert.Empty(events);
            }
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task NamedDownloadEnforcementAndTelemetryAreIndependent(bool enforce, bool telemetry)
        {
            const string name = "bad//path\0";
            var context = DownloadBuildContext("single", enforce.ToString(), name);
            context.Variables[TelemetryKnobVariable] = telemetry.ToString();
            var unrelatedFailure = new IOException("Artifact retrieval failed");
            client.Setup(x => x.GetArtifactAsync(It.IsAny<Guid>(), 1, name, null, It.IsAny<CancellationToken>()))
                .ThrowsAsync(unrelatedFailure);

            var error = await Record.ExceptionAsync(() =>
                new DownloadBuildArtifactTaskV1_0_0().RunAsync(context, CancellationToken.None));

            if (enforce)
            {
                Assert.Equal(StringUtil.Loc(StrictError, name), Assert.IsType<ArgumentException>(error).Message);
            }
            else
            {
                Assert.Same(unrelatedFailure, error);
            }

            var events = ValidationTelemetry();
            if (telemetry)
            {
                AssertValidationEvent(Assert.Single(events), "DownloadBuildArtifacts@1", "/\0", enforce);
            }
            else
            {
                Assert.Empty(events);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void TelemetryWriteFailureDoesNotChangeValidation()
        {
            var context = Context("false", processOutput: line =>
            {
                if (line.StartsWith(TelemetryCommand, StringComparison.Ordinal))
                {
                    throw new IOException("Telemetry output failed");
                }
            });
            context.Variables[TelemetryKnobVariable] = "true";

            var validator = new ArtifactNameValidator(context, "DownloadBuildArtifacts@1");
            Assert.True(validator.IsValid("bad/name"));
            Assert.Single(ValidationTelemetry());
            Assert.Empty(Errors());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void MissingJobAndPlanIdsAreReportedAsEmpty(bool enforce)
        {
            var context = Context(enforce.ToString());
            context.Variables[TelemetryKnobVariable] = "true";
            context.Variables.Remove("system.jobId");
            context.Variables.Remove("system.planId");

            Assert.Equal(!enforce, new ArtifactNameValidator(context, "DownloadBuildArtifacts@1").IsValid("bad/name"));
            AssertValidationEvent(Assert.Single(ValidationTelemetry()), "DownloadBuildArtifacts@1", "/", enforce, string.Empty, string.Empty);
            Assert.Empty(Errors());
        }

        [Theory]
        [InlineData("..")]
        [InlineData(" . . ")]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task TelemetryOnlyAcceptsStrictOnlyNameForExplicitDownloadV2(string name)
        {
            var context = Context("false");
            context.Variables[TelemetryKnobVariable] = "true";
            context.Inputs["artifact"] = name;
            client.Setup(x => x.GetArtifactAsync(It.IsAny<Guid>(), 1, name, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(Artifact(name, "Unsupported"));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new DownloadPipelineArtifactTaskV2_0_0().RunAsync(context, CancellationToken.None));

            client.Verify(x => x.GetArtifactAsync(It.IsAny<Guid>(), 1, name, null, It.IsAny<CancellationToken>()), Times.Once());
            AssertValidationEvent(Assert.Single(ValidationTelemetry()), "DownloadPipelineArtifact@2",
                new string(name.Distinct().ToArray()), false);
            Assert.Empty(Errors());
        }

        [Theory]
        [InlineData("..")]
        [InlineData(" . . ")]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task TelemetryOnlyAcceptsStrictOnlyNameForPublishV1(string name)
        {
            var context = PublishContext(name, "false");
            context.Variables[TelemetryKnobVariable] = "true";

            // Validation passes, so the task proceeds to the (missing) publish path.
            await Assert.ThrowsAsync<FileNotFoundException>(() =>
                new PublishPipelineArtifactTaskV1().RunAsync(context, CancellationToken.None));

            AssertValidationEvent(Assert.Single(ValidationTelemetry()), "PublishPipelineArtifact@1",
                new string(name.Distinct().ToArray()), false);
            Assert.Empty(Errors());
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task DownloadAllReportsInvalidNamesInServiceOrder()
        {
            var context = Context("true");
            context.Variables[TelemetryKnobVariable] = "true";
            artifacts = new List<BuildArtifact>
            {
                Artifact("p<1", "PipelineArtifact"), Artifact("c|1", "Container"), Artifact("sym/x", "SymbolRequest"),
                Artifact("f:1", "FilePath"), Artifact("c*2", "container")
            };

            await new DownloadPipelineArtifactTaskV2_0_0().RunAsync(context, CancellationToken.None);

            // Each name has a distinct invalid character; telemetry is published alongside each error, so its order is the validation order.
            Assert.Equal(4, Errors().Count);
            Assert.Equal(new[] { "<", "|", ":", "*" }, ValidationTelemetry()
                .Select(line => { Assert.True(Command.TryParse(line, false, out Command c)); return (string)JObject.Parse(c.Data)["InvalidCharacters"]; }));
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task ErrorEscapesNameWithoutChangingGlobalLocalization()
        {
            string localizationBefore = StringUtil.Loc("MissingNodePath");
            const string name = "invalid\r\n##vso[task.complete result=Failed;]%0A";
            var context = Context("true");
            context.Variables["DECODE_PERCENTS"] = "true";
            artifacts = new List<BuildArtifact> { Artifact(name, "Container") };
            await new DownloadPipelineArtifactTaskV2_0_0().RunAsync(context, CancellationToken.None);
            Assert.Single(Errors());
            Assert.Equal(1, FailureCommands());
            output.Clear();

            var resources = IOUtil.LoadObject<Dictionary<string, object>>(Path.Combine(TestUtil.GetSrcPath(), "Misc", "layoutbin", "en-US", "strings.json"));
            string legacy = (string)resources["ArtifactNameIsNotValid"];
            string detailed = (string)resources[StrictError];
            Assert.StartsWith(legacy + ".", detailed);
            Assert.Contains("It cannot be empty or consist entirely of dots or spaces.", detailed);
            string message = StringUtil.Format(detailed, name);
            context.Error(message);
            string commandText = Assert.Single(Errors());
            Assert.DoesNotContain("\r", commandText);
            Assert.DoesNotContain("\n", commandText);
            Assert.Contains("%0D%0A", commandText);
            Assert.Contains("%AZP250A", commandText);
            Assert.True(Command.TryParse(commandText, true, out Command command));
            Assert.Equal("logissue", command.Event);
            Assert.Equal("error", command.Properties["type"]);
            Assert.Equal(message, command.Data);
            Assert.Equal(1, FailureCommands());
            Assert.Equal(localizationBefore, StringUtil.Loc("MissingNodePath"));
        }

        [Theory]
        [InlineData("current", null)]
        [InlineData("specific", "false")]
        [InlineData("current", "true")]
        [InlineData("specific", "true")]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task DownloadBuildArtifactsAllUsesFlagForBothBuildTypes(string buildType, string flag)
        {
            bool enabled = flag == "true";
            var context = DownloadBuildContext("specific", flag, buildType: buildType);
            if (enabled)
            {
                artifacts = new List<BuildArtifact>
                {
                    Artifact("../outside", "Container"), Artifact("..", "PipelineArtifact"),
                    Artifact("", "FilePath"), Artifact(null, "Container"), Artifact("bad/symbol", "SymbolRequest")
                };
            }

            await new DownloadBuildArtifactTaskV1_0_0().RunAsync(context, CancellationToken.None);

            Assert.True(Directory.Exists(target));
            Assert.Empty(Directory.GetFileSystemEntries(target));
            Assert.Equal(enabled ? 4 : 0, Errors().Count);
            Assert.Equal(enabled ? 4 : 0, FailureCommands());
            Assert.Equal("", context.Variables["DownloadPipelineArtifactResourceTypes"].Value);
            Assert.Empty(Warnings());
            client.Verify(x => x.GetArtifactsAsync(It.IsAny<Guid>(), 1, null, It.IsAny<CancellationToken>()),
                buildType == "current" ? Times.Once() : Times.Never());
            client.Verify(x => x.GetArtifactsAsync(It.IsAny<string>(), 1, null, It.IsAny<CancellationToken>()),
                buildType == "specific" ? Times.Once() : Times.Never());
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task DownloadBuildArtifactsAllReportsInvalidNamesAndStillDownloadsValidOnes()
        {
            await using var server = new ContainerServer();
            using var fixture = new ArtifactNameValidationL0(server.Address);
            var context = fixture.DownloadBuildContext("specific", "true");
            context.Variables["DISABLE_BUILD_ARTIFACTS_TO_BLOB"] = "true";
            fixture.artifacts = new List<BuildArtifact>
            {
                Artifact("../outside", "Container"), Artifact("", "PipelineArtifact"),
                Artifact("..", "FilePath"), Artifact(null, "Container"), Artifact("bad/symbol", "SymbolRequest"),
                Artifact("release-1.2", "Container"), Artifact(".build", "Container")
            };
            server.BeforeDownload = () =>
            {
                Assert.Equal(4, fixture.Errors().Count);
                Assert.Equal(4, fixture.FailureCommands());
            };

            await new DownloadBuildArtifactTaskV1_0_0().RunAsync(context, CancellationToken.None);

            Assert.Equal(4, fixture.Errors().Count);
            Assert.Equal(4, fixture.FailureCommands());
            Assert.Equal(2, server.Downloads);
            Assert.Equal("inert data", File.ReadAllText(Path.Combine(fixture.target, "release-1.2", "marker.txt")));
            Assert.Equal("inert data", File.ReadAllText(Path.Combine(fixture.target, ".build", "marker.txt")));
            Assert.Equal(2, Directory.GetDirectories(fixture.target).Length);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task DownloadBuildArtifactsAllDoesNotValidateArtifactNameInput()
        {
            artifacts = new List<BuildArtifact>();
            var context = DownloadBuildContext("specific", "true", "../outside");

            await new DownloadBuildArtifactTaskV1_0_0().RunAsync(context, CancellationToken.None);

            Assert.True(Directory.Exists(target));
            Assert.Empty(Errors());
            Assert.Empty(Warnings());
            client.Verify(x => x.GetArtifactsAsync(It.IsAny<Guid>(), 1, null, It.IsAny<CancellationToken>()), Times.Once());
            client.Verify(x => x.GetArtifactAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never());
        }

        [Theory]
        [InlineData("current", "..")]
        [InlineData("current", " . . ")]
        [InlineData("current", "")]
        [InlineData("current", null)]
        [InlineData("specific", "../outside")]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task DownloadBuildArtifactsSingleRejectsInvalidNamesBeforeAnyServiceCall(string buildType, string name)
        {
            var context = DownloadBuildContext("single", "true", name, buildType);
            if (buildType == "specific")
            {
                context.Inputs["project"] = "ProjectName";
            }

            var error = await Assert.ThrowsAsync<ArgumentException>(() =>
                new DownloadBuildArtifactTaskV1_0_0().RunAsync(context, CancellationToken.None));

            Assert.Equal(StringUtil.Loc(StrictError, name), error.Message);
            Assert.Empty(Errors());
            Assert.Empty(Warnings());
            Assert.False(Directory.Exists(target));
            client.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData("current", "false", "..")]
        [InlineData("specific", "false", " . . ")]
        [InlineData("current", "false", "../outside")]
        [InlineData("current", "true", "drop")]
        [InlineData("specific", "true", "release-1.2")]
        [InlineData("current", "true", ".build")]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task DownloadBuildArtifactsSingleReachesServiceForNamesAcceptedByActiveRules(string buildType, string flag, string name)
        {
            var context = DownloadBuildContext("single", flag, name, buildType);
            client.Setup(x => x.GetArtifactAsync(It.IsAny<Guid>(), 1, name, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(Artifact(name, "Unsupported"));
            client.Setup(x => x.GetArtifactAsync(It.IsAny<string>(), 1, name, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(Artifact(name, "Unsupported"));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new DownloadBuildArtifactTaskV1_0_0().RunAsync(context, CancellationToken.None));

            client.Verify(x => x.GetArtifactAsync(It.IsAny<Guid>(), 1, name, null, It.IsAny<CancellationToken>()),
                buildType == "current" ? Times.Once() : Times.Never());
            client.Verify(x => x.GetArtifactAsync(It.IsAny<string>(), 1, name, null, It.IsAny<CancellationToken>()),
                buildType == "specific" ? Times.Once() : Times.Never());
            Assert.True(Directory.Exists(target));
            Assert.Empty(Errors());
            Assert.Empty(Warnings());
        }

        internal async Task VerifyDownloadContinuationAsync(bool mixed, Action<string> processOutput)
        {
            await using var server = new ContainerServer();
            using var fixture = mixed ? new ArtifactNameValidationL0(server.Address) : new ArtifactNameValidationL0();
            var context = fixture.Context("true", processOutput: processOutput);
            context.Variables["DISABLE_BUILD_ARTIFACTS_TO_BLOB"] = "true";
            fixture.artifacts = new List<BuildArtifact>
            {
                Artifact("../outside", "Container"), Artifact("", "PipelineArtifact"),
                Artifact("..", "FilePath"), Artifact(null, "Container"), Artifact("bad/symbol", "SymbolRequest")
            };
            if (mixed)
            {
                fixture.artifacts.Add(Artifact("release-1.2", "Container"));
                fixture.artifacts.Add(Artifact(".build", "Container"));
                server.BeforeDownload = () =>
                {
                    Assert.Equal(4, fixture.Errors().Count);
                    Assert.Equal(4, fixture.FailureCommands());
                };
            }
            await new DownloadPipelineArtifactTaskV2_0_0().RunAsync(context, CancellationToken.None);
            Assert.Equal(4, fixture.Errors().Count);
            Assert.Equal(4, fixture.FailureCommands());
            if (mixed)
            {
                Assert.Equal(2, server.Downloads);
                Assert.Equal("inert data", File.ReadAllText(Path.Combine(fixture.target, "release-1.2", "marker.txt")));
                Assert.Equal("inert data", File.ReadAllText(Path.Combine(fixture.target, ".build", "marker.txt")));
                Assert.Equal(2, Directory.GetDirectories(fixture.target).Length);
            }
            else
            {
                Assert.Empty(Directory.GetFileSystemEntries(fixture.target));
            }
        }

        private AgentTaskPluginExecutionContext Context(string flag = null, string source = "current", Action<string> processOutput = null)
        {
            var trace = new Mock<ITraceWriter>();
            trace.Setup(x => x.Info(It.IsAny<string>(), It.IsAny<string>())).Callback((string message, string operation) =>
            {
                output.Enqueue(message);
                processOutput?.Invoke(message);
            });
            var context = new AgentTaskPluginExecutionContext(trace.Object);
            typeof(AgentTaskPluginExecutionContext).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(context, connection);
            context.Inputs["source"] = source;
            context.Inputs["artifact"] = "";
            context.Inputs["path"] = target;
            context.Inputs["tags"] = "";
            context.Inputs["project"] = Guid.NewGuid().ToString();
            context.Inputs["runVersion"] = "specific";
            context.Inputs["runId"] = "1";
            context.Variables["system.defaultworkingdirectory"] = TestUtil.GetSrcPath();
            context.Variables["system.servertype"] = "Hosted";
            context.Variables["system.teamProjectId"] = context.Inputs["project"];
            context.Variables["build.buildId"] = "1";
            context.Variables["system.jobId"] = TestJobId;
            context.Variables["system.planId"] = TestPlanId;
            if (flag != null) context.Variables[KnobVariable] = flag;
            return context;
        }

        private AgentTaskPluginExecutionContext PublishContext(string name, string flag)
        {
            var context = Context(flag);
            context.Inputs["artifactName"] = name;
            context.Variables["system.hostType"] = "Build";
            context.Variables["system.jobIdentifier"] = "Build.Job";
            return context;
        }

        private AgentTaskPluginExecutionContext DownloadBuildContext(string downloadType, string flag, string artifactName = null, string buildType = "current")
        {
            var context = Context(flag);
            context.Inputs["buildType"] = buildType;
            context.Inputs["downloadType"] = downloadType;
            context.Inputs["downloadPath"] = target;
            context.Inputs["artifactName"] = artifactName;
            context.Inputs["buildVersionToDownload"] = "specific";
            context.Inputs["buildId"] = "1";
            context.Variables["Agent.TempDirectory"] = Path.Combine(target, "temp");
            return context;
        }

        private static BuildArtifact Artifact(string name, string type) =>
            new BuildArtifact { Name = name, Resource = new ArtifactResource { Type = type, Data = "#/1/" + name } };

        private List<string> Warnings() => output.Where(line => line.StartsWith("##vso[task.logissue type=warning;]", StringComparison.Ordinal)).ToList();

        private List<string> Errors() => output.Where(line => line.StartsWith("##vso[task.logissue type=error;]", StringComparison.Ordinal)).ToList();

        private int FailureCommands() => output.Count(line => line == "##vso[task.complete result=Failed;]");

        private List<string> ValidationTelemetry() => output.Where(line =>
            line.StartsWith(TelemetryCommand, StringComparison.Ordinal)).ToList();

        private static void AssertValidationEvent(string line, string task, string invalidCharacters, bool enforce,
            string jobId = TestJobId, string planId = TestPlanId)
        {
            Assert.True(Command.TryParse(line, false, out Command command));
            var properties = JObject.Parse(command.Data);
            Assert.Equal(task, (string)properties["TaskName"]);
            Assert.Equal("Invalid", (string)properties["Outcome"]);
            Assert.Equal(invalidCharacters, (string)properties["InvalidCharacters"]);
            Assert.Equal(enforce.ToString(), (string)properties["EnforcementEnabled"]);
            Assert.Equal(jobId, (string)properties["JobId"]);
            Assert.Equal(planId, (string)properties["PlanId"]);
            Assert.Equal(6, properties.Count);
        }

        private sealed class ContainerServer : IAsyncDisposable
        {
            private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource cancellation = new CancellationTokenSource();
            private readonly Task serve;
            public Uri Address { get; }
            public int Downloads { get; private set; }
            public Action BeforeDownload { get; set; }

            public ContainerServer()
            {
                listener.Start();
                Address = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
                serve = Task.Run(ServeAsync);
            }

            private async Task ServeAsync()
            {
                try
                {
                    while (!cancellation.IsCancellationRequested)
                    {
                        using var socket = await listener.AcceptTcpClientAsync(cancellation.Token);
                        using var stream = socket.GetStream();
                        using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                        string request = await reader.ReadLineAsync(cancellation.Token);
                        while (!string.IsNullOrEmpty(await reader.ReadLineAsync(cancellation.Token))) { }
                        string body;
                        string contentType = "application/json";
                        if (request.Contains("/_apis/connectionData", StringComparison.Ordinal))
                        {
                            body = "{\"instanceId\":\"11111111-1111-1111-1111-111111111111\",\"locationServiceData\":{\"serviceOwner\":\"11111111-1111-1111-1111-111111111111\",\"defaultAccessMappingMoniker\":\"PublicAccessMapping\",\"accessMappings\":[{\"moniker\":\"PublicAccessMapping\",\"accessPoint\":\"" + Address + "\"}],\"serviceDefinitions\":[]}}";
                        }
                        else if (request.StartsWith("OPTIONS ", StringComparison.Ordinal))
                        {
                            body = "{\"count\":1,\"value\":[{\"id\":\"e4f5c81e-e250-447b-9fef-bd48471bea5e\",\"area\":\"resources\",\"resourceName\":\"Containers\",\"routeTemplate\":\"_apis/resources/Containers/{containerId}\",\"resourceVersion\":4,\"minVersion\":\"1.0\",\"maxVersion\":\"7.2\",\"releasedVersion\":\"7.0\"}]}";
                        }
                        else
                        {
                            var uri = new Uri(Address, request.Split(' ')[1]);
                            string itemPath = Uri.UnescapeDataString(uri.Query.Split('&').Single(part => part.TrimStart('?').StartsWith("itemPath=", StringComparison.Ordinal)).Split('=')[1]);
                            if (itemPath.EndsWith("/marker.txt", StringComparison.Ordinal))
                            {
                                BeforeDownload();
                                Downloads++;
                                contentType = "application/octet-stream";
                                body = "inert data";
                            }
                            else
                            {
                                body = StringUtil.ConvertToJson(new
                                {
                                    count = 1,
                                    value = new[] { new FileContainerItem { ContainerId = 1, Path = itemPath + "/marker.txt", ItemType = ContainerItemType.File, Status = ContainerItemStatus.Created, FileLength = 10 } }
                                });
                            }
                        }
                        byte[] payload = Encoding.UTF8.GetBytes(body);
                        byte[] headers = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {contentType}\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(headers, cancellation.Token);
                        await stream.WriteAsync(payload, cancellation.Token);
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                finally { listener.Stop(); }
            }

            public async ValueTask DisposeAsync()
            {
                cancellation.Cancel();
                listener.Dispose();
                await serve;
                cancellation.Dispose();
            }
        }

        public void Dispose()
        {
            client.Object.Dispose();
            connection.Dispose();
            handler.Dispose();
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        }
    }
}
