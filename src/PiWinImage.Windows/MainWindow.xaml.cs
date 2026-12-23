using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace PiWinImage.Windows;

public sealed partial class MainWindow : Window
{
    private Process? service;
    private LinuxServiceDeployment? linuxDeployment;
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
        MainTabs.SelectionChanged += MainTabs_SelectionChanged;
        BackupPanel.AttachReaderButton.Click += AttachReader_Click;
        BackupPanel.BackupLocationPicker.SelectionChanged += BackupLocationPicker_SelectionChanged;
        BackupPanel.AddBackupLocationButton.Click += AddBackupLocation_Click;
        BackupPanel.RemoveBackupLocationButton.Click += RemoveBackupLocation_Click;
        BackupPanel.ChooseBackupDestinationButton.Click += ChooseBackupDestination_Click;
        BackupPanel.StartBackupButton.Click += StartBackup_Click;
        BackupPanel.StartRestoreButton.Click += StartRestore_Click;
        BackupPanel.CancelBackupButton.Click += CancelBackup_Click;
        ReaderPanel.IdentifyReaderButton.Click += IdentifyReader_Click;
        ReaderPanel.ReaderBindingButton.Click += ReaderBinding_Click;
        ReaderPanel.DetachReaderButton.Click += DetachReader_Click;
        ReaderPanel.RefreshReaderButton.Click += RefreshReader_Click;
        WslPanel.DistroPicker.SelectionChanged += DistroPicker_SelectionChanged;
        WslPanel.RefreshButton.Click += Refresh_Click;
        WslPanel.ConnectButton.Click += Connect_Click;
        WslPanel.RefreshInformationButton.Click += RefreshInformation_Click;
        WslPanel.AutoConnectCheckBox.Checked += AutoConnectCheckBox_Changed;
        WslPanel.AutoConnectCheckBox.Unchecked += AutoConnectCheckBox_Changed;
        AppWindow.Resize(new global::Windows.Graphics.SizeInt32(950, 650));
        AppWindow.Closing += OnClosing;
        _ = InitializeAsync();
    }

    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        BackupPanel.Visibility = MainTabs.SelectedIndex is 0 or 1 ? Visibility.Visible : Visibility.Collapsed;
        ReaderPanel.Visibility = MainTabs.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        WslPanel.Visibility = MainTabs.SelectedIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
        if (MainTabs.SelectedIndex is 0 or 1 && IsRestoreMode != (MainTabs.SelectedIndex == 1))
            SetOperationMode(MainTabs.SelectedIndex == 1);
    }

    private async Task InitializeAsync()
    {
        starting = true;
        SetCardProgress(CardProgress.Checking);
        try
        {
            LoadSettings();
            await Task.WhenAll(RefreshReaderStateAsync(), InitializeWslAsync());
        }
        finally
        {
            starting = false;
            if (cardProgress == CardProgress.Checking) SetCardProgress(CardProgress.None);
            SetBusy(busy);
        }
    }

    private async Task InitializeWslAsync()
    {
        await RefreshDistrosAsync();
        if (!closing && settings.AutoConnect && WslPanel.DistroPicker.SelectedItem is string selected &&
            selected == settings.LastInstance)
            await ConnectAsync();
    }

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var loaded = JsonSerializer.Deserialize(File.ReadAllText(SettingsPath), AppSettingsJsonContext.Default.AppSettings)
                    ?? throw new JsonException("Settings must be a JSON object.");
                BackupLocationValidator.Validate(loaded.BackupLocations);
                settings = loaded;
            }
            WslPanel.AutoConnectCheckBox.IsChecked = settings.AutoConnect;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            settingsWritable = false;
            ShowSettingsWarning($"Could not load settings from {SettingsPath}: {ex.Message}. Settings will not be overwritten.");
        }
        UpdateBackupLocations(settings.LastBackupLocationPath);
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
                File.WriteAllText(tempPath, JsonSerializer.Serialize(settings, AppSettingsJsonContext.Default.AppSettings));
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

    private void SetBusy(bool value)
    {
        busy = value;
        if (!value && !starting && !backupLocationBusy) WindowStatusText.Visibility = Visibility.Collapsed;
        var unavailable = value || starting || backupCancellation is not null;
        UpdateBackupLocationControls();
        WslPanel.RefreshButton.IsEnabled = !unavailable;
        WslPanel.ConnectButton.IsEnabled = !unavailable;
        WslPanel.RefreshInformationButton.IsEnabled = !unavailable && connectedDistro is not null && browserInitialized;
        WslPanel.DistroPicker.IsEnabled = !unavailable;
        var identifying = identifyReaderCancellation is not null;
        ReaderPanel.IdentifyReaderButton.Visibility = !identifying && readerBindingState is (ReaderBindingState.Shared or ReaderBindingState.ForceBound or ReaderBindingState.Attached)
            ? Visibility.Collapsed
            : Visibility.Visible;
        ReaderPanel.IdentifyReaderButton.IsEnabled = identifying || (!unavailable && ownedReader is null &&
            (settings.ReaderInstanceId is null || settings.ReaderVidPid is null || readerBindingState != ReaderBindingState.Unknown));
        ReaderPanel.RefreshReaderButton.IsEnabled = !unavailable && settings.ReaderInstanceId is not null && settings.ReaderVidPid is not null;
        ReaderPanel.ReaderBindingButton.IsEnabled = !unavailable && ownedReader is null && readerBindingState is (ReaderBindingState.NotShared or ReaderBindingState.Shared or ReaderBindingState.ForceBound);
        ReaderPanel.ReaderBindingButton.Visibility = readerBindingState == ReaderBindingState.Attached ? Visibility.Collapsed : Visibility.Visible;
        ReaderPanel.DetachReaderButton.Visibility = readerBindingState == ReaderBindingState.Attached || ownedReader is not null
            ? Visibility.Visible : Visibility.Collapsed;
        ReaderPanel.DetachReaderButton.Content = readerBindingState == ReaderBindingState.Attached ? "Detach" : "Release attachment";
        ReaderPanel.DetachReaderButton.IsEnabled = !unavailable;
        BackupPanel.AttachReaderButton.Content = ownedReader is null ? "Attach" : "Detach";
        BackupPanel.AttachReaderButton.IsEnabled = !unavailable && connectedDistro is not null &&
            (ownedReader is not null || readerBindingState == ReaderBindingState.ForceBound);
        BackupPanel.CardRequirementsText.Text = starting || cardProgress != CardProgress.None
            ? string.Empty
            : ownedReader is not null
                ? string.Empty
            : connectedDistro is null && readerBindingState != ReaderBindingState.ForceBound
                ? "Set up the card reader and connect a WSL instance before attaching it."
                : connectedDistro is null
                    ? "Connect an instance on the WSL Instance tab before attaching the reader."
                    : readerBindingState != ReaderBindingState.ForceBound
                        ? "Check the Card Reader tab before attaching the reader."
                        : string.Empty;
        BackupPanel.CardRequirementsText.Visibility = string.IsNullOrEmpty(BackupPanel.CardRequirementsText.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
        ReaderPanel.ReaderBindingButton.Content = readerBindingState switch
        {
            ReaderBindingState.Shared or ReaderBindingState.ForceBound or ReaderBindingState.Attached => "Unbind",
            _ => "Bind"
        };
        ReaderPanel.IdentifyReaderButton.Content = identifyReaderCancellation is null ? "Identify reader" : "Cancel identification";
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (closing) return;
        args.Cancel = true;
        if (busy || starting || backupLocationBusy || backupCancellation is not null)
        {
            WindowStatusText.Text = "Please wait for the current operation to finish before closing.";
            WindowStatusText.Visibility = Visibility.Visible;
            return;
        }
        closing = true;
        SetBusy(true);
        if (!await TryStopReaderMonitoringAsync())
        {
            closing = false;
            SetBusy(false);
            WindowStatusText.Text = "Reader monitoring could not be stopped. See Backup or Restore.";
            WindowStatusText.Visibility = Visibility.Visible;
            return;
        }
        await StopServiceAsync();
        Close();
    }

}
