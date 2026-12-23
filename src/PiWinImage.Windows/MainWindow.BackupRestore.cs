using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace PiWinImage.Windows;

public sealed partial class MainWindow
{
    private enum CardProgress { None, Checking, Attaching, Reading, Detaching }

    private sealed class OwnedReader(string instanceId, string vidPid, string[] baseline)
    {
        public string InstanceId { get; } = instanceId;
        public string VidPid { get; } = vidPid;
        public string[] Baseline { get; } = baseline;
        public string? ReaderPath { get; set; }
        public string? UsbAddress { get; set; }
    }

    private sealed record InspectionResult(bool Mounted, string ReaderPath, string UsbAddress);

    private OwnedReader? ownedReader;
    private WslDeviceMonitor? deviceMonitor;
    private bool monitorHealthy;
    private bool ownershipUncertain;
    private bool attachingReader;
    private bool usbRemovalDuringAttach;
    private bool detachingReader;
    private long deviceEventVersion;
    private Task? cardRefreshTask;
    private CardProgress cardProgress;

    private async Task AdoptAttachedReaderAsync(string distro, string instanceId, string vidPid)
    {
        SetCardProgress(CardProgress.Reading);
        try
        {
            ownershipUncertain = false;
            monitorHealthy = true;
            deviceMonitor = await WslDeviceMonitor.StartAsync(distro, DeviceChanged, DeviceMonitorFailed);
            if (!monitorHealthy || await usbDeviceService.GetReaderBindingStateAsync(instanceId, vidPid) != ReaderBindingState.Attached)
                throw new InvalidOperationException("The attached reader or device monitor could not be verified.");
            ownedReader = new OwnedReader(instanceId, vidPid, []);
            QueueCardRefresh();
        }
        catch (Exception ex) when (IsCardError(ex))
        {
            SetCardProgress(CardProgress.None);
            SetCardStatus($"Could not recognize the attached reader: {ex.Message}");
            await StopDeviceMonitorAsync();
        }
    }

    private async Task<bool> TryStopReaderMonitoringAsync()
    {
        detachingReader = true;
        deviceEventVersion++;
        BackupPanel.Browser.Visibility = Visibility.Collapsed;
        SetCardProgress(CardProgress.None);
        try
        {
            if (cardRefreshTask is not null) await cardRefreshTask;
            await StopDeviceMonitorAsync();
            ownedReader = null;
            SetCardViewInteractive(true);
            return true;
        }
        catch (Exception ex) when (IsCardError(ex))
        {
            SetCardStatus($"Could not stop reader monitoring: {ex.Message}");
            return false;
        }
        finally
        {
            detachingReader = false;
        }
    }

