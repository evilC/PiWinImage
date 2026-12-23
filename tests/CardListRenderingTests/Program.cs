using System.Text.RegularExpressions;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PiWinImage.Linux;
using PiWinImage.Linux.Components.Pages;
using PiWinImage.Windows;

var empty = Disk("sda", 0);
var first = Disk("sdb", 32L * 1024 * 1024 * 1024,
    [Partition("sdb1", 8L * 1024 * 1024 * 1024, "boot", "vfat", "1234-ABCD"),
     Partition("sdb2", 24L * 1024 * 1024 * 1024, "root", "ext4", "5678-EFGH")]);
var second = Disk("sdc", 16L * 1024 * 1024 * 1024);
var third = Disk("sdd", 16L * 1024 * 1024 * 1024,
    [Partition("sdd1", 16L * 1024 * 1024 * 1024, "data", "ext4", "9876-ZYXW")]);

var noCards = await RenderAsync([empty]);
if (!noCards.Contains("No cards detected.") || noCards.Contains("type=\"radio\""))
    throw new Exception("Empty slots must not be selectable.");

using (var services = new ServiceCollection().AddLogging().AddTransient<PrerequisiteReport>().BuildServiceProvider())
await using (var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>()))
{
    var report = services.GetRequiredService<PrerequisiteReport>();
    var html = await renderer.Dispatcher.InvokeAsync(async () =>
        (await renderer.RenderComponentAsync<Prerequisites>()).ToHtmlString());
    foreach (var name in new[] { "blockdev", "partprobe", "sync" })
    {
        var tool = report.Dependencies.Single(item => item.Name == name);
        var status = tool.Available ? "Available" : "Missing";
        if (!html.Contains($"<code>{name}</code>: {status}", StringComparison.Ordinal))
            throw new Exception($"The prerequisites page must show {name} and its availability.");
    }
}

var single = await RenderAsync([empty, first]);
var singleRadios = Regex.Matches(single, "<input\\b[^>]*type=\"radio\"[^>]*>");
if (singleRadios.Count != 1 || !singleRadios[0].Value.Contains("checked") ||
    !single.Contains("Slot 2") || single.Contains("Slot 1"))
    throw new Exception("The only populated slot must be selected and retain its slot number.");
if (!single.Contains("for=\"card-slot-1\"") ||
    !Regex.IsMatch(single, "<div class=\"card-selection\">\\s*<input\\b[^>]*id=\"card-slot-1\"[^>]*>\\s*<table class=\"card-table\">"))
    throw new Exception("The slot label must identify the radio beside the card table.");
if (!single.Contains("Capacity: 32 GiB; partition table: dos") ||
    !single.Contains("8 GiB") || single.Contains("bytes"))
    throw new Exception("Sizes must be displayed in GiB without byte counts.");
var headers = new[] { "<th class=\"backup-only\">Include</th>", "<th>Label</th>", "<th>Filesystem</th>", "<th>Size</th>", "<th>UUID</th>" };
var positions = headers.Select(header => single.IndexOf(header, StringComparison.Ordinal)).ToArray();
if (positions.Any(index => index < 0) || !positions.SequenceEqual(positions.Order()))
    throw new Exception("Partition columns are missing or out of order.");
var visibleText = Regex.Replace(single, "<[^>]*>", "");
if (visibleText.Contains("sdb") || !visibleText.Contains("boot") || !visibleText.Contains("1234-ABCD"))
    throw new Exception("Partition identifiers must be hidden while card metadata remains visible.");
var checkboxes = Regex.Matches(single, "<input\\b[^>]*type=\"checkbox\"[^>]*>");
if (checkboxes.Count != 2 || checkboxes.Any(box => !box.Value.Contains("checked") ||
    !box.Value.Contains("name=\"selected-partition\"") || !box.Value.Contains("aria-label=\"Include partition ")))
    throw new Exception("Every partition must have an accessible, checked inclusion checkbox.");
if (!checkboxes[0].Value.Contains("value=\"/dev/sdb1\"") || !checkboxes[1].Value.Contains("value=\"/dev/sdb2\""))
    throw new Exception("Each checkbox must identify its partition.");
if (!singleRadios[0].Value.Contains("data-size=\"34359738368\"") ||
    !singleRadios[0].Value.Contains("data-partition-table=\"dos\"") ||
    !checkboxes[0].Value.Contains("data-size=\"8589934592\"") ||
    !checkboxes[0].Value.Contains("data-start=\"2048\"") ||
    !checkboxes[0].Value.Contains("data-filesystem=\"vfat\"") ||
    !checkboxes[0].Value.Contains("data-uuid=\"1234-ABCD\""))
    throw new Exception("The card controls must carry their backup revalidation metadata.");
if (!singleRadios[0].Value.Contains("class=\"backup-only\"") ||
    Regex.Matches(single, "<td class=\"backup-only\">").Count != 2)
    throw new Exception("Restore mode must be able to hide card selection controls without changing the table.");

var json = """
    {"Path":"/dev/sdz","Size":"9007199254740993","PartitionTable":"dos","Partitions":[
      {"Path":"/dev/sdz1","Size":"268435456","Start":"2048","FsType":"vfat","Uuid":"1234"},
      {"Path":"/dev/sdz2","Size":"63586941952","Start":"526336","FsType":"ext4","Uuid":"abcd"}
    ]}
    """;
