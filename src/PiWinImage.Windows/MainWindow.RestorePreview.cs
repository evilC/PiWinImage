using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using Microsoft.UI.Xaml;

namespace PiWinImage.Windows;

public sealed partial class MainWindow
{
    private readonly SemaphoreSlim restorePreviewLock = new(1, 1);
    private long restorePreviewVersion;

    private void ClearRestoreContents()
    {
        restorePreviewVersion++;
        BackupPanel.RestoreBrowser.Visibility = Visibility.Collapsed;
        BackupPanel.RestoreContentsMessage.Text = "Choose a backup folder.";
        BackupPanel.RestoreContentsMessage.Visibility = Visibility.Visible;
    }

    private void RestoreServiceUnavailable(string message)
    {
        restorePreviewVersion++;
        BackupPanel.RestoreBrowser.Visibility = Visibility.Collapsed;
        BackupPanel.RestoreContentsMessage.Text = IsRestoreMode && !string.IsNullOrEmpty(BackupPanel.BackupDestinationText.Text)
            ? message : "Choose a backup folder.";
        BackupPanel.RestoreContentsMessage.Visibility = Visibility.Visible;
    }

    private async Task UpdateRestorePreviewAsync()
    {
        var version = ++restorePreviewVersion;
        var path = BackupPanel.BackupDestinationText.Text;
        var distro = connectedDistro;
        BackupPanel.RestoreBrowser.Visibility = Visibility.Collapsed;
        BackupPanel.RestoreContentsMessage.Visibility = Visibility.Visible;
        if (distro is null || token is null || port == 0)
        {
            BackupPanel.RestoreContentsMessage.Text = "Connect to WSL to inspect the selected backup.";
            return;
        }

        BackupPanel.RestoreContentsMessage.Text = "Inspecting backup contents...";
        await restorePreviewLock.WaitAsync();
        try
        {
            if (version != restorePreviewVersion) return;
            var linuxPath = await TranslateRestorePathAsync(distro, path);
            if (version != restorePreviewVersion) return;
            using var client = CreateCardClient();
            using var content = JsonContent.Create(new { path = linuxPath });
            await SendCardRequestAsync(client, HttpMethod.Put, CardAddress("/api/restore/preview"), content);
            if (version != restorePreviewVersion) return;
            var browser = BackupPanel.RestoreBrowser.CoreWebView2
                ?? throw new InvalidOperationException("The backup contents view is not ready.");
            browser.Navigate($"http://127.0.0.1:{port}/connect?token={token}&view=restore");
            BackupPanel.RestoreContentsMessage.Visibility = Visibility.Collapsed;
            BackupPanel.RestoreBrowser.Visibility = Visibility.Visible;
        }
        catch (Exception ex) when (IsCardError(ex))
        {
            if (version == restorePreviewVersion)
                RestoreServiceUnavailable($"Could not inspect the backup: {ex.Message}");
        }
        finally
        {
            restorePreviewLock.Release();
        }
    }

    private static async Task<string> TranslateRestorePathAsync(string distro, string path)
    {
        var info = new ProcessStartInfo("wsl.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { "-d", distro, "--", "sh", "-c", "printf '%s' \"$PIWINIMAGE_RESTORE_PATH\"" })
            info.ArgumentList.Add(arg);
        info.Environment["PIWINIMAGE_RESTORE_PATH"] = path;
        var inherited = info.Environment.TryGetValue("WSLENV", out var wslEnv) ? wslEnv : null;
        info.Environment["WSLENV"] = string.IsNullOrEmpty(inherited)
            ? "PIWINIMAGE_RESTORE_PATH/p" : $"{inherited}:PIWINIMAGE_RESTORE_PATH/p";
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start WSL to translate the backup folder.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (TimeoutException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        var translated = await output;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"WSL could not translate the backup folder: {(await error).Trim()}");
        if (!translated.StartsWith("/", StringComparison.Ordinal))
            throw new InvalidOperationException("The selected folder could not be translated to a Linux path.");
        return translated;
    }
}
