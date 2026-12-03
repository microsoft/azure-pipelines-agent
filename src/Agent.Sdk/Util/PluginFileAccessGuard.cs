// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Agent.Sdk;
using Agent.Sdk.Knob;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Microsoft.VisualStudio.Services.Agent.Util
{
    /// <summary>
    /// Checks that a path used by a plugin task on a container step, after resolving links, is
    /// within the container's mounts. Call it right before each read or write.
    /// </summary>
    public static class PluginFileAccessGuard
    {
        private const int MaxLinkDepth = 64;
        private const FileAttributes Missing = (FileAttributes)(-1);
        private const string ProblemKey = "ContainerBoundaryProblem";
        private const string TelemetryArea = "AzurePipelinesAgent";
        private const string TelemetryFeature = "ContainerBoundaryAudit";

        private static readonly CheckState s_offState = new CheckState { Mode = CheckMode.Off };
        private static readonly ConditionalWeakTable<AgentTaskPluginExecutionContext, CheckState> s_checkStates = new ConditionalWeakTable<AgentTaskPluginExecutionContext, CheckState>();

        private static readonly ConditionalWeakTable<ContainerInfo, MountRoots> s_mountRoots = new ConditionalWeakTable<ContainerInfo, MountRoots>();

        private static readonly EnumerationOptions s_listOptions = new EnumerationOptions
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            MatchType = MatchType.Win32,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false
        };

        // Same as DirectoryInfo.EnumerateFiles with SearchOption.AllDirectories.
        private static readonly EnumerationOptions s_recurseOptions = new EnumerationOptions
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            MatchType = MatchType.Win32,
            RecurseSubdirectories = true,
            ReturnSpecialDirectories = false
        };

        public static string EnsureWithinMounts(ContainerInfo container, string path, bool write)
        {
            if (container == null || string.IsNullOrEmpty(path))
            {
                return path;
            }

            return ResolveAndCheck(GetMountRoots(container), path, write, out _);
        }

        public static bool IsUnderOrEqual(string root, string path)
        {
            string rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            return path.Equals(root, IOUtil.FilePathStringComparison) ||
                path.StartsWith(rootWithSeparator, IOUtil.FilePathStringComparison);
        }

        /// <summary>
        /// Checks a folder, which may not exist yet, and everything under it. Links are checked
        /// but not followed. Use before an external process or library uses the folder.
        /// </summary>
        public static void EnsureTreeWithinMounts(ContainerInfo container, string rootPath, bool write)
        {
            if (container == null || string.IsNullOrEmpty(rootPath))
            {
                return;
            }

            MountRoot[] roots = GetMountRoots(container);
            string resolvedRoot = ResolveAndCheck(roots, rootPath, write, out bool fullyResolved);
            if (Directory.Exists(resolvedRoot))
            {
                DescendAndCheckChildren(roots, resolvedRoot, fullyResolved, write, new HashSet<string>(StringComparer.FromComparison(IOUtil.FilePathStringComparison)));
            }
        }

        /// <summary>
        /// Lists files like Directory.EnumerateFiles. With a container, the folder is checked
        /// first, and each linked folder is checked before it's entered, so when enforced, files
        /// outside the mounts aren't listed.
        /// </summary>
        public static IEnumerable<string> EnumerateFiles(AgentTaskPluginExecutionContext context, string rootPath, string searchPattern, SearchOption searchOption)
        {
            return Enumerate(
                context,
                rootPath,
                searchPattern,
                searchOption,
                () => Directory.EnumerateFiles(rootPath, searchPattern, searchOption),
                () => rootPath,
                (ref FileSystemEntry entry) => entry.ToSpecifiedFullPath());
        }

        /// <summary>
        /// Same as EnumerateFiles, but returns FileInfo like DirectoryInfo.EnumerateFiles.
        /// </summary>
        public static IEnumerable<FileInfo> EnumerateFileInfos(AgentTaskPluginExecutionContext context, string rootPath, string searchPattern, SearchOption searchOption)
        {
            return Enumerate(
                context,
                rootPath,
                searchPattern,
                searchOption,
                () => new DirectoryInfo(rootPath).EnumerateFiles(searchPattern, searchOption),
                () => new DirectoryInfo(rootPath).FullName,
                (ref FileSystemEntry entry) => (FileInfo)entry.ToFileSystemInfo());
        }

        private static IEnumerable<T> Enumerate<T>(
            AgentTaskPluginExecutionContext context,
            string rootPath,
            string searchPattern,
            SearchOption searchOption,
            Func<IEnumerable<T>> enumerate,
            Func<string> enumerationRoot,
            FileSystemEnumerable<T>.FindTransform transform)
        {
            ContainerInfo container = context?.Container;
            CheckState state = GetCheckState(context);
            if (container == null || state.Mode == CheckMode.Off)
            {
                return enumerate();
            }

            bool listSubfolders = searchOption == SearchOption.AllDirectories;
            bool rootChecked = TryCheck(context, state, () =>
            {
                if (listSubfolders && !string.Equals(searchPattern, "*", StringComparison.Ordinal))
                {
                    throw new ArgumentException("Only '*' is supported when listing subfolders.", nameof(searchPattern));
                }

                ResolveAndCheck(GetMountRoots(container), rootPath, write: false, out _);
                return true;
            }, out _);

            if (!rootChecked || !listSubfolders)
            {
                return enumerate();
            }

            MountRoot[] roots = GetMountRoots(container);
            return new FileSystemEnumerable<T>(enumerationRoot(), transform, s_recurseOptions)
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory,
                ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        string link = entry.ToFullPath();
                        TryCheck(context, state, () => ResolveAndCheck(roots, link, write: false, out _), out _);
                    }

                    return true;
                }
            };
        }

        public static bool IsEnforced(AgentTaskPluginExecutionContext context)
        {
            return GetCheckState(context).Mode == CheckMode.Enforce;
        }

        public static bool IsChecking(AgentTaskPluginExecutionContext context)
        {
            return GetCheckState(context).Mode != CheckMode.Off;
        }

        /// <summary>
        /// Checks a path and returns the path to use: the checked path when the check is
        /// enforced, otherwise the path as given.
        /// </summary>
        public static string CheckPath(AgentTaskPluginExecutionContext context, string path, bool write)
        {
            CheckState state = GetCheckState(context);
            return state.Mode == CheckMode.Off ? path : CheckPathCore(context, state, path, write);
        }

        private static string CheckPathCore(AgentTaskPluginExecutionContext context, CheckState state, string path, bool write)
        {
            return Check(context, state, () => EnsureWithinMounts(context.Container, path, write), path);
        }

        /// <summary>
        /// Runs a check if EnforceContainerBoundary or ContainerBoundaryTelemetry is on. When
        /// enforced, returns the check's result and lets a failure fail the task. Otherwise
        /// returns <paramref name="unchanged"/> and never fails.
        /// </summary>
        public static T Check<T>(AgentTaskPluginExecutionContext context, Func<T> check, T unchanged)
        {
            return Check(context, GetCheckState(context), check, unchanged);
        }

        public static void Check(AgentTaskPluginExecutionContext context, Action check)
        {
            TryCheck(context, GetCheckState(context), () =>
            {
                check();
                return true;
            }, out _);
        }

        private static T Check<T>(AgentTaskPluginExecutionContext context, CheckState state, Func<T> check, T unchanged)
        {
            return TryCheck(context, state, check, out T result) && state.Mode == CheckMode.Enforce ? result : unchanged;
        }

        /// <summary>
        /// Runs a check and returns true if it ran and passed. When enforced, a failure is thrown.
        /// With only ContainerBoundaryTelemetry on, a failure returns false, and after the first
        /// failure in a task no more checks run. On container steps, the first failure is kept
        /// for the task's telemetry event.
        /// </summary>
        public static bool TryCheck<T>(AgentTaskPluginExecutionContext context, Func<T> check, out T result)
        {
            return TryCheck(context, GetCheckState(context), check, out result);
        }

        private static bool TryCheck<T>(AgentTaskPluginExecutionContext context, CheckState state, Func<T> check, out T result)
        {
            result = default;
            bool hasContainer = context?.Container != null;
            if (state.Mode == CheckMode.Off ||
                (state.Mode == CheckMode.Record && (!hasContainer || Volatile.Read(ref state.Problem) != null)))
            {
                return false;
            }

            if (hasContainer && !Volatile.Read(ref state.Ran))
            {
                Volatile.Write(ref state.Ran, true);
            }

            try
            {
                result = check();
                return true;
            }
            catch (Exception ex) when (hasContainer && state.Keep(ex) && state.Mode == CheckMode.Record)
            {
                return false;
            }
        }

        /// <summary>
        /// With ContainerBoundaryTelemetry on, sends one event for the task: the first failed
        /// check, or InsideMounts if the task completed and all its checks passed. Sends nothing
        /// if no check ran on a container step.
        /// </summary>
        public static void PublishTelemetry(AgentTaskPluginExecutionContext context, string task, bool taskCompleted)
        {
            try
            {
                if (context == null || !s_checkStates.TryGetValue(context, out CheckState state) || !state.Telemetry)
                {
                    return;
                }

                string mountCheck = Volatile.Read(ref state.Problem) ??
                    (taskCompleted && Volatile.Read(ref state.Ran) ? "InsideMounts" : null);
                if (mountCheck == null)
                {
                    return;
                }

                context.PublishTelemetry(TelemetryArea, TelemetryFeature, new Dictionary<string, string>
                {
                    { "Task", task ?? string.Empty },
                    { "MountCheck", mountCheck },
                    { "EnforceOn", (state.Mode == CheckMode.Enforce).ToString() },
                    { "PlanId", context.Variables?.GetValueOrDefault("system.planid")?.Value ?? string.Empty },
                    { "JobId", context.Variables?.GetValueOrDefault("system.jobid")?.Value ?? string.Empty }
                });
            }
            catch (Exception)
            {
            }
        }

        private enum CheckMode
        {
            Off,
            Record,
            Enforce
        }

        private sealed class CheckState
        {
            public CheckMode Mode;
            public bool Telemetry;
            public bool Ran;
            public string Problem;

            public bool Keep(Exception ex)
            {
                Interlocked.CompareExchange(ref Problem, ex.Data[ProblemKey] as string ?? "CheckError", null);
                return true;
            }
        }

        private static CheckState GetCheckState(AgentTaskPluginExecutionContext context)
        {
            if (context == null)
            {
                return s_offState;
            }

            return s_checkStates.GetValue(context, c =>
            {
                bool enforce = AgentKnobs.EnforceContainerBoundary.GetValue(c).AsBoolean();
                bool telemetry = AgentKnobs.ContainerBoundaryTelemetry.GetValue(c).AsBoolean();
                return new CheckState
                {
                    Mode = enforce ? CheckMode.Enforce : telemetry ? CheckMode.Record : CheckMode.Off,
                    Telemetry = telemetry
                };
            });
        }

        private static InvalidOperationException BoundaryException(string problem, string message, Exception innerException = null)
        {
            var ex = new InvalidOperationException(message, innerException);
            ex.Data[ProblemKey] = problem;
            return ex;
        }

        /// <summary>
        /// Fails if a read-only mount is inside the folder, so deleting what's in the folder
        /// can't delete files in that mount.
        /// </summary>
        public static void EnsureNoReadOnlyMountWithin(ContainerInfo container, string path)
        {
            if (container == null || string.IsNullOrEmpty(path))
            {
                return;
            }

            MountRoot[] roots = GetMountRoots(container);
            bool fullyResolved = true;
            string resolved = ResolveAllLinks(Path.GetFullPath(path), 0, roots, ref fullyResolved);
            foreach (MountRoot root in roots)
            {
                if (root.Mount.ReadOnly && IsUnderOrEqual(resolved, root.ResolvedPath))
                {
                    throw BoundaryException(
                        "ReadOnlyMount",
                        $"Path '{path}' resolves to '{resolved}', which contains '{root.ResolvedPath}', a read-only mount of the container.");
                }
            }
        }

        /// <summary>
        /// Resolves links in each part of the path, in order, the same way the OS does.
        /// Parts that don't exist yet are kept as-is.
        /// </summary>
        public static string ResolveAllLinks(string path)
        {
            bool fullyResolved = true;
            return ResolveAllLinks(path, 0, null, ref fullyResolved);
        }

        private sealed class MountRoot
        {
            public MountVolume Mount;
            public string SourcePath;
            public string ResolvedPath;
            public string ParentPath;
            public string ResolvedParentPath;
        }

        private sealed class MountRoots
        {
            public MountVolume[] Mounts;
            public string[] SourcePaths;
            public bool[] ReadOnly;
            public MountRoot[] Roots;

            public bool Matches(List<MountVolume> mounts)
            {
                if (mounts.Count != Mounts.Length)
                {
                    return false;
                }

                for (int i = 0; i < Mounts.Length; i++)
                {
                    if (!ReferenceEquals(mounts[i], Mounts[i]) ||
                        !string.Equals(mounts[i].SourceVolumePath, SourcePaths[i], StringComparison.Ordinal) ||
                        mounts[i].ReadOnly != ReadOnly[i])
                    {
                        return false;
                    }
                }

                return true;
            }
        }

        private static MountRoot[] GetMountRoots(ContainerInfo container)
        {
            List<MountVolume> mounts = container.MountVolumes;
            if (s_mountRoots.TryGetValue(container, out MountRoots cached) && cached.Matches(mounts))
            {
                return cached.Roots;
            }

            MountVolume[] snapshot = mounts.ToArray();
            var roots = new List<MountRoot>();
            var sourcePaths = new string[snapshot.Length];
            var readOnly = new bool[snapshot.Length];
            for (int i = 0; i < snapshot.Length; i++)
            {
                MountVolume mount = snapshot[i];
                sourcePaths[i] = mount.SourceVolumePath;
                readOnly[i] = mount.ReadOnly;
                if (string.IsNullOrEmpty(mount.SourceVolumePath) || !Path.IsPathRooted(mount.SourceVolumePath))
                {
                    continue;
                }

                string fullPath = Path.GetFullPath(mount.SourceVolumePath);
                string sourcePath = Path.TrimEndingDirectorySeparator(fullPath);
                string parentPath = Path.GetDirectoryName(sourcePath);
                roots.Add(new MountRoot
                {
                    Mount = mount,
                    SourcePath = sourcePath,
                    ResolvedPath = ResolveAllLinks(fullPath),
                    ParentPath = parentPath,
                    ResolvedParentPath = parentPath == null ? null : ResolveAllLinks(parentPath)
                });
            }

            var result = new MountRoots { Mounts = snapshot, SourcePaths = sourcePaths, ReadOnly = readOnly, Roots = roots.ToArray() };
            s_mountRoots.AddOrUpdate(container, result);
            return result.Roots;
        }

        private static string ResolveAndCheck(MountRoot[] roots, string path, bool write, out bool fullyResolved)
        {
            fullyResolved = true;
            string resolved = ResolveAllLinks(Path.GetFullPath(path), 0, roots, ref fullyResolved);
            CheckWithinMounts(roots, path, resolved, write);
            return resolved;
        }

        private static void CheckWithinMounts(MountRoot[] roots, string path, string resolved, bool write)
        {
            MountRoot mostSpecific = null;
            int mostSpecificLength = -1;
            foreach (MountRoot root in roots)
            {
                if (!IsUnderOrEqual(root.ResolvedPath, resolved))
                {
                    continue;
                }

                // The most specific mount wins; on a tie, the later one wins, like Docker.
                if (root.ResolvedPath.Length >= mostSpecificLength)
                {
                    mostSpecific = root;
                    mostSpecificLength = root.ResolvedPath.Length;
                }
            }

            if (mostSpecific == null)
            {
                throw BoundaryException(
                    "OutsideMounts",
                    $"Path '{path}' resolves to '{resolved}', which is outside the mounts of the container.");
            }

            if (write && mostSpecific.Mount.ReadOnly)
            {
                throw BoundaryException(
                    "ReadOnlyMount",
                    $"Path '{path}' resolves to '{resolved}', which is inside a read-only mount of the container.");
            }
        }

        private static MountRoot FindOutermostMountContaining(MountRoot[] roots, string path)
        {
            MountRoot outermost = null;
            foreach (MountRoot root in roots)
            {
                if ((outermost == null || root.SourcePath.Length < outermost.SourcePath.Length) && IsUnderOrEqual(root.SourcePath, path))
                {
                    outermost = root;
                }
            }

            return outermost;
        }

        private static string ResolveAllLinks(string path, int depth, MountRoot[] roots, ref bool fullyResolved)
        {
            if (!Path.IsPathRooted(path))
            {
                path = Path.Combine(Directory.GetCurrentDirectory(), path);
            }

            string current;
            MountRoot mount = roots == null ? null : FindOutermostMountContaining(roots, path);
            if (mount?.ParentPath != null)
            {
                current = string.Equals(mount.ParentPath, mount.ResolvedParentPath, StringComparison.Ordinal)
                    ? path.Substring(0, mount.ParentPath.Length)
                    : mount.ResolvedParentPath;
                path = path.Substring(mount.ParentPath.Length);
            }
            else
            {
                current = Path.GetPathRoot(path) ?? string.Empty;
                path = path.Substring(current.Length);
            }

            int missingParts = 0;
            foreach (string segment in path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (string.IsNullOrEmpty(segment) || segment == ".") continue;

                if (segment == "..")
                {
                    string parent = Path.GetDirectoryName(current);
                    if (parent != null)
                    {
                        current = parent;
                        if (missingParts > 0)
                        {
                            missingParts--;
                        }
                    }

                    continue;
                }

                current = Path.Combine(current, segment);
                if (missingParts > 0)
                {
                    missingParts++;
                    continue;
                }

                if (!TryGetAttributes(current, out FileAttributes attributes))
                {
                    if (roots != null)
                    {
                        throw BoundaryException(
                            "CannotRead",
                            $"Path '{current}' can't be read, so it can't be checked against the mounts of the container.");
                    }

                    continue;
                }

                if (attributes == Missing)
                {
                    missingParts = 1;
                    continue;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    current = FollowLink(current, (attributes & FileAttributes.Directory) != 0, depth, roots, ref fullyResolved);
                }
            }

            return current;
        }

        private static string FollowLink(string path, bool isDirectory, int depth, MountRoot[] roots, ref bool fullyResolved)
        {
            string linkTarget;
            try
            {
                linkTarget = GetLinkTarget(path, isDirectory);
            }
            catch (Exception ex)
            {
                if (roots != null)
                {
                    throw BoundaryException(
                        "CannotRead",
                        $"Path '{path}' is a link whose target can't be read, so it can't be checked against the mounts of the container.", ex);
                }

                return path;
            }

            if (linkTarget == null)
            {
                return path;
            }

            if (depth < MaxLinkDepth)
            {
                return ResolveAllLinks(linkTarget, depth + 1, roots, ref fullyResolved);
            }

            fullyResolved = false;
            return Path.GetFullPath(linkTarget);
        }

        private static bool TryGetAttributes(string path, out FileAttributes attributes)
        {
            try
            {
                attributes = new FileInfo(path).Attributes;
                return true;
            }
            catch
            {
                attributes = default;
                return false;
            }
        }

        private static string GetLinkTarget(string path, bool isDirectory)
        {
            if (PlatformUtil.RunningOnWindows)
            {
                FileSystemInfo target = isDirectory
                    ? Directory.ResolveLinkTarget(path, returnFinalTarget: true)
                    : File.ResolveLinkTarget(path, returnFinalTarget: true);

                return target?.FullName;
            }

            string linkTarget = new FileInfo(path).LinkTarget;
            if (linkTarget == null || Path.IsPathRooted(linkTarget))
            {
                return linkTarget;
            }

            return Path.Combine(Path.GetDirectoryName(path), linkTarget);
        }

        private static void DescendAndCheckChildren(MountRoot[] roots, string path, bool pathFullyResolved, bool write, HashSet<string> visited)
        {
            if (!visited.Add(path))
            {
                return;
            }

            var entries = new FileSystemEnumerable<(string Path, FileAttributes Attributes)>(
                path,
                (ref FileSystemEntry entry) => (entry.ToSpecifiedFullPath(), entry.Attributes),
                s_listOptions);

            // One level at a time, so each entry is checked before it is entered.
            foreach ((string entry, FileAttributes attributes) in entries)
            {
                if (!pathFullyResolved || (attributes & FileAttributes.ReparsePoint) != 0 || !string.Equals(Path.GetFullPath(entry), entry, StringComparison.Ordinal))
                {
                    ResolveAndDescend(roots, entry, write, visited);
                    continue;
                }

                CheckWithinMounts(roots, entry, entry, write);
                if ((attributes & FileAttributes.Directory) == 0)
                {
                    continue;
                }

                if (!TryGetAttributes(entry, out FileAttributes current))
                {
                    throw BoundaryException(
                        "CannotRead",
                        $"Path '{entry}' can't be read, so it can't be checked against the mounts of the container.");
                }

                if (current == Missing)
                {
                    continue;
                }

                if ((current & FileAttributes.ReparsePoint) != 0 || (current & FileAttributes.Directory) == 0)
                {
                    ResolveAndDescend(roots, entry, write, visited);
                    continue;
                }

                DescendAndCheckChildren(roots, entry, true, write, visited);
            }
        }

        private static void ResolveAndDescend(MountRoot[] roots, string entry, bool write, HashSet<string> visited)
        {
            string resolvedEntry = ResolveAndCheck(roots, entry, write, out bool fullyResolved);
            if (Directory.Exists(resolvedEntry))
            {
                DescendAndCheckChildren(roots, resolvedEntry, fullyResolved, write, visited);
            }
        }
    }
}