// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;

using Microsoft.Security.Utilities;

namespace Agent.Sdk.SecretMasking;

public sealed class OssSecretMasker : IRawSecretMasker
{
    /// <summary>
    /// Returned in place of the entire input when masking throws, because the
    /// input cannot be proven free of secrets.
    /// </summary>
    internal const string FailedMaskingRedaction = "***";

    /// <summary>
    /// Re-running every pattern to find the failing one is expensive, so only
    /// the first few failures are probed. Later failures are still counted.
    /// </summary>
    internal const int MaxFailureProbes = 5;

    private const int MaxFailureTelemetryEntries = 10;

    private SecretMasker _secretMasker;
    private Telemetry _telemetry;

    // Patterns paired with a label that is safe to send in telemetry. Labels
    // never contain pattern text, which may itself embed a secret. Runtime
    // patterns (mask hints etc.) are not public, unlike built-in rules.
    private readonly List<(RegexPattern Pattern, string Label, bool IsRuntime)> _patterns = new();
    private readonly object _patternsLock = new();
    private readonly Dictionary<string, int> _regexCountByOrigin = new(StringComparer.Ordinal);

    // Failure data is collected regardless of telemetry opt-in and written
    // during read operations, hence interlocked/concurrent state.
    private readonly ConcurrentDictionary<string, byte> _failingPatterns = new();
    private readonly ConcurrentDictionary<string, byte> _exceptionTypes = new();
    private long _maskingFailures;
    private int _failureProbes;

    // Extra details collected only when failure diagnostics are enabled.
    private const int MaxStackFrames = 5;
    private volatile bool _failureDiagnostics;
    private readonly ConcurrentDictionary<string, byte> _stackFrames = new();
    private readonly ConcurrentDictionary<string, byte> _failingInputLengths = new();
    private readonly ConcurrentDictionary<string, byte> _failingPatternShapes = new();

    public OssSecretMasker(IEnumerable<RegexPattern> patterns = null)
    {
        _secretMasker = new SecretMasker(patterns,
                                         generateCorrelatingIds: true,
                                         defaultRegexRedactionToken: "***");

        foreach (RegexPattern pattern in patterns ?? Array.Empty<RegexPattern>())
        {
            _patterns.Add((pattern, $"{pattern.Id}.{pattern.Name}", false));
        }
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

        AddRegexPattern(regexPattern, origin);
    }

