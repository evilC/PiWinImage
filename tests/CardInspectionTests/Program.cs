using PiWinImage.Linux;

if (!OperatingSystem.IsLinux()) throw new InvalidOperationException("Run these tests on Linux.");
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
    var result = await inspection.InspectAsync(new("21C4:B060", before), CancellationToken.None);
    if (result.Mounted || result.UsbAddress != "1:2" || inspection.Snapshot is not null)
        throw new Exception("Unmounted results must remain unpublished until detach succeeds.");
    var attached = await inspection.InspectAsync(new("21C4:B060", []), CancellationToken.None);
    if (attached.ReaderPath != result.ReaderPath || attached.UsbAddress != result.UsbAddress)
        throw new Exception("An already attached reader must be identifiable without a pre-attach baseline.");
    inspection.Publish();
    var cards = inspection.Snapshot?.Devices;
    if (cards is not { Count: 2 } || cards[0].PtType != "dos" ||
        cards[0].Children?.Single().FsType != "ext4" || cards[1].Size != 0)
        throw new Exception("Card partitions and empty slots were not parsed correctly.");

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
