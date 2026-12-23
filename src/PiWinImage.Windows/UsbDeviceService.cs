using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PiWinImage.Windows;

internal sealed class UsbDeviceService
{
    public async Task<UsbDeviceSnapshot?> GetReaderAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        var info = new ProcessStartInfo("usbipd.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        info.ArgumentList.Add("state");
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start usbipd.");
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try { await process.WaitForExitAsync(cancellationToken); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"usbipd state failed ({process.ExitCode}): " +
                (string.IsNullOrWhiteSpace(error) ? output.Trim() : error.Trim()));
        var devices = UsbipdStateParser.Parse(output);
        return ReaderBindingStateEvaluator.FindReader(devices, instanceId);
    }

    public async Task<ReaderBindingState> GetReaderBindingStateAsync(string instanceId, string vidPid, CancellationToken cancellationToken = default) =>
        ReaderBindingStateEvaluator.Evaluate(await GetReaderAsync(instanceId, cancellationToken), vidPid);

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
            if (identified is null || !identified.IsMassStorage || string.IsNullOrWhiteSpace(identified.InstanceId))
                throw new InvalidOperationException("The changed volume could not be matched to a USB mass-storage reader.");
            var currentReader = ReaderBindingStateEvaluator.FindReader(current, identified.InstanceId);
            if (currentReader is null || !string.Equals(currentReader.BusId, identified.BusId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(currentReader.VidPid, identified.VidPid, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The reader changed during identification. Start again.");

            return identified;
        }
    }

    public async Task ForceBindReaderAsync(string instanceId, string vidPid)
    {
        var reader = ReaderBindingStateEvaluator.FindReader(await GetDeviceSnapshotAsync(), instanceId);
        if (reader is null)
            throw new InvalidOperationException("The configured USB reader is not connected.");
        var busId = reader.BusId;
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
        var boundReader = await GetReaderAsync(instanceId);
        if (ReaderBindingStateEvaluator.Evaluate(boundReader, vidPid) is not (ReaderBindingState.Shared or ReaderBindingState.ForceBound))
            throw new InvalidOperationException($"Binding completed, but usbipd did not report Bus ID {busId} as shared. Check its current state before retrying.");
    }

    public async Task RestoreWindowsAccessAsync(string instanceId, string vidPid)
    {
        var reader = await GetReaderAsync(instanceId);
        if (reader is null)
            throw new InvalidOperationException("The configured USB reader is not connected.");
        var busId = reader.BusId;
        if (!string.Equals(reader.VidPid, vidPid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The device at Bus ID {busId} has changed. Re-identify it before restoring Windows access.");
        if (ReaderBindingStateEvaluator.Evaluate(reader, vidPid) is not (ReaderBindingState.Shared or ReaderBindingState.ForceBound))
            throw new InvalidOperationException("The reader is no longer shared without being attached. Refresh its status before restoring Windows access.");

        await RunUsbipdElevatedAsync("unbind", busId);
        if (await GetReaderBindingStateAsync(instanceId, vidPid) != ReaderBindingState.NotShared)
            throw new InvalidOperationException($"Unbinding completed, but usbipd did not report Bus ID {busId} as not shared. Check its current state before retrying.");
    }

    public async Task AttachReaderAsync(string instanceId, string vidPid, string distro)
    {
        var reader = await GetReaderAsync(instanceId);
        if (ReaderBindingStateEvaluator.Evaluate(reader, vidPid) != ReaderBindingState.ForceBound || reader is null)
            throw new InvalidOperationException("The selected reader is not force-bound and unattached. Refresh its state before inspecting.");

        await RunUsbipdAsync("attach", "--wsl", distro, "--busid", reader.BusId);
    }

    public async Task DetachReaderAsync(string instanceId, string vidPid)
    {
        var reader = await GetReaderAsync(instanceId);
        if (ReaderBindingStateEvaluator.Evaluate(reader, vidPid) != ReaderBindingState.Attached || reader is null)
            throw new InvalidOperationException("The selected reader is no longer attached, or its identity cannot be verified. Refresh its state.");

        await RunUsbipdAsync("detach", "--busid", reader.BusId);
        if (await GetReaderBindingStateAsync(instanceId, vidPid) is not (ReaderBindingState.Shared or ReaderBindingState.ForceBound))
            throw new InvalidOperationException("usbipd completed detach, but the reader is not reported as shared and unattached. Check its state.");
    }

    private static async Task RunUsbipdAsync(params string[] arguments)
    {
        var info = new ProcessStartInfo("usbipd.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start usbipd.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var text = $"{await output}\n{await error}".Trim();
        if (process.ExitCode != 0)
        {
            var errors = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(line => line.Contains("error:", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var details = errors.Length > 0 ? string.Join(" ", errors) : text;
            throw new InvalidOperationException($"usbipd exited with code {process.ExitCode}: {details}");
        }
    }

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
