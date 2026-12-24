// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Text;
using Agent.Sdk.Knob;
using Microsoft.TeamFoundation.DistributedTask.WebApi;
using Microsoft.VisualStudio.Services.Agent.Util;
using Microsoft.VisualStudio.Services.Agent.Worker.Telemetry;
using Microsoft.VisualStudio.Services.Common;
using Newtonsoft.Json;

namespace Microsoft.VisualStudio.Services.Agent.Worker.Handlers
{
    public static class ProcessHandlerHelper
    {
        private const char _escapingSymbol = '^';
        private const string _envPrefix = "%";
        private const string _envPostfix = "%";

        // Defined for cmd.exe outside the task environment; values aren't checked, but they still pair '%' signs.
        private static readonly HashSet<string> _cmdBuiltInVariables = new(StringComparer.OrdinalIgnoreCase)
        {
            "CD", "DATE", "TIME", "RANDOM", "ERRORLEVEL", "CMDEXTVERSION", "CMDCMDLINE", "HIGHESTNUMANODENUMBER", "__CD__", "__APPDIR__",
            "PROMPT", "COMSPEC", "PATHEXT", "TF_BUILD"
        };

        public static bool IsProxyEnvironmentVariable(string key)
        {
            // Persisting an inherited proxy value into Agent.Worker can leak a stale proxy to later processes.
            return string.Equals(key, "HTTP_PROXY", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "HTTPS_PROXY", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "NO_PROXY", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "ALL_PROXY", StringComparison.OrdinalIgnoreCase);
        }

        public static (string, CmdTelemetry) ExpandCmdEnv(string inputArgs, Dictionary<string, string> environment, bool expandEnvVarSubstitution = false, string workingDirectory = null)
        {
            ArgUtil.NotNull(inputArgs, nameof(inputArgs));
            ArgUtil.NotNull(environment, nameof(environment));

            string result = inputArgs;
            int startIndex = 0;
            var telemetry = new CmdTelemetry();
            string cmdDriveVariable = expandEnvVarSubstitution ? GetCmdDriveVariable(workingDirectory) : null;

            while (true)
            {
                int prefixIndex = result.IndexOf(_envPrefix, startIndex);
                if (prefixIndex < 0)
                {
                    break;
                }

                telemetry.FoundPrefixes++;

                if (prefixIndex > 0 && result[prefixIndex - 1] == _escapingSymbol)
                {
                    telemetry.EscapingSymbolBeforeVar++;
                }

                int envStartIndex = prefixIndex + _envPrefix.Length;
                int envEndIndex = FindEnclosingIndex(result, prefixIndex);
                if (envEndIndex == 0)
                {
                    telemetry.NotClosedEnvSyntaxPosition = prefixIndex;
                    break;
                }

                string envName = result[envStartIndex..envEndIndex];
                if (envName.StartsWith(_escapingSymbol))
                {
                    telemetry.VariablesStartsFromES++;
                }

                var head = result[..prefixIndex];
                if (envName.Contains(_escapingSymbol, StringComparison.Ordinal))
                {
                    telemetry.VariablesWithESInside++;
                }

                // Since Windows have case-insensetive environment, and Process handler is windows-specific, we should allign this behavior.
                var windowsEnvironment = new Dictionary<string, string>(environment, StringComparer.OrdinalIgnoreCase);

                int colonIndex = envName.IndexOf(':');
                if (expandEnvVarSubstitution && colonIndex >= 0 && colonIndex < envName.Length - 1)
                {
                    if (TryExpandEnvVarSubstitution(result, envStartIndex, envStartIndex + colonIndex, windowsEnvironment, cmdDriveVariable, out string substitutedValue, out int substitutionEndIndex))
                    {
                        result = head + substitutedValue + result[(substitutionEndIndex + _envPostfix.Length)..];
                        startIndex = prefixIndex + substitutedValue.Length;
                        telemetry.VariablesExpanded++;
                        telemetry.EnvVarSubstitutionsExpanded++;
                    }
                    else
                    {
                        startIndex = prefixIndex + 1;
                    }

                    continue;
                }

                if (expandEnvVarSubstitution && string.IsNullOrEmpty(windowsEnvironment.GetValueOrDefault(envName)) && IsKnownToCmd(envName, windowsEnvironment, cmdDriveVariable))
                {
                    result = head + result[(envEndIndex + _envPostfix.Length)..];
                    startIndex = prefixIndex;
                    continue;
                }

                // In case we don't have such variable, we just leave it as is
                if (!windowsEnvironment.TryGetValue(envName, out string envValue) || string.IsNullOrEmpty(envValue))
                {
                    telemetry.NotExistingEnv++;
                    startIndex = prefixIndex + 1;
                    continue;
                }

                var tail = result[(envEndIndex + _envPostfix.Length)..];

                result = head + envValue + tail;
                startIndex = prefixIndex + envValue.Length;

                telemetry.VariablesExpanded++;

                continue;
            }

            return (result, telemetry);
        }

