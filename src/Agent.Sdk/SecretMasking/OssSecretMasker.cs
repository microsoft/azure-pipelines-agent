// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

using Microsoft.Security.Utilities;

namespace Agent.Sdk.SecretMasking;

public sealed class OssSecretMasker : IRawSecretMasker
{
    /// <summary>
    /// Returned in place of the entire input when both the new masker and the
    /// fallback masker fail, so unmasked text is never emitted.
    /// </summary>
    internal const string FailedMaskingRedaction = "***";

    /// <summary>
    /// Maximum number of failure reports sent to the trace writer per masker.
    /// Later failures are still handled and counted in telemetry.
    /// </summary>
    internal const int MaxFailureReports = 5;

    private const int MaxFailingPatternsInTelemetry = 10;

    [ThreadStatic]
    private static bool t_reportingFailure;

    private SecretMasker _secretMasker;
    private Telemetry _telemetry;

    // Mirrors every value, regex, and encoder added to the new masker so that
    // masking can fall back to it if Microsoft.Security.Utilities throws.
    private IRawSecretMasker _fallbackMasker;

    // The legacy masker has no equivalent of the built-in patterns passed to
    // the constructor, so they are re-applied to the fallback output.
    private readonly RegexPattern[] _builtInPatterns;

    // Diagnostic descriptions of every regex pattern, used to identify which
    // pattern failed. These never contain the pattern text, which may itself
    // embed a secret (e.g. an escaped mask hint value).
    private readonly List<(RegexPattern Pattern, string Description)> _patterns = new();
    private readonly object _patternsLock = new();
    private readonly ConcurrentDictionary<string, byte> _failingPatterns = new();
    private int _addedRegexCount;
    private int _failureProbes;
    private Action<string> _failureReporter;

    public OssSecretMasker(IEnumerable<RegexPattern> patterns = null)
        : this(patterns, new LegacySecretMasker())
    {
    }

    internal OssSecretMasker(IEnumerable<RegexPattern> patterns, IRawSecretMasker fallbackMasker)
    {
        RegexPattern[] patternArray = patterns?.ToArray() ?? Array.Empty<RegexPattern>();
        _secretMasker = new SecretMasker(patternArray,
                                         generateCorrelatingIds: true,
                                         defaultRegexRedactionToken: "***");
        _fallbackMasker = fallbackMasker;
        _builtInPatterns = patternArray;

        foreach (RegexPattern pattern in patternArray)
        {
            _patterns.Add((pattern, $"{pattern.Id}.{pattern.Name}"));
        }
    }

    /// <summary>
    /// This property allows to set the minimum length of a secret for masking
    /// </summary>
    public int MinSecretLength
    {
        get => _secretMasker.MinimumSecretLength;
        set
        {
            _secretMasker.MinimumSecretLength = value;
            _fallbackMasker.MinSecretLength = value;
        }
    }

    public void AddRegex(string pattern)
    {
        AddRegex(pattern, origin: null);
    }

    internal void AddRegex(string pattern, string origin)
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

