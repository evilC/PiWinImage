using System.Text.Json;
using System.Security.Cryptography;
using PiWinImage.Windows;
using PiWinImage.Linux;

var oldSettings = JsonSerializer.Deserialize("""{"AutoConnect":true}""", AppSettingsJsonContext.Default.AppSettings)
    ?? throw new Exception("Existing settings did not load.");
BackupLocationValidator.Validate(oldSettings.BackupLocations);
if (!oldSettings.AutoConnect || oldSettings.BackupLocations.Count != 0 || oldSettings.LastBackupLocationPath is not null)
    throw new Exception("Existing settings must retain their values and start with no saved locations.");

var locations = new List<BackupLocation> { new("VC4", @"D:\Backup\VC4") };
var settings = new AppSettings { BackupLocations = locations, LastInstance = "Ubuntu", LastBackupLocationPath = locations[0].Path };
var restored = JsonSerializer.Deserialize(
    JsonSerializer.Serialize(settings, AppSettingsJsonContext.Default.AppSettings),
    AppSettingsJsonContext.Default.AppSettings)
    ?? throw new Exception("Settings did not round-trip.");
BackupLocationValidator.Validate(restored.BackupLocations);
if (restored.LastInstance != "Ubuntu" || restored.BackupLocations.Single() != locations[0] ||
    restored.LastBackupLocationPath != locations[0].Path)
    throw new Exception("Saved backup locations must round-trip with the other settings.");

restored.LastBackupLocationPath = null;
var withoutSelection = JsonSerializer.Deserialize(
    JsonSerializer.Serialize(restored, AppSettingsJsonContext.Default.AppSettings),
    AppSettingsJsonContext.Default.AppSettings)
    ?? throw new Exception("Settings without a selected location did not round-trip.");
if (withoutSelection.LastBackupLocationPath is not null)
    throw new Exception("None must round-trip as no selected location.");

