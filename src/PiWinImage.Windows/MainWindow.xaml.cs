using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace PiWinImage.Windows;

public sealed partial class MainWindow : Window
{
    private Process? service;
    private string? connectedDistro;
    private string? token;
    private int port;
    private bool busy;
    private bool starting;
    private bool closing;
    private bool browserInitialized;
    private bool updatingSelection = true;
    private bool settingsWritable = true;
    private ReaderBindingState readerBindingState = ReaderBindingState.Unknown;
    private string? readerStateMessage;
    private string? readerOperationMessage;
    private bool readerChecking;
    private CancellationTokenSource? identifyReaderCancellation;
    private readonly UsbDeviceService usbDeviceService = new();
    private AppSettings settings = new();
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PiWinImage", "settings.json");

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new global::Windows.Graphics.SizeInt32(950, 650));
        AppWindow.Closing += OnClosing;
        _ = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        starting = true;
        try
        {
            LoadSettings();
            await Task.WhenAll(RefreshReaderStateAsync(), InitializeWslAsync());
        }
        finally
        {
            starting = false;
            SetBusy(busy);
        }
    }

    private async Task InitializeWslAsync()
    {
        await RefreshDistrosAsync();
        if (!closing && settings.AutoConnect && DistroPicker.SelectedItem is string selected &&
            selected == settings.LastInstance)
            await ConnectAsync();
    }

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
                settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath))
                    ?? throw new JsonException("Settings must be a JSON object.");
            AutoConnectCheckBox.IsChecked = settings.AutoConnect;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            settingsWritable = false;
            ShowSettingsWarning($"Could not load settings from {SettingsPath}: {ex.Message}. Settings will not be overwritten.");
        }
        UpdateReaderControls();
    }

    private bool SaveSettings()
    {
        if (!settingsWritable) return false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            var tempPath = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tempPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tempPath, SettingsPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            settingsWritable = false;
            ShowSettingsWarning($"Could not save settings to {SettingsPath}: {ex.Message}");
            return false;
        }
    }

    private void ShowSettingsWarning(string message)
    {
        SettingsWarning.Title = "PiWinImage settings";
        SettingsWarning.Message = message;
        SettingsWarning.IsOpen = true;
    }

    private void DistroPicker_SelectionChanged(object sender, Microsoft.UI.Xaml.Controls.SelectionChangedEventArgs e)
    {
        if (updatingSelection || DistroPicker.SelectedItem is not string selected) return;
        settings.LastInstance = selected;
        SaveSettings();
    }

    private void AutoConnectCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (updatingSelection) return;
        settings.AutoConnect = AutoConnectCheckBox.IsChecked == true;
        if (DistroPicker.SelectedItem is string selected) settings.LastInstance = selected;
        SaveSettings();
    }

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
            CardStatusText.Text = "Preparing card inspection...";
            await SendCardRequestAsync(client, HttpMethod.Post, $"{address}/api/card/clear");
            Browser.CoreWebView2.Reload();
            var baselineJson = await SendCardRequestAsync(client, HttpMethod.Get, $"{address}/api/usb-devices");
            var baseline = JsonSerializer.Deserialize<string[]>(baselineJson) ?? throw new JsonException("Linux USB device list was empty.");
            CardStatusText.Text = "Attaching reader to WSL...";
            await usbDeviceService.AttachReaderAsync(busId, vidPid, distro);
            attachedByUs = true;
            if (await usbDeviceService.GetReaderBindingStateAsync(busId, vidPid) != ReaderBindingState.Attached)
                throw new InvalidOperationException("The selected reader did not remain attached after usbipd reported success.");

            CardStatusText.Text = "Reading card information...";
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
                    CardStatusText.Text = "Detaching reader...";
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
                    Browser.CoreWebView2.Reload();
                    CardStatusText.Text = "Card information updated. Reader detached.";
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or HttpRequestException or TaskCanceledException or COMException)
                {
                    failure = $"Reader detached, but the result could not be displayed: {ex.Message}";
                }
            }
            if (failure is not null) CardStatusText.Text = $"Card inspection failed: {failure}";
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

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshDistrosAsync();

    private async Task RefreshDistrosAsync()
    {
        SetBusy(true);
        try
        {
            var info = new ProcessStartInfo("wsl.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.Unicode,
                StandardErrorEncoding = Encoding.Unicode,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            info.ArgumentList.Add("--list");
            info.ArgumentList.Add("--verbose");
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start WSL.");
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var output = await outputTask;
            if (process.ExitCode != 0) throw new InvalidOperationException((await errorTask).Trim());

            var distros = output.Split('\n')
                .Select(line => Regex.Match(line.TrimEnd('\r', '\0'), @"^\s*\*?\s*(?<name>.+?)\s{2,}.+?\s+(?<version>[12])\s*$"))
                .Where(match => match.Success && match.Groups["version"].Value == "2")
                .Select(match => match.Groups["name"].Value.Trim())
                .ToArray();
            updatingSelection = true;
            try
            {
                DistroPicker.ItemsSource = distros;
                DistroPicker.SelectedItem = settings.LastInstance is null
                    ? distros.FirstOrDefault()
                    : distros.FirstOrDefault(name => name == settings.LastInstance);
            }
            finally
            {
                updatingSelection = false;
            }
            StatusText.Text = distros.Length == 0
                ? "No WSL 2 instances found. Install WSL and Ubuntu first."
                : settings.LastInstance is not null && DistroPicker.SelectedItem is null
                    ? $"Saved WSL instance '{settings.LastInstance}' was not found. Select an instance to continue."
                    : "Select your Ubuntu instance. No software or disks will be changed.";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            StatusText.Text = $"Could not list WSL instances: {ex.Message}";
        }
        finally
        {
            updatingSelection = false;
            SetBusy(false);
        }
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (service is null)
        {
            await ConnectAsync();
            return;
        }

        SetBusy(true);
        try
        {
            var distro = connectedDistro;
            var stoppedCleanly = await StopServiceAsync();
            if (browserInitialized) Browser.CoreWebView2.Navigate("about:blank");
            CardStatusText.Text = string.Empty;
            if (stoppedCleanly)
                StatusText.Text = $"Disconnected from {distro ?? "the WSL instance"}.";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task ConnectAsync()
    {
        if (DistroPicker.SelectedItem is not string distro)
        {
            StatusText.Text = "Select a WSL 2 instance first.";
            return;
        }

        SetBusy(true);
        try
        {
            await StopServiceAsync();
            var binary = FindLinuxBinary();
            token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var info = new ProcessStartInfo("wsl.exe")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var arg in new[] { "-d", distro, "--", "sh", "-s" }) info.ArgumentList.Add(arg);
            info.Environment["PIWINIMAGE_LINUX_APP"] = binary;
            info.Environment["PIWINIMAGE_TOKEN"] = token;
            var inherited = info.Environment.TryGetValue("WSLENV", out var wslEnv) ? wslEnv : null;
            info.Environment["WSLENV"] = string.IsNullOrEmpty(inherited)
                ? "PIWINIMAGE_LINUX_APP/p:PIWINIMAGE_TOKEN"
                : $"{inherited}:PIWINIMAGE_LINUX_APP/p:PIWINIMAGE_TOKEN";

            service = Process.Start(info) ?? throw new InvalidOperationException("Could not start the Linux service.");
            await service.StandardInput.WriteAsync("exec \"$PIWINIMAGE_LINUX_APP\"\n");
            service.StandardInput.Close();
            var errorTask = service.StandardError.ReadToEndAsync();
            StatusText.Text = $"Starting Linux service in {distro}...";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            string? line;
            while ((line = await service.StandardOutput.ReadLineAsync(timeout.Token)) is not null)
            {
                if (line.StartsWith("PIWINIMAGE_READY:", StringComparison.Ordinal) &&
                    int.TryParse(line["PIWINIMAGE_READY:".Length..], out port) && port is > 0 and <= 65535)
                    break;
            }
            if (line is null) throw new InvalidOperationException($"Linux service exited: {(await errorTask).Trim()}");
            _ = service.StandardOutput.ReadToEndAsync();
            await WaitForForwardingAsync(timeout.Token);
            await Browser.EnsureCoreWebView2Async();
            if (!browserInitialized)
            {
                Browser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                Browser.CoreWebView2.NavigationStarting += (_, args) =>
                {
                    if (args.Uri == "about:blank") return;
                    if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) ||
                        uri.Scheme != Uri.UriSchemeHttp || uri.Host != "127.0.0.1" || uri.Port != port)
                        args.Cancel = true;
                };
                Browser.CoreWebView2.NavigationCompleted += (_, args) =>
                {
                    if (!args.IsSuccess)
                        StatusText.Text = $"WebView navigation failed: {args.WebErrorStatus}";
                };
                browserInitialized = true;
            }
            Browser.CoreWebView2.Navigate($"http://127.0.0.1:{port}/connect?token={token}");
            connectedDistro = distro;
            ConnectButton.Content = "Disconnect";
            StatusText.Text = $"Connected to {distro}.";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException or UnauthorizedAccessException or HttpRequestException or COMException)
        {
            await StopServiceAsync();
            StatusText.Text = $"Could not start the Linux service: {ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task WaitForForwardingAsync(CancellationToken cancellationToken)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        client.DefaultRequestHeaders.Add("X-PiWinImage-Token", token);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HttpResponseMessage response;
            try
            {
                response = await client.GetAsync($"http://127.0.0.1:{port}/", cancellationToken);
            }
            catch (HttpRequestException) when (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(250, cancellationToken);
                continue;
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(250, cancellationToken);
                continue;
            }
            using (response) response.EnsureSuccessStatusCode();
            return;
        }
    }

    private static string FindLinuxBinary()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "PiWinImage.slnx")))
            {
                var binary = Path.Combine(directory.FullName, "artifacts", "linux-x64", "PiWinImage.Linux");
                if (File.Exists(binary)) return binary;
                break;
            }
            directory = directory.Parent;
        }
        throw new FileNotFoundException("Linux prototype not found. Publish it first as described in README.md.");
    }

    private async Task<bool> StopServiceAsync()
    {
        if (service is null) return true;
        var stoppedCleanly = true;
        try
        {
            if (!service.HasExited && token is not null && port != 0)
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                client.DefaultRequestHeaders.Add("X-PiWinImage-Token", token);
                using var response = await client.PostAsync($"http://127.0.0.1:{port}/shutdown", null);
                response.EnsureSuccessStatusCode();
                await service.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or InvalidOperationException)
        {
            stoppedCleanly = false;
            StatusText.Text = $"Could not stop the Linux service cleanly: {ex.Message}";
        }
        finally
        {
            if (!service.HasExited) service.Kill(entireProcessTree: true);
            service.Dispose();
            service = null;
            connectedDistro = null;
            token = null;
            port = 0;
            ConnectButton.Content = "Connect";
        }
        return stoppedCleanly;
    }

    private void SetBusy(bool value)
    {
        busy = value;
        var unavailable = value || starting;
        RefreshButton.IsEnabled = !unavailable;
        ConnectButton.IsEnabled = !unavailable;
        DistroPicker.IsEnabled = !unavailable;
        var identifying = identifyReaderCancellation is not null;
        IdentifyReaderButton.Visibility = !identifying && readerBindingState is (ReaderBindingState.Shared or ReaderBindingState.ForceBound or ReaderBindingState.Attached)
            ? Visibility.Collapsed
            : Visibility.Visible;
        IdentifyReaderButton.IsEnabled = identifying || (!unavailable &&
            (settings.ReaderBusId is null || settings.ReaderVidPid is null || readerBindingState != ReaderBindingState.Unknown));
        RefreshReaderButton.IsEnabled = !unavailable && settings.ReaderBusId is not null && settings.ReaderVidPid is not null;
        ReaderBindingButton.IsEnabled = !unavailable && readerBindingState is (ReaderBindingState.NotShared or ReaderBindingState.Shared or ReaderBindingState.ForceBound);
        ReaderBindingButton.Visibility = readerBindingState == ReaderBindingState.Attached ? Visibility.Collapsed : Visibility.Visible;
        DetachReaderButton.Visibility = readerBindingState == ReaderBindingState.Attached ? Visibility.Visible : Visibility.Collapsed;
        DetachReaderButton.IsEnabled = !unavailable;
        InspectCardButton.IsEnabled = !unavailable && connectedDistro is not null && readerBindingState == ReaderBindingState.ForceBound;
        ReaderBindingButton.Content = readerBindingState switch
        {
            ReaderBindingState.Shared or ReaderBindingState.ForceBound or ReaderBindingState.Attached => "Unbind",
            _ => "Bind"
        };
        IdentifyReaderButton.Content = identifyReaderCancellation is null ? "Identify reader" : "Cancel identification";
    }

    private void UpdateReaderControls()
    {
        var hasReader = settings.ReaderBusId is string && settings.ReaderVidPid is string;
        SelectedReaderText.Text = hasReader
            ? $"{(string.IsNullOrWhiteSpace(settings.ReaderDescription) ? "USB reader" : settings.ReaderDescription)} ({settings.ReaderBusId}, {settings.ReaderVidPid})"
            : "None";
        var presentation = ReaderStatusPresentation.Create(hasReader, readerBindingState, readerStateMessage);
        ReaderStateText.Text = presentation.State;
        ReaderStatusText.Text = readerOperationMessage is not null
            ? readerOperationMessage + (!readerChecking && readerStateMessage is not null ? $" {readerStateMessage}" : string.Empty)
            : readerChecking ? "Checking reader state..." : presentation.Message;
        ReaderWarningIcon.Visibility = !readerChecking && readerOperationMessage is null && presentation.ShowWarning
            ? Visibility.Visible
            : Visibility.Collapsed;
        SetBusy(busy);
    }

    private void SetReaderOperationMessage(string? message)
    {
        readerOperationMessage = message;
        UpdateReaderControls();
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (closing) return;
        args.Cancel = true;
        if (busy || starting)
        {
            StatusText.Text = "Please wait for the current operation to finish before closing.";
            return;
        }
        closing = true;
        await StopServiceAsync();
        Close();
    }

}
