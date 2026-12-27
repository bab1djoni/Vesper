using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;

namespace Vesper;

public partial class MainWindow : ISiteSelection
{
    (string? Voice, string? Quality) ISiteSelection.SiteTracks
    {
        get => (_siteChoice.Voice, _siteChoice.Quality);
        set => _siteChoice = new("site", Voice: value.Voice, Quality: value.Quality);
    }

    private string? _torrentVoice;
    private int? _torrentHeight;
    private WatchSource _siteChoice = new("site");
    private int _resumeRequest;

    private TouchDevice? _backTouch;
    private Point _backStart;

    private bool CanGoBack => DetailOverlay.IsVisible && !_detailClosing && !PlaybackHost.IsActive(this);

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.XButton1 || !CanGoBack) return;
        e.Handled = true;
        if (!TryHandleDetailBackKey()) CloseDetail();
    }

    private void DetailTouchDown(object sender, TouchEventArgs e)
    {
        if (_backTouch != null || !CanGoBack) return;
        var start = e.GetTouchPoint(DetailOverlay).Position;
        if (start.X > 26 || !DetailOverlay.CaptureTouch(e.TouchDevice)) return;
        _backTouch = e.TouchDevice;
        _backStart = start;
        e.Handled = true;
    }

    private double SwipeProgress(TouchEventArgs e)
    {
        var delta = e.GetTouchPoint(DetailOverlay).Position - _backStart;
        return Math.Abs(delta.Y) > Math.Max(24, delta.X) ? -1 : Math.Clamp(delta.X / 110, 0, 1);
    }

    private void DetailTouchMove(object sender, TouchEventArgs e)
    {
        if (e.TouchDevice != _backTouch) return;
        var progress = SwipeProgress(e);
        if (progress < 0) { DetailOverlay.ReleaseTouchCapture(e.TouchDevice); return; }
        BackPreview.Visibility = Visibility.Visible;
        BackOffset.X = -48 + 78 * progress;
        BackPreview.Opacity = progress >= 1 ? 1 : .65 * progress;
        e.Handled = true;
    }

    private void DetailLostCapture(object sender, TouchEventArgs e)
    {
        if (e.TouchDevice != _backTouch) return;
        BackPreview.Visibility = Visibility.Collapsed;
        _backTouch = null;
    }

    private void DetailTouchUp(object sender, TouchEventArgs e)
    {
        if (e.TouchDevice != _backTouch) return;
        var complete = SwipeProgress(e) >= 1;
        DetailOverlay.ReleaseTouchCapture(e.TouchDevice);
        e.Handled = true;
        if (complete && CanGoBack && !TryHandleDetailBackKey()) CloseDetail();
    }

    private void ShowHistory()
    {
        CaptureCurrentBrowsePosition();
        CancelBrowseLoad();
        _currentBrowse = null;
        _currentSection = "history";
        _currentQuery = string.Empty;
        SetNavChecked(_currentSection);
        ClearSearchTextSilently();
        HideContentOverlays();
        HideBrowseChrome();
        HomeView.Visibility = Visibility.Collapsed;
        SectionView.Visibility = Visibility.Visible;
        RefreshHistory();
        MainScroll.ScrollToTop();
    }

    private void RefreshHistory()
    {
        if (_currentSection != "history") return;
        var entries = StateStore.History();
        HistoryList.ItemsSource = entries.Select(p => new ContinueItemVm(p)).ToArray();
        SetSectionHeader("history", entries.Length);
        if (entries.Length == 0)
            ShowEmpty("История пока пуста", "Здесь появятся просмотренные фильмы и серии.",
                "Открыть каталог", EmptyActionKind.OpenCatalog);
    }

    private void Forget_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { CommandParameter: ContinueItemVm item }) return;
        StateStore.Forget(item.Entry);
        PersistState(showError: true);
        RefreshAfterPlayback();
    }

    private void ShowSlides(BrowseState state, IReadOnlyList<Film> films)
    {
        var slides = films.Take(6).ToList();
        HeroDots.Children.Clear();
        void Select(Film film)
        {
            state.HeroFilmId = film.Id;
            if (_heroFilm != film) SetHeroFilm(film);
            foreach (Button b in HeroDots.Children)
            {
                bool active = Equals(b.Tag, film.Id);
                b.Content = new Border
                {
                    Background = (Brush)FindResource(active ? "AccentBrush" : "MutedBrush"),
                    CornerRadius = new CornerRadius(4), Width = active ? 23 : 8, Height = 8
                };
            }
        }
        foreach (var film in slides)
        {
            var dot = new Button { Style = (Style)FindResource("GhostButton"), Tag = film.Id,
                ToolTip = film.Title, Padding = new Thickness(6), MinWidth = 0 };
            System.Windows.Automation.AutomationProperties.SetName(dot, film.Title);
            dot.Click += (_, _) => Select(film);
            HeroDots.Children.Add(dot);
        }
        Select(slides.FirstOrDefault(f => f.Id == state.HeroFilmId) ??
            slides.FirstOrDefault(f => !string.IsNullOrEmpty(f.Backdrop)) ?? slides[0]);
    }

    private string SavedTab()
    {
        if (_detailFilm is not { } film) return "online";
        var route = SavedProgressFor(film, _selectedSeason, _selectedEpisode)?.Source?.Tab;
        return PlaybackCore.Call(new { op = "selection.route", route, film.Anime })
            .GetProperty("tab").GetString()!;
    }

    private async void ResumeSelection()
    {
        if (_detailFilm is not { } film || !ApplyManualSelection()) return;
        if (PlaybackHost.IsActive(this)) { DetailPlayerSlot.BringIntoView(); return; }
        var request = ++_resumeRequest;
        int detail = _detailOpenVersion, tab = _sourceTabVersion, revision = _selectionRevision;
        bool Current() => !_isClosing && !_detailClosing && request == _resumeRequest &&
            detail == _detailOpenVersion && tab == _sourceTabVersion && revision == _selectionRevision &&
            _detailFilm == film && !PlaybackHost.IsActive(this);
        var saved = SavedProgressFor(film, _selectedSeason, _selectedEpisode)?.Source;
        if (_currentSourceTab == "torrents")
        {
            DetailJumpToPlayerButton_Click(this, new RoutedEventArgs());
            if (saved?.Tab != "torrents") return;
            if (_torrentResults.Count == 0) await SearchTorrentsAsync();
            if (!Current()) return;
            int i = PlaybackCore.Call(new
            {
                op = "selection.release", id = saved.Release, saved.Voice,
                rows = _torrentResults.Select(r => new { r.Choice.Id, voice = r.Choice.Studio })
            }).GetProperty("index").GetInt32();
            var row = i < 0 ? null : _torrentResults[i];
            if (row == null) ShowToast("Прежняя раздача недоступна. Выберите другую.", ToastKind.Info, 4500);
            else await OpenTorrentChoiceAsync(row.Choice, saved);
            return;
        }
        if (_currentSourceTab != "online" || saved?.Tab != "online" ||
            _voiceFilter != null || _sourceFilter != null || _qualityFilter != null ||
            _chosenAnimeProvider != null)
        {
            DetailWatch_Click(this, new RoutedEventArgs());
            return;
        }
        if (film.Anime && saved.Provider != null)
        {
            var chip = _animeRequests.Keys.FirstOrDefault(c => Equals(c.Tag, saved.Provider));
            if (chip != null && chip.IsChecked != true) chip.IsChecked = true;
        }
        if (film.Anime) await EnsureOnlineLoadedAsync();
        else
        {
            _ = EnsureOnlineLoadedAsync();
            await WaitForCinemaOptionsAsync(saved);
        }
        if (!Current()) return;
        var option = MatchOnlineSelection(saved);
        if (option == null)
        {
            ShowToast("Прежняя озвучка недоступна. Выберите другую.", ToastKind.Info, 4500);
            DetailJumpToPlayerButton_Click(this, new RoutedEventArgs());
            return;
        }
        _showAllOptions = true;
        RenderOnlineOptions();
        await PlayOnlineAsync(film, option);
    }

    // A disconnected provider worker stops loading but does not confirm missing qualities.
    private StreamOption? MatchOnlineSelection(WatchSource saved) =>
        saved.Match(_onlineOptions, complete: _detailFilm?.Anime == true ? !_onlineLoading : _cinemaComplete);

    private void ResetTorrentChoices()
    {
        _torrentVoice = null;
        _torrentHeight = null;
        var style = (Style)FindResource("ChoiceChipStyle");
        void Add(Panel panel, string label, bool all, Action select)
        {
            var chip = CreateFilterChip(label, style, all, panel.Name);
            chip.Checked += (_, _) => { select(); ApplyTorrentFilter(); };
            panel.Children.Add(chip);
        }
        TorrentStudios.Children.Clear();
        TorrentHeights.Children.Clear();
        var voices = _torrentResults.Select(r => r.Choice.Studio).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().Order().ToList();
        if (voices.Count > 0)
        {
            Add(TorrentStudios, "Все озвучки", true, () => _torrentVoice = null);
            foreach (var voice in voices) Add(TorrentStudios, voice, false, () => _torrentVoice = voice);
        }
        var heights = _torrentResults.Select(r => r.Choice.Height).Where(h => h > 0).Distinct().OrderDescending().ToList();
        if (heights.Count > 1)
        {
            Add(TorrentHeights, "Любое качество", true, () => _torrentHeight = null);
            foreach (var height in heights) Add(TorrentHeights, height + "p", false, () => _torrentHeight = height);
        }
    }
}
