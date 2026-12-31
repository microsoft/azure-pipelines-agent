// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Agent.Sdk;
using Agent.Sdk.Knob;
using Microsoft.TeamFoundation.DistributedTask.WebApi;

namespace Agent.Plugins.PipelineArtifact
{
    public static class PipelineArtifactPathHelper
    {
        // This collection of invalid characters is based on the characters that are illegal in Windows/NTFS filenames.
        // Also prevent files (pipeline artifact names) from containing "/" or "\" due to the added complexity this introduces for file pattern matching on download.
        private static readonly char[] ForbiddenArtifactNameChars =
                    new char[] {
                        (char) 0, (char) 1, (char) 2, (char) 3, (char) 4, (char) 5, (char) 6,
                        (char) 7, (char) 8, (char) 9, (char) 10, (char) 11, (char) 12, (char) 13,
                        (char) 14, (char) 15, (char) 16, (char) 17, (char) 18, (char) 19, (char) 20,
                        (char) 21, (char) 22, (char) 23, (char) 24, (char) 25, (char) 26, (char) 27,
                        (char) 28, (char) 29, (char) 30, (char) 31,
                        '"', ':', '<', '>', '|', '*', '?', '/', '\\' };
        private static readonly HashSet<Char> ForbiddenArtifactNameCharsSet = new HashSet<Char>(ForbiddenArtifactNameChars);

        public static bool IsValidArtifactName(string artifactName, bool useStrictValidation = false)
        {
            if (useStrictValidation && IsEmptyOrDotsAndSpaces(artifactName))
            {
                return false;
            }

            return !artifactName.Any(c => ForbiddenArtifactNameCharsSet.Contains(c));
        }

        internal static bool IsEmptyOrDotsAndSpaces(string artifactName) =>
            string.IsNullOrEmpty(artifactName) || artifactName.Trim('.', ' ').Length == 0;

        internal static string GetInvalidCharacters(string artifactName) =>
            artifactName == null ? string.Empty : new string(
                (IsEmptyOrDotsAndSpaces(artifactName) ? artifactName : artifactName.Where(ForbiddenArtifactNameCharsSet.Contains))
                .Distinct().ToArray());
    }

    internal sealed class ArtifactNameValidator
    {
        private readonly AgentTaskPluginExecutionContext context;
        private readonly string taskName;
        private bool telemetrySent;

        internal ArtifactNameValidator(AgentTaskPluginExecutionContext context, string taskName)
        {
            this.context = context;
            this.taskName = taskName;
            Enforce = AgentKnobs.EnableArtifactNameValidation.GetValue(context).AsBoolean();
        }

        internal bool Enforce { get; }

        internal bool IsValid(string artifactName, bool hasLegacyValidation = false)
        {
            try
            {
                if (!StrictCheck(artifactName))
                {
                    // Report at most one invalid name per task run to keep telemetry volume bounded.
                    if (!telemetrySent)
                    {
                        telemetrySent = true;
                        PublishInvalidNameTelemetry(artifactName);
                    }

                    if (Enforce)
                    {
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"Strict artifact name validation failed ({ex.GetType().Name}); using legacy validation.");
            }

            return !hasLegacyValidation || PipelineArtifactPathHelper.IsValidArtifactName(artifactName);
        }

        // Overridable in tests to simulate a failure inside the strict check.
        internal Func<string, bool> StrictCheck { get; set; } =
            name => PipelineArtifactPathHelper.IsValidArtifactName(name, useStrictValidation: true);

        private void PublishInvalidNameTelemetry(string artifactName)
        {
            try
            {
                context.PublishTelemetry(PipelineArtifactConstants.AzurePipelinesAgent, "ArtifactNameValidation", new Dictionary<string, string>
                {
                    ["TaskName"] = taskName,
                    ["InvalidCharacters"] = PipelineArtifactPathHelper.GetInvalidCharacters(artifactName),
                    ["JobId"] = context.Variables.GetValueOrDefault(WellKnownDistributedTaskVariables.JobId)?.Value ?? string.Empty,
                    ["PlanId"] = context.Variables.GetValueOrDefault(WellKnownDistributedTaskVariables.PlanId)?.Value ?? string.Empty
                });
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"Could not publish artifact name validation telemetry ({ex.GetType().Name}).");
            }
        }
    }
}