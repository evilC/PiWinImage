using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PiWinImage.Windows;

internal sealed class UsbDeviceService
{
    public async Task<ReaderBindingState> GetReaderBindingStateAsync(string busId, string vidPid, CancellationToken cancellationToken = default)
    {
        var devices = await GetDeviceSnapshotAsync(cancellationToken);
        return ReaderBindingStateEvaluator.Evaluate(FindReader(devices, busId), vidPid);
    }

    public async Task<UsbDeviceSnapshot> IdentifyReaderAsync(
        CancellationToken cancellationToken,
        IProgress<string>? progress = null)
    {
        var baseline = await GetDeviceSnapshotAsync(cancellationToken);
        var mountedVolumes = baseline
            .SelectMany(device => device.Disks.SelectMany(disk => disk.Volumes)
                .Where(volume => volume.IsMounted)
                .Select(volume => new { device.BusId, Volume = volume }))
            .ToArray();
        if (mountedVolumes.Length == 0)
            throw new InvalidOperationException("Insert a card and let Windows mount it before identifying the reader.");

        var baselineVolumes = mountedVolumes
            .GroupBy(item => item.Volume.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.Select(item => item.BusId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                StringComparer.OrdinalIgnoreCase);
        progress?.Report("Safely eject one card from the reader you want to configure. Do not unplug the reader.");

        while (true)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(750), cancellationToken);
            var current = await GetDeviceSnapshotAsync(cancellationToken);
            var currentMountedIds = current
                .SelectMany(device => device.Disks.SelectMany(disk => disk.Volumes))
                .Where(volume => volume.IsMounted)
                .Select(volume => volume.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var removedBusIds = baselineVolumes
                .Where(item => !currentMountedIds.Contains(item.Key))
                .SelectMany(item => item.Value)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (removedBusIds.Length == 0) continue;
            if (removedBusIds.Length != 1)
                throw new InvalidOperationException("More than one reader changed. Start identification again and eject a card from only the intended reader.");

            var identified = baseline.FirstOrDefault(device =>
                string.Equals(device.BusId, removedBusIds[0], StringComparison.OrdinalIgnoreCase));
            if (identified is null || !identified.IsMassStorage)
                throw new InvalidOperationException("The changed volume could not be matched to a USB mass-storage reader.");

            return identified;
        }
    }

    public async Task ForceBindReaderAsync(string busId, string vidPid)
    {
        var devices = await GetDeviceSnapshotAsync();
        var reader = FindReader(devices, busId);
        if (reader is null)
            throw new InvalidOperationException($"No USB device is currently connected at Bus ID {busId}.");
        if (!string.Equals(reader.VidPid, vidPid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The device at Bus ID {busId} has changed from {vidPid} to {reader.VidPid}. Identify the reader again before binding.");
        if (!reader.IsMassStorage)
            throw new InvalidOperationException($"The device at Bus ID {busId} is no longer identified as a mass-storage reader.");
        if (ReaderBindingStateEvaluator.Evaluate(reader, vidPid) != ReaderBindingState.NotShared)
            throw new InvalidOperationException("The reader is no longer in the not-shared state. Refresh its status before binding.");

        var mountedVolumes = reader.Disks
            .SelectMany(disk => disk.Volumes)
            .Where(volume => volume.IsMounted)
            .ToArray();
        if (mountedVolumes.Length > 0)
        {
            var mounts = mountedVolumes
                .SelectMany(volume => volume.MountPaths)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var mountDescription = mounts.Length > 0
                ? string.Join(", ", mounts)
                : $"{mountedVolumes.Length} Windows-mounted volume(s) without drive letters";
            throw new InvalidOperationException($"Cannot force-bind while Windows has volumes mounted from this reader: {mountDescription}. Safely eject all cards from this reader, then try again.");
        }

        await RunUsbipdElevatedAsync("bind --force", busId);
        var updated = await GetDeviceSnapshotAsync();
        var boundReader = FindReader(updated, busId);
        if (ReaderBindingStateEvaluator.Evaluate(boundReader, vidPid) is not (ReaderBindingState.Shared or ReaderBindingState.ForceBound))
            throw new InvalidOperationException($"Binding completed, but usbipd did not report Bus ID {busId} as shared. Check its current state before retrying.");
    }

    public async Task RestoreWindowsAccessAsync(string busId, string vidPid)
    {
        var devices = await GetDeviceSnapshotAsync();
        var reader = FindReader(devices, busId);
        if (reader is null)
            throw new InvalidOperationException($"No USB device is currently connected at Bus ID {busId}.");
        if (!string.Equals(reader.VidPid, vidPid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The device at Bus ID {busId} has changed. Re-identify it before restoring Windows access.");
        if (ReaderBindingStateEvaluator.Evaluate(reader, vidPid) is not (ReaderBindingState.Shared or ReaderBindingState.ForceBound))
            throw new InvalidOperationException("The reader is no longer shared without being attached. Refresh its status before restoring Windows access.");

        await RunUsbipdElevatedAsync("unbind", busId);
        var updated = await GetDeviceSnapshotAsync();
        if (ReaderBindingStateEvaluator.Evaluate(FindReader(updated, busId), vidPid) != ReaderBindingState.NotShared)
            throw new InvalidOperationException($"Unbinding completed, but usbipd did not report Bus ID {busId} as not shared. Check its current state before retrying.");
    }

    private static UsbDeviceSnapshot? FindReader(IEnumerable<UsbDeviceSnapshot> devices, string busId) =>
        devices.FirstOrDefault(device =>
            string.Equals(device.BusId, busId, StringComparison.OrdinalIgnoreCase));

    private static async Task<List<UsbDeviceSnapshot>> GetDeviceSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var scriptPath = Path.Combine(AppContext.BaseDirectory, "UsbDeviceSnapshot.ps1");
        if (!File.Exists(scriptPath))
            throw new FileNotFoundException("USB device discovery script not found.", scriptPath);

        var info = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-ExecutionPolicy");
        info.ArgumentList.Add("Bypass");
        info.ArgumentList.Add("-File");
        info.ArgumentList.Add(scriptPath);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start PowerShell for USB device discovery.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }

        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"USB device discovery failed: {error.Trim()}");

        var snapshot = JsonSerializer.Deserialize<UsbDeviceSnapshotResult>(output,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new JsonException("USB device discovery returned no data.");
        if (snapshot.MappingErrors.Count > 0)
            throw new InvalidOperationException(string.Join(" ", snapshot.MappingErrors));
        return snapshot.Devices;
    }

    private static async Task RunUsbipdElevatedAsync(string command, string busId)
    {
        if (!Regex.IsMatch(busId, @"^\d+-[\d.]+$"))
            throw new InvalidOperationException("The saved USB Bus ID is invalid.");

        var info = new ProcessStartInfo("usbipd.exe")
        {
            Arguments = $"{command} --busid {busId}",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Normal
        };
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start usbipd.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"usbipd exited with code {process.ExitCode}.");
    }
}
