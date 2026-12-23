using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiWinImage.Linux;

public sealed class CardInspection
{
    private readonly string usbDevices;
    private readonly string blockDevices;
    private readonly string lsblk;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public CardInspection() : this("/sys/bus/usb/devices", "/sys/block", "lsblk") { }

    internal CardInspection(string usbDevices, string blockDevices, string lsblk)
    {
        this.usbDevices = usbDevices;
        this.blockDevices = blockDevices;
        this.lsblk = lsblk;
    }

    public CardSnapshot? Snapshot { get; private set; }
    private CardSnapshot? pending;

    public void Clear()
    {
        Snapshot = null;
        pending = null;
    }

    public void Publish()
    {
        Snapshot = pending ?? throw new InvalidOperationException("No completed card inspection is available.");
        pending = null;
    }

    public string[] GetUsbDevices()
    {
        var usbBus = Path.GetDirectoryName(usbDevices)!;
        if (!Directory.Exists(usbBus) && Directory.Exists(Path.GetDirectoryName(usbBus)))
            return [];
        return Directory.EnumerateDirectories(usbDevices)
            .Select(path => Path.GetFileName(path))
            .ToArray();
    }

    public async Task<CardInspectionResponse> InspectAsync(CardInspectionRequest request, CancellationToken cancellationToken)
    {
        pending = null;
        var ids = request.VidPid?.Split(':') ?? [];
        if (ids.Length != 2 || ids.Any(id => id.Length != 4 || !id.All(Uri.IsHexDigit)))
            throw new ArgumentException("The selected reader's VID/PID is invalid.");
        if (request.Before is null)
            throw new ArgumentException("A USB device baseline is required.");

        string? readerPath = null;
        var before = request.Before.ToHashSet(StringComparer.Ordinal);
        for (var attempt = 0; attempt < 30; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var matches = FindNewReaders(before, ids[0], ids[1]);
            if (matches.Length > 1)
                throw new InvalidOperationException("More than one matching USB reader appeared in WSL; the card cannot be identified safely.");
            if (matches.Length == 1)
            {
                readerPath = matches[0];
                break;
            }
            await Task.Delay(500, cancellationToken);
        }
        if (readerPath is null)
            throw new InvalidOperationException("The attached reader did not appear in WSL, or its identity could not be verified.");

        var usbAddress = ReadUsbAddress(readerPath);
        if (request.UsbAddress is not null && request.UsbAddress != usbAddress)
            throw new InvalidOperationException("The reader's USB connection changed since it was attached.");

        string[] disks = [];
        var stablePolls = 0;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var current = GetReaderDisks(readerPath);
            stablePolls = current.Length > 0 && current.SequenceEqual(disks) ? stablePolls + 1 : 0;
            disks = current;
            if (disks.Length > 0 && (!request.WaitForStableDevices || stablePolls >= 4)) break;
            await Task.Delay(500, cancellationToken);
        }
        if (disks.Length == 0)
            throw new InvalidOperationException("The reader appeared in WSL but did not expose any block devices.");
        if (request.WaitForStableDevices && stablePolls < 4)
            throw new InvalidOperationException("The reader's block devices did not settle. Inspect the reader before retrying.");

