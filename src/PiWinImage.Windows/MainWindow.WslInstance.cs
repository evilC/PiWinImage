using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace PiWinImage.Windows;

public sealed partial class MainWindow
{
    private void DistroPicker_SelectionChanged(object sender, Microsoft.UI.Xaml.Controls.SelectionChangedEventArgs e)
    {
        if (updatingSelection || WslPanel.DistroPicker.SelectedItem is not string selected) return;
        settings.LastInstance = selected;
        SaveSettings();
    }

    private void AutoConnectCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (updatingSelection) return;
        settings.AutoConnect = WslPanel.AutoConnectCheckBox.IsChecked == true;
        if (WslPanel.DistroPicker.SelectedItem is string selected) settings.LastInstance = selected;
        SaveSettings();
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
                WslPanel.DistroPicker.ItemsSource = distros;
                WslPanel.DistroPicker.SelectedItem = settings.LastInstance is null
                    ? distros.FirstOrDefault()
                    : distros.FirstOrDefault(name => name == settings.LastInstance);
            }
            finally
            {
                updatingSelection = false;
            }
            WslPanel.StatusText.Text = distros.Length == 0
                ? "No WSL 2 instances found. Install WSL and Ubuntu first."
                : settings.LastInstance is not null && WslPanel.DistroPicker.SelectedItem is null
                    ? $"Saved WSL instance '{settings.LastInstance}' was not found. Select an instance to continue."
                    : "Select your Ubuntu instance. No software or disks will be changed.";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            WslPanel.StatusText.Text = $"Could not list WSL instances: {ex.Message}";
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
            if (!await TryStopReaderMonitoringAsync())
            {
                WslPanel.StatusText.Text = "Could not disconnect because reader monitoring could not be stopped. See Backup or Restore.";
                return;
            }
            var distro = connectedDistro;
            var stoppedCleanly = await StopServiceAsync();
            if (browserInitialized)
            {
                BackupPanel.Browser.CoreWebView2.Navigate("about:blank");
                WslPanel.Browser.CoreWebView2.Navigate("about:blank");
            }
            if (stoppedCleanly)
                WslPanel.StatusText.Text = $"Disconnected from {distro ?? "the WSL instance"}.";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task ConnectAsync()
    {
        if (WslPanel.DistroPicker.SelectedItem is not string distro)
        {
            WslPanel.StatusText.Text = "Select a WSL 2 instance first.";
            return;
        }

        SetBusy(true);
        try
        {
            if (!await StopServiceAsync())
                throw new InvalidOperationException("The previous Linux service could not be cleaned up.");
            var publishedBinary = FindLinuxBinary();
            WslPanel.StatusText.Text = "Preparing Linux service...";
            linuxDeployment = await Task.Run(() => LinuxServiceDeployment.Create(publishedBinary));
            var binary = linuxDeployment.BinaryPath;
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
            info.Environment["PIWINIMAGE_COORDINATOR"] = linuxDeployment.CoordinatorPath;
            info.Environment["PIWINIMAGE_PUBLISHED_APP"] = publishedBinary;
            info.Environment["PIWINIMAGE_DEPLOYMENT_ROOT"] = Path.Combine(Path.GetTempPath(), "PiWinImage");
            info.Environment["PIWINIMAGE_TOKEN"] = token;
            var inherited = info.Environment.TryGetValue("WSLENV", out var wslEnv) ? wslEnv : null;
            info.Environment["WSLENV"] = string.IsNullOrEmpty(inherited)
                ? "PIWINIMAGE_LINUX_APP/p:PIWINIMAGE_COORDINATOR/p:PIWINIMAGE_PUBLISHED_APP/p:PIWINIMAGE_DEPLOYMENT_ROOT/p:PIWINIMAGE_TOKEN"
                : $"{inherited}:PIWINIMAGE_LINUX_APP/p:PIWINIMAGE_COORDINATOR/p:PIWINIMAGE_PUBLISHED_APP/p:PIWINIMAGE_DEPLOYMENT_ROOT/p:PIWINIMAGE_TOKEN";

            service = Process.Start(info) ?? throw new InvalidOperationException("Could not start the Linux service.");
            var startedService = service;
            startedService.EnableRaisingEvents = true;
            startedService.Exited += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (service != startedService) return;
                RestoreServiceUnavailable("The Linux service stopped unexpectedly. Reconnect to inspect the backup.");
                if (ownedReader is not null) DeviceMonitorFailed("The Linux service stopped unexpectedly.");
            });
            await service.StandardInput.WriteAsync("exec \"$PIWINIMAGE_COORDINATOR\" --start-service\n");
            await service.StandardInput.FlushAsync();
            var errorTask = service.StandardError.ReadToEndAsync();
            WslPanel.StatusText.Text = $"Starting Linux service in {distro}...";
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
            await BackupPanel.Browser.EnsureCoreWebView2Async();
            await WslPanel.Browser.EnsureCoreWebView2Async();
            if (!browserInitialized)
            {
                ConfigureBrowser(BackupPanel.Browser, message => SetCardStatus(message));
                BackupPanel.Browser.CoreWebView2.NavigationCompleted += (sender, args) =>
                {
                    if (args.IsSuccess) _ = UpdateCardViewModeAsync();
                };
                ConfigureBrowser(WslPanel.Browser, message => WslPanel.StatusText.Text = message);
                browserInitialized = true;
            }
            await NavigateCardPageAsync(BackupPanel.Browser.CoreWebView2, $"http://127.0.0.1:{port}/connect?token={token}");
            WslPanel.Browser.CoreWebView2.Navigate($"http://127.0.0.1:{port}/connect?token={token}&view=prerequisites");
            connectedDistro = distro;
            if (IsRestoreMode)
            {
                BackupPanel.Browser.Visibility = Visibility.Visible;
                await ApplyCardViewModeAsync();
                await ApplyRestoreMessageAsync(restorePreviewVersion);
            }
            if (IsRestoreMode && !string.IsNullOrEmpty(BackupPanel.BackupDestinationText.Text))
                await UpdateRestorePreviewAsync();
            WslPanel.ConnectButton.Content = "Disconnect";
            WslPanel.StatusText.Text = $"Connected to {distro}.";
            await RefreshReaderStateAsync();
            if (readerBindingState == ReaderBindingState.Attached &&
                settings.ReaderInstanceId is string instanceId && settings.ReaderVidPid is string vidPid)
                await AdoptAttachedReaderAsync(distro, instanceId, vidPid);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException or UnauthorizedAccessException or HttpRequestException or COMException or TimeoutException)
        {
            var stoppedCleanly = await StopServiceAsync();
            var cleanupMessage = stoppedCleanly ? string.Empty : $" {WslPanel.StatusText.Text}";
            WslPanel.StatusText.Text = $"Could not start the Linux service: {ex.Message}{cleanupMessage}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void ConfigureBrowser(WebView2 browser, Action<string> reportFailure)
    {
        browser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
        browser.CoreWebView2.NavigationStarting += (_, args) =>
        {
            if (args.Uri == "about:blank") return;
            if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttp || uri.Host != "127.0.0.1" || uri.Port != port)
                args.Cancel = true;
        };
        browser.CoreWebView2.NavigationCompleted += (_, args) =>
        {
            if (!args.IsSuccess)
                reportFailure($"WebView navigation failed: {args.WebErrorStatus}");
        };
    }

    private void RefreshInformation_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            WslPanel.Browser.CoreWebView2.Reload();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            WslPanel.StatusText.Text = $"Could not refresh Linux information: {ex.Message}";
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
#if DEBUG
        return LinuxServiceDeployment.FindPublishedBinary(AppContext.BaseDirectory, allowDevelopmentFallback: true);