    private async void AttachReader_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        try
        {
            if (ownedReader is not null)
            {
                await TryDetachOwnedReaderAsync();
                return;
            }
            if (connectedDistro is not string distro || token is null ||
                settings.ReaderInstanceId is not string instanceId || settings.ReaderVidPid is not string vidPid) return;

            BackupPanel.Browser.Visibility = Visibility.Collapsed;
            SetCardProgress(CardProgress.Attaching);
            SetCardStatus(null);
            ownershipUncertain = false;
            monitorHealthy = true;
            deviceMonitor = await WslDeviceMonitor.StartAsync(distro, DeviceChanged, DeviceMonitorFailed);
            if (!monitorHealthy) throw new InvalidOperationException("Linux device monitoring stopped during startup.");
            using var client = CreateCardClient();
            await SendCardRequestAsync(client, HttpMethod.Post, CardAddress("/api/card/clear"));
            var baselineJson = await SendCardRequestAsync(client, HttpMethod.Get, CardAddress("/api/usb-devices"));
            var baseline = JsonSerializer.Deserialize<string[]>(baselineJson) ?? throw new JsonException("Linux USB device list was empty.");
            attachingReader = true;
            usbRemovalDuringAttach = false;
            await usbDeviceService.AttachReaderAsync(instanceId, vidPid, distro);
            ownedReader = new OwnedReader(instanceId, vidPid, baseline);
            attachingReader = false;
            if (usbRemovalDuringAttach)
            {
                ownershipUncertain = true;
                throw new InvalidOperationException("A USB device was removed while attaching; the reader's connection cannot be verified.");
            }
            if (await usbDeviceService.GetReaderBindingStateAsync(instanceId, vidPid) != ReaderBindingState.Attached)
                throw new InvalidOperationException("The selected reader did not remain attached after usbipd reported success.");
            if (!monitorHealthy) throw new InvalidOperationException("Linux device monitoring stopped while attaching the reader.");
            QueueCardRefresh();
        }
        catch (Exception ex) when (IsCardError(ex))
        {
            SetCardStatus($"Could not attach the reader: {ex.Message} " +
                "If it is attached, check the Card Reader tab before using the recovery detach.");
            BackupPanel.Browser.Visibility = Visibility.Collapsed;
            SetCardProgress(CardProgress.None);
            if (ownedReader is null) await StopDeviceMonitorAsync();
        }
        finally
        {
            attachingReader = false;
            await RefreshReaderStateAsync();
            SetBusy(false);
        }
    }

    private void DeviceChanged(string path, string subsystem, string action)
    {
        if (ownedReader is not { } reader)
        {
            if (attachingReader && subsystem == "usb" && action == "remove") usbRemovalDuringAttach = true;
            return;
        }
        if (reader.ReaderPath is string readerPath)
        {
            var absolutePath = "/sys" + path;
            if (absolutePath != readerPath && !absolutePath.StartsWith(readerPath + "/", StringComparison.Ordinal)) return;
        }
        if (backupCancellation is not null)
        {
            deviceEventVersion++;
            if (action == "remove") BackupPanel.Browser.Visibility = Visibility.Collapsed;
            ownershipUncertain |= subsystem == "usb" && action == "remove";
            backupCancellation.Cancel();
            return;
        }
        if (subsystem == "usb" && action == "remove" &&
            (reader.ReaderPath is null || "/sys" + path == reader.ReaderPath))
        {
            ownershipUncertain = true;
            deviceEventVersion++;
            BackupPanel.Browser.Visibility = Visibility.Collapsed;
            if (!detachingReader)
            {
                SetCardProgress(CardProgress.None);
                SetCardStatus("The reader's USB connection was removed. Its attachment can no longer be verified; use the Card Reader tab for recovery.");
            }
            return;
        }
        if (action == "remove") BackupPanel.Browser.Visibility = Visibility.Collapsed;
        QueueCardRefresh();
    }

    private void DeviceMonitorFailed(string message)
    {
        backupCancellation?.Cancel();
        monitorHealthy = false;
        deviceEventVersion++;
        if (ownedReader is not null)
        {
            BackupPanel.Browser.Visibility = Visibility.Collapsed;
            if (!detachingReader) SetCardProgress(CardProgress.None);
            SetCardStatus($"{message} Card information is unavailable. Use the Card Reader tab for recovery.");
            SetBusy(busy);
        }
    }

    private void QueueCardRefresh()
    {
        deviceEventVersion++;
        SetCardViewInteractive(false);
        if (detachingReader || ownershipUncertain) return;
        if (monitorHealthy) SetCardProgress(CardProgress.Reading);
        if (monitorHealthy && (cardRefreshTask is null || cardRefreshTask.IsCompleted))
            cardRefreshTask = RefreshCardFromEventsAsync();
    }

    private async Task RefreshCardFromEventsAsync()
    {
        while (!detachingReader && monitorHealthy && !ownershipUncertain && ownedReader is { } reader)
        {
            var version = deviceEventVersion;
            try
            {
                await Task.Delay(400);
                if (version != deviceEventVersion) continue;
                using var client = CreateCardClient();
                var result = await InspectReaderAsync(client, reader, waitForStableDevices: false);
                reader.ReaderPath ??= result.ReaderPath;
                reader.UsbAddress ??= result.UsbAddress;
                if (detachingReader || !monitorHealthy || ownershipUncertain || version != deviceEventVersion) continue;
                await SendCardRequestAsync(client, HttpMethod.Post, CardAddress("/api/card/publish"));
                if (detachingReader || !monitorHealthy || ownershipUncertain || version != deviceEventVersion) continue;
                await ReloadCardPageAsync();
                if (detachingReader || !monitorHealthy || ownershipUncertain || version != deviceEventVersion) continue;
                SetCardProgress(CardProgress.None);
                BackupPanel.Browser.Visibility = Visibility.Visible;
                SetCardViewInteractive(true);
                UpdateBackupButton(busy || starting || backupCancellation is not null);
                SetCardStatus(result.Mounted
                    ? "A filesystem is mounted; it must be unmounted before detaching."
                    : null, InfoBarSeverity.Warning);
                return;
            }
            catch (Exception ex) when (IsCardError(ex))
            {
                if (!detachingReader && monitorHealthy && !ownershipUncertain && version != deviceEventVersion) continue;
                if (!detachingReader && monitorHealthy && !ownershipUncertain)
                {
                    BackupPanel.Browser.Visibility = Visibility.Collapsed;
                    SetCardProgress(CardProgress.None);
                    SetCardStatus($"Could not update card information: {ex.Message} " +
                        "Card information is unavailable. Detach when safe or use the Card Reader tab for recovery.");
                }
                return;
            }
        }
    }

    private async Task<InspectionResult> InspectReaderAsync(HttpClient client, OwnedReader reader, bool waitForStableDevices = true)
    {
        using var content = JsonContent.Create(new { vidPid = reader.VidPid, before = reader.Baseline, usbAddress = reader.UsbAddress, waitForStableDevices });
        var json = await SendCardRequestAsync(client, HttpMethod.Post, CardAddress("/api/card/inspect"), content);
        var result = JsonSerializer.Deserialize<InspectionResult>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new JsonException("The Linux service returned no inspection result.");
        if (string.IsNullOrWhiteSpace(result.ReaderPath) ||
            !result.ReaderPath.StartsWith("/sys/devices/", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(result.UsbAddress) ||
            (reader.ReaderPath is not null && result.ReaderPath != reader.ReaderPath) ||
            (reader.UsbAddress is not null && result.UsbAddress != reader.UsbAddress))
            throw new InvalidOperationException("The Linux service could not verify the original reader connection.");
        return result;
    }

    private async Task<bool> TryDetachOwnedReaderAsync()
    {
        if (ownedReader is not { } reader) return true;
        detachingReader = true;
        deviceEventVersion++;
        BackupPanel.Browser.Visibility = Visibility.Collapsed;
        SetCardProgress(CardProgress.Detaching);
        SetCardStatus(null);
        try
        {
            if (cardRefreshTask is not null) await cardRefreshTask;
            var state = await usbDeviceService.GetReaderBindingStateAsync(reader.InstanceId, reader.VidPid);
            if (state is ReaderBindingState.ForceBound or ReaderBindingState.Shared)
            {
                await ReleaseOwnedReaderAsync();
                return true;
            }
            if (state != ReaderBindingState.Attached)
                throw new InvalidOperationException("The selected reader's attachment state cannot be verified.");
            if (!monitorHealthy || ownershipUncertain || reader.UsbAddress is null)
                throw new InvalidOperationException("The original Linux connection or device monitor cannot be verified.");
            var version = deviceEventVersion;
            using var client = CreateCardClient();
            var result = await InspectReaderAsync(client, reader);
            if (result.Mounted)
                throw new InvalidOperationException("A filesystem on the reader is mounted in WSL. Unmount it before detaching.");
            if (!monitorHealthy || version != deviceEventVersion)
                throw new InvalidOperationException("The reader changed while checking whether it was safe to detach. Try again.");
            await usbDeviceService.DetachReaderAsync(reader.InstanceId, reader.VidPid);
            await ReleaseOwnedReaderAsync();
            return true;
        }
        catch (Exception ex) when (IsCardError(ex))
        {
            SetCardStatus($"Could not safely detach the reader: {ex.Message} " +
                "The app remains open; use the Card Reader tab for recovery if needed.");
            return false;
        }
        finally
        {
            detachingReader = false;
            SetCardProgress(CardProgress.None);
        }
    }

    private async Task ReleaseOwnedReaderAsync()
    {
        ownedReader = null;
        try
        {
            await StopDeviceMonitorAsync();
            using var client = CreateCardClient();
            await SendCardRequestAsync(client, HttpMethod.Post, CardAddress("/api/card/clear"));
            await ReloadCardPageAsync();
            BackupPanel.Browser.Visibility = Visibility.Visible;
            SetCardViewInteractive(true);
        }
        catch (Exception ex) when (IsCardError(ex))
        {
            BackupPanel.Browser.Visibility = Visibility.Collapsed;
            SetCardStatus($"Attachment tracking ended, but cleanup failed: {ex.Message}");
        }
    }

    private void SetCardStatus(string? message, InfoBarSeverity severity = InfoBarSeverity.Error)
    {
        BackupPanel.CardStatus.Message = message ?? string.Empty;
        BackupPanel.CardStatus.Severity = severity;
        BackupPanel.CardStatus.IsOpen = message is not null;
    }

    private void SetCardProgress(CardProgress progress)
    {
        cardProgress = progress;
        BackupPanel.CardProgressText.Text = progress switch
        {
            CardProgress.Checking => "Checking reader...",
            CardProgress.Attaching => "Attaching...",
            CardProgress.Reading => "Reading card information...",
            CardProgress.Detaching => "Detaching...",
            _ => string.Empty
        };
        BackupPanel.CardProgressText.Visibility = progress == CardProgress.None ? Visibility.Collapsed : Visibility.Visible;
        SetBusy(busy);
    }

    private void SetCardViewInteractive(bool interactive)
    {
        if (!interactive && BackupPanel.Browser.FocusState != FocusState.Unfocused)
            BackupPanel.Browser.Visibility = Visibility.Collapsed;
        BackupPanel.Browser.IsHitTestVisible = interactive;
        BackupPanel.Browser.IsTabStop = interactive;
    }

    private async Task ApplyCardViewModeAsync()
    {
        var browser = BackupPanel.Browser.CoreWebView2;
        if (browser is null || browser.Source is null || browser.Source == "about:blank") return;
        bool restore;
        do
        {
            restore = IsRestoreMode;
            await browser.ExecuteScriptAsync($"document.documentElement.classList.toggle('restore-mode', {restore.ToString().ToLowerInvariant()});");
        } while (restore != IsRestoreMode);
    }

    private async Task UpdateCardViewModeAsync()
    {
        try { await ApplyCardViewModeAsync(); }
        catch (Exception ex) when (IsCardError(ex))
        {
            BackupPanel.Browser.Visibility = Visibility.Collapsed;
            SetCardStatus($"Could not update the card display: {ex.Message}");
        }
    }

    private async Task StopDeviceMonitorAsync()
    {
        monitorHealthy = false;
        if (deviceMonitor is null) return;
        var monitor = deviceMonitor;
        deviceMonitor = null;
        await monitor.DisposeAsync();
    }

    private HttpClient CreateCardClient()
    {
        if (token is null || port == 0) throw new InvalidOperationException("The Linux service is not connected.");
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        client.DefaultRequestHeaders.Add("X-PiWinImage-Token", token);
        return client;
    }

    private string CardAddress(string path) => $"http://127.0.0.1:{port}{path}";

    private async Task ReloadCardPageAsync()
    {
        var browser = BackupPanel.Browser.CoreWebView2 ?? throw new InvalidOperationException("The card information view is not ready.");
        var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong? navigationId = null;
        void OnStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
        {
            navigationId ??= args.NavigationId;
        }
        void OnCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.NavigationId != navigationId) return;
            if (args.IsSuccess) completed.TrySetResult(true);
            else completed.TrySetException(new InvalidOperationException($"Card view navigation failed: {args.WebErrorStatus}"));
        }
        browser.NavigationStarting += OnStarting;
        browser.NavigationCompleted += OnCompleted;
        try
        {
            browser.Reload();
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await ApplyCardViewModeAsync();
        }
        finally
        {
            browser.NavigationStarting -= OnStarting;
            browser.NavigationCompleted -= OnCompleted;
        }
    }

    private static bool IsCardError(Exception ex) => ex is IOException or InvalidOperationException or
        System.ComponentModel.Win32Exception or JsonException or UnauthorizedAccessException or
        HttpRequestException or OperationCanceledException or KeyNotFoundException or COMException or TimeoutException;

    private static async Task<string> SendCardRequestAsync(HttpClient client, HttpMethod method, string uri, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, uri) { Content = content };
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            var details = body;
            try
            {
                using var problem = JsonDocument.Parse(body);
                if (problem.RootElement.TryGetProperty("detail", out var detail)) details = detail.GetString() ?? body;
            }
            catch (JsonException) { }
            throw new InvalidOperationException($"Linux service returned {(int)response.StatusCode}: {details}");
        }
        return body;
    }
}
