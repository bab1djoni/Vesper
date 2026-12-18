using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace Vesper;

internal partial class DownloadsWindow : Window
{
    private readonly DownloadManager manager;

    internal DownloadsWindow(DownloadManager manager)
    {
        this.manager = manager;
        InitializeComponent();
        ScrollMotion.Attach(DownloadsScroll);
        DownloadsList.ItemsSource = manager.Items;
        manager.Items.CollectionChanged += Items_CollectionChanged;
        UpdateDirectory();
        UpdateEmptyState();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!manager.IsStopping)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        manager.Items.CollectionChanged -= Items_CollectionChanged;
        base.OnClosing(e);
    }

    private void Items_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateEmptyState();

    private void UpdateEmptyState()
    {
        if (EmptyText is not null)
            EmptyText.Visibility = manager.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Hide();
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed || e.OriginalSource is null)
            return;
        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Hide();

    private void UpdateDirectory()
    {
        DirectoryPath.Text = manager.DownloadDirectory;
        ResetDirectoryButton.ToolTip = DownloadManager.DefaultDownloadsDirectory;
        ResetDirectoryButton.Visibility = string.Equals(manager.DownloadDirectory,
            DownloadManager.DefaultDownloadsDirectory, StringComparison.OrdinalIgnoreCase)
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void ChooseDirectory_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog
        {
            Title = "Папка для новых загрузок",
            InitialDirectory = manager.DownloadDirectory,
            Multiselect = false
        };
        try
        {
            if (picker.ShowDialog(this) == true)
                await ApplyDirectoryAsync(picker.FolderName);
        }
        catch (Exception)
        {
            DirectoryError.Text = "Не удалось открыть окно выбора папки.";
            DirectoryError.Visibility = Visibility.Visible;
        }
    }

    private async void ResetDirectory_Click(object sender, RoutedEventArgs e) => await ApplyDirectoryAsync(null);

    private async Task ApplyDirectoryAsync(string? directory)
    {
        DirectoryError.Visibility = Visibility.Collapsed;
        ChooseDirectoryButton.IsEnabled = ResetDirectoryButton.IsEnabled = false;
        try
        {
            await manager.ChangeDownloadDirectoryAsync(directory);
            UpdateDirectory();
        }
        catch (DownloadException ex)
        {
            DirectoryError.Text = ex.Message;
            DirectoryError.Visibility = Visibility.Visible;
        }
        finally
        {
            ChooseDirectoryButton.IsEnabled = ResetDirectoryButton.IsEnabled = true;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DownloadItem item })
            manager.Cancel(item);
    }

    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DownloadItem item })
            manager.Reveal(item);
    }
}

/// <summary>Ширина полосы прогресса: процент × фактическая ширина дорожки.</summary>
public sealed class DownloadProgressWidthConverter : System.Windows.Data.IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is { Length: >= 2 } &&
            values[0] is double percent && values[1] is double width &&
            !double.IsNaN(percent) && !double.IsNaN(width) && width > 0)
        {
            return Math.Round(Math.Clamp(percent / 100d, 0d, 1d) * width, 2);
        }
        return 0d;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
