using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;

namespace ShellLauncher
{
    public sealed class ManagedAppUpdateService : IDisposable
    {
        private readonly Action<string> _log;
        private volatile UpdateConfig _config;
        private readonly CancellationTokenSource _shutdown = new();
        private readonly ConcurrentDictionary<string, byte> _updatingPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _appsLock = new();
        private List<AppConfig> _apps = new();
        private Task? _worker;

        public ManagedAppUpdateService(UpdateConfig config, Action<string> log)
        {
            _config = config;
            _log = log;
        }

        public void Start(IEnumerable<AppConfig> apps, bool checkOnStartup = true)
        {
            RefreshApps(apps);
            _worker ??= Task.Run(() => RunAsync(checkOnStartup));
        }

        public void RefreshApps(IEnumerable<AppConfig> apps)
        {
            lock (_appsLock)
                _apps = apps.ToList();
        }

        public void RefreshConfig(UpdateConfig config) =>
            _config = config;

        public bool IsUpdateInProgress(string executablePath) =>
            !string.IsNullOrWhiteSpace(executablePath) &&
            _updatingPaths.ContainsKey(Path.GetFullPath(Environment.ExpandEnvironmentVariables(executablePath)));

        private async Task RunAsync(bool checkOnStartup)
        {
            DateTime lastCheck = checkOnStartup ? DateTime.MinValue : DateTime.UtcNow;
            while (!_shutdown.IsCancellationRequested)
            {
                try
                {
                    var config = _config;
                    int intervalHours = Math.Clamp(config.CheckIntervalHours, 1, 720);
                    if (config.ManagedAppAutoUpdateEnabled &&
                        DateTime.UtcNow - lastCheck >= TimeSpan.FromHours(intervalHours))
                    {
                        lastCheck = DateTime.UtcNow;
                        await CheckAppsAsync(_shutdown.Token);
                    }

                    await Task.Delay(TimeSpan.FromMinutes(1), _shutdown.Token);
                }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _log($"Managed-app update cycle failed: {ex.Message}");
                }
            }
        }

