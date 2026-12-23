using System.IO;
using System.Text.Json;

namespace ShellLauncher
{
    public sealed class LauncherConfigDocument
    {
        public bool ShellTaskbarAutoHideEnabled { get; set; }
        public UpdateConfig UpdateSettings { get; set; } = new();
        public List<AppConfig> Apps { get; set; } = new();
    }

    public static class LauncherConfigStore
    {
        private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };
        private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

        public static LauncherConfigDocument Load(string path)
        {
            if (!File.Exists(path))
                return new LauncherConfigDocument { UpdateSettings = UpdateConfig.LoadLegacySidecar() };

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            LauncherConfigDocument result;
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                result = new LauncherConfigDocument
                {
                    Apps = JsonSerializer.Deserialize<List<AppConfig>>(document.RootElement.GetRawText(), ReadOptions) ?? new(),
                    UpdateSettings = UpdateConfig.LoadLegacySidecar()
                };
            }
            else if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                result = JsonSerializer.Deserialize<LauncherConfigDocument>(document.RootElement.GetRawText(), ReadOptions)
                    ?? new LauncherConfigDocument();
                result.Apps ??= new List<AppConfig>();
                if (!document.RootElement.TryGetProperty("UpdateSettings", out _) &&
                    !document.RootElement.TryGetProperty("updateSettings", out _))
                    result.UpdateSettings = UpdateConfig.LoadLegacySidecar();
            }
            else
            {
                throw new InvalidDataException("The configuration JSON must be an app array or a configuration object.");
            }

            return result;
        }

        public static bool SaveUpdateSettings(string path, UpdateConfig updateSettings)
        {
            try
            {
                LauncherConfigDocument config = Load(path);
                config.UpdateSettings = updateSettings;
                return Save(path, config);
            }
            catch
            {
                return false;
            }
        }

        public static bool Save(string path, LauncherConfigDocument config)
        {
            string tempPath = path + ".tmp";
            try
            {
                string? directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);
                File.WriteAllText(tempPath, JsonSerializer.Serialize(config, WriteOptions));
                File.Move(tempPath, path, true);
                return true;
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                return false;
            }
        }
    }
}
