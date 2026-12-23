using System.Text.Json;

namespace PiWinImage.Windows;

internal static class BackupLocationValidator
{
    public static string? GetError(IReadOnlyCollection<BackupLocation> locations, string? name, string? path)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Equals("None (This PC)", StringComparison.OrdinalIgnoreCase))
            return "Enter a name other than None (This PC).";
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path))
            return "The location must be an absolute folder path.";
        if (locations.Any(location => string.Equals(location.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)))
            return "A location with that name already exists.";
        if (locations.Any(location => string.Equals(
            System.IO.Path.TrimEndingDirectorySeparator(location.Path),
            System.IO.Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase)))
            return "That folder is already saved.";
        return null;
    }

    public static void Validate(List<BackupLocation>? locations)
    {
        if (locations is null) throw new JsonException("Backup locations must be a list.");
        var validated = new List<BackupLocation>();
        foreach (var location in locations)
        {
            if (location is null) throw new JsonException("A backup location cannot be null.");
            var error = GetError(validated, location.Name, location.Path);
            if (error is not null) throw new JsonException($"Invalid saved backup location: {error}");
            validated.Add(location);
        }
    }
}
