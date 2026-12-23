using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace PiWinImage.Linux;

internal sealed record RestoreImage(int Number, string FileName, string Tool, long Start, long Size);

internal sealed class RestorePlan
{
    public required long SourceSize { get; init; }
    public required string Table { get; init; }
    public required IReadOnlyList<RestoreImage> Images { get; init; }
    public required IReadOnlyDictionary<string, string> Checksums { get; init; }

    public static RestorePlan Load(string folder, int[] selected)
    {
        if (!Path.IsPathFullyQualified(folder) || selected is not { Length: > 0 } ||
            selected.Any(number => number <= 0) || selected.Distinct().Count() != selected.Length)
            throw new InvalidDataException("Choose a backup and at least one distinct partition image.");

        var partitions = BackupContents.Load(folder);
        var table = File.ReadAllText(Path.Combine(folder, "partitions.sfdisk"));
        var label = Regex.Match(table, @"(?m)^label:\s*(\S+)\s*$", RegexOptions.CultureInvariant);
        if (!label.Success || label.Groups[1].Value != "dos")
            throw new InvalidDataException("Only DOS/MBR partition-table backups are supported for restore.");
        var sectorSize = Regex.Match(table, @"(?m)^sector-size:\s*(\d+)\s*$", RegexOptions.CultureInvariant);
        if (sectorSize.Success && sectorSize.Groups[1].Value != "512")
            throw new InvalidDataException("Only backups with 512-byte sectors are supported for restore.");

        var starts = new Dictionary<int, long>();
        foreach (Match match in Regex.Matches(table,
                     @"(?m)^\s*\S*?(?<number>\d+)\s*:\s*start=\s*(?<start>\d+)\s*,\s*size=\s*\d+(?:\s*,|\s*$)",
                     RegexOptions.CultureInvariant))
        {
            if (!int.TryParse(match.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
                !long.TryParse(match.Groups["start"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var start) ||
                !starts.TryAdd(number, start))
                throw new InvalidDataException("The saved partition starts are invalid.");
        }
        if (starts.Count != partitions.Count)
            throw new InvalidDataException("The saved partition starts could not be verified.");

        var manifest = File.ReadAllLines(Path.Combine(folder, "manifest.txt"));
        var sizes = manifest.Select(line => Regex.Match(line, @"^#\s*size_bytes\s*:\s*(\d+)\s*$", RegexOptions.CultureInvariant))
            .Where(match => match.Success).ToArray();
        if (sizes.Length != 1 || !long.TryParse(sizes[0].Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var sourceSize) ||
            sourceSize <= 0)
            throw new InvalidDataException("The backup must record the original card size.");

        foreach (var part in partitions)
        {
            if (!starts.TryGetValue(part.Number, out var start) || part.Size > sourceSize ||
                start > (sourceSize - part.Size) / 512)
                throw new InvalidDataException($"Partition {part.Number} exceeds the original card size.");
        }

        var images = new List<RestoreImage>();
        foreach (var number in selected)
        {
            var part = partitions.SingleOrDefault(item => item.Number == number);
            if (part?.Image is null || !starts.TryGetValue(number, out var start))
                throw new InvalidDataException($"Partition {number} has no restorable image.");
            var row = manifest.Single(line => line.StartsWith($"p{number}|", StringComparison.Ordinal)).Split('|');
            var tool = row[4];
            if (tool is not ("partclone.ext2" or "partclone.ext3" or "partclone.ext4" or
                "partclone.vfat" or "partclone.exfat" or "partclone.ntfs"))
                throw new InvalidDataException($"The tool for partition {number} is not supported.");
            images.Add(new(number, part.Image, tool, start, part.Size));
        }

        var checksums = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(Path.Combine(folder, "SHA256SUMS")))
        {
            var match = Regex.Match(line, @"^(?<hash>[0-9a-fA-F]{64}) [ *](?:\./)?(?<name>[^/\\]+)$", RegexOptions.CultureInvariant);
            if (!match.Success || !checksums.TryAdd(match.Groups["name"].Value, match.Groups["hash"].Value))
                throw new InvalidDataException("The checksum file contains an invalid or duplicate entry.");
        }
        if (images.Any(image => !checksums.ContainsKey(image.FileName)))
            throw new InvalidDataException("A selected image is missing its checksum.");
        return new RestorePlan { SourceSize = sourceSize, Table = table, Images = images, Checksums = checksums };
    }

    public async Task VerifyAsync(string folder, CancellationToken cancellationToken)
    {
        foreach (var image in Images)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var stream = File.OpenRead(Path.Combine(folder, image.FileName));
            var actual = await SHA256.HashDataAsync(stream, cancellationToken);
            var expected = Convert.FromHexString(Checksums[image.FileName]);
            if (!CryptographicOperations.FixedTimeEquals(actual, expected))
                throw new InvalidDataException($"Checksum mismatch for partition {image.Number}.");
        }
    }
}