        // Mirrors cmd.exe %NAME:~start,length% and %NAME:[*]search=replace%; false where cmd.exe keeps the text.
        private static bool TryExpandEnvVarSubstitution(string input, int nameIndex, int colonIndex, Dictionary<string, string> environment, string cmdDriveVariable, out string value, out int endIndex)
        {
            value = null;
            endIndex = -1;

            string name = input[nameIndex..colonIndex];
            if (!environment.TryGetValue(name, out string envValue) || string.IsNullOrEmpty(envValue))
            {
                if (!IsKnownToCmd(name, environment, cmdDriveVariable))
                {
                    return false;
                }

                envValue = string.Empty;
            }

            int index = colonIndex + 1;
            if (input[index] == '~')
            {
                index++;
                int start = ParseCmdNumber(input, ref index);
                int? length = null;
                if (index < input.Length && input[index] == ',')
                {
                    index++;
                    length = ParseCmdNumber(input, ref index);
                }

                if (index >= input.Length || input[index] != '%')
                {
                    return false;
                }

                long valueLength = envValue.Length;
                long begin = start < 0 ? Math.Max(0, valueLength + start) : Math.Min(start, valueLength);
                long end = !length.HasValue ? valueLength : length < 0 ? valueLength + length.Value : begin + length.Value;
                end = Math.Clamp(end, begin, valueLength);

                value = envValue[(int)begin..(int)end];
                endIndex = index;
                return true;
            }

            bool replaceFromStart = input[index] == '*';
            if (replaceFromStart)
            {
                index++;
            }

            int equalsIndex = input.IndexOf('=', index);
            int closeIndex = equalsIndex > index ? input.IndexOf('%', equalsIndex + 1) : -1;
            if (closeIndex < 0)
            {
                return false;
            }

            value = ReplaceIgnoringAsciiCase(envValue, input[index..equalsIndex], input[(equalsIndex + 1)..closeIndex], replaceFromStart);
            endIndex = closeIndex;
            return true;
        }

        private static bool IsKnownToCmd(string name, Dictionary<string, string> environment, string cmdDriveVariable)
        {
            return _cmdBuiltInVariables.Contains(name)
                || string.Equals(name, cmdDriveVariable, StringComparison.OrdinalIgnoreCase)
                || (name.Length > 0 && !environment.ContainsKey(name) && !string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable(name)));
        }

        // cmd.exe defines "=X:" for the drive it starts on; for a UNC folder it starts in the Windows folder.
        private static string GetCmdDriveVariable(string workingDirectory)
        {
            string path = workingDirectory?.StartsWith(@"\\", StringComparison.Ordinal) == true
                ? System.Environment.GetEnvironmentVariable("SystemRoot")
                : workingDirectory;

            return path?.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' ? $"={path[0]}:" : null;
        }

        // Same as wcstol with base 0, which cmd.exe uses.
        private static int ParseCmdNumber(string input, ref int index)
        {
            int i = index;
            while (i < input.Length && char.IsWhiteSpace(input[i]))
            {
                i++;
            }

            bool isNegative = i < input.Length && input[i] == '-';
            if (i < input.Length && (input[i] == '+' || input[i] == '-'))
            {
                i++;
            }

            int numberBase = 10;
            if (i + 2 < input.Length && input[i] == '0' && (input[i + 1] | 0x20) == 'x' && char.IsAsciiHexDigit(input[i + 2]))
            {
                numberBase = 16;
                i += 2;
            }
            else if (i < input.Length && input[i] == '0')
            {
                numberBase = 8;
            }

            int digitsStart = i;
            long magnitude = 0;
            while (i < input.Length)
            {
                int digit = char.IsAsciiDigit(input[i]) ? input[i] - '0'
                    : char.IsAsciiHexDigit(input[i]) ? (input[i] | 0x20) - 'a' + 10
                    : numberBase;
                if (digit >= numberBase)
                {
                    break;
                }

                magnitude = Math.Min(magnitude * numberBase + digit, 1L << 32);
                i++;
            }

            if (i == digitsStart)
            {
                return 0;
            }

            index = i;
            return (int)Math.Clamp(isNegative ? -magnitude : magnitude, int.MinValue, int.MaxValue);
        }