        var result = new List<BlockDevice>();
        foreach (var disk in disks)
        {
            if (!IsUnderReader(Path.Combine(blockDevices, disk), readerPath))
                throw new InvalidOperationException("The reader changed while its card was being inspected.");
            result.AddRange(await ReadDiskAsync(disk, cancellationToken));
        }
        var finalReaders = FindNewReaders(before, ids[0], ids[1]);
        if (finalReaders.Length != 1 || finalReaders[0] != readerPath || ReadUsbAddress(readerPath) != usbAddress)
            throw new InvalidOperationException("The matching USB readers changed while the card was being inspected.");
        if (!GetReaderDisks(readerPath).SequenceEqual(disks))
            throw new InvalidOperationException("The reader's block devices changed while the card was being inspected.");
        pending = new CardSnapshot(DateTimeOffset.Now, result);
        return new CardInspectionResponse(result.Any(HasMounts), readerPath, usbAddress);
    }

    private static string ReadUsbAddress(string readerPath)
    {
        var bus = File.ReadAllText(Path.Combine(readerPath, "busnum")).Trim();
        var device = File.ReadAllText(Path.Combine(readerPath, "devnum")).Trim();
        if (!int.TryParse(bus, out var busNumber) || busNumber <= 0 ||
            !int.TryParse(device, out var deviceNumber) || deviceNumber <= 0)
            throw new InvalidOperationException("The reader's USB address could not be verified.");
        return $"{busNumber}:{deviceNumber}";
    }

    private string?[] FindNewReaders(HashSet<string> before, string vendor, string product) =>
        Directory.EnumerateDirectories(usbDevices)
            .Where(path => !before.Contains(Path.GetFileName(path)))
            .Where(path => MatchesDevice(path, vendor, product))
            .Select(path => new DirectoryInfo(path).ResolveLinkTarget(true)?.FullName)
            .Where(path => path is not null && path.Contains("/vhci_hcd", StringComparison.Ordinal))
            .ToArray();

    private static bool HasMounts(BlockDevice device) =>
        device.Mountpoints?.Any(mount => !string.IsNullOrWhiteSpace(mount)) == true ||
        device.Children?.Any(HasMounts) == true;

    private static bool MatchesDevice(string path, string vendor, string product)
    {
        var vendorPath = Path.Combine(path, "idVendor");
        var productPath = Path.Combine(path, "idProduct");
        return File.Exists(vendorPath) && File.Exists(productPath) &&
            string.Equals(File.ReadAllText(vendorPath).Trim(), vendor, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(File.ReadAllText(productPath).Trim(), product, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUnderReader(string path, string readerPath)
    {
        var target = new DirectoryInfo(path).ResolveLinkTarget(true)?.FullName;
        return target is not null && target.StartsWith(readerPath + "/", StringComparison.Ordinal);
    }

    private string[] GetReaderDisks(string readerPath) =>
        Directory.EnumerateDirectories(blockDevices)
            .Where(path => IsUnderReader(path, readerPath))
            .Select(path => Path.GetFileName(path))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private async Task<IReadOnlyList<BlockDevice>> ReadDiskAsync(string disk, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(lsblk)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "--all", "--json", "--bytes", "--output",
            "NAME,PATH,SIZE,TYPE,FSTYPE,LABEL,UUID,PTTYPE,MODEL,MOUNTPOINTS,START", "/dev/" + disk })
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start lsblk.");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        try { await process.WaitForExitAsync(cancellationToken); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"lsblk could not inspect /dev/{disk}: {(await error).Trim()}");
        var parsed = JsonSerializer.Deserialize<BlockDeviceList>(await output, JsonOptions);
        if (parsed?.BlockDevices is not { Count: 1 } devices || devices[0].Name != disk ||
            devices[0].Type != "disk" || !HasMountInformation(devices[0]))
            throw new InvalidOperationException($"lsblk returned incomplete or unexpected information for /dev/{disk}.");
        return parsed.BlockDevices;
    }

    private static bool HasMountInformation(BlockDevice device) =>
        device.Mountpoints is not null && (device.Children?.All(HasMountInformation) ?? true);
}

/// <summary>Identifies the reader and the USB devices present before attachment.</summary>
public sealed record CardInspectionRequest(string VidPid, string[] Before, string? UsbAddress = null, bool WaitForStableDevices = true);
/// <summary>Reports mount state and the Linux USB connection inspected.</summary>
public sealed record CardInspectionResponse(bool Mounted, string ReaderPath, string UsbAddress);
public sealed record CardSnapshot(DateTimeOffset InspectedAt, IReadOnlyList<BlockDevice> Devices);
public sealed record BlockDeviceList([property: JsonPropertyName("blockdevices")] List<BlockDevice> BlockDevices);
public sealed record BlockDevice(
    string Name, string Path, long Size, string Type, string? FsType, string? Label,
    string? Uuid, string? PtType, string? Model, string?[]? Mountpoints, List<BlockDevice>? Children, long? Start = null);
