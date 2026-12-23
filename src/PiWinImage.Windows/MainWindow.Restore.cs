using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PiWinImage.Linux;

namespace PiWinImage.Windows;

public sealed partial class MainWindow
{
    private string? restorePartitioningDisk;

    private async void StartRestore_Click(object sender, RoutedEventArgs e)
    {
        if (!IsRestoreMode || backupCancellation is not null || ownedReader is not { } reader ||
            reader.ReaderPath is null || reader.UsbAddress is null || connectedDistro is not string distro ||
            linuxDeployment is null) return;

        var source = BackupPanel.BackupDestinationText.Text;
        using var cancellation = new CancellationTokenSource();
        backupCancellation = cancellation;
        var version = deviceEventVersion;
        SetBusy(true);
        SetCardStatus(null);
        SetCardViewInteractive(false);
        try
        {
            if (!Path.IsPathFullyQualified(source) || source.StartsWith(@"\\", StringComparison.Ordinal))
                throw new InvalidOperationException("Choose a backup folder on a local Windows drive.");
            if (!monitorHealthy || ownershipUncertain ||
                await usbDeviceService.GetReaderBindingStateAsync(reader.InstanceId, reader.VidPid) != ReaderBindingState.Attached)
                throw new InvalidOperationException("The attached reader cannot be verified.");
            var browser = BackupPanel.Browser.CoreWebView2 ?? throw new InvalidOperationException("The card view is unavailable.");
            const string script = """
                (() => {
                    const cards = document.querySelectorAll('input[name="selected-card"]');
                    if (cards.length !== 1) return null;
                    const card = cards[0];
                    const partitions = Array.from(card.closest('.card-selection').querySelectorAll('input[name="selected-partition"]'))
                        .map(p => ({ Path: p.value, Size: p.dataset.size, Start: p.dataset.start || null, FsType: p.dataset.filesystem || null, Uuid: p.dataset.uuid || null }));
                    return { Path: card.value, Size: card.dataset.size, PartitionTable: card.dataset.partitionTable || null, Partitions: partitions };
                })()
                """;
            var selection = JsonSerializer.Deserialize(await browser.ExecuteScriptAsync(script), BackupJsonContext.Default.BackupUiSelection)
                ?? throw new InvalidOperationException("Exactly one card must be present in the reader.");
            var numbers = JsonSerializer.Deserialize(
                await browser.ExecuteScriptAsync("Array.from(document.querySelectorAll('input[name=\"restore-partition\"]:checked')).map(p => Number(p.value))"),
                BackupJsonContext.Default.Int32Array)
                ?? throw new InvalidOperationException("The backup selection is unavailable.");
            if (numbers.Length == 0) throw new InvalidOperationException("Select at least one backup image to restore.");
            cancellation.Token.ThrowIfCancellationRequested();
            if (version != deviceEventVersion || !monitorHealthy || ownershipUncertain)
                throw new InvalidOperationException("The reader changed while preparing the restore.");

            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = "Erase and restore this card?",
                Content = $"Backup: {source}\n\nDestination: {selection.Path} ({selection.Size / 1073741824.0:0.##} GiB)\n" +
                    $"Restore images: {string.Join(", ", numbers.Select(number => $"p{number}"))}\n\n" +
                    "The entire partition table will be replaced. All existing data on the card must be considered lost, " +
                    "including data in unchecked partitions. This cannot be undone.",
                PrimaryButtonText = "Erase and restore",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            cancellation.Token.ThrowIfCancellationRequested();
            if (version != deviceEventVersion || !monitorHealthy || ownershipUncertain || ownedReader != reader ||
                await usbDeviceService.GetReaderBindingStateAsync(reader.InstanceId, reader.VidPid) != ReaderBindingState.Attached)
                throw new InvalidOperationException("The reader changed before the restore started.");

            var request = new RestoreRequest(reader.VidPid, reader.Baseline, reader.ReaderPath, reader.UsbAddress,
                selection.Path, selection.Size, selection.PartitionTable,
                selection.Partitions.Select(part => part.ToSelection()).ToArray(), numbers);
            BackupPanel.CancelBackupButton.Content = "Cancel restore";
            BackupPanel.CancelBackupButton.Visibility = Visibility.Visible;
            BackupPanel.BackupProgressText.Text = "Checking the backup and destination...";
            await RunRestoreAsync(distro, linuxDeployment.BinaryPath, source, request, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (version != deviceEventVersion || !monitorHealthy || ownershipUncertain || ownedReader != reader)
                throw new InvalidOperationException("The reader changed before the restore finished.");
            BackupPanel.BackupProgressText.Text = "Restore complete. Remove the card and test it.";
        }
        catch (OperationCanceledException)
        {
            BackupPanel.BackupProgressText.Text = "Restore stopped. The card may be incomplete or unusable; do not rely on its contents.";
        }
        catch (Exception ex) when (IsCardError(ex))
        {
            BackupPanel.BackupProgressText.Text = $"Restore failed: {ex.Message} The card may be incomplete or unusable.";
        }
        finally
        {
            restorePartitioningDisk = null;
            BackupPanel.CancelBackupButton.Visibility = Visibility.Collapsed;
            BackupPanel.CancelBackupButton.Content = "Cancel backup";
            backupCancellation = null;
            if (ownedReader is not null && monitorHealthy && !ownershipUncertain) QueueCardRefresh();
            SetBusy(false);
        }
    }

    private async Task RunRestoreAsync(string distro, string binary, string source, RestoreRequest request, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo("wsl.exe")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var argument in new[] { "-d", distro, "-u", "root", "--", "sh", "-s" })
            info.ArgumentList.Add(argument);
        info.Environment["PIWINIMAGE_LINUX_APP"] = binary;
        info.Environment["PIWINIMAGE_RESTORE_SOURCE"] = source;
        var inherited = info.Environment.TryGetValue("WSLENV", out var wslEnv) ? wslEnv : null;
        const string paths = "PIWINIMAGE_LINUX_APP/p:PIWINIMAGE_RESTORE_SOURCE/p";
        info.Environment["WSLENV"] = string.IsNullOrEmpty(inherited) ? paths : $"{inherited}:{paths}";
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start the Linux restore worker.");
        var error = process.StandardError.ReadToEndAsync();
        var exit = process.WaitForExitAsync();
        try
        {
            await process.StandardInput.WriteAsync("exec \"$PIWINIMAGE_LINUX_APP\" --restore-job\n");
            await process.StandardInput.FlushAsync();
            var ready = await process.StandardOutput.ReadLineAsync(cancellationToken).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(45), cancellationToken);
            if (ready != "PIWINIMAGE_RESTORE_READY")
                throw new InvalidOperationException(process.HasExited
                    ? $"Linux restore worker did not become ready: {(await error).Trim()}"
                    : "Linux restore worker did not become ready.");
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(request, BackupJsonContext.Default.RestoreRequest) + "\n");
            await process.StandardInput.FlushAsync();
            var progress = ReadRestoreProgressAsync(process, request.DiskPath, cancellationToken);
            var cancelled = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            if (await Task.WhenAny(exit, cancelled) == cancelled) process.StandardInput.Close();
            await exit;
            await progress;
            var errorText = (await error).Trim();
            cancellationToken.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(errorText) ? "Linux restore worker failed." : errorText);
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

    private async Task ReadRestoreProgressAsync(Process process, string disk, CancellationToken cancellationToken)
    {
        string? line;
        while ((line = await process.StandardOutput.ReadLineAsync()) is not null)
        {
            if (line == "PIWINIMAGE_PARTITIONING")
            {
                cancellationToken.ThrowIfCancellationRequested();
                restorePartitioningDisk = disk;
                await process.StandardInput.WriteLineAsync("continue");
                await process.StandardInput.FlushAsync();
            }
            else BackupPanel.BackupProgressText.Text = line;
        }
    }
}
