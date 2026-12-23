namespace PiWinImage.Windows;

internal static class RestoreDeviceEvents
{
    public static bool IsExpected(string path, string subsystem, string action, string? diskPath)
    {
        if (subsystem != "block" || diskPath is null) return false;
        var diskName = Path.GetFileName(diskPath);
        if (string.IsNullOrEmpty(diskName)) return false;
        var marker = "/block/" + diskName;
        if (path.EndsWith(marker, StringComparison.Ordinal)) return action == "change";
        var partitionPrefix = marker + "/" + diskName + (char.IsDigit(diskName[^1]) ? "p" : "");
        var index = path.LastIndexOf(partitionPrefix, StringComparison.Ordinal);
        if (index < 0) return false;
        var number = path.AsSpan(index + partitionPrefix.Length);
        return number.Length > 0 && number.IndexOfAnyExceptInRange('0', '9') < 0 &&
            action is "add" or "remove" or "change";
    }
}
