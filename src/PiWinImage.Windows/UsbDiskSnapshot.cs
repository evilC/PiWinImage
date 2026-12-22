namespace PiWinImage.Windows;

public sealed class UsbDiskSnapshot
{
    public int Number { get; set; }
    public string DeviceInstanceId { get; set; } = string.Empty;
    public List<UsbVolumeSnapshot> Volumes { get; set; } = new();
}
