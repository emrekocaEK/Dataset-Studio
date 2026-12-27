using DatasetStudio.Application.Abstractions;

namespace DatasetStudio.Infrastructure.Configuration;

public sealed class AppPaths : IAppPaths
{
    public string DataRoot { get; }
    public string RawDir { get; }
    public string UploadsDir { get; }
    public string ExportsDir { get; }
    public string VersionsDir { get; }
    public string KeysDir { get; }
    public string LogsDir { get; }
    public string ConfigFile { get; }
    public string InstanceFile { get; }

    public AppPaths()
    {
        var envRoot = Environment.GetEnvironmentVariable("DATASETSTUDIO_DATA_DIR");
        DataRoot = !string.IsNullOrWhiteSpace(envRoot)
            ? Path.GetFullPath(envRoot.Trim())
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DatasetStudio");

        RawDir = Path.Combine(DataRoot, "data", "raw");
        UploadsDir = Path.Combine(DataRoot, "data", "uploads");
        ExportsDir = Path.Combine(DataRoot, "data", "exports");
        VersionsDir = Path.Combine(DataRoot, "data", "versions");
        KeysDir = Path.Combine(DataRoot, "keys");
        LogsDir = Path.Combine(DataRoot, "logs");
        ConfigFile = Path.Combine(DataRoot, "config.json");
        InstanceFile = Path.Combine(DataRoot, "instance.json");

        EnsureDirectories();
    }

    private void EnsureDirectories()
    {
        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(RawDir);
        Directory.CreateDirectory(UploadsDir);
        Directory.CreateDirectory(ExportsDir);
        Directory.CreateDirectory(VersionsDir);
        Directory.CreateDirectory(KeysDir);
        Directory.CreateDirectory(LogsDir);
    }
}
