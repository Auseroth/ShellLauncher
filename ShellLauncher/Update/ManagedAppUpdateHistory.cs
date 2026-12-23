using System.IO;

namespace ShellLauncher
{
    public static class ManagedAppUpdateHistory
    {
        private static readonly object WriteLock = new();
        public static string FilePath { get; } = @"C:\ProgramData\ShellLauncher\managed_update_history.log";

        public static void Write(AppConfig app, string status, string details, Action<string>? onError = null)
        {
            string appName = app.Name ?? app.Path ?? "Unknown app";
            string entry = $"{DateTimeOffset.Now:O}\t{Sanitize(appName)}\t{Sanitize(status)}\t{Sanitize(details)}{Environment.NewLine}";
            try
            {
                lock (WriteLock)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                    File.AppendAllText(FilePath, entry);
                }
            }
            catch (Exception ex)
            {
                onError?.Invoke($"Managed-app update history could not be written: {ex.Message}");
            }
        }

        private static string Sanitize(string value) =>
            value.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
    }
}