var selection = JsonSerializer.Deserialize(json, BackupJsonContext.Default.BackupUiSelection)
    ?? throw new Exception("Backup selection was not deserialized.");
var selectedRoot = selection.Partitions[1].ToSelection();
if (selection.Size != 9007199254740993 || selectedRoot.Size != 63586941952 || selectedRoot.Start != 526336)
    throw new Exception("Backup metadata must preserve exact card and partition geometry.");
var request = new BackupRequest("1234:5678", [], "/sys/devices/test", "1:2", selection.Path,
    selection.Size, selection.PartitionTable, selection.Partitions.Select(part => part.ToSelection()).ToArray());
var roundTrip = JsonSerializer.Deserialize(
    JsonSerializer.Serialize(request, BackupJsonContext.Default.BackupRequest),
    BackupJsonContext.Default.BackupRequest);
if (roundTrip?.Partitions[1].Size != 63586941952 || roundTrip.DiskSize != 9007199254740993)
    throw new Exception("The worker request must preserve the selected geometry.");
try
{
    JsonSerializer.Deserialize(json.Replace("\"63586941952\"", "\"6.3586941952e10\""), BackupJsonContext.Default.BackupUiSelection);
    throw new Exception("Invalid integer metadata must be rejected.");
}
catch (JsonException) { }

var multiple = await RenderAsync([empty, first, second, third]);
var radios = Regex.Matches(multiple, "<input\\b[^>]*type=\"radio\"[^>]*>");
if (radios.Count != 3 || radios.Any(radio => radio.Value.Contains("checked")) ||
    radios.Any(radio => !radio.Value.Contains("name=\"selected-card\"")) ||
    !multiple.Contains("Slot 2") || !multiple.Contains("Slot 3") || !multiple.Contains("Slot 4"))
    throw new Exception("Multiple populated slots must form an unselected radio group.");
if (!multiple.Contains("No partitions reported.") || !multiple.Contains("16 GiB"))
    throw new Exception("Unpartitioned cards must still show their information.");
var multipleCheckboxes = Regex.Matches(multiple, "<input\\b[^>]*type=\"checkbox\"[^>]*>");
if (multipleCheckboxes.Count != 3 || multipleCheckboxes.Any(box => !box.Value.Contains("checked")) ||
    !multipleCheckboxes[2].Value.Contains("value=\"/dev/sdd1\""))
    throw new Exception("Partitions on each card must be checked, without a checkbox for an unpartitioned card.");

using (var services = new ServiceCollection().AddLogging().AddSingleton<CardInspection>().BuildServiceProvider())
await using (var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>()))
{
    var page = await renderer.Dispatcher.InvokeAsync(async () =>
        (await renderer.RenderComponentAsync<Home>()).ToHtmlString());
    var backupHeading = page.IndexOf("Backup contents", StringComparison.Ordinal);
    var restoreContents = page.IndexOf("id=\"restore-contents\"", StringComparison.Ordinal);
    var cardHeading = page.IndexOf("Destination card", StringComparison.Ordinal);
    var cardContents = page.IndexOf("id=\"card-contents\"", StringComparison.Ordinal);
    if (backupHeading < 0 || restoreContents <= backupHeading || cardHeading <= restoreContents ||
        cardContents <= cardHeading || !page.Contains("Choose a backup folder."))
        throw new Exception("The combined page must contain the backup and destination sections in order.");
}

using (var services = new ServiceCollection().AddLogging().BuildServiceProvider())
await using (var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>()))
{
    var restore = await renderer.Dispatcher.InvokeAsync(async () =>
    {
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["Partitions"] = new BackupPartition[]
            {
                new(1, 1073741824, "vfat", "boot", "boot.img"),
                new(2, 2147483648, null, null, null)
            }
        });
        return (await renderer.RenderComponentAsync<RestoreContents>(parameters)).ToHtmlString();
    });
    var restoreChecks = Regex.Matches(restore, "<input\\b[^>]*type=\"checkbox\"[^>]*>");
    if (!restore.Contains("<table class=\"card-table\">") || restoreChecks.Count != 2 ||
        !restoreChecks[0].Value.Contains("checked") || restoreChecks[0].Value.Contains("disabled") ||
        !restoreChecks[1].Value.Contains("disabled") || restoreChecks[1].Value.Contains("checked") ||
        !restore.Contains("not yet been verified") || !restore.Contains("all existing data must be considered lost"))
        throw new Exception("Restore preview must use card borders and distinguish available and missing images.");
    if (!restore.Contains("<td>p1</td>") || !restore.Contains("<td>p2</td>"))
        throw new Exception("Restore rows must display their partition numbers.");
}

Console.WriteLine("Card list rendering tests passed.");

static BlockDevice Disk(string name, long size, List<BlockDevice>? children = null) =>
    new(name, "/dev/" + name, size, "disk", null, null, null, "dos", "MassStorageClass", [null], children);

static BlockDevice Partition(string name, long size, string label, string fsType, string uuid) =>
    new(name, "/dev/" + name, size, "part", fsType, label, uuid, null, null, [null], null, 2048);

static async Task<string> RenderAsync(IReadOnlyList<BlockDevice> devices)
{
    using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
    await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
    return await renderer.Dispatcher.InvokeAsync(async () =>
    {
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?> { ["Devices"] = devices });
        var output = await renderer.RenderComponentAsync<CardList>(parameters);
        return output.ToHtmlString();
    });
}
