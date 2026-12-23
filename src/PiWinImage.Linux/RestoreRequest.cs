namespace PiWinImage.Linux;

public sealed record RestoreRequest(
    string VidPid,
    string[] Before,
    string ReaderPath,
    string UsbAddress,
    string DiskPath,
    long DiskSize,
    string? PartitionTable,
    BackupPartitionSelection[] ExistingPartitions,
    int[] Partitions);