        _fallbackMasker.AddRegex(pattern);
        AddRegexPattern(regexPattern, origin);
    }

    internal void AddRegexPattern(RegexPattern regexPattern, string origin)
    {
        lock (_patternsLock)
        {
            _addedRegexCount++;
            string description = string.IsNullOrEmpty(origin)
                ? $"AddedRegex#{_addedRegexCount}"
                : $"AddedRegex#{_addedRegexCount}({origin})";
            _patterns.Add((regexPattern, description));
        }

        _secretMasker.AddRegex(regexPattern);
    }

    public void AddValue(string test)
    {
        _secretMasker.AddValue(test);
        _fallbackMasker.AddValue(test);
    }

    public void AddValueEncoder(Func<string, string> encoder)
    {
        _secretMasker.AddLiteralEncoder(x => encoder(x));
        _fallbackMasker.AddValueEncoder(encoder);
    }

    /// <summary>
    /// Sets a callback that receives a diagnostic message when masking fails.
    /// Messages never contain the input, secrets, regex patterns, or exception
    /// messages (which may echo input or patterns).
    /// </summary>
    internal void SetFailureReporter(Action<string> reporter)
    {
        _failureReporter = reporter;
    }

    public void Dispose()
    {
        _secretMasker?.Dispose();
        _secretMasker = null;
        _fallbackMasker?.Dispose();
        _fallbackMasker = null;
        _telemetry = null;
    }

    public string MaskSecrets(string input)
    {
        string result;
        string failureReport = null;

        _secretMasker.SyncObject.EnterReadLock();
        try
        {
            _telemetry?.ProcessInput(input);
            result = _secretMasker.MaskSecrets(input, _telemetry?.ProcessDetection);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A failure in Microsoft.Security.Utilities (for example the .NET
            // regex engine returning an out-of-range capture) must neither
            // crash the agent nor emit unmasked text.
            result = MaskSecretsAfterFailure(input, ex, out failureReport);
        }
        finally
        {
            _secretMasker.SyncObject.ExitReadLock();
        }

        // Report outside the lock. The trace writer masks its own messages,
        // which re-enters this method, so suppress nested reports.
        if (failureReport != null && !t_reportingFailure)
        {
            t_reportingFailure = true;
            try
            {
                _failureReporter?.Invoke(failureReport);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Reporting is best effort and must never break masking.
            }
            finally
            {
                t_reportingFailure = false;
            }
        }

        return result;
    }

    private string MaskSecretsAfterFailure(string input, Exception ex, out string failureReport)
    {
        failureReport = null;
        _telemetry?.ProcessMaskingFailure();

        // Identifying the failing pattern(s) re-runs every regex against the
        // input, so only do it for the first few failures. Failures while
        // masking our own failure report are not probed or reported.
        bool probe = !t_reportingFailure
                     && Interlocked.Increment(ref _failureProbes) <= MaxFailureReports;
        bool report = probe && _failureReporter != null;

        List<string> failingPatterns = null;
        if (probe)
        {
            failingPatterns = FindFailingPatterns(input);
            foreach (string pattern in failingPatterns)
            {
                if (_failingPatterns.Count < MaxFailingPatternsInTelemetry)
                {
                    _failingPatterns.TryAdd(pattern, 0);
                }
            }
        }

        string result;
        string fallbackOutcome;
        try
        {
            result = _fallbackMasker.MaskSecrets(input);
            fallbackOutcome = "The input was masked with the legacy secret masker and built-in patterns instead.";
        }
        catch (Exception fallbackEx) when (fallbackEx is not OutOfMemoryException)
        {
            result = null;
            fallbackOutcome = $"The legacy secret masker also failed ({fallbackEx.GetType().FullName}), so the entire input was redacted.";
        }

        if (result != null && !TryMaskWithBuiltInPatterns(result, out result))
        {
            fallbackOutcome = "A built-in pattern also failed on the legacy masker output, so the entire input was redacted.";
        }

        if (result == null)
        {
            _telemetry?.ProcessFullyRedactedInput();
            result = FailedMaskingRedaction;
        }

        if (report)
        {
            string patterns = failingPatterns.Count > 0
                ? string.Join(", ", failingPatterns)
                : "none (no single regex pattern reproduced the failure)";

            // WARNING: Do not include the input, a pattern, or ex.Message here.
            failureReport =
                $"Secret masker failure: Microsoft.Security.Utilities.Core {SecretMasker.Version} threw " +
                $"{ex.GetType().FullName} while masking a {input?.Length ?? 0}-character input. " +
                $"{fallbackOutcome} Failing patterns: {patterns}. Stack trace: {ex.StackTrace}";
        }

        return result;
    }

    /// <summary>
    /// Redacts every built-in pattern match in <paramref name="text"/>.
    /// Returns false if any built-in pattern throws or yields an out-of-range
    /// match, in which case the text cannot be proven safe to emit.
    /// </summary>
    private bool TryMaskWithBuiltInPatterns(string text, out string masked)
    {
        masked = null;
        if (string.IsNullOrEmpty(text))
        {
            masked = text;
            return true;
        }

        int minimumSecretLength = _secretMasker.MinimumSecretLength;
        var ranges = new List<(int Start, int End)>();
        foreach (RegexPattern pattern in _builtInPatterns)
        {
            try
            {
                foreach (Detection detection in pattern.GetDetections(text, generateCrossCompanyCorrelatingIds: false))
                {
                    if (detection.Start < 0 || detection.Length < 0 || detection.Start + detection.Length > text.Length)
                    {
                        return false;
                    }

                    if (detection.Length >= minimumSecretLength && detection.Length > 0)
                    {
                        ranges.Add((detection.Start, detection.Start + detection.Length));
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return false;
            }
        }

        if (ranges.Count == 0)
        {
            masked = text;
            return true;
        }

        ranges.Sort((x, y) => x.Start.CompareTo(y.Start));
        var builder = new System.Text.StringBuilder(text.Length);
        int position = 0;
        int index = 0;
        while (index < ranges.Count)
        {
            int start = ranges[index].Start;
            int end = ranges[index].End;
            while (++index < ranges.Count && ranges[index].Start <= end)
            {
                end = Math.Max(end, ranges[index].End);
            }

            builder.Append(text, position, start - position);
            builder.Append(FailedMaskingRedaction);
            position = end;
        }

        builder.Append(text, position, text.Length - position);
        masked = builder.ToString();
        return true;
    }

    private List<string> FindFailingPatterns(string input)
    {
        (RegexPattern Pattern, string Description)[] patterns;
        lock (_patternsLock)
        {
            patterns = _patterns.ToArray();
        }

        var failing = new List<string>();
        foreach (var (pattern, description) in patterns)
        {
            try
            {
                foreach (Detection _ in pattern.GetDetections(input, generateCrossCompanyCorrelatingIds: false))
                {
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failing.Add(description);
            }
        }

        return failing;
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

        string failingPatterns = string.Join(",", _failingPatterns.Keys.OrderBy(x => x, StringComparer.Ordinal));
        telemetry?.Publish(publishAction, _secretMasker.ElapsedMaskingTime, maxCorrelatingIdsPerEvent, failingPatterns);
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
        private long _maskingFailures;
        private long _fullyRedactedInputs;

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

        public void ProcessMaskingFailure()
        {
            Interlocked.Increment(ref _maskingFailures);
        }

        public void ProcessFullyRedactedInput()
        {
            Interlocked.Increment(ref _fullyRedactedInputs);
        }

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

        public void Publish(PublishSecretMaskerTelemetryAction publishAction, TimeSpan elapsedMaskingTime, int maxCorrelatingIdsPerEvent, string failingPatterns)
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

                // The number of times Microsoft.Security.Utilities threw while
                // masking and the legacy masker was used instead.
                { "MaskingFailures", _maskingFailures.ToString(CultureInfo.InvariantCulture) },

                // The number of times masking failed and could not be
                // completed safely by the fallback, so the entire input was
                // redacted.
                { "FullyRedactedInputs", _fullyRedactedInputs.ToString(CultureInfo.InvariantCulture) },

                // Comma-separated descriptions (rule ID and name, or mask hint
                // index and origin) of patterns that threw. Never pattern text.
                { "FailingPatterns", failingPatterns },
            };

            publishAction("SecretMasker", overallData);
        }
    }

    // The OSS SecretMasker respects MinimumSecretLength immediately without
    // requiring an extra API call, but the fallback masker does not.
    void IRawSecretMasker.RemoveShortSecretsFromDictionary()
    {
        _fallbackMasker.RemoveShortSecretsFromDictionary();
    }
}