using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace PiWinImage.Windows;

public sealed partial class MainWindow
{
    private bool updatingBackupLocations;
    private bool backupLocationBusy;

    private void SetBackupLocationBusy(bool value)
    {
        backupLocationBusy = value;
        if (!value && !busy && !starting) WindowStatusText.Visibility = Visibility.Collapsed;
        UpdateBackupLocationControls();
    }

    private void UpdateBackupLocationControls()
    {
        var available = !backupLocationBusy && !closing;
        BackupPanel.BackupLocationPicker.IsEnabled = available;
        BackupPanel.AddBackupLocationButton.IsEnabled = available;
        BackupPanel.RemoveBackupLocationButton.IsEnabled = available && SelectedBackupLocationPath() is not null;
        BackupPanel.ChooseBackupDestinationButton.IsEnabled = available;
    }

    private string? SelectedBackupLocationPath() =>
        (BackupPanel.BackupLocationPicker.SelectedItem as ComboBoxItem)?.Tag as string;

    private void UpdateBackupLocations(string? selectedPath = null)
    {
        updatingBackupLocations = true;
        try
        {
            var picker = BackupPanel.BackupLocationPicker;
            picker.Items.Clear();
            picker.Items.Add(new ComboBoxItem { Content = "None (This PC)" });
            var selectedIndex = 0;
            foreach (var location in settings.BackupLocations)
            {
                picker.Items.Add(new ComboBoxItem { Content = location.Name, Tag = location.Path });
                if (string.Equals(location.Path, selectedPath, StringComparison.OrdinalIgnoreCase))
                    selectedIndex = picker.Items.Count - 1;
            }
            picker.SelectedIndex = selectedIndex;
        }
        finally
        {
            updatingBackupLocations = false;
        }
        BackupPanel.BackupDestinationText.Text = string.Empty;
        SetBackupLocationStatus(null);
        UpdateBackupLocationControls();
    }

    private void BackupLocationPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingBackupLocations) return;
        BackupPanel.BackupDestinationText.Text = string.Empty;
        SetBackupLocationStatus(null);
        UpdateBackupLocationControls();
    }

    private async void AddBackupLocation_Click(object sender, RoutedEventArgs e)
    {
        SetBackupLocationBusy(true);
        try
        {
            var picker = new FolderPicker(AppWindow.Id)
            {
                Title = "Choose a parent folder for backups",
                SuggestedStartLocation = PickerLocationId.ComputerFolder
            };
            var result = await picker.PickSingleFolderAsync();
            if (result is null) return;

            var trimmed = Path.TrimEndingDirectorySeparator(result.Path);
            var suggestedName = Path.GetFileName(trimmed);
            if (string.IsNullOrWhiteSpace(suggestedName)) suggestedName = result.Path;
            var name = new TextBox { Header = "Location name", Text = suggestedName };
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(name);
            content.Children.Add(new TextBlock { Text = result.Path, TextWrapping = TextWrapping.Wrap });
            content.Children.Add(error);
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = "Add backup location",
                Content = content,
                PrimaryButtonText = "Add",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary
            };
            dialog.PrimaryButtonClick += (_, args) =>
            {
                var message = BackupLocationValidator.GetError(settings.BackupLocations, name.Text, result.Path);
                if (message is null) return;
                error.Text = message;
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            settings.BackupLocations.Add(new BackupLocation(name.Text.Trim(), result.Path));
            SaveSettings();
            UpdateBackupLocations(result.Path);
        }
        catch (Exception ex) when (IsBackupLocationError(ex))
        {
            SetBackupLocationStatus($"Could not add the backup location: {ex.Message}");
        }
        finally
        {
            SetBackupLocationBusy(false);
        }
    }

    private async void RemoveBackupLocation_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedBackupLocationPath() is not string path) return;
        var location = settings.BackupLocations.Single(item => item.Path == path);
        SetBackupLocationBusy(true);
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = "Remove saved location?",
                Content = $"Remove {location.Name} from the list? The folder and its contents will not be deleted.",
                PrimaryButtonText = "Remove",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            settings.BackupLocations.Remove(location);
            SaveSettings();
            UpdateBackupLocations();
        }
        catch (Exception ex) when (IsBackupLocationError(ex))
        {
            SetBackupLocationStatus($"Could not remove the backup location: {ex.Message}");
        }
        finally
        {
            SetBackupLocationBusy(false);
        }
    }

    private async void ChooseBackupDestination_Click(object sender, RoutedEventArgs e)
    {
        SetBackupLocationBusy(true);
        try
        {
            var parent = SelectedBackupLocationPath();
            if (parent is not null && !Directory.Exists(parent))
                throw new IOException($"The saved parent folder is unavailable: {parent}");
            var picker = new FileSavePicker(AppWindow.Id)
            {
                Title = "Choose a backup folder: enter its name in File name",
                CommitButtonText = "Select",
                SuggestedStartLocation = PickerLocationId.ComputerFolder,
                SettingsIdentifier = parent is null ? "BackupWithoutParent" : "BackupWithParent",
                ShowOverwritePrompt = false
            };
            if (parent is not null) picker.SuggestedFolder = parent;
            var result = await picker.PickSaveFileAsync();
            if (result is null) return;
            if (File.Exists(result.Path) || Directory.Exists(result.Path))
                throw new IOException("That path already exists. Choose a new backup folder name.");
            BackupPanel.BackupDestinationText.Text = result.Path;
            SetBackupLocationStatus(null);
        }
        catch (Exception ex) when (IsBackupLocationError(ex))
        {
            SetBackupLocationStatus($"Could not choose a backup folder: {ex.Message}");
        }
        finally
        {
            SetBackupLocationBusy(false);
        }
    }

    private void SetBackupLocationStatus(string? message)
    {
        BackupPanel.BackupLocationStatus.Message = message ?? string.Empty;
        BackupPanel.BackupLocationStatus.IsOpen = message is not null;
    }

    private static bool IsBackupLocationError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or COMException;
}
