using PiWinImage.Linux;
using System.Diagnostics;
using System.Text.Json;

if (!OperatingSystem.IsLinux()) throw new InvalidOperationException("Run these tests on Linux.");
if (args is ["--live-reader", var vidPid])
{
    var live = new CardInspection();
    var timer = Stopwatch.StartNew();
    await live.InspectAsync(new(vidPid, []), CancellationToken.None);
    var stableTime = timer.Elapsed;
    timer.Restart();
    await live.InspectAsync(new(vidPid, [], WaitForStableDevices: false), CancellationToken.None);
    var fastTime = timer.Elapsed;
    Console.WriteLine($"Read-only reader inspection: stable {stableTime.TotalMilliseconds:0} ms; display {fastTime.TotalMilliseconds:0} ms.");
    return;
}
var defaultRequest = JsonSerializer.Deserialize<CardInspectionRequest>(
    """{"vidPid":"21C4:B060","before":[]}""", new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
if (defaultRequest?.WaitForStableDevices != true)
    throw new Exception("Requests without a settling option must retain the conservative default.");
var root = Path.Combine(Path.GetTempPath(), "piwinimage-inspection-" + Guid.NewGuid().ToString("N"));
var usb = Path.Combine(root, "usb");
var block = Path.Combine(root, "block");
var reader = Path.Combine(root, "vhci_hcd.0", "usb1", "1-1");
var lsblk = Path.Combine(root, "lsblk");

try
{
    Directory.CreateDirectory(usb);
    Directory.CreateDirectory(block);
    Directory.CreateDirectory(reader);
    File.WriteAllText(Path.Combine(reader, "idVendor"), "21c4\n");
    File.WriteAllText(Path.Combine(reader, "idProduct"), "b060\n");
    File.WriteAllText(Path.Combine(reader, "busnum"), "1\n");
    File.WriteAllText(Path.Combine(reader, "devnum"), "2\n");
    var disk = Path.Combine(reader, "1-1:1.0", "host0", "block", "sda");
    Directory.CreateDirectory(disk);
    Directory.CreateSymbolicLink(Path.Combine(block, "sda"), disk);
    var emptySlot = Path.Combine(reader, "1-1:1.0", "host0", "block", "sdb");
    Directory.CreateDirectory(emptySlot);
    Directory.CreateSymbolicLink(Path.Combine(block, "sdb"), emptySlot);
    File.WriteAllText(lsblk, """
        #!/bin/sh
        case "$*" in
          */dev/sdb) printf '%s\n' '{"blockdevices":[{"name":"sdb","path":"/dev/sdb","size":0,"type":"disk","mountpoints":[null]}]}' ;;
          *) printf '%s\n' '{"blockdevices":[{"name":"sda","path":"/dev/sda","size":32000000000,"type":"disk","pttype":"dos","mountpoints":[null],"children":[{"name":"sda1","path":"/dev/sda1","size":30000000000,"type":"part","fstype":"ext4","label":"rootfs","mountpoints":[null]}]}]}' ;;
        esac
        """.Replace("\r\n", "\n"));
    File.SetUnixFileMode(lsblk, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

    var unloadedBus = new CardInspection(Path.Combine(root, "unloaded", "devices"), block, lsblk);
    if (unloadedBus.GetUsbDevices().Length != 0)
        throw new Exception("A USB bus that has not been loaded must have an empty baseline.");

    var inspection = new CardInspection(usb, block, lsblk);
    var before = inspection.GetUsbDevices();
    Directory.CreateSymbolicLink(Path.Combine(usb, "1-1"), reader);
    var timer = Stopwatch.StartNew();
    var result = await inspection.InspectAsync(new("21C4:B060", before), CancellationToken.None);
    var stableTime = timer.Elapsed;
    if (result.Mounted || result.UsbAddress != "1:2" || inspection.Snapshot is not null)
        throw new Exception("Unmounted results must remain unpublished until detach succeeds.");
    timer.Restart();
    var attached = await inspection.InspectAsync(new("21C4:B060", [], WaitForStableDevices: false), CancellationToken.None);
    var fastTime = timer.Elapsed;
    if (attached.ReaderPath != result.ReaderPath || attached.UsbAddress != result.UsbAddress)
        throw new Exception("An already attached reader must be identifiable without a pre-attach baseline.");
    if (stableTime - fastTime < TimeSpan.FromSeconds(1))
        throw new Exception($"Display inspection must avoid the settling delay (stable: {stableTime}, display: {fastTime}).");
    inspection.Publish();
    var cards = inspection.Snapshot?.Devices;
    if (cards is not { Count: 2 } || cards[0].PtType != "dos" ||
        cards[0].Children?.Single().FsType != "ext4" || cards[1].Size != 0)
        throw new Exception("Card partitions and empty slots were not parsed correctly.");

    var previousSnapshot = inspection.Snapshot;
    File.WriteAllText(lsblk, """
        #!/bin/sh
        case "$*" in
          */dev/sdb) printf '%s\n' '{"blockdevices":[{"name":"sdb","path":"/dev/sdb","size":16000000000,"type":"disk","mountpoints":[null]}]}' ;;
          *) printf '%s\n' '{"blockdevices":[{"name":"sda","path":"/dev/sda","size":32000000000,"type":"disk","mountpoints":[null]}]}' ;;
        esac
        """.Replace("\r\n", "\n"));
    await inspection.InspectAsync(new("21C4:B060", before, result.UsbAddress, false), CancellationToken.None);
    if (!ReferenceEquals(inspection.Snapshot, previousSnapshot))
        throw new Exception("The previous card display must remain available until the new inspection is published.");
    inspection.Publish();
    if (inspection.Snapshot?.Devices is not { Count: 2 } refreshed || refreshed.Any(device => device.Size <= 0))
        throw new Exception("The published refresh must contain both populated slots.");

    File.WriteAllText(lsblk, """
        #!/bin/sh
        case "$*" in
          */dev/sdb) printf '%s\n' '{"blockdevices":[{"name":"sdb","path":"/dev/sdb","size":0,"type":"disk","mountpoints":[null]}]}' ;;
          *) printf '%s\n' '{"blockdevices":[{"name":"sda","path":"/dev/sda","size":1,"type":"disk","mountpoints":[null],"children":[{"name":"sda1","path":"/dev/sda1","size":1,"type":"part","mountpoints":["/mnt/card"]}]}]}' ;;
        esac
        """.Replace("\r\n", "\n"));
    if (!(await inspection.InspectAsync(new("21C4:B060", before, result.UsbAddress), CancellationToken.None)).Mounted)
        throw new Exception("A mounted partition must be reported to the host.");
    File.WriteAllText(Path.Combine(reader, "devnum"), "3\n");
    try
    {
        await inspection.InspectAsync(new("21C4:B060", before, result.UsbAddress), CancellationToken.None);
        throw new Exception("A reattached USB reader must not be accepted as the original connection.");
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains("USB connection changed")) { }
    File.WriteAllText(Path.Combine(reader, "devnum"), "2\n");

    var marker = Path.Combine(root, "scan-started");
    File.WriteAllText(lsblk, $$"""
        #!/bin/sh
        touch '{{marker}}'
        sleep 1
        case "$*" in
          */dev/sdb) printf '%s\n' '{"blockdevices":[{"name":"sdb","path":"/dev/sdb","size":0,"type":"disk","mountpoints":[null]}]}' ;;
          *) printf '%s\n' '{"blockdevices":[{"name":"sda","path":"/dev/sda","size":1,"type":"disk","mountpoints":[null]}]}' ;;
        esac
        """.Replace("\r\n", "\n"));
    var runningScan = inspection.InspectAsync(new("21C4:B060", before, result.UsbAddress), CancellationToken.None);
    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
    {
        while (!File.Exists(marker)) await Task.Delay(50, timeout.Token);
        File.WriteAllText(Path.Combine(reader, "devnum"), "3\n");
    }
    try
    {
        await runningScan;
        throw new Exception("A USB connection change during inspection must invalidate the result.");
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains("changed while")) { }
    File.WriteAllText(Path.Combine(reader, "devnum"), "2\n");

    File.Delete(marker);
    var changedDisks = inspection.InspectAsync(new("21C4:B060", before, result.UsbAddress, false), CancellationToken.None);
    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
    {
        while (!File.Exists(marker)) await Task.Delay(50, timeout.Token);
        var newDisk = Path.Combine(reader, "1-1:1.0", "host0", "block", "sdc");
        Directory.CreateDirectory(newDisk);
        Directory.CreateSymbolicLink(Path.Combine(block, "sdc"), newDisk);
    }
    try
    {
        await changedDisks;
        throw new Exception("A block-device change during a display scan must invalidate the result.");
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains("block devices changed")) { }
    File.Delete(Path.Combine(block, "sdc"));

    inspection.Clear();
    if (inspection.Snapshot is not null) throw new Exception("Clear must discard the previous snapshot.");
    try { inspection.Publish(); throw new Exception("Cleared results must not be published."); }
    catch (InvalidOperationException) { }

    File.WriteAllText(lsblk, """
        #!/bin/sh
        printf '%s\n' '{"blockdevices":[{"name":"sda","path":"/dev/sda","size":1,"type":"disk"}]}'
        """.Replace("\r\n", "\n"));
    try
    {
        await inspection.InspectAsync(new("21C4:B060", before), CancellationToken.None);
        throw new Exception("Missing mount information must not be treated as unmounted.");
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains("incomplete")) { }
    try { inspection.Publish(); throw new Exception("A failed inspection must not be published."); }
    catch (InvalidOperationException) { }

    var second = Path.Combine(root, "vhci_hcd.0", "usb1", "1-2");
    Directory.CreateDirectory(second);
    File.WriteAllText(Path.Combine(second, "idVendor"), "21c4");
    File.WriteAllText(Path.Combine(second, "idProduct"), "b060");
    Directory.CreateSymbolicLink(Path.Combine(usb, "1-2"), second);
    try
    {
        await inspection.InspectAsync(new("21C4:B060", before), CancellationToken.None);
        throw new Exception("Ambiguous matching readers must not be inspected.");
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains("More than one")) { }

    Console.WriteLine("Card inspection tests passed.");
}
finally
{
    Directory.Delete(root, recursive: true);
}
