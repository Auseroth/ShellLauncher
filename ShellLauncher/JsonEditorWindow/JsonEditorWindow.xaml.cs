using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ShellLauncher
{
    public partial class JsonEditorWindow : Window, System.ComponentModel.INotifyPropertyChanged
    {
        public ObservableCollection<AppConfig> AppConfigs { get; set; }
        public bool LaunchAfterSave   { get; private set; } = false;
        public bool ShutdownAfterKill { get; private set; } = false;

        private readonly string _filePath;
        private readonly Dictionary<string, int>? _launchedPids;
        private readonly Action? _onKillComplete;
        private readonly string? _iconPath;
        private readonly UpdateService? _updateService;
        private readonly UpdateConfig _updateConfig;
        private bool _isGlobalManagedUpdateEnabled;

        public UpdateConfig UpdateSettings => _updateConfig;

        public bool IsGlobalManagedUpdateEnabled
        {
            get => _isGlobalManagedUpdateEnabled;
            private set
            {
                if (_isGlobalManagedUpdateEnabled == value) return;
                _isGlobalManagedUpdateEnabled = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsGlobalManagedUpdateEnabled)));
            }
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public JsonEditorWindow(
            string filePath,
            List<AppConfig> defaultConfigs,
            string? iconPath = null,
            Dictionary<string, int>? launchedPids = null,
            Action? onKillComplete = null,
            UpdateService? updateService = null,
            UpdateConfig? updateConfig = null)
        {
            InitializeComponent();
            _filePath       = filePath;
            _launchedPids   = launchedPids;
            _onKillComplete = onKillComplete;
            _iconPath       = iconPath;
            _updateService  = updateService;
            var configDocument = LauncherConfigStore.Load(filePath);
            _updateConfig   = updateConfig ?? configDocument.UpdateSettings;
            TaskbarAutoHideCheckBox.IsChecked = configDocument.ShellTaskbarAutoHideEnabled;
            AppConfigs      = new ObservableCollection<AppConfig>(defaultConfigs);
            _updateConfig.PropertyChanged += UpdateConfig_PropertyChanged;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(UpdateSettings)));
            ShellLauncherAutoUpdateCheckBox.IsChecked = _updateConfig.ShellLauncherAutoUpdateEnabled;
            IsGlobalManagedUpdateEnabled = _updateConfig.ManagedAppAutoUpdateEnabled;
            GlobalManagedUpdatesCheckBox.IsChecked = IsGlobalManagedUpdateEnabled;
            UpdateIntervalTextBox.Text = _updateConfig.CheckIntervalHours.ToString();
            AppList.ItemsSource = AppConfigs;

            if (iconPath != null && File.Exists(iconPath))
                Icon = new BitmapImage(new System.Uri(iconPath, System.UriKind.Absolute));
        }

        protected override void OnClosed(EventArgs e)
        {
            _updateConfig.PropertyChanged -= UpdateConfig_PropertyChanged;
            base.OnClosed(e);
        }

        private void UpdateConfig_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(UpdateConfig.IcaclsAccount)) return;
            _updateConfig.ShellLauncherIcaclsConfigured = false;
            foreach (var app in AppConfigs)
                app.IcaclsConfigured = false;
        }

        private void GlobalManagedUpdates_Changed(object sender, RoutedEventArgs e)
        {
            if (GlobalManagedUpdatesCheckBox is null)
                return;

            IsGlobalManagedUpdateEnabled = GlobalManagedUpdatesCheckBox.IsChecked == true;
            _updateConfig.ManagedAppAutoUpdateEnabled = IsGlobalManagedUpdateEnabled;
        }

        private void AddApplication_Click(object sender, RoutedEventArgs e)
        {
            AppConfigs.Add(new AppConfig { Name = "", Path = "", Args = "" });
        }

        private void RemoveApplication_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Button btn && btn.Tag is AppConfig app)
                AppConfigs.Remove(app);
        }

        private void ReadVersion_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not AppConfig app)
                return;

            if (TryGetInstalledAssemblyVersion(app, out Version version, out string error))
                app.DetectedVersion = FormatAssemblyVersion(version);
            else
                app.DetectedVersion = error;
        }

        private static bool TryGetInstalledAssemblyVersion(AppConfig app, out Version version, out string error)
        {
            version = null!;
            string executable = Environment.ExpandEnvironmentVariables(
                string.IsNullOrWhiteSpace(app.VersionExePath) ? app.Path ?? "" : app.VersionExePath).Trim();
            if (!File.Exists(executable) && !System.IO.Path.IsPathRooted(executable))
            {
                executable = Environment.GetEnvironmentVariable("PATH")?
                    .Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                    .Select(directory => System.IO.Path.Combine(directory.Trim(), executable))
                    .FirstOrDefault(File.Exists) ?? executable;
            }

            if (!File.Exists(executable))
            {
                error = "Executable not found";
                return false;
            }

            string[] candidates = { executable, System.IO.Path.ChangeExtension(executable, ".dll") };
            foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!File.Exists(candidate))
                    continue;

                try
                {
                    Version? assemblyVersion = AssemblyName.GetAssemblyName(candidate).Version;
                    if (assemblyVersion is not null)
                    {
                        version = assemblyVersion;
                        error = "";
                        return true;
                    }
                }
                catch (BadImageFormatException) { }
                catch (FileLoadException) { }
            }

            error = "Managed assembly version unavailable";
            return false;
        }

        private static string FormatAssemblyVersion(Version version) =>
            version.Revision == 0 ? $"{version.Major}.{version.Minor}.{version.Build}" : version.ToString();

        private async void CheckAppUpdates_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not AppConfig app)
                return;

            ManagedAppUpdateHistory.Write(app, "ManualCheckStarted", $"Repository {app.GitHubOwner}/{app.GitHubRepo}");
            if (!TryGetInstalledAssemblyVersion(app, out Version currentVersion, out string error))
            {
                ManagedAppUpdateHistory.Write(app, "ManualCheckSkipped", error);
                MessageBox.Show(error, "Version Unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (string.IsNullOrWhiteSpace(app.GitHubRepo))
            {
                ManagedAppUpdateHistory.Write(app, "ManualCheckSkipped", "GitHub repository is not configured");
                MessageBox.Show("Enter a GitHub repository before checking for updates.", "Repository Required",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            button.IsEnabled = false;
            string originalContent = button.Content?.ToString() ?? "Check for updates";
            string operation = "check";
            button.Content = "Checking…";
            try
            {
                using var updater = new GitHubUpdater(new GitHubUpdaterOptions
                {
                    GitHubOwner = app.GitHubOwner,
                    GitHubRepo = app.GitHubRepo,
                    AssetNamePattern = app.AssetNamePattern ?? "",
                    CurrentVersion = currentVersion,
                    CurrentVersionText = FormatAssemblyVersion(currentVersion),
                    DownloadDirectory = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "ShellLauncher", "updates"),
                    ETagCacheDirectory = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "ShellLauncher", "update_cache"),
                    UserAgent = "ShellLauncher"
                });

                UpdateCheckResult? result = await updater.CheckForUpdateAsync();
                if (result is null)
                {
                    ManagedAppUpdateHistory.Write(app, "ManualCheckFailed", "GitHub release check returned no result");
                    MessageBox.Show("Could not check this repository. Verify the owner, repository, release tags, and network connection.",
                        "Update Check Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                else if (result.UpdateAvailable)
                {
                    ManagedAppUpdateHistory.Write(app, "ManualUpdateAvailable",
                        $"Installed AssemblyVersion {FormatAssemblyVersion(currentVersion)}; release {result.TagName}");
                    if (string.IsNullOrWhiteSpace(result.DownloadUrl) || string.IsNullOrWhiteSpace(result.AssetName))
                    {
                        MessageBox.Show("An update is available, but no release asset matches the configured asset name pattern.",
                            "Update Asset Not Found", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    string extension = System.IO.Path.GetExtension(result.AssetName);
                    if (!extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
                        !extension.Equals(".msi", StringComparison.OrdinalIgnoreCase))
                    {
                        MessageBox.Show($"The selected release asset type '{extension}' cannot be launched as an installer.",
                            "Unsupported Update Asset", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    MessageBoxResult confirmation = MessageBox.Show(
                        $"Version {result.TagName} is available for {app.Name ?? app.GitHubRepo}.\n" +
                        $"Installed AssemblyVersion: {FormatAssemblyVersion(currentVersion)}\n" +
                        $"Asset: {result.AssetName}\n\nDownload and launch this installer now?",
                        "Update Available", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (confirmation != MessageBoxResult.Yes)
                        return;

                    operation = "download";
                    var progress = new Progress<double>(value =>
                        button.Content = $"Downloading {value:P0}…");
                    button.Content = "Downloading…";
                    string? installerPath = await updater.DownloadInstallerAsync(result, progress);
                    if (string.IsNullOrWhiteSpace(installerPath) || !File.Exists(installerPath))
                        throw new InvalidOperationException("The update installer was not downloaded.");
                    ManagedAppUpdateHistory.Write(app, "ManualDownloadCompleted", $"Release {result.TagName}; asset {result.AssetName}");

                    operation = "launch";
                    updater.LaunchInstaller(installerPath);
                    ManagedAppUpdateHistory.Write(app, "ManualInstallerLaunched", $"Release {result.TagName}; asset {result.AssetName}");
                    MessageBox.Show($"Downloaded and launched {result.AssetName}. Follow the installer to complete the update.",
                        "Installer Launched", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    ManagedAppUpdateHistory.Write(app, "ManualNoUpdate",
                        $"Installed AssemblyVersion {FormatAssemblyVersion(currentVersion)}; latest release {result.TagName}");
                    MessageBox.Show($"No update available. Installed AssemblyVersion: {FormatAssemblyVersion(currentVersion)}; latest release: {result.TagName}.",
                        "No Update Available", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                ManagedAppUpdateHistory.Write(app, $"Manual{operation}Failed", ex.Message);
                string title = operation == "download" ? "Update Download Failed" :
                    operation == "launch" ? "Installer Launch Failed" : "Update Check Failed";
                MessageBox.Show($"Could not {operation} the update:\n\n{ex.Message}", title,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                button.Content = originalContent;
                button.IsEnabled = true;
            }
        }

        private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                if (child is T match)
                    yield return match;

                foreach (T descendant in FindVisualChildren<T>(child))
                    yield return descendant;
            }
        }

        private bool TrySave()
        {
            try
            {
                AppList.UpdateLayout();
                foreach (var textBox in FindVisualChildren<TextBox>(AppList)
                             .Where(box => box.Tag is string tag &&
                                           (tag == "UpdateSuccessExitCode" || tag == "UpdateFailureExitCode")))
                {
                    textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
                    if (Validation.GetHasError(textBox))
                    {
                        MessageBox.Show("Exit codes must be unsigned 32-bit integers.", "Invalid Exit Code",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
                        textBox.Focus();
                        return false;
                    }
                }

                if (!int.TryParse(UpdateIntervalTextBox.Text, out int intervalHours) || intervalHours < 1 || intervalHours > 720)
                {
                    MessageBox.Show("Enter an update check interval from 1 to 720 hours.", "Invalid Check Interval",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    UpdateIntervalTextBox.Focus();
                    return false;
                }

                _updateConfig.ShellLauncherAutoUpdateEnabled = ShellLauncherAutoUpdateCheckBox.IsChecked == true;
                _updateConfig.ManagedAppAutoUpdateEnabled = GlobalManagedUpdatesCheckBox.IsChecked == true;
                _updateConfig.CheckIntervalHours = intervalHours;
                var document = new LauncherConfigDocument
                {
                    ShellTaskbarAutoHideEnabled = TaskbarAutoHideCheckBox.IsChecked == true,
                    UpdateSettings = _updateConfig,
                    Apps = AppConfigs.ToList()
                };
                if (!LauncherConfigStore.Save(_filePath, document))
                    throw new IOException("The unified configuration file could not be saved.");

                RestartCountdownWindow.UpdateForConfig(_filePath, _updateConfig);
                if (!PermissionBootstrapper.Configure(AppConfigs.ToList(), _filePath, _updateConfig))
                {
                    MessageBox.Show(
                        "Setup was not completed. The configuration was saved, but an enabled permission or scheduled restart setup remains incomplete. Review the settings and retry.",
                        "Setup Incomplete",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to save configuration:\n\n{ex.Message}", "Save Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }

        private void SaveAndClose_Click(object sender, RoutedEventArgs e)
        {
            if (!TrySave()) return;
            MessageBox.Show("Configuration saved successfully!", "Success",
                MessageBoxButton.OK, MessageBoxImage.Information);
            LaunchAfterSave = false;
            Close();
        }

        private void SaveAndLaunch_Click(object sender, RoutedEventArgs e)
        {
            if (!TrySave()) return;
            MessageBox.Show("Configuration saved. ShellLauncher will now start monitoring.", "Saved - Launching",
                MessageBoxButton.OK, MessageBoxImage.Information);
            LaunchAfterSave = true;
            Close();
        }

        private void CloseAllApps_Click(object sender, RoutedEventArgs e)
        {
            if (_launchedPids == null || _launchedPids.Count == 0)
            {
                MessageBox.Show("No tracked applications to close.", "Close All Apps",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var result = MessageBox.Show(
                $"This will close all {_launchedPids.Count} monitored application(s), ShellTaskbar, and ShellLauncher itself.\n\nContinue?",
                "Close All Apps",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result != MessageBoxResult.Yes) return;

            int killed = 0;
            foreach (var kvp in _launchedPids)
            {
                try
                {
                    var proc = Process.GetProcessById(kvp.Value);
                    if (!proc.HasExited) { proc.Kill(); killed++; }
                }
                catch { }
            }

            foreach (var p in Process.GetProcessesByName("ShellTaskbar"))
            {
                try { p.Kill(); killed++; } catch { }
            }

            _launchedPids.Clear();
            _onKillComplete?.Invoke();

            ShutdownAfterKill = true;
            Close();
        }

        private void Updates_Click(object sender, RoutedEventArgs e)
        {
            var config       = _updateConfig;
            var service      = _updateService;
            bool ownsService = service is null;

            if (ownsService)
            {
                service = new UpdateService(_ => { });
                service.Configure(config);
            }

            var win = new UpdateSettingsWindow(service!, config, _iconPath) { Owner = this };
            win.ShowDialog();
            if (config.Save(_filePath))
                _updateService?.Configure(config);
            else
                MessageBox.Show("Could not save global update settings to config.json.", "Save Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);

            if (ownsService)
                service!.Dispose();
        }

        private void Help_Click(object sender, RoutedEventArgs e)
        {
            MessageBox.Show(
                "SHELLLAUNCHER - CONFIGURATION HELP\n\n" +
                "Global Managed App Updates enables automatic checks; each app must also have Auto-update enabled.\n\n" +
                "COLUMNS\n" +
                "Name              Display name shown in logs and the taskbar button.\n" +
                "Path              Full path or filename of the executable.\n" +
                "Arguments         Command-line args passed to the executable.\n" +
                "Hide from Taskbar When checked, the app runs silently with no taskbar button.\n" +
                "Launch Mode       Monitor=launch+restart, RunOnce=launch once, NoLaunch=taskbar only.\n" +
                "Depends On        Enter the exact Name of another app. This app launches once\n" +
                "                  per parent session. Disables Launch Mode (always Monitor).\n\n" +
                "HOTKEYS\n" +
                "Ctrl+Shift+Alt+S  Show/hide the console status window.\n" +
                "Ctrl+Shift+Alt+C  Open this config editor at any time.\n\n" +
                "Config file:  C:\\ProgramData\\ShellLauncher\\config.json",
                "ShellLauncher Help",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }
}