#else
        return LinuxServiceDeployment.FindPublishedBinary(AppContext.BaseDirectory, allowDevelopmentFallback: false);
#endif
    }

    private async Task<bool> StopServiceAsync()
    {
        if (service is null) return RemoveLinuxDeployment();
        var stoppedCleanly = true;
        var safeToRemoveDeployment = false;
        try
        {
            if (!service.HasExited && token is not null && port != 0)
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                client.DefaultRequestHeaders.Add("X-PiWinImage-Token", token);
                using var response = await client.PostAsync($"http://127.0.0.1:{port}/shutdown", null);
                response.EnsureSuccessStatusCode();
                await service.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
                safeToRemoveDeployment = true;
            }
            else
            {
                stoppedCleanly = false;
                WslPanel.StatusText.Text = "The Linux service was not available for a clean shutdown.";
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or InvalidOperationException)
        {
            stoppedCleanly = false;
            WslPanel.StatusText.Text = $"Could not stop the Linux service cleanly: {ex.Message}";
        }
        finally
        {
            if (!service.HasExited) service.Kill(entireProcessTree: true);
            service.Dispose();
            service = null;
            connectedDistro = null;
            token = null;
            port = 0;
            RestoreServiceUnavailable("Connect to WSL to inspect the selected backup.");
            WslPanel.ConnectButton.Content = "Connect";
        }
        if (safeToRemoveDeployment)
            stoppedCleanly &= RemoveLinuxDeployment();
        else if (linuxDeployment is not null)
        {
            WslPanel.StatusText.Text += $" Temporary service files were retained at {linuxDeployment.DirectoryPath}.";
            linuxDeployment = null;
        }
        return stoppedCleanly;
    }

    private bool RemoveLinuxDeployment()
    {
        var deployment = linuxDeployment;
        if (deployment is null) return true;
        try
        {
            deployment.Delete();
            linuxDeployment = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            WslPanel.StatusText.Text = $"Could not remove temporary Linux service files at {deployment.DirectoryPath}: {ex.Message}";
            return false;
        }
    }
}
