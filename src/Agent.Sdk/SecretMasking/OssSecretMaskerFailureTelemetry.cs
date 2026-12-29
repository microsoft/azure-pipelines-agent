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

/// <summary>
/// Telemetry for <see cref="OssSecretMasker"/> failures only. Nothing here
/// runs while masking succeeds: the only normal-path work is registering a
/// label for each regex at setup time. When masking throws, this identifies
/// the failing pattern(s) and summarizes failures in one
/// 'SecretMaskerFailure' event per job.
/// </summary>
/// <remarks>
/// Always collected (cheap, no matching): failure count and exception types.
///
/// Collected only when <see cref="DiagnosticsEnabled"/> is set, which the agent
/// does when the 'SendSecretMaskerFailureDiagnostics' feature flag is on:
/// re-running each pattern to identify the failing one(s), stack frames,
/// input lengths and regex shape.
///
/// Nothing collected here may contain input text, regex text, or exception
/// messages: input may contain secrets, mask-hint regexes may embed escaped
/// secrets, and exception messages may echo either.
/// </remarks>
internal sealed class OssSecretMaskerFailureTelemetry
{
    public const string EventName = "SecretMaskerFailure";

    /// <summary>
    /// Re-running every pattern to find the failing one is expensive, so only
    /// the first few failures per job are probed. Later ones are still counted.
    /// </summary>
    public const int MaxFailureProbes = 5;

    private const int MaxEntriesPerField = 10;
    private const int MaxStackFrames = 5;

    // Patterns paired with a label that is safe to send. Built-in rules are
    // public; runtime regexes (mask hints etc.) are not.
    private readonly List<(RegexPattern Pattern, string Label, bool IsRuntime)> _patterns = new();
    private readonly Dictionary<string, int> _regexCountByOrigin = new(StringComparer.Ordinal);
    private readonly object _patternsLock = new();

    // Written while masking (under the masker's read lock, possibly from many
    // threads), hence interlocked/concurrent state.
    private readonly ConcurrentDictionary<string, byte> _failingPatterns = new();
    private readonly ConcurrentDictionary<string, byte> _exceptionTypes = new();
    private long _failures;
    private int _probes;

    // Feature-flagged diagnostics.
    private volatile bool _diagnosticsEnabled;
    private readonly ConcurrentDictionary<string, byte> _stackFrames = new();
    private readonly ConcurrentDictionary<string, byte> _inputLengths = new();
    private readonly ConcurrentDictionary<string, byte> _patternShapes = new();

    public void AddBuiltInPatterns(IEnumerable<RegexPattern> patterns)
    {
        lock (_patternsLock)
        {
            foreach (RegexPattern pattern in patterns ?? Array.Empty<RegexPattern>())
            {
                _patterns.Add((pattern, $"{pattern.Id}.{pattern.Name}", false));
            }
        }
    }

    /// <summary>
    /// Registers a runtime regex as '&lt;origin&gt;#&lt;N&gt;', where N is its
    /// 1-based position among regexes with that origin. For example,
    /// 'Worker_AddingMaskHint#2' is the second regex mask hint in the job message.
    /// </summary>
    public void AddRuntimePattern(RegexPattern pattern, string origin)
    {
        string key = string.IsNullOrEmpty(origin) ? "MaskHint" : origin;
        lock (_patternsLock)
        {
            _regexCountByOrigin.TryGetValue(key, out int count);
            _regexCountByOrigin[key] = ++count;
            _patterns.Add((pattern, $"{key}#{count}", true));
        }
    }

    /// <summary>
    /// Feature flag 'SendSecretMaskerFailureDiagnostics': identify failing
    /// patterns and collect extra details when masking throws.
    /// </summary>
    public bool DiagnosticsEnabled
    {
        get => _diagnosticsEnabled;
        set => _diagnosticsEnabled = value;
    }

    /// <summary>
    /// Records a masking failure. Never throws: it runs inside the masker's
    /// catch block, and a telemetry bug must not turn a redacted line back
    /// into a job failure.
    /// </summary>
    public void RecordFailure(Exception ex, string input)
    {
        try
        {
            Interlocked.Increment(ref _failures);
            TryAddCapped(_exceptionTypes, ex.GetType().FullName);

            // Everything below re-runs patterns or inspects the exception, so
            // it is behind the feature flag and limited to the first few failures.
            if (!_diagnosticsEnabled || Interlocked.Increment(ref _probes) > MaxFailureProbes)
            {
                return;
            }

            TryAddCapped(_stackFrames, DescribeStackFrames(ex));
            TryAddCapped(_inputLengths, (input?.Length ?? 0).ToString(CultureInfo.InvariantCulture));
            ProbePatterns(input);
        }
        catch (Exception telemetryEx) when (telemetryEx is not OutOfMemoryException)
        {
            // Best effort; the input has already been redacted by the caller.
        }
    }

    // Runs each pattern alone in a throwaway masker to see which one throws.
    // Uses the same settings as OssSecretMasker's real masker so code paths
    // such as correlating-ID generation for high-confidence matches also run.
    private void ProbePatterns(string input)
    {
        (RegexPattern Pattern, string Label, bool IsRuntime)[] patterns;
        lock (_patternsLock)
        {
            patterns = _patterns.ToArray();
        }

        foreach (var (pattern, label, isRuntime) in patterns)
        {
            try
            {
                using var probe = new SecretMasker(new[] { pattern },
                                                   generateCorrelatingIds: true,
                                                   defaultRegexRedactionToken: "***");
                probe.MaskSecrets(input);
            }
            catch (Exception probeEx) when (probeEx is not OutOfMemoryException)
            {
                TryAddCapped(_failingPatterns, label);
                if (isRuntime)
                {
                    TryAddCapped(_patternShapes, DescribePatternShape(pattern, label));
                }
            }
        }
    }

    /// <summary>
    /// Publishes one event summarizing failures since the last call, then
    /// resets. Does nothing if there were none.
    /// </summary>
    public void Publish(PublishSecretMaskerTelemetryAction publishAction)
    {
        long failures = Interlocked.Exchange(ref _failures, 0);
        if (failures == 0)
        {
            return;
        }

        int probes = Interlocked.Exchange(ref _probes, 0);
        var data = new Dictionary<string, string>
        {
            { "Version", SecretMasker.Version.ToString() },
            { "MaskingFailures", failures.ToString(CultureInfo.InvariantCulture) },
            { "ExceptionTypes", DrainSorted(_exceptionTypes) },
        };

        // Feature-flagged diagnostics: present only if failures were probed.
        if (probes > 0)
        {
            // Labels of patterns that threw when run alone: built-in rules as
            // 'Id.Name', runtime regexes as '<origin>#<N>'. Empty means no
            // single pattern reproduced the failure.
            data["FailingPatterns"] = DrainSorted(_failingPatterns);
        }

        AddIfAny(data, "StackFrames", _stackFrames);
        AddIfAny(data, "FailingInputLengths", _inputLengths);
        AddIfAny(data, "FailingPatternShapes", _patternShapes);

        publishAction(EventName, data);
    }

    // Method names only; never the exception message.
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

    // Describes a regex without its text, which may embed a secret.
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
        if (set.Count < MaxEntriesPerField)
        {
            set.TryAdd(value, 0);
        }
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
}
