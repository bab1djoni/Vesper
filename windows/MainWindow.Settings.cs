using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Vesper;

public partial class MainWindow
{
    private bool _settingsDirectoryBusy;
    private bool _suppressTheme;

    private void HideSettingsView()
    {
        if (SettingsView is not null)
            SettingsView.Visibility = Visibility.Collapsed;
    }

    private void ShowSettingsSection()
    {
        CaptureCurrentBrowsePosition();
        CancelBrowseLoad();
        _currentBrowse = null;
        _currentSection = "settings";
        _currentQuery = string.Empty;
        SetNavChecked("settings");
        ClearSearchTextSilently();

        HideContentOverlays();
        PlaceBrowseChrome(false);
        HomeView.Visibility = Visibility.Collapsed;
        SectionView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Visible;
        RefreshSettingsFields();
        MainScroll.ScrollToTop();
        Motion.RevealWithShift(SettingsView, Motion.SectionShift, Motion.SectionMs);
    }

    private void RefreshSettingsFields()
    {
        RefreshSettingsDirectory();
        SettingsDataPath.Text = StateStore.DataDirectory;
        SettingsDataPath.ToolTip = SettingsDataPath.Text;
        SettingsDataError.Visibility = Visibility.Collapsed;
        SyncHideSeedersChecks();
        SyncThemeChecks();
    }

    private void RefreshSettingsDirectory()
    {
        if (SettingsDownloadPath is null)
            return;
        SettingsDownloadPath.Text = _downloadManager.DownloadDirectory;
        SettingsDownloadPath.ToolTip = SettingsDownloadPath.Text;
        var standard = string.Equals(
            _downloadManager.DownloadDirectory,
            DownloadManager.DefaultDownloadsDirectory,
            StringComparison.OrdinalIgnoreCase);
        SettingsResetDirectoryButton.Visibility = standard ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SyncHideSeedersChecks()
    {
        if (HideZeroSeedersCheckBox.IsChecked == _hideZeroSeeders
            && SettingsHideSeedersCheck.IsChecked == _hideZeroSeeders)
            return;
        _suppressTorrentFilter = true;
        HideZeroSeedersCheckBox.IsChecked = _hideZeroSeeders;
        SettingsHideSeedersCheck.IsChecked = _hideZeroSeeders;
        _suppressTorrentFilter = false;
    }

    private void CommitHideZeroSeeders(bool hide)
    {
        if (_suppressTorrentFilter || !_uiReady)
            return;
        if (_hideZeroSeeders != hide && !StateStore.SaveHideZeroSeeders(hide))
        {
            SyncHideSeedersChecks();
            ShowToast("Не удалось сохранить настройку. Список раздач не изменился.", ToastKind.Error);
            return;
        }

        var changed = _hideZeroSeeders != hide;
        _hideZeroSeeders = hide;
        SyncHideSeedersChecks();
        if (changed && _detailFilm is not null && _torrentResults.Count > 0)
            ApplyTorrentFilter();
    }

    private void SettingsHideSeeders_Changed(object sender, RoutedEventArgs e) =>
        CommitHideZeroSeeders(SettingsHideSeedersCheck.IsChecked == true);

    private void SyncThemeChecks()
    {
        _suppressTheme = true;
        foreach (RadioButton button in ThemeChoices.Children)
        {
            var id = (string)button.Tag;
            if (button.DataContext is not AppTheme.Swatch)
                button.DataContext = AppTheme.Preview(id);
            button.IsChecked = AppTheme.Current == id;
        }
        _suppressTheme = false;
    }

    private void SettingsTheme_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressTheme || !_uiReady || sender is not RadioButton { IsChecked: true, Tag: string theme })
            return;
        if (!StateStore.SaveTheme(theme))
        {
            SyncThemeChecks();
            ShowToast("Не удалось сохранить тему.", ToastKind.Error);
            return;
        }
        AppTheme.Apply(theme);
        ApplyWindowTheme();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyWindowTheme();
    }

    private void ApplyWindowTheme()
    {
        var panel = (SolidColorBrush)FindResource("PanelBrush");
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRoundedRectangle(panel, null, new Rect(0, 0, 96, 96), 23, 23);
            drawing.PushTransform(new TranslateTransform(11, 17));
            foreach (System.Windows.Shapes.Path path in ((Canvas)LogoMark.Child).Children)
                drawing.DrawGeometry(path.Fill, null, path.Data);
            drawing.Pop();
        }
        var icon = new RenderTargetBitmap(96, 96, 96, 96, PixelFormats.Pbgra32);
        icon.Render(visual);
        icon.Freeze();
        Icon = icon;

        if (SystemParameters.HighContrast || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
            return;

        var handle = new WindowInteropHelper(this).Handle;
        const int darkMode = 20, captionColor = 35, textColor = 36;
        int enabled = 1;
        if (DwmSetWindowAttribute(handle, darkMode, ref enabled, sizeof(int)) < 0)
            DwmSetWindowAttribute(handle, 19, ref enabled, sizeof(int));
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            SetColor(captionColor, panel.Color);
            SetColor(textColor, ((SolidColorBrush)FindResource("PaperBrush")).Color);
        }

        void SetColor(int attribute, Color color)
        {
            int rgb = color.R | color.G << 8 | color.B << 16;
            DwmSetWindowAttribute(handle, attribute, ref rgb, sizeof(int));
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private async void SettingsChooseDirectory_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog
        {
            Title = "Папка для новых загрузок",
            InitialDirectory = _downloadManager.DownloadDirectory,
            Multiselect = false,
        };
        try
        {
            if (picker.ShowDialog(this) == true)
                await ApplySettingsDirectoryAsync(picker.FolderName);
        }
        catch (Exception)
        {
            ShowSettingsDirectoryError("Не удалось открыть окно выбора папки.");
        }
    }

    private async void SettingsResetDirectory_Click(object sender, RoutedEventArgs e) =>
        await ApplySettingsDirectoryAsync(null);

    private async Task ApplySettingsDirectoryAsync(string? directory)
    {
        if (_settingsDirectoryBusy)
            return;
        _settingsDirectoryBusy = true;
        SettingsDownloadError.Visibility = Visibility.Collapsed;
        SettingsChooseDirectoryButton.IsEnabled = false;
        SettingsResetDirectoryButton.IsEnabled = false;
        try
        {
            await _downloadManager.ChangeDownloadDirectoryAsync(directory);
            RefreshSettingsDirectory();
        }
        catch (DownloadException ex)
        {
            ShowSettingsDirectoryError(ex.Message);
        }
        finally
        {
            SettingsChooseDirectoryButton.IsEnabled = true;
            SettingsResetDirectoryButton.IsEnabled = true;
            _settingsDirectoryBusy = false;
        }
    }

    private void ShowSettingsDirectoryError(string message)
    {
        SettingsDownloadError.Text = message;
        SettingsDownloadError.Visibility = Visibility.Visible;
    }

    private void SettingsOpenDownloads_Click(object sender, RoutedEventArgs e) =>
        OpenSettingsFolder(_downloadManager.DownloadDirectory, SettingsDownloadError);

    private void SettingsOpenData_Click(object sender, RoutedEventArgs e) =>
        OpenSettingsFolder(StateStore.DataDirectory, SettingsDataError);

    private static void OpenSettingsFolder(string path, TextBlock error)
    {
        error.Visibility = Visibility.Collapsed;
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch (Exception)
        {
            error.Text = "Не удалось открыть папку.";
            error.Visibility = Visibility.Visible;
        }
    }
}
