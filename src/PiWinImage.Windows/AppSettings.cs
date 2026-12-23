using System.Text.Json.Serialization;

namespace PiWinImage.Windows;

public sealed class AppSettings
{
    public string? LastInstance { get; set; }
    public bool AutoConnect { get; set; }
    public string? ReaderBusId { get; set; }
    public string? ReaderVidPid { get; set; }
    public string? ReaderInstanceId { get; set; }
    public string? ReaderDescription { get; set; }
    public List<BackupLocation> BackupLocations { get; set; } = [];
    public string? LastBackupLocationPath { get; set; }
}

public sealed record BackupLocation(string Name, string Path);

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
internal partial class AppSettingsJsonContext : JsonSerializerContext;
