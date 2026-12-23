using System.Text.Json.Serialization;
using PiWinImage.Linux;

namespace PiWinImage.Windows;

internal sealed record BackupUiPartition(
    string Path,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long Size,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long? Start,
    string? FsType,
    string? Uuid)
{
    public BackupPartitionSelection ToSelection() => new(Path, Size, Start, FsType, Uuid);
}

internal sealed record BackupUiSelection(
    string Path,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long Size,
    string? PartitionTable,
    BackupUiPartition[] Partitions);

[JsonSerializable(typeof(BackupUiSelection))]
[JsonSerializable(typeof(BackupRequest))]
[JsonSerializable(typeof(RestoreRequest))]
[JsonSerializable(typeof(int[]))]
internal partial class BackupJsonContext : JsonSerializerContext;
