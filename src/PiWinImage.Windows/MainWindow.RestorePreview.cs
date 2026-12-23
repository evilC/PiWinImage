using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;

namespace PiWinImage.Windows;

public sealed partial class MainWindow
{
    private readonly SemaphoreSlim restorePreviewLock = new(1, 1);
    private long restorePreviewVersion;
    private bool restorePreviewReady;
    private string restorePreviewMessage = "Choose a backup folder.";

    private void ClearRestoreContents()
    {
        restorePreviewVersion++;
        restorePreviewReady = false;
        UpdateBackupButton(busy || starting || backupCancellation is not null);
        ShowRestoreMessage("Choose a backup folder.");
    }

    private void RestoreServiceUnavailable(string message)
    {
        restorePreviewVersion++;
        restorePreviewReady = false;
        UpdateBackupButton(busy || starting || backupCancellation is not null);
        ShowRestoreMessage(IsRestoreMode && !string.IsNullOrEmpty(BackupPanel.BackupDestinationText.Text)
            ? message : "Choose a backup folder.");
    }

    private async Task UpdateRestorePreviewAsync()
    {
        var version = ++restorePreviewVersion;
        var path = BackupPanel.BackupDestinationText.Text;
        var distro = connectedDistro;
        restorePreviewReady = false;
        UpdateBackupButton(busy || starting || backupCancellation is not null);
        if (distro is null || token is null || port == 0)
        {
            ShowRestoreMessage("Connect to WSL to inspect the selected backup.");
            return;
        }

        ShowRestoreMessage("Inspecting backup contents...");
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
            var html = await SendCardRequestAsync(client, HttpMethod.Get, CardAddress("/restore"));
            if (version != restorePreviewVersion) return;
            await ReplacePageSectionAsync("restore-contents", html, version);
            if (version != restorePreviewVersion) return;
            restorePreviewReady = true;
            BackupPanel.RestoreStatusText.Visibility = Visibility.Collapsed;
            UpdateBackupButton(busy || starting || backupCancellation is not null);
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

    private void ShowRestoreMessage(string message)
    {
        restorePreviewMessage = message;
        BackupPanel.RestoreStatusText.Text = message;
        BackupPanel.RestoreStatusText.Visibility = IsRestoreMode ? Visibility.Visible : Visibility.Collapsed;
        _ = ApplyRestoreMessageAsync(restorePreviewVersion);
    }

    private async Task ApplyRestoreMessageAsync(long version)
    {
        var browser = BackupPanel.Browser.CoreWebView2;
        if (browser is null || browser.Source is null || browser.Source == "about:blank" || connectedDistro is null) return;
        var message = JsonSerializer.Serialize(restorePreviewMessage);
        try
        {
            var result = await browser.ExecuteScriptAsync($$"""
                (() => {
                    if ((window.piWinImageRestoreVersion ?? -1) > {{version}}) return false;
                    if (window.piWinImageRestoreVersion === {{version}} && window.piWinImageRestoreReady) return false;
                    const target = document.getElementById('restore-contents');
                    if (!target) return false;
                    window.piWinImageRestoreVersion = {{version}};
                    window.piWinImageRestoreReady = false;
                    const paragraph = document.createElement('p');
                    paragraph.textContent = {{message}};
                    target.replaceChildren(paragraph);
                    return true;
                })()
                """);
            if (result == "true" && version == restorePreviewVersion)
                BackupPanel.RestoreStatusText.Visibility = Visibility.Collapsed;
            else if (version == restorePreviewVersion)
                BackupPanel.RestoreStatusText.Text = "Could not update the backup display.";
        }
        catch (Exception ex) when (IsCardError(ex))
        {
            if (version == restorePreviewVersion)
                BackupPanel.RestoreStatusText.Text = $"Could not update the backup display: {ex.Message}";
        }
    }

    private async Task ReplacePageSectionAsync(string id, string html, long? version = null)
    {
        var browser = BackupPanel.Browser.CoreWebView2
            ?? throw new InvalidOperationException("The card and backup view is not ready.");
        var idJson = JsonSerializer.Serialize(id);
        var htmlJson = JsonSerializer.Serialize(html);
        var versionJson = version?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null";
        var result = await browser.ExecuteScriptAsync($$"""
            (() => {
                const version = {{versionJson}};
                if (version !== null && (window.piWinImageRestoreVersion ?? -1) > version) return false;
                const source = new DOMParser().parseFromString({{htmlJson}}, 'text/html').getElementById({{idJson}});
                const target = document.getElementById({{idJson}});
                if (!source || !target) return false;
                if (version !== null) {
                    window.piWinImageRestoreVersion = version;
                    window.piWinImageRestoreReady = true;
                }
                target.replaceChildren(...source.childNodes);
                return true;
            })()
            """);
        if (result != "true")
            throw new InvalidOperationException($"Could not update the {id} display.");
    }

    private static async Task NavigateCardPageAsync(CoreWebView2 browser, string address)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong? navigationId = null;
        void OnStarting(object? sender, CoreWebView2NavigationStartingEventArgs args) => navigationId ??= args.NavigationId;
        void OnCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.NavigationId != navigationId) return;
            if (args.IsSuccess) completed.TrySetResult();
            else completed.TrySetException(new InvalidOperationException($"Backup contents view failed: {args.WebErrorStatus}"));
        }
        browser.NavigationStarting += OnStarting;
        browser.NavigationCompleted += OnCompleted;
        try
        {
            browser.Navigate(address);
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            browser.NavigationStarting -= OnStarting;
            browser.NavigationCompleted -= OnCompleted;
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