    internal void AddRegexPattern(RegexPattern regexPattern, string origin)
    {
        _secretMasker.AddRegex(regexPattern);

        // Label is '<origin>#<N>' where N is the 1-based position among regexes
        // added with the same origin, e.g. 'Worker_AddingMaskHint#2' is the
        // second regex-type mask hint in the job message.
        string key = string.IsNullOrEmpty(origin) ? "MaskHint" : origin;
        lock (_patternsLock)
        {
            _regexCountByOrigin.TryGetValue(key, out int count);
            _regexCountByOrigin[key] = ++count;
            _patterns.Add((regexPattern, $"{key}#{count}", true));
        }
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
            // The masker could not run to completion, so nothing in the input
            // can be emitted safely.
            RecordMaskingFailure(ex, input);
            return FailedMaskingRedaction;
        }
        finally
        {
            _secretMasker.SyncObject.ExitReadLock();
        }
    }

    private void RecordMaskingFailure(Exception ex, string input)
    {
        Interlocked.Increment(ref _maskingFailures);
        TryAddCapped(_exceptionTypes, ex.GetType().FullName);

        if (Interlocked.Increment(ref _failureProbes) > MaxFailureProbes)
        {
            return;
        }

        bool diagnostics = _failureDiagnostics;
        if (diagnostics)
        {
            TryAddCapped(_stackFrames, DescribeStackFrames(ex));
            TryAddCapped(_failingInputLengths, (input?.Length ?? 0).ToString(CultureInfo.InvariantCulture));
        }

        (RegexPattern Pattern, string Label, bool IsRuntime)[] patterns;
        lock (_patternsLock)
        {
            patterns = _patterns.ToArray();
        }

        foreach (var (pattern, label, isRuntime) in patterns)
        {
            try
            {
                using var probe = new SecretMasker(new[] { pattern }, generateCorrelatingIds: false);
                probe.MaskSecrets(input);
            }
            catch (Exception probeEx) when (probeEx is not OutOfMemoryException)
            {
                TryAddCapped(_failingPatterns, label);
                if (diagnostics && isRuntime)
                {
                    TryAddCapped(_failingPatternShapes, DescribePatternShape(pattern, label));
                }
            }
        }
    }

    /// <summary>
    /// Opts in to collecting extra, non-sensitive failure details (stack
    /// frames, input lengths, regex shape) for the failure event.
    /// </summary>
    public void EnableFailureDiagnostics()
    {
        _failureDiagnostics = true;
    }

    // Method names only; no exception message, which may echo input.
    private static string DescribeStackFrames(Exception ex)
    {
        var frames = new List<string>(MaxStackFrames);
        foreach (StackFrame frame in new StackTrace(ex, fNeedFileInfo: false).GetFrames())
        {
            MethodBase method = frame.GetMethod();
            if (method == null)
            {
                continue;
            }

            frames.Add($"{method.DeclaringType?.Name}.{method.Name}");
            if (frames.Count == MaxStackFrames)
            {
                break;
            }
        }

        return string.Join(">", frames);
    }

    // Describes a regex without revealing its text, which may embed a secret.
    private static string DescribePatternShape(RegexPattern pattern, string label)
    {
        string options = pattern.RegexOptions.ToString().Replace(", ", "+", StringComparison.Ordinal);
        return $"{label}[len={pattern.Pattern.Length} opts={options} features={DescribeRegexFeatures(pattern.Pattern)}]";
    }

    /// <summary>
    /// Best-effort detection of regex constructs known to stress the .NET
    /// regex engine. Returns '+'-joined feature names or 'none'.
    /// </summary>
    internal static string DescribeRegexFeatures(string pattern)
    {
        var features = new List<string>();
        if (pattern.Contains("(?<=", StringComparison.Ordinal) || pattern.Contains("(?<!", StringComparison.Ordinal))
        {
            features.Add("lookbehind");
        }

        if (pattern.Contains("(?=", StringComparison.Ordinal) || pattern.Contains("(?!", StringComparison.Ordinal))
        {
            features.Add("lookahead");
        }

        if (Regex.IsMatch(pattern, @"\\[1-9]|\\k<"))
        {
            features.Add("backreference");
        }

        if (Regex.IsMatch(pattern, @"(?<!\\)\)[*+?{]"))
        {
            features.Add("quantifiedgroup");
        }

        if (Regex.IsMatch(pattern, @"(?<!\\)\|"))
        {
            features.Add("alternation");
        }

        return features.Count == 0 ? "none" : string.Join("+", features);
    }

    private static void TryAddCapped(ConcurrentDictionary<string, byte> set, string value)
    {
        if (set.Count < MaxFailureTelemetryEntries)
        {
            set.TryAdd(value, 0);
        }
    }

    /// <summary>
    /// Publishes a single 'SecretMaskerFailure' event summarizing every
    /// masking failure since the last call, then resets. Does nothing if no
    /// failures occurred. Unlike <see cref="StopAndPublishTelemetry"/>, this
    /// does not require telemetry to have been started.
    /// </summary>
    public void PublishMaskingFailureTelemetry(PublishSecretMaskerTelemetryAction publishAction)
    {
        long failures = Interlocked.Exchange(ref _maskingFailures, 0);
        if (failures == 0)
        {
            return;
        }

        Interlocked.Exchange(ref _failureProbes, 0);
        var data = new Dictionary<string, string>
        {
            { "Version", SecretMasker.Version.ToString() },
            { "MaskingFailures", failures.ToString(CultureInfo.InvariantCulture) },

            // Labels of patterns that threw when re-run individually: built-in
            // rules as 'Id.Name', regexes as '<origin>#<N>'. Never pattern
            // text or input.
            { "FailingPatterns", DrainSorted(_failingPatterns) },
            { "ExceptionTypes", DrainSorted(_exceptionTypes) },
        };

        // Present only when failure diagnostics are enabled.
        AddIfAny(data, "StackFrames", _stackFrames);
        AddIfAny(data, "FailingInputLengths", _failingInputLengths);
        AddIfAny(data, "FailingPatternShapes", _failingPatternShapes);

        publishAction("SecretMaskerFailure", data);
    }

    private static void AddIfAny(Dictionary<string, string> data, string key, ConcurrentDictionary<string, byte> set)
    {
        if (!set.IsEmpty)
        {
            data[key] = DrainSorted(set);
        }
    }

    private static string DrainSorted(ConcurrentDictionary<string, byte> set)
    {
        var values = new List<string>(set.Keys);
        set.Clear();
        values.Sort(StringComparer.Ordinal);
        return string.Join(",", values);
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