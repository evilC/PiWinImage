using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;

namespace PiWinImage.Windows;

public sealed partial class MainWindow
{
    private async void InspectCard_Click(object sender, RoutedEventArgs e)
    {
        if (connectedDistro is not string distro || token is null ||
            settings.ReaderBusId is not string busId || settings.ReaderVidPid is not string vidPid) return;

        SetBusy(true);
        var attachedByUs = false;
        var safeToDetach = false;
        var detached = false;
        string? failure = null;
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        client.DefaultRequestHeaders.Add("X-PiWinImage-Token", token);
        var address = $"http://127.0.0.1:{port}";
        try
        {
            BackupPanel.CardStatusText.Text = "Preparing card inspection...";
            await SendCardRequestAsync(client, HttpMethod.Post, $"{address}/api/card/clear");
            BackupPanel.Browser.CoreWebView2.Reload();
            var baselineJson = await SendCardRequestAsync(client, HttpMethod.Get, $"{address}/api/usb-devices");
            var baseline = JsonSerializer.Deserialize<string[]>(baselineJson) ?? throw new JsonException("Linux USB device list was empty.");
            BackupPanel.CardStatusText.Text = "Attaching reader to WSL...";
            await usbDeviceService.AttachReaderAsync(busId, vidPid, distro);
            attachedByUs = true;
            if (await usbDeviceService.GetReaderBindingStateAsync(busId, vidPid) != ReaderBindingState.Attached)
                throw new InvalidOperationException("The selected reader did not remain attached after usbipd reported success.");

            BackupPanel.CardStatusText.Text = "Reading card information...";
            using var content = JsonContent.Create(new { vidPid, before = baseline });
            var resultJson = await SendCardRequestAsync(client, HttpMethod.Post, $"{address}/api/card/inspect", content);
            using var result = JsonDocument.Parse(resultJson);
            if (result.RootElement.GetProperty("mounted").GetBoolean())
                throw new InvalidOperationException("A card is mounted in WSL. It has been left attached to avoid interrupting its use.");
            safeToDetach = true;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or
            JsonException or UnauthorizedAccessException or HttpRequestException or TaskCanceledException or KeyNotFoundException or COMException)
        {
            failure = ex.Message;
        }
        finally
        {
            if (attachedByUs && safeToDetach)
            {
                try
                {
                    BackupPanel.CardStatusText.Text = "Detaching reader...";
                    await usbDeviceService.DetachReaderAsync(busId, vidPid);
                    detached = true;
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or JsonException or UnauthorizedAccessException)
                {
                    failure = $"{failure} Could not detach reader: {ex.Message}".Trim();
                }
            }
            if (attachedByUs && !detached)
                failure = $"{failure} The reader may still be attached. Check its state and use Detach only when safe.".Trim();
            if (detached && failure is null)
            {
                try
                {
                    await SendCardRequestAsync(client, HttpMethod.Post, $"{address}/api/card/publish");
                    BackupPanel.Browser.CoreWebView2.Reload();
                    BackupPanel.CardStatusText.Text = "Card information updated. Reader detached.";
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or HttpRequestException or TaskCanceledException or COMException)
                {
                    failure = $"Reader detached, but the result could not be displayed: {ex.Message}";
                }
            }
            if (failure is not null) BackupPanel.CardStatusText.Text = $"Card inspection failed: {failure}";
            await RefreshReaderStateAsync();
            SetBusy(false);
        }
    }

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
