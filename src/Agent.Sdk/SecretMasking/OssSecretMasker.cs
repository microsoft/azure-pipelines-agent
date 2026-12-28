// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;

using Microsoft.Security.Utilities;

namespace Agent.Sdk.SecretMasking;

public sealed class OssSecretMasker : IRawSecretMasker
{
    /// <summary>
    /// Replaces the entire input when masking throws. Deliberately different
    /// from the normal '***' redaction so a line lost to a masker failure can
    /// be told apart from a masked secret. Must not start with '##' so it is
    /// never mistaken for a logging command or log formatting prefix.
    /// </summary>
    internal const string FailedMaskingRedaction = "**#**";

    private SecretMasker _secretMasker;
    private Telemetry _telemetry;

    // Telemetry for masking failures only; see OssSecretMaskerFailureTelemetry.
    private readonly OssSecretMaskerFailureTelemetry _failureTelemetry = new();

    public OssSecretMasker(IEnumerable<RegexPattern> patterns = null)
    {
        _secretMasker = new SecretMasker(patterns,
                                         generateCorrelatingIds: true,
                                         defaultRegexRedactionToken: "***");

        // Failure telemetry: label built-in rules so a failing one can be named.
        _failureTelemetry.AddBuiltInPatterns(patterns);
    }

    /// <summary>
    /// This property allows to set the minimum length of a secret for masking
    /// </summary>
    public int MinSecretLength
    {
        get => _secretMasker.MinimumSecretLength;
        set => _secretMasker.MinimumSecretLength = value;
    }

    public void AddRegex(string pattern)
    {
        AddRegex(pattern, origin: null);
    }

