namespace PiWinImage.Windows;

internal static class RestoreLocationValidator
{
    public static string? GetError(string path)
    {
        if (!Directory.Exists(path))
            return "The selected folder is unavailable.";
        if (File.Exists(Path.Combine(path, "INCOMPLETE.txt")))
            return "The selected backup is marked incomplete and cannot be restored.";
        foreach (var file in new[] { "manifest.txt", "partitions.sfdisk", "SHA256SUMS" })
            if (!File.Exists(Path.Combine(path, file)))
                return $"The selected folder is missing {file}.";
        return null;
    }
}
