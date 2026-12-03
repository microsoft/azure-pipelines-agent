// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Agent.Sdk;
using BuildXL.Cache.ContentStore.Hashing;
using Microsoft.VisualStudio.Services.Agent.Util;
using Microsoft.VisualStudio.Services.BlobStore.WebApi;

namespace Agent.Plugins.PipelineCache
{
    public static class TarUtils
    {
        public const string TarLocationEnvironmentVariableName = "VSTS_TAR_EXECUTABLE";

        private readonly static bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        private const string archive = "archive.tar";

        /// <summary>
        /// Will archive files in the input path into a TAR file.
        /// </summary>
        /// <returns>The path to the TAR.</returns>
        public static async Task<string> ArchiveFilesToTarAsync(
            AgentTaskPluginExecutionContext context,
            string inputPath,
            CancellationToken cancellationToken)
        {
            if (File.Exists(inputPath))
            {
                throw new DirectoryNotFoundException($"Please specify path to a directory, File path is not allowed. {inputPath} is a file.");
            }

            string originalInputPath = inputPath;
            inputPath = PluginFileAccessGuard.Check(context, () =>
            {
                string fullInputPath = Path.GetFullPath(originalInputPath);
                PluginFileAccessGuard.EnsureTreeWithinMounts(context.Container, fullInputPath, write: false);
                return fullInputPath;
            }, originalInputPath);

            var archiveFileName = CreateArchiveFileName();
            var archiveFile = Path.Combine(Path.GetTempPath(), archiveFileName);

            ProcessStartInfo processStartInfo = GetCreateTarProcessInfo(context, archiveFileName, inputPath);

            Action actionOnFailure = () =>
            {
                // Delete archive file.
                TryDeleteFile(archiveFile);
            };

            await RunProcessAsync(
                context,
                processStartInfo,
                // no additional tasks on create are required to run whilst running the TAR process
                (Process process, CancellationToken ct) => Task.CompletedTask,
                actionOnFailure,
                cancellationToken);
            return archiveFile;
        }

        /// <summary>
        /// This will download the dedup into stdin stream while extracting the TAR simulataneously (piped). This is done by
        /// starting the download through a Task and starting the TAR/7z process which is reading from STDIN.
        /// </summary>
        /// <remarks>
        /// Windows will use 7z to extract the TAR file (only if 7z is installed on the machine and is part of PATH variables). 
        /// Non-Windows machines will extract TAR file using the 'tar' command'.
        /// </remarks>
        public static Task DownloadAndExtractTarAsync(
            AgentTaskPluginExecutionContext context,
            Manifest manifest,
            DedupManifestArtifactClient dedupManifestClient,
            string targetDirectory,
            CancellationToken cancellationToken)
        {
            ValidateTarManifest(manifest);

            // Check before creating the folder, since creating it follows links.
            string originalTargetDirectory = targetDirectory;
            targetDirectory = PluginFileAccessGuard.Check(context, () =>
            {
                string fullTargetDirectory = Path.GetFullPath(originalTargetDirectory);
                PluginFileAccessGuard.EnsureTreeWithinMounts(context.Container, fullTargetDirectory, write: true);
                return fullTargetDirectory;
            }, originalTargetDirectory);

            Directory.CreateDirectory(targetDirectory);

            DedupIdentifier dedupId = DedupIdentifier.Create(manifest.Items.Single(i => i.Path.EndsWith(archive, StringComparison.OrdinalIgnoreCase)).Blob.Id);

            ProcessStartInfo processStartInfo = GetExtractStartProcessInfo(context, targetDirectory);

            Func<Process, CancellationToken, Task> downloadTaskFunc =
                (process, ct) =>
                Task.Run(async () =>
                {
                    try
                    {
                        await dedupManifestClient.DownloadToStreamAsync(dedupId, process.StandardInput.BaseStream, proxyUri: null, cancellationToken: ct);
                        process.StandardInput.BaseStream.Close();
                    }
                    catch (Exception e)
                    {
                        try
                        {
                            process.Kill();
                        }
                        catch { }
                        ExceptionDispatchInfo.Capture(e).Throw();
                    }
                });

            return RunProcessAsync(
                context,
                processStartInfo,
                downloadTaskFunc,
                () => { },
                cancellationToken);
        }

