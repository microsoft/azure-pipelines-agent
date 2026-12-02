// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Agent.Sdk;
using Agent.Sdk.Knob;
using Microsoft.TeamFoundation.DistributedTask.WebApi;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;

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
        private const string AuditArea = "AzurePipelinesAgent";
        private const string AuditFeature = "ContainerBoundaryAudit";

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
        /// first, and each linked folder is checked before it's entered, so files outside the
        /// mounts aren't listed.
        /// </summary>
        public static IEnumerable<string> EnumerateFilesWithinMounts(ContainerInfo container, string rootPath, string searchPattern, SearchOption searchOption)
        {
            return EnumerateWithinMounts(
                container,
                rootPath,
                searchPattern,
                searchOption,
                () => Directory.EnumerateFiles(rootPath, searchPattern, searchOption),
                rootPath,
                (ref FileSystemEntry entry) => entry.ToSpecifiedFullPath());
        }

        /// <summary>
        /// Same as EnumerateFilesWithinMounts, but returns FileInfo like DirectoryInfo.EnumerateFiles.
        /// </summary>
        public static IEnumerable<FileInfo> EnumerateFileInfosWithinMounts(ContainerInfo container, string rootPath, string searchPattern, SearchOption searchOption)
        {
            return EnumerateWithinMounts(
                container,
                rootPath,
                searchPattern,
                searchOption,
                () => new DirectoryInfo(rootPath).EnumerateFiles(searchPattern, searchOption),
                new DirectoryInfo(rootPath).FullName,
                (ref FileSystemEntry entry) => (FileInfo)entry.ToFileSystemInfo());
        }

        private static IEnumerable<T> EnumerateWithinMounts<T>(
            ContainerInfo container,
            string rootPath,
            string searchPattern,
            SearchOption searchOption,
            Func<IEnumerable<T>> enumerate,
            string enumerationRoot,
            FileSystemEnumerable<T>.FindTransform transform)
        {
            if (container == null)
            {
                return enumerate();
            }

            if (searchOption == SearchOption.AllDirectories && !string.Equals(searchPattern, "*", StringComparison.Ordinal))
            {
                throw new ArgumentException("Only '*' is supported when listing subfolders.", nameof(searchPattern));
            }

            MountRoot[] roots = GetMountRoots(container);
            ResolveAndCheck(roots, rootPath, write: false, out _);
            if (searchOption == SearchOption.TopDirectoryOnly)
            {
                return enumerate();
            }

            return new FileSystemEnumerable<T>(enumerationRoot, transform, s_recurseOptions)
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory,
                ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        ResolveAndCheck(roots, entry.ToFullPath(), write: false, out _);
                    }

                    return true;
                }
            };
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
                    throw new InvalidOperationException(
                        $"Path '{path}' resolves to '{resolved}', which contains '{root.ResolvedPath}', a read-only mount of the container.");
                }
            }
        }

        public static void PublishAudit(AgentTaskPluginExecutionContext context, string task, string operation, string path, bool write)
        {
            try
            {
                if (context?.Container == null || string.IsNullOrEmpty(path))
                {
                    return;
                }

                string fullPath = Path.GetFullPath(path);
                var properties = new Dictionary<string, string>
                {
                    { "Task", task },
                    { "Operation", operation },
                    { "MountCheck", GetMountCheck(context.Container, fullPath, write) },
                    { "FlagOn", AgentKnobs.EnforceContainerBoundary.GetValue(context).AsBoolean().ToString() },
                    { "PlanId", GetVariable(context, "system.planid") },
                    { "JobId", GetVariable(context, "system.jobid") }
                };

                context.PublishTelemetry(AuditArea, AuditFeature, properties);
            }
            catch (Exception)
            {
            }
        }

        private static string GetMountCheck(ContainerInfo container, string fullPath, bool write)
        {
            MountVolume mostSpecific = null;
            int mostSpecificLength = -1;
            foreach (MountVolume mount in container.MountVolumes)
            {
                if (string.IsNullOrEmpty(mount.SourceVolumePath) || !Path.IsPathRooted(mount.SourceVolumePath))
                {
                    continue;
                }

                string source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mount.SourceVolumePath));
                if (IsUnderOrEqual(source, fullPath) && source.Length >= mostSpecificLength)
                {
                    mostSpecific = mount;
                    mostSpecificLength = source.Length;
                }
            }

            if (mostSpecific == null)
            {
                return "OutsideMounts";
            }

            return write && mostSpecific.ReadOnly ? "ReadOnlyMount" : "InsideMounts";
        }

        private static string GetVariable(AgentTaskPluginExecutionContext context, string name)
        {
            return context.Variables != null && context.Variables.TryGetValue(name, out VariableValue value)
                ? value?.Value ?? string.Empty
                : string.Empty;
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
                throw new InvalidOperationException(
                    $"Path '{path}' resolves to '{resolved}', which is outside the mounts of the container.");
            }

            if (write && mostSpecific.Mount.ReadOnly)
            {
                throw new InvalidOperationException(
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
                        throw new InvalidOperationException(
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
                    throw new InvalidOperationException(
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
                    throw new InvalidOperationException(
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