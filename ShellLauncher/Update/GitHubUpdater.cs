using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ShellLauncher
{
    public sealed class GitHubUpdaterOptions
    {
        public string ReleasesApiUrl { get; set; } = "";
        public string GitHubOwner { get; set; } = "Auseroth";
        public string GitHubRepo { get; set; } = "ShellLauncher";
        public Version CurrentVersion { get; set; } = new Version(1, 0, 0);
        public string? CurrentVersionText { get; set; }
        public string DownloadDirectory { get; set; } = @"C:\ProgramData\ShellLauncher\updates";
        public string ETagCacheDirectory { get; set; } = @"C:\ProgramData\ShellLauncher\update_cache";
        public string UserAgent { get; set; } = "ShellLauncher";
        public string AssetNamePattern { get; set; } = "";
        public string AssetNameFilter { get; set; } = ".exe";
        public double AutoCheckIntervalHours { get; set; } = 24;
        public bool IncludePrereleases { get; set; }
        public Action<string>? Log { get; set; }
    }

    public sealed class GitHubUpdater : IDisposable
    {
        private sealed class CachedResponse
        {
            public string? ETag { get; set; }
            public string Json { get; set; } = "";
        }

        private sealed class ReleaseVersion : IComparable<ReleaseVersion>
        {
            public int[] Components { get; init; } = new int[4];
            public string[] Prerelease { get; init; } = Array.Empty<string>();
            public Version ToVersion() => new(Components[0], Components[1], Components[2], Components[3]);

            public int CompareTo(ReleaseVersion? other)
            {
                if (other == null) return 1;
                for (int i = 0; i < Components.Length; i++)
                {
                    int comparison = Components[i].CompareTo(other.Components[i]);
                    if (comparison != 0) return comparison;
                }

                if (Prerelease.Length == 0) return other.Prerelease.Length == 0 ? 0 : 1;
                if (other.Prerelease.Length == 0) return -1;

                for (int i = 0; i < Math.Min(Prerelease.Length, other.Prerelease.Length); i++)
                {
                    bool numeric = int.TryParse(Prerelease[i], out int leftNumber);
                    bool otherNumeric = int.TryParse(other.Prerelease[i], out int rightNumber);
                    int comparison;
                    if (numeric && otherNumeric)
                        comparison = leftNumber.CompareTo(rightNumber);
                    else if (numeric != otherNumeric)
                        comparison = numeric ? -1 : 1;
                    else
                        comparison = string.Compare(Prerelease[i], other.Prerelease[i], StringComparison.OrdinalIgnoreCase);

                    if (comparison != 0) return comparison;
                }

                return Prerelease.Length.CompareTo(other.Prerelease.Length);
            }
        }

        private static readonly ConcurrentDictionary<string, CachedResponse> ResponseCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Regex VersionPattern = new(
            @"^[vV]?(?<core>\d+(?:\.\d+){1,3})(?:-(?<pre>[0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private readonly GitHubUpdaterOptions _opts;
        private readonly HttpClient _http;
        private Timer? _timer;
        private bool _disposed;
        private readonly SemaphoreSlim _checkGate = new(1, 1);

        public event EventHandler<UpdateCheckResult>? UpdateAvailable;

        public GitHubUpdater(GitHubUpdaterOptions opts)
        {
            _opts = opts;
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            string version = string.IsNullOrWhiteSpace(_opts.CurrentVersionText)
                ? _opts.CurrentVersion.ToString()
                : _opts.CurrentVersionText!;
            _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(_opts.UserAgent, version));
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        }

        public Task<UpdateCheckResult?> CheckForUpdateAsync(CancellationToken ct = default) =>
            CheckForUpdateAsync(ct, false);

        private async Task<UpdateCheckResult?> CheckForUpdateAsync(CancellationToken ct, bool automatic)
        {
            await _checkGate.WaitAsync(ct);
            try
            {
                _opts.Log?.Invoke($"ShellLauncher update check started ({(automatic ? "periodic" : "startup or manual")}).");
                string apiUrl = GetReleasesApiUrl();
                CachedResponse? cached = LoadCachedResponse(apiUrl);
                using var request = new HttpRequestMessage(HttpMethod.Get, apiUrl);
                if (!string.IsNullOrWhiteSpace(cached?.ETag) && EntityTagHeaderValue.TryParse(cached.ETag, out var etag))
                    request.Headers.IfNoneMatch.Add(etag);

                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                string json;
                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    if (cached == null)
                    {
                        _opts.Log?.Invoke("ShellLauncher update check failed: server returned not modified without a cached response.");
                        return null;
                    }
                    json = cached.Json;
                }
                else
                {
                    response.EnsureSuccessStatusCode();
                    json = await response.Content.ReadAsStringAsync(ct);
                    SaveCachedResponse(apiUrl, new CachedResponse
                    {
                        ETag = response.Headers.ETag?.ToString(),
                        Json = json
                    });
                }

                using var document = JsonDocument.Parse(json);
                var release = FindLatestRelease(document.RootElement);
                if (release == null || !TryParseVersion(GetString(release.Value, "tag_name"), out var latestVersion) ||
                    !TryParseVersion(string.IsNullOrWhiteSpace(_opts.CurrentVersionText)
                        ? _opts.CurrentVersion.ToString()
                        : _opts.CurrentVersionText!, out var currentVersion))
                {
                    _opts.Log?.Invoke("ShellLauncher update check failed: no suitable release or valid version was found.");
                    return null;
                }

                string tag = GetString(release.Value, "tag_name");
                string? notes = GetOptionalString(release.Value, "body");
                var asset = FindMatchingAsset(release.Value);
                bool available = latestVersion.CompareTo(currentVersion) > 0;
                var result = new UpdateCheckResult
                {
                    UpdateAvailable = available,
                    TagName = tag,
                    DownloadUrl = asset?.Url,
                    AssetName = asset?.Name,
                    AssetDigest = asset?.Digest,
                    ReleaseNotes = notes,
                    LatestVersion = latestVersion.ToVersion()
                };

                _opts.Log?.Invoke($"ShellLauncher update check completed: {(available ? "update available" : "no update available")}; installed AssemblyVersion {_opts.CurrentVersion}, latest release {tag}.");
                if (available && automatic)
                    UpdateAvailable?.Invoke(this, result);

                return result;
            }
            catch (Exception ex)
            {
                _opts.Log?.Invoke($"ShellLauncher update check failed: {ex.Message}");
                return null;
            }
            finally
            {
                _checkGate.Release();
            }
        }

        public void StartAutoChecks()
        {
            _timer?.Dispose();
            if (_opts.AutoCheckIntervalHours <= 0 || _disposed) return;
            _timer = new Timer(CheckOnTimer, null, GetJitteredInterval(), Timeout.InfiniteTimeSpan);
        }

        private async void CheckOnTimer(object? state)
        {
            if (_disposed) return;
            try { await CheckForUpdateAsync(CancellationToken.None, true); }
            catch { }
            if (!_disposed)
                _timer?.Change(GetJitteredInterval(), Timeout.InfiniteTimeSpan);
        }

        private TimeSpan GetJitteredInterval()
        {
            double interval = _opts.AutoCheckIntervalHours * (0.9 + Random.Shared.NextDouble() * 0.2);
            return TimeSpan.FromHours(interval);
        }

        public async Task<string?> DownloadInstallerAsync(
            UpdateCheckResult result,
            IProgress<double>? progress = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(result.DownloadUrl)) return null;

            Directory.CreateDirectory(_opts.DownloadDirectory);
            string fileName = Path.GetFileName(result.AssetName ?? new Uri(result.DownloadUrl).AbsolutePath);
            if (string.IsNullOrWhiteSpace(fileName))
                throw new InvalidDataException("The selected release asset has no filename.");
            string destination = Path.Combine(_opts.DownloadDirectory, fileName);

            using var response = await _http.GetAsync(
                result.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            long total = response.Content.Headers.ContentLength ?? -1;
            long received = 0;
            await using (var stream = await response.Content.ReadAsStreamAsync(ct))
            await using (var file = File.Create(destination))
            {
                byte[] buffer = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(buffer, ct)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                    received += read;
                    if (total > 0) progress?.Report((double)received / total);
                }
            }

            try
            {
                await VerifyDigestAsync(destination, result.AssetDigest, ct);
            }
            catch
            {
                try { File.Delete(destination); } catch { }
                throw;
            }

            return destination;
        }

        public void LaunchInstaller(string installerPath)
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = installerPath,
                UseShellExecute = true
            });
        }

        private string GetReleasesApiUrl()
        {
            string url = _opts.ReleasesApiUrl;
            if (string.IsNullOrWhiteSpace(url))
            {
                string repository = $"https://api.github.com/repos/{Uri.EscapeDataString(_opts.GitHubOwner)}/{Uri.EscapeDataString(_opts.GitHubRepo)}/releases";
                url = _opts.IncludePrereleases ? $"{repository}?per_page=100" : repository + "/latest";
            }
            else if (_opts.IncludePrereleases && url.EndsWith("/latest", StringComparison.OrdinalIgnoreCase))
            {
                url = url[..^"latest".Length] + "?per_page=100";
            }

            return url;
        }

        private JsonElement? FindLatestRelease(JsonElement root)
        {
            if (root.ValueKind == JsonValueKind.Object)
                return IsUsableRelease(root) ? root : null;
            if (root.ValueKind != JsonValueKind.Array)
                return null;

            JsonElement? bestRelease = null;
            ReleaseVersion? bestVersion = null;
            foreach (var release in root.EnumerateArray())
            {
                if (!IsUsableRelease(release) ||
                    !TryParseVersion(GetString(release, "tag_name"), out var version))
                    continue;
                if (bestVersion == null || version.CompareTo(bestVersion) > 0)
                {
                    bestVersion = version;
                    bestRelease = release;
                }
            }

            return bestRelease;
        }

        private bool IsUsableRelease(JsonElement release)
        {
            bool draft = release.TryGetProperty("draft", out var draftElement) && draftElement.ValueKind == JsonValueKind.True;
            bool prerelease = release.TryGetProperty("prerelease", out var prereleaseElement) && prereleaseElement.ValueKind == JsonValueKind.True;
            return !draft && (_opts.IncludePrereleases || !prerelease);
        }

        private (string? Name, string? Url, string? Digest)? FindMatchingAsset(JsonElement release)
        {
            if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var asset in assets.EnumerateArray())
            {
                string name = GetString(asset, "name");
                if (!MatchesAssetName(name)) continue;
                return (
                    name,
                    GetOptionalString(asset, "browser_download_url"),
                    GetOptionalString(asset, "digest"));
            }

            return null;
        }

        private bool MatchesAssetName(string name)
        {
            string pattern = string.IsNullOrWhiteSpace(_opts.AssetNamePattern)
                ? _opts.AssetNameFilter
                : _opts.AssetNamePattern;
            if (string.IsNullOrWhiteSpace(pattern))
                return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

            if (!pattern.Contains('*') && !pattern.Contains('?'))
                return name.Contains(pattern, StringComparison.OrdinalIgnoreCase);

            string regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            return Regex.IsMatch(name, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        private static bool TryParseVersion(string? text, out ReleaseVersion version)
        {
            version = null!;
            if (string.IsNullOrWhiteSpace(text)) return false;
            Match match = VersionPattern.Match(text.Trim());
            if (!match.Success) return false;

            string[] parts = match.Groups["core"].Value.Split('.');
            int[] components = new int[4];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!int.TryParse(parts[i], out components[i])) return false;
            }

            string prerelease = match.Groups["pre"].Value;
            string[] identifiers = string.IsNullOrEmpty(prerelease) ? Array.Empty<string>() : prerelease.Split('.');
            if (identifiers.Any(string.IsNullOrEmpty)) return false;

            version = new ReleaseVersion { Components = components, Prerelease = identifiers };
            return true;
        }

        private static string GetString(JsonElement element, string property) =>
            GetOptionalString(element, property) ?? "";

        private static string? GetOptionalString(JsonElement element, string property) =>
            element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        private CachedResponse? LoadCachedResponse(string url)
        {
            if (ResponseCache.TryGetValue(url, out var memoryCache)) return memoryCache;
            try
            {
                string file = GetCacheFilePath(url);
                if (!File.Exists(file)) return null;
                var cached = JsonSerializer.Deserialize<CachedResponse>(File.ReadAllText(file));
                if (cached != null) ResponseCache[url] = cached;
                return cached;
            }
            catch { return null; }
        }

        private void SaveCachedResponse(string url, CachedResponse cached)
        {
            ResponseCache[url] = cached;
            try
            {
                Directory.CreateDirectory(_opts.ETagCacheDirectory);
                string file = GetCacheFilePath(url);
                string temp = file + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(cached));
                File.Move(temp, file, true);
            }
            catch { }
        }

        private string GetCacheFilePath(string url)
        {
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)));
            return Path.Combine(_opts.ETagCacheDirectory, key + ".json");
        }

        private static async Task VerifyDigestAsync(string file, string? digest, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(digest)) return;
            if (!digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The release asset uses an unsupported digest algorithm.");

            byte[] expected;
            try { expected = Convert.FromHexString(digest[7..]); }
            catch (FormatException ex) { throw new InvalidDataException("The release asset digest is invalid.", ex); }

            await using var stream = File.OpenRead(file);
            byte[] actual = await SHA256.HashDataAsync(stream, ct);
            if (!CryptographicOperations.FixedTimeEquals(actual, expected))
                throw new InvalidDataException("The release asset SHA-256 digest did not match.");
        }

        public void Dispose()
        {
            _disposed = true;
            _timer?.Dispose();
            _http.Dispose();
        }
    }
}