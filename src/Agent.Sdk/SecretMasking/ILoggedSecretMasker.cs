// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;

namespace Agent.Sdk.SecretMasking
{
    /// <summary>
    /// An action that publishes the given data corresonding to the given
    /// feature to a telemetry channel.
    /// </summary>
    public delegate void PublishSecretMaskerTelemetryAction(string feature, Dictionary<string, string> data);

    /// <summary>
    /// Extended ISecretMasker interface that adds support for telemetry and
    /// logging the origin of regexes, encoders and literal secret values.
    /// </summary>
    public interface ILoggedSecretMasker : IDisposable
    {
        int MinSecretLength { get; set; }

        void AddRegex(string pattern, string origin);
        void AddValue(string value, string origin);
        void AddValueEncoder(Func<string, string> encoder, string origin);
        string MaskSecrets(string input);
        void RemoveShortSecretsFromDictionary();
        void SetTrace(ITraceWriter trace);

        /// <summary>
        /// Begin collecting data for secret masking telemetry.
        /// </summary>
        /// <remarks>
        /// This is a no-op if <see cref="LegacySecretMasker"/> is being used,
        /// only <see cref="OssSecretMasker"/> supports telemetry. The agent
        /// only calls this when a secret masking telemetry feature flag is on.
        /// </remarks>
        /// <param name="maxUniqueCorrelatingIds">
        /// The maximum number of unique correlating IDs to collect.
        /// </param>
        /// <param name="detectionTelemetry">
        /// Collect scan and detection data for the 'SecretMasker' and
        /// 'SecretMaskerCorrelation' events ('SendSecretMaskerTelemetry').
        /// </param>
        /// <param name="failureDiagnostics">
        /// When masking throws, also identify the failing pattern(s) and
        /// collect stack frames, input lengths and regex shape for the
        /// 'SecretMaskerFailure' event ('SendSecretMaskerFailureDiagnostics').
        /// Never the input or regex text.
        /// </param>
        void StartTelemetry(int maxUniqueCorrelatingIds, bool detectionTelemetry = true, bool failureDiagnostics = false);

        /// <summary>
        /// Stop collecting data for secret masking telemetry and publish the
        /// telemetry events.
        /// </summary>
        /// <remarks>
        /// This is a no-op if <see cref="LegacySecretMasker"/> is being used,
        /// only <see cref="OssSecretMasker"/> supports telemetry.
        ///
        /// A 'SecretMaskerFailure' event is published whenever masking failed
        /// since the last call, even if <see cref="StartTelemetry"/> was not
        /// called. Other events are published only for data that
        /// <see cref="StartTelemetry"/> asked to collect.
        /// </remarks>
        /// <param name="maxCorrelatingIdsPerEvent">
        /// The maximum number of correlating IDs to report in a single
        /// telemetry event.
        /// </param>
        /// <param name="publishAction">
        /// Callback to publish the telemetry data.
        /// </param>
        void StopAndPublishTelemetry(int maxCorrelatingIdsPerEvent, PublishSecretMaskerTelemetryAction publishAction);
    }
}
