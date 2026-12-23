namespace PiWinImage.Linux;

public sealed record BackupPartitionSelection(string Path, long Size, long? Start, string? FsType, string? Uuid);
public sealed record BackupRequest(
    string VidPid,
    string[] Before,
    string ReaderPath,
    string UsbAddress,
    string DiskPath,
    long DiskSize,
    string? PartitionTable,
    BackupPartitionSelection[] Partitions);
