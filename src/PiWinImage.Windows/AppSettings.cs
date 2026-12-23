namespace PiWinImage.Windows;

public sealed class AppSettings
{
    public string? LastInstance { get; set; }
    public bool AutoConnect { get; set; }
    public string? ReaderBusId { get; set; }
    public string? ReaderVidPid { get; set; }
    public string? ReaderInstanceId { get; set; }
    public string? ReaderDescription { get; set; }
}
