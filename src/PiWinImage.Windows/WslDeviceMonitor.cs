using System.Diagnostics;

namespace PiWinImage.Windows;

internal sealed class WslDeviceMonitor : IAsyncDisposable
{
    private readonly Process process;
    private readonly Task<string> errors;
    private readonly Action<string, string, string> onEvent;
    private readonly Action<string> onFailure;
    private Task? readTask;
    private bool stopping;

    private WslDeviceMonitor(Process process, Action<string, string, string> onEvent, Action<string> onFailure)
    {
        this.process = process;
        this.onEvent = onEvent;
        this.onFailure = onFailure;
        errors = process.StandardError.ReadToEndAsync();
    }

    public static async Task<WslDeviceMonitor> StartAsync(
        string distro, Action<string, string, string> onEvent, Action<string> onFailure, string executable = "wsl.exe")
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-d", distro, "--", "env", "LC_ALL=C", "udevadm", "monitor", "--udev", "--property" })
            info.ArgumentList.Add(argument);
        var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start the Linux device monitor.");
        var monitor = new WslDeviceMonitor(process, onEvent, onFailure);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var first = await process.StandardOutput.ReadLineAsync(timeout.Token);
            var second = await process.StandardOutput.ReadLineAsync(timeout.Token);
            var third = await process.StandardOutput.ReadLineAsync(timeout.Token);
            if (first != "monitor will print the received events for:" ||
                second is null || !second.StartsWith("UDEV -", StringComparison.Ordinal) || third != "")
            {
                var details = monitor.errors.IsCompletedSuccessfully ? monitor.errors.Result.Trim() : string.Empty;
                throw new InvalidOperationException("The Linux device monitor did not report readiness." +
                    (details.Length == 0 ? string.Empty : $" {details}"));
            }
            monitor.readTask = monitor.ReadEventsAsync();
            return monitor;
        }
        catch
        {
            await monitor.DisposeAsync();
            throw;
        }
    }

    private async Task ReadEventsAsync()
    {
        string? path = null;
        string? subsystem = null;
        string? action = null;
        try
        {
            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync()) is not null)
            {
                if (line.StartsWith("DEVPATH=", StringComparison.Ordinal)) path = line["DEVPATH=".Length..];
                else if (line.StartsWith("SUBSYSTEM=", StringComparison.Ordinal)) subsystem = line["SUBSYSTEM=".Length..];
                else if (line.StartsWith("ACTION=", StringComparison.Ordinal)) action = line["ACTION=".Length..];
                else if (line.Length == 0)
                {
                    if (subsystem is "block" or "usb")
                    {
                        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(action))
                            throw new InvalidOperationException("The Linux device monitor returned an incomplete event.");
                        onEvent(path, subsystem, action);
                    }
                    path = null;
                    subsystem = null;
                    action = null;
                }
            }
            if (!stopping)
            {
                var error = process.HasExited ? (await errors).Trim() : string.Empty;
                onFailure($"Linux device monitoring stopped unexpectedly{(error.Length == 0 ? "." : $": {error}")}");
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            if (!stopping) onFailure($"Linux device monitoring failed: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        stopping = true;
        if (!process.HasExited)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
        }
        if (readTask is not null) await readTask;
        await process.WaitForExitAsync();
        process.Dispose();
    }
}
