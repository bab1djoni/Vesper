using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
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
    }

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
