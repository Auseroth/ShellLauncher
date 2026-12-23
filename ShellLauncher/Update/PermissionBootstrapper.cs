using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace ShellLauncher
{
    internal static class PermissionBootstrapper
    {
        private const string LogFilePath = @"C:\ProgramData\ShellLauncher\log.txt";

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool LookupAccountSid(string? systemName, byte[] sid, StringBuilder? name,
            ref uint nameLength, StringBuilder? domain, ref uint domainLength, out int sidType);

        private sealed class AclRequest
        {
            public string Sid { get; set; } = "";
            public string[] Directories { get; set; } = Array.Empty<string>();
            public bool ConfigureRestart { get; set; }
        }

        private sealed class AclTarget
        {
            public string Directory { get; set; } = "";
            public List<AppConfig> Apps { get; } = new();
            public bool IsShellLauncher { get; set; }
            public bool IsShellLauncherData { get; set; }
        }

        public static bool Configure(
            List<AppConfig> apps,
            string configPath,
            UpdateConfig updateConfig,
            Action<string>? log = null)
        {
            void WriteLog(string message)
            {
                if (log != null)
                {
                    log(message);
                    return;
                }

                try { File.AppendAllText(LogFilePath, $"{DateTime.Now:HH:mm:ss} - {message}{Environment.NewLine}"); }
                catch { }
            }

            bool targetConfigurationValid = true;
            var targets = new Dictionary<string, AclTarget>(StringComparer.OrdinalIgnoreCase);

            foreach (var app in apps.Where(app => app.IcaclsEnabled))
            {
                if (string.IsNullOrWhiteSpace(app.InstallPath))
                {
                    WriteLog($"ICACLS is enabled for '{app.Name}', but no install folder is configured.");
                    targetConfigurationValid = false;
                    continue;
                }

                AddTarget(app.InstallPath, app, false);
            }

            string shellDirectory = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory);
            string shellDataDirectory = Path.GetFullPath(Path.GetDirectoryName(LogFilePath)!);
            if (updateConfig.ShellLauncherIcaclsEnabled)
            {
                AddTarget(shellDirectory, null, true);
                AddTarget(shellDataDirectory, null, false, isShellLauncherData: true);
            }

            bool restartPending = updateConfig.ScheduledRestartEnabled && !updateConfig.ScheduledRestartPermissionGranted;
            if (targets.Count == 0 && !restartPending)
                return targetConfigurationValid;

            string sidValue = "";
            if (targets.Values.Any(target => target.Apps.Count > 0 || target.IsShellLauncher || target.IsShellLauncherData))
            {
                if (!TryResolveUserSid(updateConfig.IcaclsAccount, out SecurityIdentifier? accountSid, out string accountError))
                {
                    WriteLog(accountError);
                    System.Windows.MessageBox.Show(accountError, "ICACLS Account Required",
                        System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                    return false;
                }
                sidValue = accountSid!.Value;
            }
            var pending = new List<AclTarget>();
            foreach (var target in targets.Values)
            {
                if (!Directory.Exists(target.Directory))
                {
                    WriteLog($"Permission setup skipped; install directory does not exist: {target.Directory}");
                    targetConfigurationValid = false;
                    continue;
                }

                bool markerMatches = (!target.IsShellLauncher ||
                    (updateConfig.ShellLauncherIcaclsConfigured &&
                     string.Equals(updateConfig.ShellLauncherIcaclsConfiguredSid, sidValue, StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(updateConfig.ShellLauncherIcaclsConfiguredPath, target.Directory, StringComparison.OrdinalIgnoreCase))) &&
                    target.Apps.All(app => app.IcaclsConfigured &&
                        string.Equals(app.IcaclsConfiguredSid, sidValue, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(app.IcaclsConfiguredPath, target.Directory, StringComparison.OrdinalIgnoreCase));
                if (!markerMatches || !HasAccountModifyAccess(target.Directory, sidValue))
                    pending.Add(target);
            }

            bool shellSetupPending = updateConfig.ShellLauncherIcaclsEnabled &&
                (!targets.ContainsKey(shellDirectory) || !targets.ContainsKey(shellDataDirectory) ||
                 !Directory.Exists(shellDirectory) || !Directory.Exists(shellDataDirectory) ||
                 pending.Any(target => target.IsShellLauncher || target.IsShellLauncherData));
            if (shellSetupPending && updateConfig.ShellLauncherIcaclsConfigured)
            {
                updateConfig.ShellLauncherIcaclsConfigured = false;
                if (!updateConfig.Save(configPath))
                    WriteLog("ShellLauncher incomplete permission status could not be saved to config.json.");
            }

            if (pending.Count == 0 && !restartPending)
                return targetConfigurationValid;

            if (pending.Count > 0)
            {
                string directoryList = string.Join(Environment.NewLine, pending.Select(target => $"• {target.Directory}"));
                if (System.Windows.MessageBox.Show(
                        $"ICACLS will grant Modify access to '{updateConfig.IcaclsAccount}' on these folders and their contents:{Environment.NewLine}{Environment.NewLine}{directoryList}{Environment.NewLine}{Environment.NewLine}Continue?",
                        "Confirm ICACLS Permissions",
                        System.Windows.MessageBoxButton.YesNo,
                        System.Windows.MessageBoxImage.Warning) != System.Windows.MessageBoxResult.Yes)
                {
                    WriteLog("ICACLS permission setup was declined; completion flags were not changed.");
                    return false;
                }
            }

            string payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new AclRequest
            {
                Sid = sidValue,
                Directories = pending.Select(target => target.Directory).ToArray(),
                ConfigureRestart = restartPending
            }));

            if (IsElevated())
            {
                if (RunElevated(payload) != 0)
                {
                    WriteLog("Permission setup failed in the already-elevated process.");
                    return false;
                }
            }
            else
            {
                try
                {
                    string executable = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName
                        ?? throw new InvalidOperationException("Could not locate ShellLauncher.exe.");
                    using var elevated = Process.Start(new ProcessStartInfo
                    {
                        FileName = executable,
                        Arguments = $"/apply-acl {payload}",
                        Verb = "runas",
                        UseShellExecute = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    });
                    if (elevated == null)
                    {
                        WriteLog("Permission setup failed to start its elevated batch process.");
                        return false;
                    }
                    elevated.WaitForExit();
                    if (elevated.ExitCode != 0)
                    {
                        WriteLog($"Permission/restart setup failed with exit code {elevated.ExitCode}; completion flags were not changed.");
                        return false;
                    }
                }
                catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    WriteLog("Permission setup was cancelled at the UAC prompt; completion flags were not changed.");
                    return false;
                }
                catch (Exception ex)
                {
                    WriteLog($"Permission setup failed: {ex.Message}");
                    return false;
                }
            }

            bool appFlagsChanged = false;
            bool allVerified = true;
            foreach (var target in pending)
            {
                if (!HasAccountModifyAccess(target.Directory, sidValue))
                {
                    WriteLog($"Configured account Modify permission verification failed: {target.Directory}");
                    targetConfigurationValid = false;
                    allVerified = false;
                    continue;
                }

                foreach (var app in target.Apps)
                {
                    app.IcaclsConfigured = true;
                    app.IcaclsConfiguredSid = sidValue;
                    app.IcaclsConfiguredPath = target.Directory;
                    appFlagsChanged = true;
                }
                WriteLog($"Modify permission verified for '{updateConfig.IcaclsAccount}' on {target.Directory}");
            }

            if (shellSetupPending && targets.ContainsKey(shellDirectory) && targets.ContainsKey(shellDataDirectory) &&
                Directory.Exists(shellDirectory) && Directory.Exists(shellDataDirectory) &&
                HasAccountModifyAccess(shellDirectory, sidValue) && HasAccountModifyAccess(shellDataDirectory, sidValue))
            {
                updateConfig.ShellLauncherIcaclsConfigured = true;
                updateConfig.ShellLauncherIcaclsConfiguredSid = sidValue;
                updateConfig.ShellLauncherIcaclsConfiguredPath = shellDirectory;
            }

            bool settingsSaved = true;
            if (restartPending)
            {
                updateConfig.ScheduledRestartPermissionGranted = true;
                if (!updateConfig.Save(configPath))
                {
                    updateConfig.ScheduledRestartPermissionGranted = false;
                    WriteLog("Scheduled restart completion could not be saved to config.json.");
                    settingsSaved = false;
                }
            }
            if (appFlagsChanged && !SaveAppConfig(configPath, apps))
            {
                WriteLog("App permission completion flags could not be saved to config.json.");
                settingsSaved = false;
            }
            if (shellSetupPending && updateConfig.ShellLauncherIcaclsConfigured && !updateConfig.Save(configPath))
            {
                WriteLog("ShellLauncher permission completion flag could not be saved to config.json.");
                settingsSaved = false;
            }
            return targetConfigurationValid && allVerified && settingsSaved &&
                (!updateConfig.ShellLauncherIcaclsEnabled || updateConfig.ShellLauncherIcaclsConfigured);

            void AddTarget(string path, AppConfig? app, bool isShellLauncher, bool isShellLauncherData = false)
            {
                string fullPath;
                try
                {
                    fullPath = Path.GetFullPath(path);
                    if (File.Exists(fullPath))
                        fullPath = Path.GetDirectoryName(fullPath) ?? fullPath;
                }
                catch (Exception ex)
                {
                    WriteLog($"Permission setup skipped invalid install path '{path}': {ex.Message}");                    targetConfigurationValid = false;
                    return;
                }

                if (!IsAllowedInstallPath(fullPath, isShellLauncher || isShellLauncherData))
                {
                    WriteLog($"Permission setup skipped path outside Program Files or ShellLauncher folders: {fullPath}");
                    targetConfigurationValid = false;
                    return;
                }

                if (!targets.TryGetValue(fullPath, out var target))
                {
                    target = new AclTarget { Directory = fullPath };
                    targets.Add(fullPath, target);
                }

                if (app != null && !target.Apps.Contains(app))
                    target.Apps.Add(app);
                target.IsShellLauncher |= isShellLauncher;
                target.IsShellLauncherData |= isShellLauncherData;
            }
        }

        public static int RunElevated(string payload)
        {
            try
            {
                var request = JsonSerializer.Deserialize<AclRequest>(Convert.FromBase64String(payload));
                if (request == null || (request.Directories.Length == 0 && !request.ConfigureRestart))
                    return 2;

                string? sidValue = null;
                if (request.Directories.Length > 0)
                {
                    var sid = new SecurityIdentifier(request.Sid);
                    if (!IsUserSid(sid))
                        return 2;
                    sidValue = sid.Value;
                }

                bool succeeded = true;
                if (request.Directories.Length > 0)
                {
                    string icacls = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "icacls.exe");
                    foreach (string directory in request.Directories.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        string fullPath = Path.GetFullPath(directory);
                        if (!Directory.Exists(fullPath) || !IsAllowedInstallPath(fullPath, true))
                        {
                            File.AppendAllText(LogFilePath, $"{DateTime.Now:HH:mm:ss} - Elevated permission setup rejected path: {fullPath}{Environment.NewLine}");
                            succeeded = false;
                            continue;
                        }

                        using var process = Process.Start(new ProcessStartInfo
                        {
                            FileName = icacls,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            ArgumentList =
                            {
                                fullPath,
                                "/grant",
                                $"*{sidValue}:(OI)(CI)M",
                                "/T",
                                "/C",
                                "/Q"
                            }
                        });

                        if (process == null)
                        {
                            succeeded = false;
                            continue;
                        }

                        process.WaitForExit();
                        if (process.ExitCode != 0)
                        {
                            File.AppendAllText(LogFilePath, $"{DateTime.Now:HH:mm:ss} - icacls failed for {fullPath} with exit code {process.ExitCode}{Environment.NewLine}");
                            succeeded = false;
                        }
                    }
                }

                if (request.ConfigureRestart && ScheduledRestartTaskManager.ConfigureElevated() != 0)
                    succeeded = false;

                return succeeded ? 0 : 1;
            }
            catch (Exception ex)
            {
                try
                {
                    File.AppendAllText(LogFilePath, $"{DateTime.Now:HH:mm:ss} - Elevated permission setup error: {ex}{Environment.NewLine}");
                }
                catch { }
                return 1;
            }
        }

        private static bool HasAccountModifyAccess(string directory, string sid)
        {
            try
            {
                var security = new DirectoryInfo(directory).GetAccessControl(AccessControlSections.Access);
                var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
                var accountSid = new SecurityIdentifier(sid);
                const InheritanceFlags requiredInheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                return rules.OfType<FileSystemAccessRule>().Any(rule =>
                    rule.IdentityReference.Equals(accountSid) &&
                    rule.AccessControlType == AccessControlType.Allow &&
                    (rule.FileSystemRights & FileSystemRights.Modify) == FileSystemRights.Modify &&
                    (rule.InheritanceFlags & requiredInheritance) == requiredInheritance &&
                    (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return false;
            }
        }

        private static bool TryResolveUserSid(string account, out SecurityIdentifier? sid, out string error)
        {
            sid = null;
            if (string.IsNullOrWhiteSpace(account))
            {
                error = "Enter a dedicated Windows user account before enabling ICACLS permission setup.";
                return false;
            }

            try
            {
                string accountName = account.Trim().Replace('/', '\\');
                if (accountName.StartsWith(@".\", StringComparison.Ordinal))
                    accountName = Environment.MachineName + accountName.Substring(1);
                sid = (SecurityIdentifier)new NTAccount(accountName).Translate(typeof(SecurityIdentifier));
                if (!IsUserSid(sid))
                {
                    error = "Select a Windows user account, not a group or system account.";
                    sid = null;
                    return false;
                }

                error = "";
                return true;
            }
            catch (Exception ex)
            {
                error = $"Could not resolve Windows account '{account}': {ex.Message}";
                return false;
            }
        }

        private static bool IsUserSid(SecurityIdentifier sid)
        {
            var bytes = new byte[sid.BinaryLength];
            sid.GetBinaryForm(bytes, 0);
            uint nameLength = 0;
            uint domainLength = 0;
            LookupAccountSid(null, bytes, null, ref nameLength, null, ref domainLength, out _);
            if (Marshal.GetLastWin32Error() != 122 || nameLength == 0)
                return false;

            var name = new StringBuilder((int)nameLength);
            var domain = new StringBuilder((int)domainLength);
            return LookupAccountSid(null, bytes, name, ref nameLength, domain, ref domainLength, out int sidType)
                && sidType == 1;
        }

        private static bool IsAllowedInstallPath(string path, bool allowShellLauncherDirectory)
        {
            string fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string shellDirectory = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string shellDataDirectory = Path.GetFullPath(Path.GetDirectoryName(LogFilePath)!).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (allowShellLauncherDirectory &&
                (fullPath.Equals(shellDirectory, StringComparison.OrdinalIgnoreCase) ||
                 fullPath.Equals(shellDataDirectory, StringComparison.OrdinalIgnoreCase)))
                return true;

            string[] roots =
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            };

            return roots.Where(root => !string.IsNullOrWhiteSpace(root)).Any(root => IsChildPath(fullPath, root));
        }

        private static bool IsChildPath(string path, string root)
        {
            string relative = Path.GetRelativePath(Path.GetFullPath(root), path);
            return relative != "." && relative != ".." &&
                   !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                   !Path.IsPathRooted(relative);
        }

        private static bool SaveAppConfig(string configPath, List<AppConfig> apps)
        {
            string tempPath = configPath + ".tmp";
            try
            {
                LauncherConfigDocument config = LauncherConfigStore.Load(configPath);
                config.Apps = apps;
                if (!LauncherConfigStore.Save(configPath, config))
                    throw new IOException("Unified config save failed.");
                return true;
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                return false;
            }
        }

        private static bool IsElevated()
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }
}