        internal static async Task RunProcessAsync(
            AgentTaskPluginExecutionContext context,
            ProcessStartInfo processStartInfo,
            Func<Process, CancellationToken, Task> additionalTaskToExecuteWhilstRunningProcess,
            Action actionOnFailure,
            CancellationToken cancellationToken)
        {
            using (var process = new Process())
            {
                process.StartInfo = processStartInfo;
                process.EnableRaisingEvents = true;

                try
                {
                    context.Debug($"Starting '{process.StartInfo.FileName}' with arguments '{process.StartInfo.Arguments}'...");
                    process.Start();
                }
                catch (Exception e)
                {
                    // couldn't start the process, so throw a slightly nicer message about required dependencies:
                    throw new InvalidOperationException($"Failed to start the required dependency '{process.StartInfo.FileName}'.  Please verify the correct version is installed and available on the path.", e);
                }

                // Our goal is to always have the process ended or killed by the time we exit the function.
                try
                {
                    await additionalTaskToExecuteWhilstRunningProcess(process, cancellationToken);
                    process.WaitForExit();

                    int exitCode = process.ExitCode;

                    if (exitCode == 0)
                    {
                        context.Output($"Process exit code: {exitCode}");
                    }
                    else
                    {
                        throw new Exception($"Process returned non-zero exit code: {exitCode}");
                    }
                }
                catch (Exception e)
                {
                    actionOnFailure();
                    ExceptionDispatchInfo.Capture(e).Throw();
                }
            }
        }

        private static void CreateProcessStartInfo(ProcessStartInfo processStartInfo, string processFileName, string[] processArguments, string processWorkingDirectory)
        {
            processStartInfo.FileName = processFileName;
            foreach (var arg in processArguments)
            {
                processStartInfo.ArgumentList.Add(arg);
            }
            processStartInfo.UseShellExecute = false;
            processStartInfo.RedirectStandardInput = true;
            processStartInfo.WorkingDirectory = processWorkingDirectory;
        }

        private static ProcessStartInfo GetCreateTarProcessInfo(AgentTaskPluginExecutionContext context, string archiveFileName, string inputPath)
        {
            var processFileName = GetTar(context);
            inputPath = inputPath.TrimEnd(Path.DirectorySeparatorChar).TrimEnd(Path.AltDirectorySeparatorChar);
            var args = new System.Collections.Generic.List<string>();

            if (context.IsSystemDebugTrue())
            {
                args.Add("-v");
            }
            if (isWindows)
            {
                args.Add("-h");
            }
            args.Add("-cf");
            args.Add(archiveFileName);
            args.Add("-C");
            args.Add(inputPath);
            args.Add(".");

            ProcessStartInfo processStartInfo = new ProcessStartInfo();
            CreateProcessStartInfo(processStartInfo, processFileName, args.ToArray(), processWorkingDirectory: Path.GetTempPath()); // We want to create the archiveFile in temp folder, and hence starting the tar process from TEMP to avoid absolute paths in tar cmd line.
            return processStartInfo;
        }

        private static string GetTar(AgentTaskPluginExecutionContext context)
        {
            // check if the user specified the tar executable to use:
            string location = Environment.GetEnvironmentVariable(TarLocationEnvironmentVariableName);
            return String.IsNullOrWhiteSpace(location) ? "tar" : location;
        }

        private static ProcessStartInfo GetExtractStartProcessInfo(AgentTaskPluginExecutionContext context, string targetDirectory)
        {
            string processFileName;
            var args = new System.Collections.Generic.List<string>();
            if (isWindows && CheckIf7ZExists())
            {
                processFileName = "7z";
                if (context.IsSystemDebugTrue())
                {
                    args.Add("-bb1");
                }
                args.Add("x");
                args.Add("-si");
                args.Add("-aoa");
                args.Add($"-o{targetDirectory}");
                args.Add("-ttar");
            }
            else
            {
                processFileName = GetTar(context);
                if (context.IsSystemDebugTrue())
                {
                    args.Add("-v");
                }
                args.Add("-xf");
                args.Add("-");
                args.Add("-C");
                args.Add("."); // Instead of targetDirectory, we are providing . to tar, because the tar process is being started from targetDirectory.
            }

            ProcessStartInfo processStartInfo = new ProcessStartInfo();
            CreateProcessStartInfo(processStartInfo, processFileName, args.ToArray(), processWorkingDirectory: targetDirectory);
            return processStartInfo;
        }

        private static void ValidateTarManifest(Manifest manifest)
        {
            if (manifest == null || manifest.Items.Count() != 1 || !manifest.Items.Single().Path.EndsWith(archive, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Manifest containing a tar cannot have more than one item.");
            }
        }

        private static void TryDeleteFile(string fileName)
        {
            try
            {
                if (File.Exists(fileName))
                {
                    File.Delete(fileName);
                }
            }
            catch { }
        }

        private static string CreateArchiveFileName()
        {
            return $"{Guid.NewGuid().ToString("N")}_{archive}";
        }

        private static bool CheckIf7ZExists()
        {
            using (var process = new Process())
            {
                process.StartInfo.FileName = "7z";
                process.StartInfo.RedirectStandardError = true;
                process.StartInfo.RedirectStandardOutput = true;
                try
                {
                    process.Start();
                }
                catch
                {
                    return false;
                }
                return true;
            }
        }
    }
}
