using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShellLauncher
{
    /// <summary>Global update settings stored in the unified launcher config.json.</summary>
    public class UpdateConfig : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        private bool _shellLauncherIcaclsEnabled;
        public bool ShellLauncherIcaclsEnabled
        {
            get => _shellLauncherIcaclsEnabled;
            set
            {
                if (_shellLauncherIcaclsEnabled == value) return;
                _shellLauncherIcaclsEnabled = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ShellLauncherIcaclsEnabled)));
            }
        }

        private bool _shellLauncherIcaclsConfigured;
        public bool ShellLauncherIcaclsConfigured
        {
            get => _shellLauncherIcaclsConfigured;
            set
            {
                if (_shellLauncherIcaclsConfigured == value) return;
                _shellLauncherIcaclsConfigured = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ShellLauncherIcaclsConfigured)));
            }
        }

        private string _icaclsAccount = "";
        public string IcaclsAccount
        {
            get => _icaclsAccount;
            set
            {
                if (_icaclsAccount == value) return;
                _icaclsAccount = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IcaclsAccount)));
            }
        }
        public string ShellLauncherIcaclsConfiguredSid { get; set; } = "";
        public string ShellLauncherIcaclsConfiguredPath { get; set; } = "";

        private bool _scheduledRestartEnabled;
        public bool ScheduledRestartEnabled
        {
            get => _scheduledRestartEnabled;
            set
            {
                if (_scheduledRestartEnabled == value) return;
                _scheduledRestartEnabled = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ScheduledRestartEnabled)));
            }
        }

        private bool _scheduledRestartPermissionGranted;
        public bool ScheduledRestartPermissionGranted
        {
            get => _scheduledRestartPermissionGranted;
            set
            {
                if (_scheduledRestartPermissionGranted == value) return;
                _scheduledRestartPermissionGranted = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ScheduledRestartPermissionGranted)));
            }
        }

        /// <summary>GitHub Releases API endpoint for this project.</summary>
        public string GithubReleasesUrl { get; set; } =
            "https://api.github.com/repos/Auseroth/ShellLauncher/releases/latest";

        public bool ShellLauncherAutoUpdateEnabled { get; set; }
        public bool ManagedAppAutoUpdateEnabled { get; set; }
        public string GitHubOwner { get; set; } = "Auseroth";
        public string GitHubRepo { get; set; } = "ShellLauncher";
        public string AssetNamePattern { get; set; } = "ShellLauncher*.exe";
        public int CheckIntervalHours { get; set; } = 24;
        public bool IncludePrereleases { get; set; }
        public int AppUpdaterTimeoutMinutes { get; set; } = 30;

        [JsonIgnore]
        public static string LegacyFilePath { get; } =
            @"C:\ProgramData\ShellLauncher\update_config.json";

        [JsonIgnore]
        public static string DefaultConfigPath { get; } =
            @"C:\ProgramData\ShellLauncher\config.json";

        public static UpdateConfig Load() => Load(DefaultConfigPath);

        public static UpdateConfig Load(string configPath)
        {
            try
            {
                if (File.Exists(configPath))
                {
                    using JsonDocument document = JsonDocument.Parse(File.ReadAllText(configPath));
                    if (document.RootElement.ValueKind == JsonValueKind.Object &&
                        (document.RootElement.TryGetProperty("UpdateSettings", out JsonElement settings) ||
                         document.RootElement.TryGetProperty("updateSettings", out settings)))
                    {
                        return JsonSerializer.Deserialize<UpdateConfig>(settings.GetRawText()) ?? new UpdateConfig();
                    }
                }
            }
            catch { }

            return LoadLegacySidecar();
        }

        internal static UpdateConfig LoadLegacySidecar()
        {
            try
            {
                if (File.Exists(LegacyFilePath))
                    return JsonSerializer.Deserialize<UpdateConfig>(File.ReadAllText(LegacyFilePath)) ?? new UpdateConfig();
            }
            catch { }
            return new UpdateConfig();
        }

        public bool Save() => LauncherConfigStore.SaveUpdateSettings(DefaultConfigPath, this);
        public bool Save(string configPath) => LauncherConfigStore.SaveUpdateSettings(configPath, this);

        public static void MigrateLegacySidecar(string configPath)
        {
            if (!File.Exists(LegacyFilePath)) return;
            try
            {
                LauncherConfigDocument current = LauncherConfigStore.Load(configPath);
                if (current.UpdateSettings.ManagedAppAutoUpdateEnabled || current.UpdateSettings.ShellLauncherAutoUpdateEnabled)
                    return;
                var settings = JsonSerializer.Deserialize<UpdateConfig>(File.ReadAllText(LegacyFilePath));
                if (settings is not null)
                    LauncherConfigStore.SaveUpdateSettings(configPath, settings);
            }
            catch { }
        }
    }
}