        private async Task CheckAppsAsync(CancellationToken cancellationToken)
        {
            List<AppConfig> apps;
            lock (_appsLock)
                apps = _apps.ToList();

            foreach (AppConfig app in apps.Where(app => app.AutoUpdateEnabled &&
                         !string.IsNullOrWhiteSpace(app.Path) &&
                         !string.IsNullOrWhiteSpace(app.GitHubOwner) &&
                         !string.IsNullOrWhiteSpace(app.GitHubRepo)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string key = GetUpdateKey(app.Path!);
                if (_updatingPaths.ContainsKey(key))
                    continue;

                try
                {
                    await CheckAndApplyAsync(app, key, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    WriteHistory(app, "Error", ex.Message);
                    _log($"{app.Name}: automatic update failed: {ex.Message}");
                }
            }
        }

        private async Task CheckAndApplyAsync(AppConfig app, string key, CancellationToken cancellationToken)
        {
            WriteHistory(app, "CheckStarted", $"Repository {app.GitHubOwner}/{app.GitHubRepo}");
            if (!TryGetAssemblyVersion(app, out Version? currentVersion, out string error))
            {
                WriteHistory(app, "CheckSkipped", error);
                _log($"{app.Name}: automatic update skipped: {error}.");
                return;
            }

            string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            using var updater = new GitHubUpdater(new GitHubUpdaterOptions
            {
                GitHubOwner = app.GitHubOwner,
                GitHubRepo = app.GitHubRepo!,
                AssetNamePattern = app.AssetNamePattern ?? "",
                CurrentVersion = currentVersion!,
                CurrentVersionText = FormatAssemblyVersion(currentVersion!),
                DownloadDirectory = Path.Combine(localData, "ShellLauncher", "updates"),
                ETagCacheDirectory = Path.Combine(localData, "ShellLauncher", "update_cache"),
                UserAgent = "ShellLauncher",
                AutoCheckIntervalHours = 0
            });

            UpdateCheckResult? result;
            try
            {
                result = await updater.CheckForUpdateAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                WriteHistory(app, "CheckFailed", ex.Message);
                throw;
            }

            if (result is null)
            {
                WriteHistory(app, "CheckFailed", "GitHub release check returned no result");
                _log($"{app.Name}: GitHub release check failed.");
                return;
            }

            string currentVersionText = FormatAssemblyVersion(currentVersion!);
            if (!result.UpdateAvailable)
            {
                WriteHistory(app, "NoUpdate", $"Installed AssemblyVersion {currentVersionText}; latest release {result.TagName}");
                return;
            }

            WriteHistory(app, "UpdateAvailable", $"Installed AssemblyVersion {currentVersionText}; release {result.TagName}");
            if (string.IsNullOrWhiteSpace(result.DownloadUrl) || string.IsNullOrWhiteSpace(result.AssetName))
            {
                WriteHistory(app, "AssetMissing", $"No asset matches '{app.AssetNamePattern}' for release {result.TagName}");
                _log($"{app.Name}: release {result.TagName} has no asset matching '{app.AssetNamePattern}'.");
                return;
            }

            string extension = Path.GetExtension(result.AssetName);
            if (!extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
                !extension.Equals(".msi", StringComparison.OrdinalIgnoreCase))
            {
                WriteHistory(app, "UnsupportedAsset", $"Release asset '{result.AssetName}' is not an executable installer");
                _log($"{app.Name}: release {result.TagName} asset '{result.AssetName}' is not a supported installer.");
                return;
            }

            WriteHistory(app, "DownloadStarted", $"Release {result.TagName}; asset {result.AssetName}");
            _log($"{app.Name}: update {result.TagName} is available; downloading {result.AssetName}.");
            string? installerPath = await updater.DownloadInstallerAsync(result, ct: cancellationToken);
            if (string.IsNullOrWhiteSpace(installerPath) || !File.Exists(installerPath))
                throw new InvalidOperationException("The update installer was not downloaded.");
            WriteHistory(app, "DownloadCompleted", $"Release {result.TagName}; asset {result.AssetName}");

            if (!_updatingPaths.TryAdd(key, 0))
                return;

            try
            {
                await RunInstallerAsync(installerPath, result.AssetName, app, cancellationToken);
            }
            catch (Exception ex)
            {
                WriteHistory(app, "InstallerError", ex.Message);
                throw;
            }
            finally
            {
                _updatingPaths.TryRemove(key, out _);
            }
        }

        private async Task RunInstallerAsync(string installerPath, string assetName, AppConfig app, CancellationToken cancellationToken)
        {
            ProcessStartInfo startInfo = new()
            {
                FileName = installerPath,
                UseShellExecute = true
            };
            if (Path.GetExtension(assetName).Equals(".msi", StringComparison.OrdinalIgnoreCase))
            {
                startInfo.FileName = "msiexec.exe";
                startInfo.Arguments = $"/i \"{installerPath}\"";
            }

            using Process? installer = Process.Start(startInfo);
            if (installer is null)
                throw new InvalidOperationException("Windows did not start the updater process.");
            if (installer.HasExited)
                throw new InvalidOperationException($"Installer exited immediately with code {installer.ExitCode}.");

            WriteHistory(app, "InstallerStarted", $"PID {installer.Id}; asset {assetName}");
            _log($"{app.Name}: installer started (PID {installer.Id}); watchdog monitoring is paused for this app.");
            int timeoutMinutes = Math.Max(1, _config.AppUpdaterTimeoutMinutes);
            Task exitTask = installer.WaitForExitAsync();
            Task timeoutTask = Task.Delay(TimeSpan.FromMinutes(timeoutMinutes), cancellationToken);
            Task completed = await Task.WhenAny(exitTask, timeoutTask);
            if (completed == timeoutTask)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WriteHistory(app, "InstallerTimedOut", $"Installer exceeded {timeoutMinutes} minutes and remains active");
                _log($"{app.Name}: installer exceeded the {timeoutMinutes}-minute timeout; it will remain monitored until it exits, and watchdog restart remains paused.");
                await exitTask;
            }
            else
            {
                await exitTask;
            }

            uint exitCode = unchecked((uint)installer.ExitCode);
            if (exitCode == app.UpdateFailureExitCode)
            {
                WriteHistory(app, "InstallerFailure", $"Installer returned configured failure code {exitCode}");
                _log($"{app.Name}: installer returned configured failure code {exitCode}.");
            }
            else
            {
                WriteHistory(app, "InstallerExitedUnverified", $"Installer process exited with code {exitCode}; update outcome was not verified");
                _log($"{app.Name}: installer process exited; no explicit configured failure code was returned. Update outcome was not independently verified.");
            }
        }

        private static bool TryGetAssemblyVersion(AppConfig app, out Version? version, out string error)
        {
            version = null;
            string executable = Environment.ExpandEnvironmentVariables(
                string.IsNullOrWhiteSpace(app.VersionExePath) ? app.Path ?? "" : app.VersionExePath).Trim();
            if (!File.Exists(executable) && !Path.IsPathRooted(executable))
            {
                executable = Environment.GetEnvironmentVariable("PATH")?
                    .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                    .Select(directory => Path.Combine(directory.Trim(), executable))
                    .FirstOrDefault(File.Exists) ?? executable;
            }

            if (!File.Exists(executable))
            {
                error = "configured executable was not found";
                return false;
            }

            string[] candidates = { executable, Path.ChangeExtension(executable, ".dll") };
            foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!File.Exists(candidate))
                    continue;

                try
                {
                    version = AssemblyName.GetAssemblyName(candidate).Version;
                    if (version is not null)
                    {
                        error = "";
                        return true;
                    }
                }
                catch (BadImageFormatException) { }
                catch (FileLoadException) { }
            }

            error = "managed AssemblyVersion is unavailable";
            return false;
        }

        private static string FormatAssemblyVersion(Version version) =>
            version.Revision == 0 ? $"{version.Major}.{version.Minor}.{version.Build}" : version.ToString();

        private static string GetUpdateKey(string path) =>
            Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));

        private void WriteHistory(AppConfig app, string status, string details) =>
            ManagedAppUpdateHistory.Write(app, status, details, _log);

        public void Dispose()
        {
            _shutdown.Cancel();
            _shutdown.Dispose();
        }
    }
}
