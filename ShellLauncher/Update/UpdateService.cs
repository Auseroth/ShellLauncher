using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ShellLauncher
{
    /// <summary>
    /// Facade over <see cref="GitHubUpdater"/>.
    /// Adapted from the UpdateService pattern; takes a log delegate and an <see cref="UpdateConfig"/>.
    /// </summary>
    public sealed class UpdateService : IDisposable
    {
        private sealed class PendingUpdateMarker
        {
            public string TagName { get; set; } = "";
            public string StagedAssetPath { get; set; } = "";
            public string? AssetName { get; set; }
            public DateTime CreatedUtc { get; set; }
        }

        private const string DefaultReleasesUrl = "https://api.github.com/repos/Auseroth/ShellLauncher/releases/latest";
        private readonly Action<string> _log;
        private GitHubUpdater? _updater;
        private bool _autoChecksStarted;

        public event EventHandler<UpdateCheckResult>? UpdateAvailable;

        public UpdateService(Action<string> log)
        {
            _log = log;
        }

        public static Version GetCurrentAssemblyVersion() =>
            Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);

        public void Configure(UpdateConfig config)
        {
            _updater?.Dispose();

            var version = GetCurrentAssemblyVersion();
            string releasesApiUrl = string.Equals(config.GithubReleasesUrl, DefaultReleasesUrl, StringComparison.OrdinalIgnoreCase)
                ? ""
                : config.GithubReleasesUrl;

            _updater = new GitHubUpdater(new GitHubUpdaterOptions
            {
                ReleasesApiUrl = releasesApiUrl,
                GitHubOwner = config.GitHubOwner,
                GitHubRepo = config.GitHubRepo,
                CurrentVersion = version,
                CurrentVersionText = version.ToString(),
                DownloadDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "staging"),
                ETagCacheDirectory = Path.Combine(@"C:\ProgramData\ShellLauncher", "update_cache"),
                UserAgent = "ShellLauncher",
                AssetNamePattern = config.AssetNamePattern,
                AutoCheckIntervalHours = config.CheckIntervalHours,
                IncludePrereleases = config.IncludePrereleases,
                Log = _log
            });

            _updater.UpdateAvailable += (_, result) => UpdateAvailable?.Invoke(this, result);
            if (_autoChecksStarted)
                _updater.StartAutoChecks();
        }

        public async Task<UpdateCheckResult?> CheckNowAsync(CancellationToken ct = default)
        {
            if (_updater is null) return null;

            var result = await _updater.CheckForUpdateAsync(ct);
            if (result?.UpdateAvailable == true)
                _log($"Update available: {result.TagName}");

            return result;
        }

        public void StartAutoChecks()
        {
            _autoChecksStarted = true;
            _updater?.StartAutoChecks();
        }

        public async Task<string?> DownloadAndStageAsync(
            UpdateCheckResult result,
            IProgress<double>? progress = null,
            CancellationToken ct = default)
        {
            if (_updater is null) return null;

            string markerPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "update.pending");
            try
            {
                if (File.Exists(markerPath))
                {
                    var existing = JsonSerializer.Deserialize<PendingUpdateMarker>(File.ReadAllText(markerPath));
                    if (existing?.TagName == result.TagName && File.Exists(existing.StagedAssetPath))
                        return existing.StagedAssetPath;
                }
            }
            catch { }

            string? stagedPath = await _updater.DownloadInstallerAsync(result, progress, ct);
            if (string.IsNullOrWhiteSpace(stagedPath)) return null;

            var marker = new PendingUpdateMarker
            {
                TagName = result.TagName ?? "",
                StagedAssetPath = stagedPath,
                AssetName = result.AssetName,
                CreatedUtc = DateTime.UtcNow
            };
            string tempPath = markerPath + ".tmp";
            await File.WriteAllTextAsync(tempPath, JsonSerializer.Serialize(marker, new JsonSerializerOptions { WriteIndented = true }), ct);
            File.Move(tempPath, markerPath, true);
            _log($"Update {result.TagName} staged for application after ShellLauncher restarts.");
            return stagedPath;
        }

        public void Dispose()
        {
            _autoChecksStarted = false;
            _updater?.Dispose();
        }
    }
}