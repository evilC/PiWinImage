namespace PiWinImage.Linux;

/// <summary>Identifies the Linux-accessible folder to inspect for restore.</summary>
public sealed record UpdateRestorePreviewRequest(string Path);

internal sealed record RestorePreviewSnapshot(IReadOnlyList<BackupPartition>? Partitions, string? Error);

internal sealed class RestorePreview
{
    private readonly object sync = new();
    private RestorePreviewSnapshot? snapshot;

    public RestorePreviewSnapshot? Snapshot => Volatile.Read(ref snapshot);

    public void Inspect(string path)
    {
        lock (sync)
        {
            RestorePreviewSnapshot result;
            try { result = new(BackupContents.Load(path), null); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                result = new(null, ex.Message);
            }
            Volatile.Write(ref snapshot, result);
        }
    }
}