        private static string ReplaceIgnoringAsciiCase(string value, string search, string replacement, bool replaceFromStart)
        {
            var result = new StringBuilder();
            int i = 0;
            while (i < value.Length)
            {
                if (IsMatchIgnoringAsciiCase(value, i, search))
                {
                    if (replaceFromStart)
                    {
                        return replacement + value[(i + search.Length)..];
                    }

                    result.Append(replacement);
                    i += search.Length;
                }
                else
                {
                    result.Append(value[i]);
                    i++;
                }
            }

            return result.ToString();
        }

        private static bool IsMatchIgnoringAsciiCase(string value, int index, string search)
        {
            if (index + search.Length > value.Length)
            {
                return false;
            }

            for (int i = 0; i < search.Length; i++)
            {
                char a = value[index + i];
                char b = search[i];
                if (a != b && !(char.IsAsciiLetter(a) && char.IsAsciiLetter(b) && (a | 0x20) == (b | 0x20)))
                {
                    return false;
                }
            }

            return true;
        }

        private static int FindEnclosingIndex(string input, int targetIndex)
        {
            for (int i = 0; i < input.Length; i++)
            {
                if (input[i] == '%' && i > targetIndex)
                {
                    return i;
                }
            }

            return 0;
        }

        public static (bool, Dictionary<string, object>) ValidateInputArguments(
            string inputArgs,
            Dictionary<string, string> environment,
            IExecutionContext context,
            string workingDirectory = null)
        {
            var enableValidation = AgentKnobs.ProcessHandlerSecureArguments.GetValue(context).AsBoolean();
            context.Debug($"Enable args validation: '{enableValidation}'");
            var enableAudit = AgentKnobs.ProcessHandlerSecureArgumentsAudit.GetValue(context).AsBoolean();
            context.Debug($"Enable args validation audit: '{enableAudit}'");
            var enableTelemetry = AgentKnobs.ProcessHandlerTelemetry.GetValue(context).AsBoolean();
            context.Debug($"Enable telemetry: '{enableTelemetry}'");

            if (enableValidation || enableAudit || enableTelemetry)
            {
                context.Debug("Starting args env expansion");
                var (expandedArgs, envExpandTelemetry) = ExpandCmdEnv(inputArgs, environment);
                context.Debug($"Expanded args={expandedArgs}");

                context.Debug("Starting args sanitization");
                var (sanitizedArgs, sanitizeTelemetry) = CmdArgsSanitizer.SanitizeArguments(expandedArgs);

                Dictionary<string, object> telemetry = null;
                if (sanitizedArgs != inputArgs)
                {
                    if (enableTelemetry)
                    {
                        telemetry = envExpandTelemetry.ToDictionary();
                        if (sanitizeTelemetry != null)
                        {
                            telemetry.AddRange(sanitizeTelemetry.ToDictionary());
                        }
                    }
                    if (sanitizedArgs != expandedArgs)
                    {
                        if (enableAudit && !enableValidation)
                        {
                            AddAuditIssue(context);
                        }
                        if (enableValidation)
                        {
                            return (false, telemetry);
                        }

                        return (true, telemetry);
                    }
                }

                bool isValid = ValidateCmdEnvVarSubstitution(inputArgs, environment, workingDirectory, enableTelemetry, context);
                if (!isValid && enableAudit && !enableValidation)
                {
                    AddAuditIssue(context);
                }

                return (isValid || !enableValidation, null);
            }
            else
            {
                context.Debug("Args sanitization skipped.");
                return (true, null);
            }
        }

        public static (bool, Dictionary<string, object>) ValidateInputArgumentsV2(
            IExecutionContext context,
            string inputArgs,
            Dictionary<string, string> environment,
            bool canIncludeTelemetry,
            string workingDirectory = null)
        {
            context.Debug("Starting args env expansion");
            var (expandedArgs, envExpandTelemetry) = ExpandCmdEnv(inputArgs, environment);
            context.Debug($"Expanded args={expandedArgs}");

            context.Debug("Starting args sanitization");
            var (sanitizedArgs, sanitizationTelemetry) = CmdArgsSanitizer.SanitizeArguments(expandedArgs);

            if (sanitizedArgs != inputArgs)
            {
                Dictionary<string, object> telemetry = null;
                if (canIncludeTelemetry)
                {
                    telemetry = envExpandTelemetry.ToDictionary();
                    if (sanitizationTelemetry != null)
                    {
                        telemetry.AddRange(sanitizationTelemetry.ToDictionary());
                    }
                }
                if (sanitizedArgs != expandedArgs)
                {
                    return (false, telemetry);
                }
            }

            return (ValidateCmdEnvVarSubstitution(inputArgs, environment, workingDirectory, canIncludeTelemetry, context), null);
        }