    /// <param name="origin">
    /// Where the regex came from (e.g. 'Worker_AddingMaskHint'). Used only to
    /// label the regex in failure telemetry.
    /// </param>
    public void AddRegex(string pattern, string origin)
    {
        // NOTE: This code path is used for regexes sent to the agent via
        // `AgentJobRequestMessage.MaskHints`. The regexes are effectively
        // arbitrary from our perspective at this layer and therefore we cannot
        // use regex options like 'NonBacktracking' that may not be compatible
        // with them. 
        var regexPattern = new RegexPattern(
            id: string.Empty,
            name: string.Empty,
            label: string.Empty,
            pattern: pattern,
            patternMetadata: DetectionMetadata.None,
            regexOptions: RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

        AddRegexPattern(regexPattern, origin);
    }

    internal void AddRegexPattern(RegexPattern regexPattern, string origin)
    {
        _secretMasker.AddRegex(regexPattern);

        // Failure telemetry: label the regex so a failing one can be named.
        _failureTelemetry.AddRuntimePattern(regexPattern, origin);
    }

    public void AddValue(string test)
    {
        _secretMasker.AddValue(test);
    }

    public void AddValueEncoder(Func<string, string> encoder)
    {
        _secretMasker.AddLiteralEncoder(x => encoder(x));
    }

    public void Dispose()
    {
        _secretMasker?.Dispose();
        _secretMasker = null;
        _telemetry = null;
    }

    public string MaskSecrets(string input)
    {
        _secretMasker.SyncObject.EnterReadLock();
        try
        {
            _telemetry?.ProcessInput(input);
            return _secretMasker.MaskSecrets(input, _telemetry?.ProcessDetection);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A bug in Microsoft.Security.Utilities or the .NET regex engine
            // (root cause still unknown) must not fail the job. Masking did not
            // complete, so no part of the input is known to be safe: fail
            // closed by redacting all of it. OutOfMemoryException is not caught
            // because the process cannot reliably continue after it.
            _failureTelemetry.RecordFailure(ex, input);
            return FailedMaskingRedaction;
        }
        finally
        {
            _secretMasker.SyncObject.ExitReadLock();
        }
    }

    /// <summary>
    /// Failure telemetry: publishes one 'SecretMaskerFailure' event if any
    /// masking failures occurred since the last call. Independent of
    /// <see cref="StartTelemetry"/>.
    /// </summary>
    public void PublishMaskingFailureTelemetry(PublishSecretMaskerTelemetryAction publishAction)
    {
        _failureTelemetry.Publish(publishAction);
    }

    /// <summary>
    /// Failure telemetry (feature flag 'SendSecretMaskerFailureDiagnostics'):
    /// include stack frames, input lengths and regex shape in the event.
    /// </summary>
    public void EnableFailureDiagnostics()
    {
        _failureTelemetry.EnableDiagnostics();
    }

    public void StartTelemetry(int maxUniqueCorrelatingIds)
    {
        _secretMasker.SyncObject.EnterWriteLock();
        try
        {
            _telemetry ??= new Telemetry(maxUniqueCorrelatingIds);
        }
        finally
        {
            _secretMasker.SyncObject.ExitWriteLock();
        }
    }

    public void StopAndPublishTelemetry(PublishSecretMaskerTelemetryAction publishAction, int maxCorrelatingIdsPerEvent)
    {
        Telemetry telemetry;

        _secretMasker.SyncObject.EnterWriteLock();
        try
        {
            telemetry = _telemetry;
            _telemetry = null;
        }
        finally
        {
            _secretMasker.SyncObject.ExitWriteLock();
        }

        telemetry?.Publish(publishAction, _secretMasker.ElapsedMaskingTime, maxCorrelatingIdsPerEvent);
    }

    private sealed class Telemetry
    {
        // NOTE: Telemetry does not fit into the reader-writer lock model of the
        // SecretMasker API because we *write* telemetry during *read*
        // operations. We therefore use separate interlocked operations and a
        // concurrent dictionary when writing to telemetry.

        // Key=CrossCompanyCorrelatingId (C3ID), Value=Rule Moniker C3ID is a
        // non-reversible seeded hash and only available when detection is made
        // by a high-confidence rule that matches secrets with high entropy.
        private readonly ConcurrentDictionary<string, string> _correlationData;
        private readonly int _maxUniqueCorrelatingIds;
        private long _charsScanned;
        private long _stringsScanned;
        private long _totalDetections;

        public Telemetry(int maxDetections)
        {
            _correlationData = new ConcurrentDictionary<string, string>();
            _maxUniqueCorrelatingIds = maxDetections;
            ProcessDetection = ProcessDetectionImplementation;
        }

        public void ProcessInput(string input)
        {
            Interlocked.Add(ref _charsScanned, input.Length);
            Interlocked.Increment(ref _stringsScanned);
        }

        public Action<Detection> ProcessDetection { get; }

        private void ProcessDetectionImplementation(Detection detection)
        {
            Interlocked.Increment(ref _totalDetections);

            // NOTE: We cannot prevent the concurrent dictionary from exceeding
            // the maximum detection count when multiple threads add detections
            // in parallel. The condition here is therefore a best effort to
            // constrain the memory consumed by excess detections that will not
            // be published. Furthermore, it is deliberate that we use <=
            // instead of < here as it allows us to detect the case where the
            // maximum number of events have been exceeded without adding any
            // additional state.
            if (_correlationData.Count <= _maxUniqueCorrelatingIds &&
                detection.CrossCompanyCorrelatingId != null)
            {
                _correlationData.TryAdd(detection.CrossCompanyCorrelatingId, detection.Moniker);
            }
        }

        public void Publish(PublishSecretMaskerTelemetryAction publishAction, TimeSpan elapsedMaskingTime, int maxCorrelatingIdsPerEvent)
        {
            Dictionary<string, string> correlationData = null;
            int uniqueCorrelatingIds = 0;
            bool correlationDataIsIncomplete = false;

            // Publish 'SecretMaskerCorrelation' events mapping unique C3IDs to
            // rule moniker. No more than 'maxCorrelatingIdsPerEvent' are
            // published in a single event.
            foreach (var pair in _correlationData)
            {
                if (uniqueCorrelatingIds >= _maxUniqueCorrelatingIds)
                {
                    correlationDataIsIncomplete = true;
                    break;
                }

                correlationData ??= new Dictionary<string, string>(maxCorrelatingIdsPerEvent);
                correlationData.Add(pair.Key, pair.Value);
                uniqueCorrelatingIds++;

                if (correlationData.Count >= maxCorrelatingIdsPerEvent)
                {
                    publishAction("SecretMaskerCorrelation", correlationData);
                    correlationData = null;
                }
            }

            if (correlationData != null)
            {
                publishAction("SecretMaskerCorrelation", correlationData);
                correlationData = null;
            }

            // Send overall information in a 'SecretMasker' event.
            var overallData = new Dictionary<string, string> {
                // The version of Microsoft.Security.Utilities.Core used.
                { "Version", SecretMasker.Version.ToString() },

                // The total number number of characters scanned by the secret masker.
                { "CharsScanned", _charsScanned.ToString(CultureInfo.InvariantCulture) },
                
                // The total number of strings scanned by the secret masker.
                { "StringsScanned", _stringsScanned.ToString(CultureInfo.InvariantCulture) },

                // The total number of detections made by the secret masker.
                // This includes duplicate detections and detections without
                // correlating IDs such as those made by literal values.
                { "TotalDetections", _totalDetections.ToString(CultureInfo.InvariantCulture) },

                // The total amount of time spent masking secrets.
                { "ElapsedMaskingTimeInMilliseconds", elapsedMaskingTime.TotalMilliseconds.ToString(CultureInfo.InvariantCulture) },

                // Whether the 'maxUniqueCorrelatingIds' limit was exceeded and
                // therefore the 'SecretMaskerDetectionCorrelation' events does
                // not contain all unique correlating IDs detected.
                { "CorrelationDataIsIncomplete", correlationDataIsIncomplete.ToString(CultureInfo.InvariantCulture) },

                // The total number of unique correlating IDs reported in
                // 'SecretMaskerCorrelation' events.
                //
                // NOTE: This may be less than the total number of unique
                // correlating IDs if the maximum was exceeded. See above.
                { "UniqueCorrelatingIds", uniqueCorrelatingIds.ToString(CultureInfo.InvariantCulture) },
            };

            publishAction("SecretMasker", overallData);
        }
    }

    // This is a no-op for the OSS SecretMasker because it respects
    // MinimumSecretLength immediately without requiring an extra API call.
    void IRawSecretMasker.RemoveShortSecretsFromDictionary() { }
}