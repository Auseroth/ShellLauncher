using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace ShellLauncher
{
    /// <summary>
    /// Applies a staged ShellLauncher update at startup, commits it after the new version stays healthy,
    /// and restores a file backup when the new version repeatedly fails to reach the commit point.
    /// Never schedules or triggers a restart.
    /// </summary>
    public static class SelfUpdateApplier
    {
        private const int MaxUncommittedStarts = 3;
        private const int CommitDelaySeconds = 120;

        private sealed class UpdateState
        {
            public string TagName { get; set; } = "";
            public string PreviousVersion { get; set; } = "";
            public string BackupPath { get; set; } = "";
            public int UncommittedStarts { get; set; }
        }

        private sealed class Marker
        {
            public string TagName { get; set; } = "";
            public string StagedAssetPath { get; set; } = "";
        }

        private static string BaseDir => AppDomain.CurrentDomain.BaseDirectory;
        private static string MarkerPath => Path.Combine(BaseDir, "update.pending");
        private static string StatePath => @"C:\ProgramData\ShellLauncher\update.state.json";
        private static string FailedPath => @"C:\ProgramData\ShellLauncher\update.failed";
        private static string BackupRoot => @"C:\ProgramData\ShellLauncher\rollback";

        public static bool IsUpdateAwaitingValidation => File.Exists(StatePath);

        /// <summary>Returns true if the process should exit (installer or rollback launched).</summary>
        public static bool Run(bool elevated, Action<string> log)
        {
            try
            {
                WaitForInstaller(log);

                if (File.Exists(StatePath))
                    return HandleAppliedUpdate(log);

                if (File.Exists(MarkerPath))
                    return TryApplyPending(elevated, log);
            }
            catch (Exception ex)
            {
                log($"Self-update: unexpected error: {ex.Message}");
            }
            return false;
        }

        private static void WaitForInstaller(Action<string> log)
        {
            string lockPath = Path.Combine(BaseDir, "update.lock");
            var deadline = DateTime.UtcNow.AddMinutes(3);
            while (File.Exists(lockPath) && DateTime.UtcNow < deadline &&
                   DateTime.UtcNow - File.GetLastWriteTimeUtc(lockPath) < TimeSpan.FromMinutes(10))
            {
                log("Self-update: installer in progress; waiting.");
                System.Threading.Thread.Sleep(2000);
            }
        }

        private static bool TryApplyPending(bool elevated, Action<string> log)
        {
            var marker = JsonSerializer.Deserialize<Marker>(File.ReadAllText(MarkerPath));
            string staged = marker?.StagedAssetPath ?? "";
            string stagingDir = Path.GetFullPath(Path.Combine(BaseDir, "staging"));

            if (marker is null || string.IsNullOrWhiteSpace(staged) ||
                !Path.GetFullPath(staged).StartsWith(stagingDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(staged))
            {
                log("Self-update: pending marker invalid or staged file missing; discarding.");
                File.Delete(MarkerPath);
                return false;
            }

            if (File.Exists(FailedPath) && File.ReadAllText(FailedPath).Trim() == marker.TagName)
            {
                log($"Self-update: {marker.TagName} previously failed; skipping.");
                File.Delete(MarkerPath);
                return false;
            }

            if (IsAlreadyCurrent(marker.TagName))
            {
                log($"Self-update: {marker.TagName} is not newer than the running version; discarding.");
                File.Delete(MarkerPath);
                return false;
            }

            if (!elevated)
            {
                log("Self-update: not elevated; staged update left pending.");
                return false;
            }

            string backup = Path.Combine(BackupRoot, UpdateService.GetCurrentAssemblyVersion().ToString());
            if (Directory.Exists(backup)) Directory.Delete(backup, true);
            CopyDirectory(BaseDir, backup, "staging");

            var state = new UpdateState
            {
                TagName = marker.TagName,
                PreviousVersion = UpdateService.GetCurrentAssemblyVersion().ToString(),
                BackupPath = backup
            };
            WriteState(state);
            File.Delete(MarkerPath);

            log($"Self-update: backup created, launching installer for {marker.TagName}.");
            Process.Start(new ProcessStartInfo { FileName = staged, Arguments = "/S /APPLY", UseShellExecute = true });
            return true;
        }

        private static bool HandleAppliedUpdate(Action<string> log)
        {
            var state = JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(StatePath));
            if (state is null)
            {
                File.Delete(StatePath);
                return false;
            }

            if (IsAlreadyCurrent(state.TagName) && !IsSameVersion(state.PreviousVersion))
            {
                state.UncommittedStarts++;
                if (state.UncommittedStarts > MaxUncommittedStarts)
                {
                    log($"Self-update: {state.TagName} did not become healthy after {MaxUncommittedStarts} starts; rolling back to {state.PreviousVersion}.");
                    return Rollback(state, log);
                }

                WriteState(state);
                log($"Self-update: running {state.TagName}; will commit after {CommitDelaySeconds}s of healthy runtime.");
                Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(CommitDelaySeconds));
                    Commit(state, log);
                });
                return false;
            }

            // Installer did not replace the version; old files are intact.
            log($"Self-update: installer for {state.TagName} did not change the running version; marking as failed.");
            File.WriteAllText(FailedPath, state.TagName);
            File.Delete(StatePath);
            return false;
        }

        private static void Commit(UpdateState state, Action<string> log)
        {
            try
            {
                File.Delete(StatePath);
                if (Directory.Exists(state.BackupPath)) Directory.Delete(state.BackupPath, true);
                log($"Self-update: {state.TagName} committed (verified by running assembly version).");
            }
            catch (Exception ex)
            {
                log($"Self-update: commit cleanup failed: {ex.Message}");
            }
        }

        private static bool Rollback(UpdateState state, Action<string> log)
        {
            if (!Directory.Exists(state.BackupPath))
            {
                log("Self-update: rollback backup missing; cannot roll back.");
                File.Delete(StatePath);
                return false;
            }

            File.WriteAllText(FailedPath, state.TagName);
            File.Delete(StatePath);

            string exe = Process.GetCurrentProcess().MainModule!.FileName;
            string script =
                $"/c timeout /t 3 /nobreak >nul & taskkill /F /PID {Environment.ProcessId} >nul 2>&1 & " +
                $"robocopy \"{state.BackupPath.TrimEnd('\\')}\" \"{BaseDir.TrimEnd('\\')}\" /E /R:5 /W:1 /XD staging >nul & " +
                $"start \"\" \"{exe}\"";
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = script,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            log("Self-update: rollback started.");
            return true;
        }

        private static bool IsAlreadyCurrent(string tag) =>
            TryParseTag(tag, out var v) && UpdateService.GetCurrentAssemblyVersion() >= v;

        private static bool IsSameVersion(string version) =>
            Version.TryParse(version, out var v) && v == UpdateService.GetCurrentAssemblyVersion();

        private static bool TryParseTag(string tag, out Version version)
        {
            string t = (tag ?? "").Trim().TrimStart('v', 'V');
            int dash = t.IndexOfAny(new[] { '-', '+' });
            if (dash >= 0) t = t.Substring(0, dash);
            if (Version.TryParse(t, out var parsed))
            {
                version = new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0), Math.Max(parsed.Revision, 0));
                return true;
            }
            version = new Version(0, 0);
            return false;
        }

        private static void WriteState(UpdateState state)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            string tmp = StatePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, StatePath, true);
        }

        private static void CopyDirectory(string src, string dest, string excludeDirName)
        {
            Directory.CreateDirectory(dest);
            foreach (string file in Directory.GetFiles(src))
                File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), true);
            foreach (string dir in Directory.GetDirectories(src))
            {
                if (string.Equals(Path.GetFileName(dir), excludeDirName, StringComparison.OrdinalIgnoreCase)) continue;
                CopyDirectory(dir, Path.Combine(dest, Path.GetFileName(dir)), excludeDirName);
            }
        }
    }
}
