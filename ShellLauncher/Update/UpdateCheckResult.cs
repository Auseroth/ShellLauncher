namespace ShellLauncher
{
    public class UpdateCheckResult
    {
        public bool     UpdateAvailable { get; set; }
        public string?  TagName         { get; set; }
        public string?  DownloadUrl     { get; set; }
        public string?  AssetName       { get; set; }
        public string?  AssetDigest     { get; set; }
        public string?  ReleaseNotes    { get; set; }
        public Version? LatestVersion   { get; set; }
    }
}