        private static bool ValidateCmdEnvVarSubstitution(
            string inputArgs,
            Dictionary<string, string> environment,
            string workingDirectory,
            bool publishTelemetry,
            IExecutionContext context)
        {
            try
            {
                var validate = AgentKnobs.ValidateCmdEnvVarSubstitution.GetValue(context).AsBoolean();
                context.Debug($"Validate cmd env var substitution: '{validate}'");

                var (expandedArgs, envExpandTelemetry) = ExpandCmdEnv(inputArgs, environment, expandEnvVarSubstitution: true, workingDirectory);
                var (sanitizedArgs, sanitizationTelemetry) = CmdArgsSanitizer.SanitizeArguments(expandedArgs);
                bool isValid = sanitizedArgs == expandedArgs;
                context.Debug($"Env var substitution check: valid='{isValid}', substitutions='{envExpandTelemetry.EnvVarSubstitutionsExpanded}'");

                if (publishTelemetry && !isValid)
                {
                    PublishEnvVarSubstitutionTelemetry(context, () => new Dictionary<string, object>
                    {
                        ["envVarSubstitutionsExpanded"] = envExpandTelemetry.EnvVarSubstitutionsExpanded,
                        ["argsValidationEnabled"] = AgentKnobs.ProcessHandlerSecureArguments.GetValue(context).AsBoolean(),
                        ["invalidSymbols"] = sanitizationTelemetry?.RemovedSymbols,
                        ["invalidSymbolsCount"] = sanitizationTelemetry?.RemovedSymbolsCount ?? 0,
                        ["PlanId"] = context.Variables?.System_PlanId,
                        ["JobId"] = context.Variables?.System_JobId
                    });
                }

                return isValid || !validate;
            }
            catch (Exception ex)
            {
                context.Debug($"Env var substitution check failed: {ex.Message}");
                if (publishTelemetry)
                {
                    PublishEnvVarSubstitutionTelemetry(context, () => new Dictionary<string, object>
                    {
                        ["envVarSubstitutionError"] = ex.Message,
                        ["envVarSubstitutionErrorStackTrace"] = ex.StackTrace,
                        ["PlanId"] = context.Variables?.System_PlanId,
                        ["JobId"] = context.Variables?.System_JobId
                    });
                }

                return true;
            }
        }

        private static void PublishEnvVarSubstitutionTelemetry(IExecutionContext context, Func<Dictionary<string, object>> getTelemetry)
        {
            try
            {
                var command = new Command("telemetry", "publish")
                {
                    Data = JsonConvert.SerializeObject(getTelemetry(), Formatting.None)
                };
                command.Properties.Add("area", "PipelinesTasks");
                command.Properties.Add("feature", "ProcessHandler");

                var publishTelemetryCommand = new TelemetryCommandExtension();
                publishTelemetryCommand.Initialize(context.GetHostContext());
                publishTelemetryCommand.ProcessCommand(context, command);
            }
            catch (Exception ex)
            {
                context.Debug($"Unable to publish env var substitution telemetry: {ex.Message}");
            }
        }

        private static void AddAuditIssue(IExecutionContext context)
        {
            var issue = new Issue
            {
                Type = IssueType.Warning,
                Message = StringUtil.Loc("ProcessHandlerInvalidScriptArgs"),
            };
            issue.Data.Add("auditAction", "1"); // ShellTasksValidation = 1
            context.AddIssue(issue);
        }
    }

    public class CmdTelemetry
    {
        public int FoundPrefixes { get; set; } = 0;
        public int VariablesExpanded { get; set; } = 0;
        public int EscapingSymbolBeforeVar { get; set; } = 0;
        public int VariablesStartsFromES { get; set; } = 0;
        public int VariablesWithESInside { get; set; } = 0;
        public int QuotesNotEnclosed { get; set; } = 0;
        public int NotClosedEnvSyntaxPosition { get; set; } = 0;
        public int NotExistingEnv { get; set; } = 0;
        public int EnvVarSubstitutionsExpanded { get; set; } = 0;

        public Dictionary<string, object> ToDictionary()
        {
            return new Dictionary<string, object>
            {
                ["foundPrefixes"] = FoundPrefixes,
                ["variablesExpanded"] = VariablesExpanded,
                ["escapedVariables"] = EscapingSymbolBeforeVar,
                ["variablesStartsFromES"] = VariablesStartsFromES,
                ["bariablesWithESInside"] = VariablesWithESInside,
                ["quotesNotEnclosed"] = QuotesNotEnclosed,
                ["notClosedBraceSyntaxPosition"] = NotClosedEnvSyntaxPosition,
                ["notExistingEnv"] = NotExistingEnv
            };
        }
    };
}
