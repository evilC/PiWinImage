namespace PiWinImage.Windows;

public sealed class UsbVolumeSnapshot
{
    public string Id { get; set; } = string.Empty;
    public string? DriveLetter { get; set; }
    public string? FileSystem { get; set; }
    public string? Label { get; set; }
    public List<string> MountPaths { get; set; } = new();
    public bool IsMounted { get; set; }
}
