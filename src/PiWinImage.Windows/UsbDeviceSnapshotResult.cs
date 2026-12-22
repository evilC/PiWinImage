namespace PiWinImage.Windows;

public sealed class UsbDeviceSnapshotResult
{
    public List<UsbDeviceSnapshot> Devices { get; set; } = new();
    public List<string> MappingErrors { get; set; } = new();
}
