using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml;
using PiWinImage.Linux;

namespace PiWinImage.Windows;

public sealed partial class MainWindow
{
    private CancellationTokenSource? backupCancellation;

    private void UpdateBackupButton(bool unavailable)
    {
        BackupPanel.StartBackupButton.IsEnabled = !IsRestoreMode && !unavailable && !backupLocationBusy && !closing &&
            ownedReader is not null && monitorHealthy && !ownershipUncertain &&
            cardProgress == CardProgress.None && cardViewAvailable && BackupPanel.Browser.Visibility == Visibility.Visible &&
            !string.IsNullOrWhiteSpace(BackupPanel.BackupDestinationText.Text);
        BackupPanel.StartRestoreButton.IsEnabled = IsRestoreMode && !unavailable && !backupLocationBusy && !closing &&
            ownedReader is not null && monitorHealthy && !ownershipUncertain &&
            cardProgress == CardProgress.None && cardViewAvailable && BackupPanel.Browser.Visibility == Visibility.Visible &&
            restorePreviewReady &&
            !string.IsNullOrWhiteSpace(BackupPanel.BackupDestinationText.Text);
    }

    private void CancelBackup_Click(object sender, RoutedEventArgs e) => backupCancellation?.Cancel();

    private async void StartBackup_Click(object sender, RoutedEventArgs e)
    {
        if (IsRestoreMode || backupCancellation is not null || ownedReader is not { } reader ||
            reader.ReaderPath is null || reader.UsbAddress is null || connectedDistro is not string distro ||
            linuxDeployment is null) return;

        var destination = BackupPanel.BackupDestinationText.Text;
        using var cancellation = new CancellationTokenSource();
        backupCancellation = cancellation;
        var version = deviceEventVersion;
        var completed = false;
        SetBusy(true);
        SetCardStatus(null);
        BackupPanel.CancelBackupButton.Visibility = Visibility.Visible;
        BackupPanel.BackupProgressText.Text = "Checking card and backup destination...";
        try
        {
            if (!Path.IsPathFullyQualified(destination) || destination.StartsWith(@"\\", StringComparison.Ordinal) ||
                File.Exists(destination) || Directory.Exists(destination))
                throw new InvalidOperationException("Choose a new backup folder on a local Windows drive.");
            var driveRoot = Path.GetPathRoot(destination);
            if (driveRoot is null || new DriveInfo(driveRoot).DriveType == DriveType.Network)
                throw new InvalidOperationException("Choose a new backup folder on a local Windows drive.");
            if (!monitorHealthy || ownershipUncertain ||
                await usbDeviceService.GetReaderBindingStateAsync(reader.InstanceId, reader.VidPid) != ReaderBindingState.Attached)
                throw new InvalidOperationException("The attached reader cannot be verified.");
            var browser = BackupPanel.Browser.CoreWebView2 ?? throw new InvalidOperationException("The card view is unavailable.");
            const string script = """
                (() => {
                    const card = document.querySelector('input[name="selected-card"]:checked');
                    if (!card) return null;
                    const partitions = Array.from(card.closest('.card-selection').querySelectorAll('input[name="selected-partition"]:checked'))
                        .map(p => ({ Path: p.value, Size: p.dataset.size, Start: p.dataset.start || null, FsType: p.dataset.filesystem || null, Uuid: p.dataset.uuid || null }));
                    return { Path: card.value, Size: card.dataset.size, PartitionTable: card.dataset.partitionTable || null, Partitions: partitions };
                })()
                """;
            var json = await browser.ExecuteScriptAsync(script);
            var selection = JsonSerializer.Deserialize(json, BackupJsonContext.Default.BackupUiSelection)
                ?? throw new InvalidOperationException("Select a card before starting a backup.");
            if (selection.Partitions is not { Length: > 0 })
                throw new InvalidOperationException("Select at least one partition to back up.");
            if (version != deviceEventVersion || !monitorHealthy || ownershipUncertain)
                throw new InvalidOperationException("The reader changed while preparing the backup.");
            var request = new BackupRequest(reader.VidPid, reader.Baseline, reader.ReaderPath, reader.UsbAddress,
                selection.Path, selection.Size, selection.PartitionTable, selection.Partitions.Select(part => part.ToSelection()).ToArray());
            SetCardViewInteractive(false);
            await RunBackupAsync(distro, linuxDeployment.BinaryPath, destination, request, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (version != deviceEventVersion || !monitorHealthy || ownershipUncertain || ownedReader != reader)
                throw new InvalidOperationException("The reader changed before the backup could be finalized.");
            var marker = Path.Combine(destination, "INCOMPLETE.txt");
            if (!File.Exists(marker)) throw new IOException("The backup's incomplete marker is missing.");
            File.Delete(marker);
            BackupPanel.BackupProgressText.Text = "Backup complete.";
            completed = true;
        }
        catch (OperationCanceledException)
        {
            BackupPanel.BackupProgressText.Text = version != deviceEventVersion || !monitorHealthy
                ? "Backup stopped because the reader or device monitor changed. Any incomplete backup folder has been left in place."
                : "Backup cancelled. Any incomplete backup folder has been left in place.";
        }
        catch (Exception ex) when (IsCardError(ex))
        {
            BackupPanel.BackupProgressText.Text = $"Backup failed: {ex.Message} Any incomplete backup folder has been left in place.";
        }
        finally
        {
            BackupPanel.CancelBackupButton.Visibility = Visibility.Collapsed;
            backupCancellation = null;
            if (ownedReader is not null && monitorHealthy && !ownershipUncertain)
            {
                if (completed && ownedReader == reader && deviceEventVersion == version)
                {
                    SetCardViewAvailable();
                    SetCardViewInteractive(true);
                }
                else
                {
                    QueueCardRefresh();
                }
            }
            SetBusy(false);
        }
    }

    private async Task RunBackupAsync(string distro, string binary, string destination, BackupRequest request, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo("wsl.exe")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-d", distro, "-u", "root", "--", "sh", "-s" })
            info.ArgumentList.Add(argument);
        info.Environment["PIWINIMAGE_LINUX_APP"] = binary;
        info.Environment["PIWINIMAGE_BACKUP_DESTINATION"] = destination;
        var inherited = info.Environment.TryGetValue("WSLENV", out var wslEnv) ? wslEnv : null;
        const string paths = "PIWINIMAGE_LINUX_APP/p:PIWINIMAGE_BACKUP_DESTINATION/p";
        info.Environment["WSLENV"] = string.IsNullOrEmpty(inherited) ? paths : $"{inherited}:{paths}";

        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start the Linux backup worker.");
        var error = process.StandardError.ReadToEndAsync();
        var exit = process.WaitForExitAsync();
        try
        {
            await process.StandardInput.WriteAsync("exec \"$PIWINIMAGE_LINUX_APP\" --backup-job\n");
            await process.StandardInput.FlushAsync();
            var readyTask = process.StandardOutput.ReadLineAsync(cancellationToken).AsTask();
            var ready = await readyTask.WaitAsync(TimeSpan.FromSeconds(45), cancellationToken);
            if (ready != "PIWINIMAGE_BACKUP_READY")
            {
                var details = process.HasExited ? (await error).Trim() : string.Empty;
                throw new InvalidOperationException(string.IsNullOrEmpty(details)
                    ? "Linux backup worker did not become ready."
                    : $"Linux backup worker did not become ready: {details}");
            }
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(request, BackupJsonContext.Default.BackupRequest) + "\n");
            await process.StandardInput.FlushAsync();

            var progress = ReadBackupProgressAsync(process);
            var cancelled = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            if (await Task.WhenAny(exit, cancelled) == cancelled)
                process.StandardInput.Close();
            await exit;
            await progress;
            var errorText = (await error).Trim();
            cancellationToken.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(errorText) ? "Linux backup worker failed." : errorText);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.StandardInput.Close();
                await exit;
            }
        }
    }

    private async Task ReadBackupProgressAsync(Process process)
    {
        string? line;
        while ((line = await process.StandardOutput.ReadLineAsync()) is not null)
            BackupPanel.BackupProgressText.Text = line;
    }
}
