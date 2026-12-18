// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using Agent.Sdk;
using Agent.Sdk.SecretMasking;
using Microsoft.Security.Utilities;
using Xunit;

// LoggedSecretMasker and OssSecretMasker take ownership of the maskers passed to them.
#pragma warning disable CA2000

namespace Microsoft.VisualStudio.Services.Agent.Tests
{
    /// <summary>
    /// Verifies that a failure inside Microsoft.Security.Utilities never
    /// crashes the agent and never results in unmasked output.
    /// </summary>
    public sealed class OssSecretMaskerFallbackL0
    {
        private const string Trigger = "TRIGGER_MASKER_FAILURE";
        private const string Secret = "my-secret-value";

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "SecretMasker")]
        public void MaskSecrets_AddedRegexThrows_FallsBackToLegacyMaskerAndBuiltInPatterns()
        {
            using var masker = new OssSecretMasker(new RegexPattern[] { CreateWorkingPattern() });
            masker.AddRegexPattern(new ThrowingRegexPattern(Trigger), origin: "Test");
            masker.AddValue(Secret);
            masker.AddValueEncoder(x => x.Replace("-", "_"));
            masker.AddRegex("abc[0-9]+");

            string result = masker.MaskSecrets($"value={Secret} encoded=my_secret_value regex=abc123 key=WORKS42 {Trigger}");

            Assert.Equal($"value=*** encoded=*** regex=*** key=*** {Trigger}", result);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "SecretMasker")]
        public void MaskSecrets_AddedRegexThrowsOnlyForSomeInputs_OtherInputsUseNewMasker()
        {
            using var masker = new OssSecretMasker();
            masker.AddRegexPattern(new ThrowingRegexPattern(Trigger), origin: "Test");
            masker.AddValue(Secret);

            Assert.Equal($"*** {Trigger}", masker.MaskSecrets($"{Secret} {Trigger}"));
            Assert.Equal("ok ***", masker.MaskSecrets($"ok {Secret}"));
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "SecretMasker")]
        public void MaskSecrets_BuiltInPatternThrows_RedactsWholeInput()
        {
            // The legacy masker cannot apply built-in patterns, so if one of
            // them fails, its secrets could only be masked by redacting all.
            using var masker = new OssSecretMasker(new RegexPattern[] { new ThrowingRegexPattern(Trigger), CreateWorkingPattern() });
            masker.AddValue(Secret);

            Assert.Equal(OssSecretMasker.FailedMaskingRedaction, masker.MaskSecrets($"key=WORKS42 value={Secret} {Trigger}"));
            Assert.Equal("ok *** ***", masker.MaskSecrets($"ok {Secret} WORKS42"));
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "SecretMasker")]
        public void MaskSecrets_FallbackAlsoThrows_RedactsWholeInput()
        {
            using var masker = new OssSecretMasker(Array.Empty<RegexPattern>(), new ThrowingRawSecretMasker());
            masker.AddRegexPattern(new ThrowingRegexPattern(Trigger), origin: "Test");
            masker.AddValue(Secret);

            string result = masker.MaskSecrets($"value={Secret} other text {Trigger}");

            Assert.Equal(OssSecretMasker.FailedMaskingRedaction, result);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "SecretMasker")]
        public void MaskSecrets_PatternThrows_ReportsFailingPatternWithoutSecretOrInput()
        {
            var trace = new CapturingTraceWriter();
            using var lsm = LoggedSecretMasker.Create(
                new OssSecretMasker(new RegexPattern[] { new ThrowingRegexPattern(Trigger), CreateWorkingPattern() }));
            lsm.SetTrace(trace);
            lsm.AddValue(Secret, origin: "Test");

            lsm.MaskSecrets($"value={Secret} {Trigger}");

            string report = Assert.Single(trace.Messages, m => m.Contains("Secret masker failure", StringComparison.Ordinal));
            Assert.Contains("TEST999/001.ThrowingPattern", report);
            Assert.DoesNotContain("TEST998/001.WorkingPattern", report);
            Assert.Contains(nameof(ArgumentOutOfRangeException), report);
            Assert.DoesNotContain(Secret, report);
            Assert.DoesNotContain(Trigger, report);
            Assert.DoesNotContain(ThrowingRegexPattern.ExceptionMessage, report);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "SecretMasker")]
        public void MaskSecrets_AddedRegexThrows_ReportIdentifiesRegexByOrigin()
        {
            var trace = new CapturingTraceWriter();
            var oss = new OssSecretMasker();
            using var lsm = LoggedSecretMasker.Create(oss);
            lsm.SetTrace(trace);
            lsm.AddRegex("abc[0-9]+", origin: "HostContext_Test");
            lsm.AddRegex("def[0-9]+", origin: "Worker_AddingMaskHint");
            oss.AddRegexPattern(new ThrowingRegexPattern(Trigger), "Worker_AddingMaskHint");

            lsm.MaskSecrets($"x {Trigger}");

            string report = Assert.Single(trace.Messages, m => m.Contains("Secret masker failure", StringComparison.Ordinal));
            Assert.Contains("AddedRegex#3(Worker_AddingMaskHint)", report);
            Assert.DoesNotContain("AddedRegex#1", report);
            Assert.DoesNotContain("AddedRegex#2", report);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "SecretMasker")]
        public void MaskSecrets_TraceWriterMasksReport_DoesNotRecurseIndefinitely()
        {
            // The agent's trace writer masks every message it writes, so
            // reporting a failure re-enters the masker. Use a pattern that
            // fails on every input, including the failure report itself.
            ILoggedSecretMasker lsm = null;
            var trace = new CapturingTraceWriter(message => lsm.MaskSecrets(message));
            var oss = new OssSecretMasker();
            oss.AddRegexPattern(new ThrowingRegexPattern(trigger: string.Empty), origin: "Test");
            using (lsm = LoggedSecretMasker.Create(oss))
            {
                lsm.SetTrace(trace);
                lsm.AddValue(Secret, origin: "Test");

                Assert.Equal("a ***", lsm.MaskSecrets($"a {Secret}"));
                Assert.Equal("b ***", lsm.MaskSecrets($"b {Secret}"));
            }

            Assert.Equal(2, trace.Messages.Count);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "SecretMasker")]
        public void MaskSecrets_RepeatedFailures_DetailedReportsAreCapped()
        {
            var trace = new CapturingTraceWriter();
            using var lsm = LoggedSecretMasker.Create(new OssSecretMasker(new RegexPattern[] { new ThrowingRegexPattern(Trigger) }));
            lsm.SetTrace(trace);

            for (int i = 0; i < OssSecretMasker.MaxFailureReports + 5; i++)
            {
                lsm.MaskSecrets($"{i} {Trigger}");
            }

            Assert.Equal(OssSecretMasker.MaxFailureReports, trace.Messages.Count);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "SecretMasker")]
        public void MaskSecrets_PatternThrows_TelemetryRecordsFailure()
        {
            using var lsm = LoggedSecretMasker.Create(new OssSecretMasker(new RegexPattern[] { new ThrowingRegexPattern(Trigger) }));
            lsm.StartTelemetry(10);

            lsm.MaskSecrets($"a {Trigger}");
            lsm.MaskSecrets($"b {Trigger}");
            lsm.MaskSecrets("no failure");

            Dictionary<string, string> overall = null;
            lsm.StopAndPublishTelemetry(10, (feature, data) =>
            {
                if (feature == "SecretMasker")
                {
                    overall = data;
                }
            });

            Assert.NotNull(overall);
            Assert.Equal("2", overall["MaskingFailures"]);
            Assert.Equal("2", overall["FullyRedactedInputs"]);
            Assert.Equal("TEST999/001.ThrowingPattern", overall["FailingPatterns"]);
        }

        private static RegexPattern CreateWorkingPattern()
        {
            return new RegexPattern(id: "TEST998/001",
                                    name: "WorkingPattern",
                                    label: "a test pattern that works",
                                    DetectionMetadata.None,
                                    pattern: "WORKS[0-9]+");
        }

        /// <summary>
        /// Simulates the incident: an exception thrown while enumerating
        /// detections from inside SecretMasker.DetectSecretsCore.
        /// </summary>
        private sealed class ThrowingRegexPattern : RegexPattern
        {
            public const string ExceptionMessage = "Index and length must refer to a location within the string.";
            private readonly string _trigger;

            public ThrowingRegexPattern(string trigger)
                : base(id: "TEST999/001",
                       name: "ThrowingPattern",
                       label: "a test pattern that throws",
                       DetectionMetadata.None,
                       pattern: "THROWS[0-9]+")
            {
                _trigger = trigger;
            }

            public override IEnumerable<Detection> GetDetections(string input, bool generateCrossCompanyCorrelatingIds, string defaultRedactionToken = "+++", IRegexEngine regexEngine = null)
            {
                if (input != null && input.Contains(_trigger, StringComparison.Ordinal))
                {
                    throw new ArgumentOutOfRangeException("length", ExceptionMessage);
                }

                yield break;
            }
        }

        private sealed class ThrowingRawSecretMasker : IRawSecretMasker
        {
            public int MinSecretLength { get; set; }
            public void AddRegex(string pattern) { }
            public void AddValue(string value) { }
            public void AddValueEncoder(Func<string, string> encoder) { }
            public void Dispose() { }
            public string MaskSecrets(string input) => throw new InvalidOperationException("fallback failure");
            public void RemoveShortSecretsFromDictionary() { }
        }

        private sealed class CapturingTraceWriter : ITraceWriter
        {
            private readonly Func<string, string> _transform;

            public CapturingTraceWriter(Func<string, string> transform = null)
            {
                _transform = transform;
            }

            public List<string> Messages { get; } = new List<string>();

            public void Info(string message, [CallerMemberName] string operation = "")
            {
                if (message.StartsWith("Setting up", StringComparison.Ordinal))
                {
                    return;
                }

                Messages.Add(_transform == null ? message : _transform(message));
            }

            public void Verbose(string message, [CallerMemberName] string operation = "")
            {
                Info(message, operation);
            }
        }
    }
}
