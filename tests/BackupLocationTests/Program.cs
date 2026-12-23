using System.Text.Json;
using PiWinImage.Windows;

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

Console.WriteLine("Backup location tests passed.");
