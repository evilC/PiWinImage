using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace PiWinImage.Windows;

public sealed partial class MainWindow
{
    private void ClearRestoreContents()
    {
        BackupPanel.RestorePartitionsGrid.Children.Clear();
        BackupPanel.RestorePartitionsGrid.RowDefinitions.Clear();
        BackupPanel.RestoreContentsMessage.Text = "Choose a backup folder.";
    }

    private void ShowRestoreContents(IReadOnlyList<BackupPartition> partitions)
    {
        var grid = BackupPanel.RestorePartitionsGrid;
        grid.Children.Clear();
        grid.RowDefinitions.Clear();
        AddRow(["Include", "Partition", "Label", "Filesystem", "Size"], null);
        foreach (var partition in partitions)
        {
            var include = new CheckBox { IsChecked = partition.Image is not null, IsEnabled = partition.Image is not null };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(include, $"Include partition {partition.Number} in restore");
            AddRow(["", $"p{partition.Number}", string.IsNullOrEmpty(partition.Label) ? "-" : partition.Label,
                string.IsNullOrEmpty(partition.FileSystem) ? "-" : partition.FileSystem,
                $"{partition.Size / 1073741824.0:0.##} GiB"], include);
        }
        BackupPanel.RestoreContentsMessage.Text = partitions.Any(partition => partition.Image is null)
            ? "Partitions without an image cannot be restored; existing data is not guaranteed to be preserved. Backup contents have not yet been verified."
            : "Select the images to restore. Backup contents have not yet been verified.";

        void AddRow(string[] values, CheckBox? checkbox)
        {
            var row = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var column = 0; column < values.Length; column++)
            {
                FrameworkElement element = column == 0 && checkbox is not null
                    ? checkbox
                    : new TextBlock { Text = values[column], VerticalAlignment = VerticalAlignment.Center };
                Grid.SetRow(element, row);
                Grid.SetColumn(element, column);
                grid.Children.Add(element);
            }
        }
    }
}
