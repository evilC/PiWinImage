using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;

namespace PiWinImage.Windows;

public partial class MainWindow : Window
{
    private Process? service;
    private string? token;
    private int port;
    private bool closing;
    private bool connecting;
    private bool updatingSelection = true;
    private bool settingsWritable = true;
    private AppSettings settings = new();
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PiWinImage", "settings.json");

    public MainWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            LoadSettings();
            await RefreshDistrosAsync();
            if (!closing && settings.AutoConnect && DistroPicker.SelectedItem is string selected &&
                selected == settings.LastInstance)
                await ConnectAsync();
        };
        Closing += MainWindow_Closing;
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshDistrosAsync();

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
            MessageBox.Show(this, $"Could not load settings from {SettingsPath}:\n{ex.Message}\n\nSettings will not be overwritten.",
                "PiWinImage settings", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SaveSettings()
    {
        if (!settingsWritable) return;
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
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"Could not save settings to {SettingsPath}:\n{ex.Message}",
                "PiWinImage settings", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void DistroPicker_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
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

    private async Task RefreshDistrosAsync()
    {
        RefreshButton.IsEnabled = false;
        DistroPicker.IsEnabled = false;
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
            RefreshButton.IsEnabled = true;
            DistroPicker.IsEnabled = true;
            updatingSelection = false;
        }
    }

    private async void Connect_Click(object sender, RoutedEventArgs e) => await ConnectAsync();

    private async Task ConnectAsync()
    {
        if (DistroPicker.SelectedItem is not string distro)
        {
            StatusText.Text = "Select a WSL 2 instance first.";
            return;
        }

        ConnectButton.IsEnabled = false;
        RefreshButton.IsEnabled = false;
        DistroPicker.IsEnabled = false;
        connecting = true;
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
            Browser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            Browser.CoreWebView2.NavigationStarting += (_, args) =>
            {
                if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) ||
                    uri.Scheme != Uri.UriSchemeHttp || uri.Host != "127.0.0.1" || uri.Port != port)
                    args.Cancel = true;
            };
            Browser.CoreWebView2.Navigate($"http://127.0.0.1:{port}/connect?token={token}");
            StatusText.Text = $"Connected to {distro}. This prototype is read-only.";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException or UnauthorizedAccessException or HttpRequestException or COMException)
        {
            await StopServiceAsync();
            StatusText.Text = $"Could not start the Linux service: {ex.Message}";
        }
        finally
        {
            ConnectButton.IsEnabled = true;
            RefreshButton.IsEnabled = true;
            DistroPicker.IsEnabled = true;
            connecting = false;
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

    private async Task StopServiceAsync()
    {
        if (service is null) return;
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
            StatusText.Text = $"Could not stop the Linux service cleanly: {ex.Message}";
        }
        finally
        {
            if (!service.HasExited) service.Kill(entireProcessTree: true);
            service.Dispose();
            service = null;
            token = null;
            port = 0;
        }
    }

    private async void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (closing) return;
        e.Cancel = true;
        if (connecting)
        {
            StatusText.Text = "Please wait for the connection attempt to finish before closing.";
            return;
        }
        closing = true;
        await StopServiceAsync();
        Close();
    }

    public sealed class AppSettings
    {
        public string? LastInstance { get; set; }
        public bool AutoConnect { get; set; }
    }
}
