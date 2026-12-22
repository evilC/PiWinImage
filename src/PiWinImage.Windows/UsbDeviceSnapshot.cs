namespace PiWinImage.Windows;

public sealed class UsbDeviceSnapshot
{
    public string BusId { get; set; } = string.Empty;
    public string VidPid { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string? InstanceId { get; set; }
    public bool IsMassStorage { get; set; }
    public List<UsbDiskSnapshot> Disks { get; set; } = new();
}
