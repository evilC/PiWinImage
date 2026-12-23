using System.Globalization;
using System.Text.RegularExpressions;

namespace PiWinImage.Linux;

public sealed record BackupPartition(int Number, long Size, string? FileSystem, string? Label, string? Image);

internal static class BackupContents
{
    public static IReadOnlyList<BackupPartition> Load(string folder)
    {
        var error = RestoreLocationValidator.GetError(folder);
        if (error is not null) throw new InvalidDataException(error);
        var sectorSize = 512L;
        var partitions = new SortedDictionary<int, long>();
        foreach (var line in File.ReadLines(Path.Combine(folder, "partitions.sfdisk")))
        {
            if (line.StartsWith("sector-size:", StringComparison.Ordinal))
            {
                if (!long.TryParse(line["sector-size:".Length..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out sectorSize) || sectorSize <= 0)
                    throw new InvalidDataException("The saved partition table has an invalid sector size.");
                continue;
            }
            var match = Regex.Match(line, @"^\s*\S*?(?<number>\d+)\s*:\s*start=\s*\d+\s*,\s*size=\s*(?<size>\d+)(?:\s*,|\s*$)", RegexOptions.CultureInvariant);
            if (!match.Success)
            {
                if (line.Contains("start=", StringComparison.Ordinal))
                    throw new InvalidDataException("The saved partition table contains an unreadable partition.");
                continue;
            }
            if (!int.TryParse(match.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
                number <= 0 || !long.TryParse(match.Groups["size"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var sectors) ||
                sectors <= 0 || !partitions.TryAdd(number, sectors))
                throw new InvalidDataException("The saved partition table contains invalid or duplicate partitions.");
        }
        if (partitions.Count == 0) throw new InvalidDataException("The saved partition table contains no readable partitions.");

        var images = new Dictionary<int, (string FileSystem, string Label, string? Image)>();
        foreach (var line in File.ReadLines(Path.Combine(folder, "manifest.txt")))
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#')) continue;
            var fields = line.Split('|');
            if (fields.Length != 5 || !fields[0].StartsWith('p') ||
                !int.TryParse(fields[0].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
                number <= 0 || !partitions.ContainsKey(number) || images.ContainsKey(number))
                throw new InvalidDataException("The backup manifest contains an invalid or duplicate partition.");
            string? image = fields[3] == "SKIPPED" ? null : fields[3];
            if (image is not null &&
                (string.IsNullOrWhiteSpace(image) || image is "." or ".." || image.Contains('/') || image.Contains('\\') ||
                 image.Contains(':') || !File.Exists(Path.Combine(folder, image)) || string.IsNullOrWhiteSpace(fields[4])))
                throw new InvalidDataException($"The image for partition {number} is missing or invalid.");
            images.Add(number, (fields[1], fields[2], image));
        }

        try
        {
            return partitions.Select(entry =>
            {
                images.TryGetValue(entry.Key, out var image);
                return new BackupPartition(entry.Key, checked(entry.Value * sectorSize), image.FileSystem, image.Label, image.Image);
            }).ToArray();
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException("The saved partition size is too large.", ex);
        }
    }
}