if (BackupLocationValidator.GetError(locations, "WareWare", @"D:\Backup\WareWare") is not null ||
    BackupLocationValidator.GetError(locations, "vc4", @"D:\Another") is null ||
    BackupLocationValidator.GetError(locations, "Other", @"d:\backup\vc4\") is null ||
    BackupLocationValidator.GetError(locations, "None (This PC)", @"D:\Another") is null ||
    BackupLocationValidator.GetError(locations, "Other", "relative") is null)
    throw new Exception("Saved location names and paths must be valid and unique.");

try
{
    BackupLocationValidator.Validate(null);
    throw new Exception("Invalid saved locations must be reported.");
}
catch (JsonException) { }

var testFolder = Path.Combine(Path.GetTempPath(), "piwinimage-restore-location-" + Guid.NewGuid().ToString("N"));
try
{
    if (RestoreLocationValidator.GetError(testFolder) is null)
        throw new Exception("Unavailable restore folders must be rejected.");
    Directory.CreateDirectory(testFolder);
    if (RestoreLocationValidator.GetError(testFolder) is null)
        throw new Exception("Folders without backup metadata must be rejected.");
    foreach (var file in new[] { "manifest.txt", "partitions.sfdisk", "SHA256SUMS" })
        File.WriteAllText(Path.Combine(testFolder, file), "test");
    if (RestoreLocationValidator.GetError(testFolder) is not null)
        throw new Exception("Folders with the required backup metadata must be selectable.");
    foreach (var file in new[] { "manifest.txt", "partitions.sfdisk", "SHA256SUMS" })
    {
        var path = Path.Combine(testFolder, file);
        File.Delete(path);
        if (RestoreLocationValidator.GetError(testFolder) is not string error || !error.Contains(file, StringComparison.Ordinal))
            throw new Exception($"Missing {file} must be identified.");
        File.WriteAllText(path, "test");
    }
    File.WriteAllText(Path.Combine(testFolder, "INCOMPLETE.txt"), "test");
    if (RestoreLocationValidator.GetError(testFolder) is null)
        throw new Exception("An incomplete backup must not be selectable for restore.");
    File.Delete(Path.Combine(testFolder, "INCOMPLETE.txt"));
    File.WriteAllText(Path.Combine(testFolder, "partitions.sfdisk"), """
        label: dos
        sector-size: 512
        /dev/sdg1 : start= 8192, size= 524288, type=c
        /dev/sdg2 : start= 532480, size= 40960000, type=83
        /dev/sdg3 : start= 41492480, size= 83681280, type=83
        """);
    File.WriteAllText(Path.Combine(testFolder, "manifest.txt"), """
        # sd-backup manifest
        p1|vfat|bootfs|p1-bootfs-vfat.img.zst|partclone.vfat
        p2|ext4|rootfs|p2-rootfs-ext4.img.zst|partclone.ext4
        """);
    File.WriteAllText(Path.Combine(testFolder, "p1-bootfs-vfat.img.zst"), "image");
    File.WriteAllText(Path.Combine(testFolder, "p2-rootfs-ext4.img.zst"), "image");
    var contents = BackupContents.Load(testFolder);
    if (contents.Count != 3 || contents[0].Image != "p1-bootfs-vfat.img.zst" ||
        contents[1].Label != "rootfs" || contents[1].Size != 40960000L * 512 ||
        contents[2].Number != 3 || contents[2].Image is not null)
        throw new Exception("The saved layout and available images must be combined correctly.");
    var tablePath = Path.Combine(testFolder, "partitions.sfdisk");
    File.WriteAllText(tablePath, "label: dos\n" + File.ReadAllText(tablePath));
    var manifestPath = Path.Combine(testFolder, "manifest.txt");
    File.WriteAllText(manifestPath, "# size_bytes : 100000000000\n" + File.ReadAllText(manifestPath));
    var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(testFolder, "p1-bootfs-vfat.img.zst"))));
    File.WriteAllText(Path.Combine(testFolder, "SHA256SUMS"), $"{hash}  ./p1-bootfs-vfat.img.zst\n{hash}  ./p2-rootfs-ext4.img.zst\n");
    var plan = RestorePlan.Load(testFolder, [1, 2]);
    if (plan.SourceSize != 100000000000 || plan.Images.Count != 2 || plan.Images[1].Start != 532480)
        throw new Exception("Restore must use the recorded disk size and partition geometry.");
    var partial = RestorePlan.Load(testFolder, [1]);
    if (partial.Images.Count != 1 || partial.Images[0].Number != 1)
        throw new Exception("Only selected backup images should be restored.");
    await plan.VerifyAsync(testFolder, CancellationToken.None);
    File.WriteAllText(Path.Combine(testFolder, "p1-bootfs-vfat.img.zst"), "modified");
    try
    {
        await plan.VerifyAsync(testFolder, CancellationToken.None);
        throw new Exception("Restore must reject images with mismatched checksums.");
    }
    catch (InvalidDataException) { }
    File.WriteAllText(Path.Combine(testFolder, "p1-bootfs-vfat.img.zst"), "image");
    try
    {
        RestorePlan.Load(testFolder, [1, 1]);
        throw new Exception("Duplicate image selections must be rejected.");
    }
    catch (InvalidDataException) { }
    var validManifest = File.ReadAllText(manifestPath);
    File.WriteAllText(manifestPath, validManifest.Replace("partclone.vfat", "/bin/sh"));
    try
    {
        RestorePlan.Load(testFolder, [1]);
        throw new Exception("Unknown restore tools must be rejected.");
    }
    catch (InvalidDataException) { }
    File.WriteAllText(manifestPath, validManifest);
    try
    {
        RestorePlan.Load(testFolder, [3]);
        throw new Exception("A partition without an image cannot be restored.");
    }
    catch (InvalidDataException) { }
    File.AppendAllText(Path.Combine(testFolder, "manifest.txt"), "\np3|unknown||SKIPPED|\n");
    if (BackupContents.Load(testFolder)[2].Image is not null)
        throw new Exception("Skipped partitions must not be selectable.");
    File.Delete(Path.Combine(testFolder, "p2-rootfs-ext4.img.zst"));
    try
    {
        BackupContents.Load(testFolder);
        throw new Exception("Missing backup images must be rejected.");
    }
    catch (InvalidDataException) { }
    File.WriteAllText(Path.Combine(testFolder, "manifest.txt"), "p1|vfat|bootfs|..\\other|partclone.vfat\n");
    try
    {
        BackupContents.Load(testFolder);
        throw new Exception("Manifest image paths outside the backup folder must be rejected.");
    }
    catch (InvalidDataException) { }
    File.WriteAllText(Path.Combine(testFolder, "manifest.txt"), "p1|vfat|bootfs|p1-bootfs-vfat.img.zst|partclone.vfat\np1|vfat|bootfs|p1-bootfs-vfat.img.zst|partclone.vfat\n");
    try
    {
        BackupContents.Load(testFolder);
        throw new Exception("Duplicate manifest partitions must be rejected.");
    }
    catch (InvalidDataException) { }
    File.WriteAllText(Path.Combine(testFolder, "partitions.sfdisk"), "/dev/sdg1 : start= 8192, size= broken, type=c\n");
    try
    {
        BackupContents.Load(testFolder);
        throw new Exception("Unreadable partition table entries must be rejected.");
    }
    catch (InvalidDataException) { }
}
finally
{
    if (Directory.Exists(testFolder)) Directory.Delete(testFolder, recursive: true);
}

Console.WriteLine("Backup location tests passed.");
