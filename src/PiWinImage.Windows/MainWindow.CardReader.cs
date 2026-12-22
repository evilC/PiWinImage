using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace PiWinImage.Windows;

public sealed partial class MainWindow
{
    private async void IdentifyReader_Click(object sender, RoutedEventArgs e)
    {
        if (identifyReaderCancellation is not null)
        {
            identifyReaderCancellation.Cancel();
            return;
        }

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        identifyReaderCancellation = cancellation;
        SetBusy(true);
        SetReaderOperationMessage("Checking reader state...");
        try
        {
            await EnsureReaderCanBeIdentifiedAsync(cancellation.Token);
            var waitingForEjection = true;
            SetReaderOperationMessage("Checking mounted cards...");
            var progress = new Progress<string>(message =>
            {
                if (identifyReaderCancellation == cancellation && waitingForEjection)
                    SetReaderOperationMessage(message);
            });
            var identified = await usbDeviceService.IdentifyReaderAsync(cancellation.Token, progress);
            waitingForEjection = false;
            SetReaderOperationMessage("Checking reader state...");
            await EnsureReaderCanBeIdentifiedAsync(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            settings.ReaderBusId = identified.BusId;
            settings.ReaderVidPid = identified.VidPid;
            settings.ReaderDescription = identified.Description;
            var saved = SaveSettings();
            await RefreshReaderStateAsync();
            SetReaderOperationMessage(saved
                ? null
                : $"Reader identified at Bus ID {identified.BusId} ({identified.VidPid}), but the settings could not be saved.");
        }
        catch (OperationCanceledException)
        {
            SetReaderOperationMessage("Reader identification cancelled or timed out.");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or JsonException or UnauthorizedAccessException)
        {
            SetReaderOperationMessage($"Could not identify the USB reader: {ex.Message}");
        }
        finally
        {
            identifyReaderCancellation = null;
            SetBusy(false);
        }
    }

    private async Task EnsureReaderCanBeIdentifiedAsync(CancellationToken cancellationToken)
    {
        if (settings.ReaderBusId is not string || settings.ReaderVidPid is not string) return;
        await RefreshReaderStateAsync(cancellationToken);
        if (readerBindingState is ReaderBindingState.Shared or ReaderBindingState.ForceBound or ReaderBindingState.Attached)
            throw new InvalidOperationException("Restore Windows access to the configured reader before identifying another.");
        if (readerBindingState == ReaderBindingState.Unknown)
            throw new InvalidOperationException("Could not verify the configured reader's state. Refresh it before identifying another.");
    }

    private async void RefreshReader_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        SetReaderOperationMessage(null);
        try
        {
            await RefreshReaderStateAsync();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task RefreshReaderStateAsync(CancellationToken cancellationToken = default)
    {
        readerStateMessage = null;
        readerChecking = true;
        UpdateReaderControls();
        if (settings.ReaderBusId is not string busId || settings.ReaderVidPid is not string vidPid)
        {
            readerChecking = false;
            UpdateReaderControls();
            return;
        }
        try
        {
            readerBindingState = await usbDeviceService.GetReaderBindingStateAsync(busId, vidPid, cancellationToken);
            readerStateMessage = readerBindingState switch
            {
                ReaderBindingState.Attached => "Reader is attached. Detach it before restoring Windows access or inspecting a card.",
                ReaderBindingState.Missing => "Reader not found at this port.",
                ReaderBindingState.DifferentDevice => "A different device is at this port; identify the reader again.",
                ReaderBindingState.Unknown => "Unrecognized usbipd state.",
                _ => null
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or JsonException or UnauthorizedAccessException)
        {
            readerBindingState = ReaderBindingState.Unknown;
            readerStateMessage = $"Could not check reader state: {ex.Message}";
        }
        catch (OperationCanceledException)
        {
            readerBindingState = ReaderBindingState.Unknown;
            throw;
        }
        finally
        {
            readerChecking = false;
            UpdateReaderControls();
        }
    }

    private async void ReaderBinding_Click(object sender, RoutedEventArgs e)
    {
        if (settings.ReaderBusId is not string busId || settings.ReaderVidPid is not string vidPid ||
            readerBindingState is not (ReaderBindingState.NotShared or ReaderBindingState.Shared or ReaderBindingState.ForceBound))
        {
            SetReaderOperationMessage("Refresh the reader state before changing its binding.");
            return;
        }

        var binding = readerBindingState == ReaderBindingState.NotShared;
        var succeeded = false;
        SetBusy(true);
        try
        {
            if (binding)
            {
                SetReaderOperationMessage("Approve the administrator prompt to force-bind the reader.");
                await usbDeviceService.ForceBindReaderAsync(busId, vidPid);
            }
            else
            {
                SetReaderOperationMessage("Approve the administrator prompt to restore Windows access.");
                await usbDeviceService.RestoreWindowsAccessAsync(busId, vidPid);
            }
            succeeded = true;
            SetReaderOperationMessage("Checking reader state...");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            SetReaderOperationMessage("Administrator approval was cancelled; reader binding was not changed.");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or JsonException or UnauthorizedAccessException)
        {
            SetReaderOperationMessage($"Could not {(binding ? "force-bind the USB reader" : "restore Windows access")}: {ex.Message}");
        }
        finally
        {
            await RefreshReaderStateAsync();
            if (succeeded) SetReaderOperationMessage(null);
            SetBusy(false);
        }
    }

    private async void DetachReader_Click(object sender, RoutedEventArgs e)
    {
        if (settings.ReaderBusId is not string busId || settings.ReaderVidPid is not string vidPid) return;
        SetBusy(true);
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = "Detach reader?",
                Content = "The reader may be in use by another process or WSL instance. Detaching it may interrupt operations and cause data loss. Continue only if it is safe to detach.",
                PrimaryButtonText = "Detach",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            SetReaderOperationMessage("Detaching reader...");
            await usbDeviceService.DetachReaderAsync(busId, vidPid);
            SetReaderOperationMessage(null);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or JsonException or UnauthorizedAccessException)
        {
            SetReaderOperationMessage($"Could not detach the reader: {ex.Message}");
        }
        finally
        {
            await RefreshReaderStateAsync();
            SetBusy(false);
        }
    }

    private void UpdateReaderControls()
    {
        var hasReader = settings.ReaderBusId is string && settings.ReaderVidPid is string;
        ReaderPanel.SelectedReaderText.Text = hasReader
            ? $"{(string.IsNullOrWhiteSpace(settings.ReaderDescription) ? "USB reader" : settings.ReaderDescription)} ({settings.ReaderBusId}, {settings.ReaderVidPid})"
            : "None";
        var presentation = ReaderStatusPresentation.Create(hasReader, readerBindingState, readerStateMessage);
        ReaderPanel.ReaderStateText.Text = presentation.State;
        ReaderPanel.ReaderStatusText.Text = readerOperationMessage is not null
            ? readerOperationMessage + (!readerChecking && readerStateMessage is not null ? $" {readerStateMessage}" : string.Empty)
            : readerChecking ? "Checking reader state..." : presentation.Message;
        ReaderPanel.ReaderWarningIcon.Visibility = !readerChecking && readerOperationMessage is null && presentation.ShowWarning
            ? Visibility.Visible
            : Visibility.Collapsed;
        SetBusy(busy);
    }

    private void SetReaderOperationMessage(string? message)
    {
        readerOperationMessage = message;
        UpdateReaderControls();
    }
}
