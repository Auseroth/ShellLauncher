using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Principal;

namespace ShellLauncher
{
    internal static class ScheduledRestartTaskManager
    {
        public const string WarningTaskName = "\\ShellLauncherRestartWarning";
        public const string EnforcementTaskName = "\\ShellLauncherMandatoryRestart";

        public static int ConfigureElevated()
        {
            if (!IsElevated())
                return 2;

            string schtasks = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe");
            string powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            string configPath = @"C:\ProgramData\ShellLauncher\config.json";
            string shutdown = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "shutdown.exe");
            string enforcementScript = $"$c=Get-Content -Raw '{configPath}'|ConvertFrom-Json;if($c.UpdateSettings.ScheduledRestartEnabled -and $c.UpdateSettings.ScheduledRestartPermissionGranted){{& '{shutdown}' /r /f /t 0 /d p:0:0 /c 'ShellLauncher mandatory daily restart'}}";
            return CreateDailyTask(schtasks, powershell, EnforcementTaskName, "00:10", enforcementScript);
        }

        private static int CreateDailyTask(string schtasks, string powershell, string taskName, string time, string script)
        {
            string encodedScript = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
            string arguments = $"-NoProfile -NonInteractive -EncodedCommand {encodedScript}";
            string xml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <Triggers>
    <CalendarTrigger>
      <StartBoundary>2000-01-01T{time}:00</StartBoundary>
      <Enabled>true</Enabled>
      <ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>
    </CalendarTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>S-1-5-18</UserId>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <StartWhenAvailable>false</StartWhenAvailable>
    <Enabled>true</Enabled>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{System.Security.SecurityElement.Escape(powershell)}</Command>
      <Arguments>{System.Security.SecurityElement.Escape(arguments)}</Arguments>
    </Exec>
  </Actions>
</Task>";
            string xmlPath = Path.Combine(Path.GetTempPath(), $"slrestart_{Guid.NewGuid():N}.xml");
            File.WriteAllText(xmlPath, xml, System.Text.Encoding.Unicode);
            try
            {
                using var create = Process.Start(new ProcessStartInfo
                {
                    FileName = schtasks,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    ArgumentList = { "/Create", "/TN", taskName, "/XML", xmlPath, "/F" }
                });
                if (create == null)
                    return 1;
                string output = create.StandardOutput.ReadToEnd() + create.StandardError.ReadToEnd();
                create.WaitForExit();
                if (create.ExitCode != 0)
                {
                    try { File.AppendAllText(@"C:\ProgramData\ShellLauncher\log.txt", $"{DateTime.Now:HH:mm:ss} - Restart task creation failed ({create.ExitCode}): {output.Trim()}{Environment.NewLine}"); } catch { }
                    return create.ExitCode;
                }
            }
            finally
            {
                try { File.Delete(xmlPath); } catch { }
            }

            using var verify = Process.Start(new ProcessStartInfo
            {
                FileName = schtasks,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "/Query", "/TN", taskName }
            });
            if (verify == null)
                return 1;
            verify.WaitForExit();
            return verify.ExitCode;
        }


        private static bool IsElevated()
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }
}
