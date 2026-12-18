using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Vesper;

public partial class MainWindow : Window, INotifyPropertyChanged, ISourcePicker
{
    private const string BlankStudioKey = "Другая озвучка";
    private const double PosterGap = 18;
    private const double MinPosterCell = 166;
    private const int MaxSeason = 999;
    private const int MaxEpisode = 99999;

    private static readonly Brush SuccessDotBrush = Freeze(Color.FromRgb(0x9C, 0xD8, 0xAB));
    private static readonly Brush DangerDotBrush = Freeze(Color.FromRgb(0xFF, 0x8E, 0x84));

    private enum ToastKind { Info, Success, Error }
    private enum EmptyActionKind { None, Retry, ClearSearch, OpenCatalog, Home }
    private enum TorrentUiState { Idle, Loading, Cancelled, Error, Empty, Results, Opening }

    private sealed record EpisodeRange(int First, int Last, IReadOnlyList<int> Episodes);

    private readonly ObservableCollection<FilmCardVm> _homeItems = new();
    private readonly ObservableCollection<FilmCardVm> _catalogItems = new();
    private readonly ObservableCollection<ContinueItemVm> _continueItems = new();
    private readonly ObservableCollection<OnlineOptionRow> _onlineRows = new();
    private readonly ObservableCollection<TorrentRowVm> _torrentRows = new();

    private readonly DispatcherTimer _searchTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _saveTimer;
    private readonly RadioButton[] _navButtons;
    private readonly CancellationTokenSource _lifetimeCts = new();

    private bool _uiReady;
    private bool _isClosing;
    private bool _compact;
    private bool _suppressNav;
    private bool _suppressSearchText;
    private bool _suppressSourceTab;
    private bool _suppressProvider;
    private bool _suppressEpisode;
    private bool _suppressSeasonTabs;
    private bool _suppressOnlineFilters;

    private int _cardWidth = 186;
    private string _currentSection = "home";
    private string _currentQuery = string.Empty;
    private string _searchOrigin = "home";
    private EmptyActionKind _emptyAction = EmptyActionKind.None;

    private List<Film> _homeFilms = new();
    private List<Film> _catalogFilms = new();
    private Film? _heroFilm;

    // Карточка фильма
    private Film? _detailFilm;
    private IInputElement? _detailReturnFocus;
    private bool _cinemaPlaybackActive;
    private CancellationTokenSource? _cinemaPlaybackCts;
    private string _selectedProvider = "aniliberty";
    private string _currentSourceTab = "torrents";
    private int _selectedSeason;
    private int _selectedEpisode;

    private readonly List<RadioButton> _seasonTabs = new();
    private readonly List<RadioButton> _episodeRangeChips = new();
    private readonly List<RadioButton> _episodeButtons = new();
    private List<int> _seasonOptions = new();
    private List<int> _episodeOptions = new();
    private List<EpisodeRange> _episodeRanges = new();
    private int _episodeOptionsSeason;
    private int _activeRangeIndex;
    private bool _seasonDataUnavailable;
    private CancellationTokenSource? _seasonLoadCts;
    private CancellationTokenSource? _episodeLoadCts;
    private int _seasonLoadGeneration;
    private int _episodeLoadGeneration;
    private int _selectionRevision;
    private bool _manualEpisodeSelection;

    // Онлайн-варианты
    private readonly List<StreamOption> _onlineOptions = new();
    private IReadOnlyList<StreamOption> _filteredOnline = Array.Empty<StreamOption>();
    private string? _voiceFilter;
    private string? _sourceFilter;
    private int _onlinePlayRevision;
    private string? _qualityFilter;
    private CancellationTokenSource? _resolveCts;
    private int _resolveGeneration;
    private Task? _onlineLoadTask;
    private bool _onlineLoading;
    private bool _onlineLoaded;
    private int _sourceTabVersion;
    private int _animeWatchGeneration;
    private AnimeWatchRequest? _animeWatchPending;

    private readonly record struct AnimeWatchRequest(
        Film Film,
        int DetailOpenVersion,
        int SourceTabVersion,
        int ResolveVersion,
        string Provider,
        int Season,
        int Episode,
        int SelectionRevision);

    // Торренты
    private CancellationTokenSource? _torrentSearchCts;
    private int _torrentSearchGeneration;
    private CancellationTokenSource? _torrentOpenCts;
    private int _torrentOpenGeneration;
    private bool _torrentsEngaged;
    private readonly List<TorrentRowVm> _torrentResults = new();
    private bool _hideZeroSeeders = true;
    private bool _suppressTorrentFilter;

    private readonly DownloadManager _downloadManager;
    private bool _exitStopRequested;
    private bool _exitStopFinished;

    public MainWindow()
    {
        _suppressTorrentFilter = true;
        InitializeComponent();
        _hideZeroSeeders = StateStore.HideZeroSeeders;
        HideZeroSeedersCheckBox.IsChecked = _hideZeroSeeders;
        SettingsHideSeedersCheck.IsChecked = _hideZeroSeeders;
        _suppressTorrentFilter = false;
        _downloadManager = new DownloadManager(this);
        _downloadManager.DownloadDirectoryChanged += (_, _) =>
        {
            RefreshSettingsDirectory();
            if (SettingsDownloadError is not null)
                SettingsDownloadError.Visibility = Visibility.Collapsed;
        };
        _navButtons = new[] { NavHome, NavMovies, NavSeries, NavAnime, NavFavorites, NavSettings };

        HomeGrid.ItemsSource = _homeItems;
        CatalogGrid.ItemsSource = _catalogItems;
        ContinueList.ItemsSource = _continueItems;
        OnlineOptionsList.ItemsSource = _onlineRows;
        TorrentList.ItemsSource = _torrentRows;

        BrowseToolbar.Changed += BrowseToolbar_Changed;
        BrowseToolbar.SectionChanged += BrowseToolbar_SectionChanged;
        MainScroll.ScrollChanged += MainScroll_ScrollChanged;
        MainScroll.PreviewMouseWheel += MainScroll_PreviewMouseWheel;
        ContentRoot.AddHandler(FrameworkElement.RequestBringIntoViewEvent,
            new RequestBringIntoViewEventHandler(ContentRoot_RequestBringIntoView), true);
        PosterGate.AttachViewport(MainScroll);

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _searchTimer.Tick += SearchTimer_Tick;

        _toastTimer = new DispatcherTimer();
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            HideToast();
        };

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            PersistState(showError: true);
        };

        HomeGrid.SizeChanged += Grid_SizeChanged;
        CatalogGrid.SizeChanged += Grid_SizeChanged;
        MainScroll.SizeChanged += (_, _) =>
        {
            if (!_uiReady)
                return;
            UpdateHeroLayout();
            UpdateCardWidth();
            UpdateDetailSizing();
            PosterGate.ScheduleRefresh();
            KickBrowseFillFromViewport();
        };
        try
        {
            var area = SystemParameters.WorkArea;
            Width = Math.Min(Width, Math.Max(MinWidth, area.Width - 24));
            Height = Math.Min(Height, Math.Max(MinHeight, area.Height - 24));
        }
        catch
        {
            // Размер окна по умолчанию подходит и без подгонки под рабочую область.
        }

        _uiReady = true;
        UpdateContinueShelf();
        UpdateSearchVisuals();
        InitializeMotion();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public int CardWidth
    {
        get => _cardWidth;
        private set
        {
            if (_cardWidth == value)
                return;
            _cardWidth = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardWidth)));
        }
    }

    private static Brush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    // =====================================================================
    // Жизненный цикл окна
    // =====================================================================

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_uiReady)
            return;

        UpdateResponsiveLayout();
        UpdateDetailSizing();
        UpdateCardWidth();

        if (!string.IsNullOrWhiteSpace(StateStore.LoadWarning))
            ShowToast(StateStore.LoadWarning!, ToastKind.Error, 5600);

        _suppressNav = true;
        try
        {
            NavHome.IsChecked = true;
        }
        finally
        {
            _suppressNav = false;
        }

        if (!IsKeyboardFocusWithin) NavHome.Focus();
        StartPrefetchOnWindowLoaded();
        await LoadCatalogAsync("home", string.Empty);
        EnqueueHomePrefetchAfterLoad();
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_exitStopFinished)
            return;
        e.Cancel = true;
        if (_exitStopRequested)
            return;
        _exitStopRequested = true;

        if (!_isClosing)
        {
            _isClosing = true;

            _searchTimer.Stop();
            _toastTimer.Stop();
            _saveTimer.Stop();

            try { _lifetimeCts.Cancel(); } catch { }
            CancelPrefetchAll();
            CancelEpisodePickerLoads();
            CancelBrowseLoad();
            try { _resolveCts?.Cancel(); } catch { }
            CancelTorrentSearch();
            CancelTorrentOpen();

            PersistState(showError: false);
        }

        try
        {
            await _downloadManager.StopAsync();
        }
        catch
        {
            // Остановка загрузок не должна мешать закрытию приложения.
        }

        _exitStopFinished = true;
        try
        {
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                // Закрываем после возврата из текущего Closing: синхронный Close() внутри
                // обработчика (когда StopAsync уже завершён) WPF не выполняет.
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (_exitStopFinished)
                            Close();
                    }
                    catch (InvalidOperationException)
                    {
                        // Окно уже закрывается планировщиком WPF.
                    }
                }), DispatcherPriority.Normal);
            }
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_uiReady)
            return;
        UpdateResponsiveLayout();
        UpdateDetailSizing();
        UpdateCardWidth();
    }

    private void Grid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_uiReady && e.WidthChanged)
        {
            UpdateCardWidth();
            PosterGate.ScheduleRefresh();
        }
    }

    // =====================================================================
    // Адаптивность и сетка
    // =====================================================================

    private void UpdateResponsiveLayout()
    {
        if (!_uiReady)
            return;

        var width = ActualWidth > 0 ? ActualWidth : Width;
        var compact = width < 1120;

        if (compact != _compact)
        {
            _compact = compact;
            SidebarColumn.Width = new GridLength(compact ? 78 : 216);
            Sidebar.Padding = compact ? new Thickness(12, 22, 12, 18) : new Thickness(16, 22, 16, 18);
            LogoFull.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            LogoMark.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            SidebarVersion.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;

            var labels = new[] { NavHomeText, NavMoviesText, NavSeriesText, NavAnimeText, NavFavoritesText, NavSettingsText };
            foreach (var label in labels)
                label.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;

            foreach (var nav in _navButtons)
            {
                nav.HorizontalContentAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
                nav.Padding = compact ? new Thickness(0) : new Thickness(12, 0, 12, 0);
                if (nav.Content is StackPanel content)
                    content.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            }

            var contentMargin = compact ? new Thickness(24, 0, 24, 36) : new Thickness(34, 0, 34, 40);
            ContentRoot.Margin = contentMargin;
            TopBar.Margin = compact ? new Thickness(24, 22, 24, 18) : new Thickness(34, 22, 34, 18);
        }

        UpdateHeroLayout();

        DetailTitle.FontSize = width < 1080 ? 26 : 30;
        DetailTitle.LineHeight = width < 1080 ? 32 : 37;
        UpdateDetailSizing();
    }

    private void UpdateHeroLayout()
    {
        if (!_uiReady)
            return;

        var width = ActualWidth > 0 ? ActualWidth : Width;
        var narrow = width < 1180;
        double viewport = MainScroll.ActualHeight;
        if (viewport <= 0)
            viewport = Math.Max(420, (ActualHeight > 0 ? ActualHeight : Height) - 88);

        double posterTarget = viewport < 660 ? 225 : 150;
        const double toolbarHeight = 42;
        var denseViewport = viewport < 660;
        double heroMargin = denseViewport ? 18 : (narrow ? 22 : 28);
        double headerReserve = denseViewport ? 34 : (narrow ? 42 : 46);
        double maxHero = viewport - (heroMargin + headerReserve + toolbarHeight + posterTarget);
        double cap = narrow ? 392 : 424;
        double heroHeight = maxHero >= 300
            ? Math.Min(cap, Math.Max(312, maxHero))
            : Math.Clamp(maxHero, 240, Math.Min(cap, 299));

        HeroCard.Height = heroHeight;
        double cardGap;
        double headerGap;
        double headerFont;
        double contentBottom;
        double kindGap;
        double titleSize;
        double titleLine;
        double titleMax;
        double titleGap;
        double originalSize;
        double originalGap;
        double overviewSize;
        double overviewLine;
        double overviewMax;
        double overviewGap;
        double actionHeight;
        double shelfGap;
        double shelfHeaderGap;
        double shelfFont;

        if (heroHeight >= 400)
        {
            cardGap = 28; headerGap = 16; headerFont = 19;
            contentBottom = 32; kindGap = 12;
            titleSize = 40; titleLine = 46; titleMax = 94; titleGap = 6;
            originalSize = 14.5; originalGap = 10;
            overviewSize = 15; overviewLine = 22; overviewMax = 66; overviewGap = 20;
            actionHeight = 44;
            shelfGap = 26; shelfHeaderGap = 14; shelfFont = 19;
        }
        else if (heroHeight >= 338)
        {
            cardGap = 22; headerGap = 12; headerFont = 18;
            contentBottom = 24; kindGap = 10;
            titleSize = 34; titleLine = 40; titleMax = 82; titleGap = 4;
            originalSize = 14; originalGap = 8;
            overviewSize = 14.5; overviewLine = 21; overviewMax = 42; overviewGap = 16;
            actionHeight = 44;
            shelfGap = 20; shelfHeaderGap = 12; shelfFont = 18;
        }
        else if (heroHeight >= 300)
        {
            cardGap = 18; headerGap = 10; headerFont = 17;
            contentBottom = 18; kindGap = 8;
            titleSize = 30; titleLine = 36; titleMax = 72; titleGap = 4;
            originalSize = 13.5; originalGap = 6;
            overviewSize = 14; overviewLine = 19; overviewMax = 38; overviewGap = 12;
            actionHeight = 40;
            shelfGap = 18; shelfHeaderGap = 10; shelfFont = 17;
        }
        else
        {
            cardGap = 14; headerGap = 8; headerFont = 16;
            contentBottom = 14; kindGap = 8;
            titleSize = 26; titleLine = 32; titleMax = 64; titleGap = 4;
            originalSize = 13.5; originalGap = 4;
            overviewSize = 14; overviewLine = 19; overviewMax = 38; overviewGap = 0;
            actionHeight = 40;
            shelfGap = 16; shelfHeaderGap = 10; shelfFont = 17;
        }

        HeroCard.Margin = new Thickness(0, 0, 0, cardGap);
        HeroContent.Margin = new Thickness(28, 0, 28, contentBottom);
        HeroOverview.MaxWidth = Math.Clamp((ActualWidth - SidebarColumn.ActualWidth) * 0.46, 360, 530);
        HeroKindRow.Margin = new Thickness(0, 0, 0, kindGap);
        HeroTitle.FontSize = titleSize;
        HeroTitle.LineHeight = titleLine;
        HeroTitle.MaxHeight = titleMax;
        HeroTitle.Margin = new Thickness(0, 0, 0, titleGap);
        HeroOriginal.FontSize = originalSize;
        HeroOriginal.Margin = new Thickness(0, 0, 0, originalGap);
        HeroOverview.FontSize = overviewSize;
        HeroOverview.LineHeight = overviewLine;
        HeroOverview.MaxHeight = overviewMax;
        HeroOverview.Margin = new Thickness(0, 0, 0, overviewGap);
        HeroOverview.Visibility = heroHeight >= 300 ? Visibility.Visible : Visibility.Collapsed;
        HeroWatchButton.Height = actionHeight;
        HeroFavoriteButton.Height = actionHeight;
        HeroDetailsButton.Height = actionHeight;

        HomeCatalogHeader.Margin = new Thickness(2, 0, 0, headerGap);
        HomeCatalogTitle.FontSize = headerFont;
        ContinueShelf.Margin = new Thickness(0, 0, 0, shelfGap);
        ContinueShelfHeader.Margin = new Thickness(2, 0, 0, shelfHeaderGap);
        ContinueShelfTitle.FontSize = shelfFont;
    }

    private void UpdateDetailSizing()
    {
        if (!_uiReady)
            return;
        ApplyDetailLayout();
    }

    private void UpdateCardWidth()
    {
        if (!_uiReady)
            return;

        double available = 0;
        if (HomeView.Visibility == Visibility.Visible && HomeGrid.ActualWidth > 0)
            available = HomeGrid.ActualWidth;
        else if (SectionView.Visibility == Visibility.Visible && CatalogGrid.ActualWidth > 0)
            available = CatalogGrid.ActualWidth;
        else if (MainScroll.ActualWidth > 0)
            available = Math.Max(240, MainScroll.ActualWidth - 10 - ContentRoot.Margin.Left - ContentRoot.Margin.Right);

        if (available < 200)
            return;

        var columns = Math.Clamp((int)((available + PosterGap) / (MinPosterCell + PosterGap)), 2, 8);
        var width = Math.Max(140, (int)Math.Floor(available / columns));
        CardWidth = width;
        PosterGate.ScheduleRefresh();
    }

    // =====================================================================
    // Навигация
    // =====================================================================

    private async void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressNav || !_uiReady || _isClosing)
            return;
        if (sender is not RadioButton radio || radio.Tag is not string section)
            return;

        ClearSearchTextSilently();
        await NavigateToSectionAsync(section);
    }

    private async Task NavigateToSectionAsync(string section)
    {
        switch (section)
        {
            case "settings":
                ShowSettingsSection();
                break;
            case "favorites":
                ShowFavoritesSection();
                break;
            case "home":
            case "movies":
            case "series":
            case "anime":
            case "anime-movies":
            case "anime-series":
                await LoadCatalogAsync(section, string.Empty);
                break;
            default:
                await LoadCatalogAsync("home", string.Empty);
                break;
        }
    }

    private void SetNavChecked(string section)
    {
        _suppressNav = true;
        try
        {
            var target = section switch
            {
                "home" => NavHome,
                "movies" or "anime-movies" => NavMovies,
                "series" or "anime-series" => NavSeries,
                "anime" => NavAnime,
                "favorites" => NavFavorites,
                "settings" => NavSettings,
                _ => null,
            };

            if (target is not null)
            {
                target.IsChecked = true;
            }
            else
            {
                foreach (var nav in _navButtons)
                    nav.IsChecked = false;
            }
        }
        finally
        {
            _suppressNav = false;
        }
    }

    private void ShowFavoritesSection()
    {
        CaptureCurrentBrowsePosition();
        CancelBrowseLoad();
        _currentBrowse = null;
        _currentSection = "favorites";
        _currentQuery = string.Empty;
        SetNavChecked("favorites");
        ClearSearchTextSilently();

        HideContentOverlays();
        PlaceBrowseChrome(false);
        HomeView.Visibility = Visibility.Collapsed;
        SectionView.Visibility = Visibility.Visible;
        HideSettingsView();
        HideBrowseChrome();

        var favorites = StateStore.GetFavorites();
        _catalogFilms = favorites.ToList();
        _catalogItems.Clear();
        foreach (var film in favorites)
            _catalogItems.Add(new FilmCardVm(film));

        SetSectionHeader("favorites", favorites.Count);
        if (favorites.Count == 0)
        {
            ShowEmpty(
                "В избранном пока пусто",
                "Нажмите на закладку на обложке или в карточке фильма, чтобы сохранить его здесь.",
                "Открыть каталог",
                EmptyActionKind.OpenCatalog);
        }

        MainScroll.ScrollToTop();
        _ = Dispatcher.BeginInvoke(new Action(UpdateCardWidth), DispatcherPriority.Loaded);
    }

    private void ClearSearchTextSilently()
    {
        _searchTimer.Stop();
        _suppressSearchText = true;
        try
        {
            if (SearchBox.Text.Length > 0)
                SearchBox.Text = string.Empty;
        }
        finally
        {
            _suppressSearchText = false;
        }
        _searchOrigin = "home";
        UpdateSearchVisuals();
    }

    // =====================================================================
    // Поиск
    // =====================================================================

    private void UpdateSearchVisuals()
    {
        var text = SearchBox.Text ?? string.Empty;
        var hasText = text.Length > 0;
        SearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        SearchClearButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        SearchShortcutBadge.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
    }

    private void FocusSearch()
    {
        if (!SearchBox.IsEnabled)
            return;
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateSearchVisuals();
        if (_suppressSearchText || !_uiReady || _isClosing)
            return;
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private async void SearchTimer_Tick(object? sender, EventArgs e)
    {
        _searchTimer.Stop();
        if (_uiReady && !_isClosing)
            await SearchNowAsync();
    }

    private async Task SearchNowAsync()
    {
        _searchTimer.Stop();
        var query = (SearchBox.Text ?? string.Empty).Trim();
        if (query.Length == 0)
        {
            if (_currentSection == "search")
                await ClearSearchAsync(refocusSearch: false);
            return;
        }

        if (_currentSection == "search" && _currentQuery == query && SectionView.Visibility == Visibility.Visible
            && _currentBrowse is { CompletedFirstLoad: true } searchState && !searchState.Pager.HasError
            && !searchState.Pager.IsLoading)
            return;

        await LoadCatalogAsync("search", query);
    }

    private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _searchTimer.Stop();
            await SearchNowAsync();
        }
        else if (e.Key == Key.Down && _currentSection == "search" && CatalogGrid.Visibility == Visibility.Visible)
        {
            var first = FindFirstPosterButton(CatalogGrid);
            if (first is not null)
            {
                first.Focus();
                e.Handled = true;
            }
        }
    }

    private async void SearchClear_Click(object sender, RoutedEventArgs e)
    {
        await ClearSearchAsync(refocusSearch: true);
    }

    private async Task ClearSearchAsync(bool refocusSearch)
    {
        _searchTimer.Stop();
        _suppressSearchText = true;
        try
        {
            SearchBox.Text = string.Empty;
        }
        finally
        {
            _suppressSearchText = false;
        }
        UpdateSearchVisuals();

        var target = _searchOrigin;
        _searchOrigin = "home";
        if (!IsSearchReturnSection(target))
            target = "home";

        await NavigateToSectionAsync(target);
        if (refocusSearch && SearchBox.IsLoaded)
            _ = Dispatcher.BeginInvoke(() => SearchBox.Focus(), DispatcherPriority.Input);
    }

    // =====================================================================
    // Загрузка каталога
    // =====================================================================

    private void ShowLoadingState(string section, string query)
    {
        LoadingPanel.Visibility = Visibility.Visible;
        ErrorPanel.Visibility = Visibility.Collapsed;
        EmptyPanel.Visibility = Visibility.Collapsed;
        HomeView.Visibility = Visibility.Collapsed;
        SectionView.Visibility = Visibility.Collapsed;
        HideSettingsView();

        LoadingText.Text = section switch
        {
            "home" => "Загружаем подборку…",
            "movies" => "Загружаем фильмы…",
            "series" => "Загружаем сериалы…",
            "anime" => "Загружаем аниме…",
            "anime-movies" => "Загружаем аниме-фильмы…",
            "anime-series" => "Загружаем аниме-сериалы…",
            "search" => "Ищем по каталогу…",
            _ => "Загружаем…",
        };
    }

    private void HideContentOverlays()
    {
        LoadingPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        EmptyPanel.Visibility = Visibility.Collapsed;
        HideSettingsView();
    }

    private void SetSectionHeader(string section, int count)
    {
        string title;
        string countText;

        switch (section)
        {
            case "movies":
                title = "Фильмы";
                countText = $"{count} {UiText.Plural(count, "фильм", "фильма", "фильмов")}";
                break;
            case "series":
                title = "Сериалы";
                countText = $"{count} {UiText.Plural(count, "сериал", "сериала", "сериалов")}";
                break;
            case "anime":
                title = "Аниме";
                countText = $"{count} аниме";
                break;
            case "anime-movies":
                title = "Аниме-фильмы";
                countText = $"{count} аниме";
                break;
            case "anime-series":
                title = "Аниме-сериалы";
                countText = $"{count} аниме";
                break;
            case "search":
                title = "Результаты поиска";
                countText = $"{count} {UiText.Plural(count, "результат", "результата", "результатов")}";
                break;
            case "favorites":
                title = "Избранное";
                countText = count > 0 ? $"Сохранено: {count}" : string.Empty;
                break;
            default:
                title = "Каталог";
                countText = string.Empty;
                break;
        }

        SectionTitle.Text = title;
        SectionCount.Text = count > 0 ? countText : string.Empty;
    }

    private void ShowCatalogError(string section, Exception ex)
    {
        HomeView.Visibility = Visibility.Collapsed;
        SectionView.Visibility = Visibility.Collapsed;
        HideSettingsView();
        LoadingPanel.Visibility = Visibility.Collapsed;
        EmptyPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Visible;

        ErrorTitle.Text = section == "search" ? "Поиск временно недоступен" : "Не удалось загрузить каталог";
        ErrorDetail.Text = "Проверьте подключение к интернету и попробуйте ещё раз.";
        ErrorDetail.ToolTip = string.IsNullOrWhiteSpace(ex.Message) ? null : ex.Message;
    }

    private void ShowEmpty(string title, string detail, string actionText, EmptyActionKind action)
    {
        LoadingPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        EmptyPanel.Visibility = Visibility.Visible;
        HomeView.Visibility = Visibility.Collapsed;
        SectionView.Visibility = Visibility.Collapsed;
        HideSettingsView();

        EmptyTitle.Text = title;
        EmptyDetail.Text = detail;
        _emptyAction = action;
        EmptyActionButton.Content = actionText;
        EmptyActionButton.Visibility = action == EmptyActionKind.None ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task RefreshCurrentAsync()
    {
        if (_isClosing)
            return;

        switch (_currentSection)
        {
            case "favorites":
                ShowFavoritesSection();
                break;
            case "settings":
                RefreshSettingsFields();
                break;
            case "home":
                if (_currentBrowse is { } homeState && IsCurrentBrowse(homeState))
                    await RefreshBrowseAsync();
                else
                    await LoadCatalogAsync("home", string.Empty);
                break;
            case "search":
                await RefreshBrowseAsync();
                break;
            default:
                if (IsBrowseSection(_currentSection))
                    await RefreshBrowseAsync();
                else
                    await LoadCatalogAsync("home", string.Empty);
                break;
        }
    }

    private async Task RetryCurrentAsync()
    {
        if (_isClosing)
            return;
        if (_currentSection == "favorites")
        {
            await RefreshCurrentAsync();
            return;
        }
        if (_currentSection == "home")
        {
            if (_currentBrowse is { } homeState && IsCurrentBrowse(homeState))
                await RetryCurrentBrowseAsync();
            else
                await LoadCatalogAsync("home", string.Empty);
            return;
        }
        if (!IsBrowseSection(_currentSection))
        {
            await LoadCatalogAsync("home", string.Empty);
            return;
        }
        await RetryCurrentBrowseAsync();
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await RefreshCurrentAsync();

    private async void RetryButton_Click(object sender, RoutedEventArgs e) => await RetryCurrentAsync();

    private async void EmptyActionButton_Click(object sender, RoutedEventArgs e)
    {
        switch (_emptyAction)
        {
            case EmptyActionKind.ClearSearch:
                await ClearSearchAsync(refocusSearch: false);
                if (IsLoaded)
                    _ = Dispatcher.BeginInvoke(() => SearchBox.Focus(), DispatcherPriority.Input);
                break;
            case EmptyActionKind.Retry:
                await RetryCurrentAsync();
                break;
            case EmptyActionKind.OpenCatalog:
                await LoadCatalogAsync("movies", string.Empty);
                break;
            case EmptyActionKind.Home:
                await LoadCatalogAsync("home", string.Empty);
                break;
        }
    }

    // =====================================================================
    // Главная и герой-кадр
    // =====================================================================

    private void SetHeroFilm(Film film)
    {
        _heroFilm = film;
        var title = UiText.Title(film);
        var original = OriginalText(film);
        var overview = OverviewText(film);

        HeroBackdrop.SourceUrl = UiText.WideImage(film);
        HeroBackdrop.Title = title;
        HeroTitle.Text = title;
        HeroOriginal.Text = original;
        HeroOriginal.Visibility = original.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        HeroOverview.Text = overview;
        HeroOverview.SetResourceReference(
            TextBlock.ForegroundProperty,
            string.IsNullOrWhiteSpace(film.Overview) ? "CaptionBrush" : "MilkBrush");
        HeroKindText.Text = UiText.Kind(film);
        HeroYearText.Text = film.Year > 0 ? film.Year.ToString(CultureInfo.InvariantCulture) : string.Empty;
        HeroYearText.Visibility = film.Year > 0 ? Visibility.Visible : Visibility.Collapsed;
        HeroRatingBadge.Visibility = film.Rating > 0 ? Visibility.Visible : Visibility.Collapsed;
        HeroRatingText.Text = film.Rating > 0 ? film.Rating.ToString("0.0", CultureInfo.InvariantCulture) : string.Empty;
        RefreshHeroState();
    }

    private void RefreshHeroState()
    {
        if (_heroFilm is null)
            return;

        var favorite = StateStore.IsFavorite(_heroFilm.Id);
        HeroFavOutline.Visibility = favorite ? Visibility.Collapsed : Visibility.Visible;
        HeroFavFill.Visibility = favorite ? Visibility.Visible : Visibility.Collapsed;
        HeroFavoriteLabel.Text = favorite ? "В избранном" : "В избранное";
        AutomationProperties.SetName(HeroFavoriteButton, favorite ? "Убрать из избранного" : "В избранное");

        var progress = StateStore.GetProgress(_heroFilm.Id);
        if (progress is not null && progress.DurationMs > 0 && progress.PositionMs >= StateStore.ResumeThresholdMs)
        {
            HeroWatchLabel.Text = $"Продолжить с {UiText.FormatTime(progress.PositionMs)}";
            AutomationProperties.SetName(HeroWatchButton, HeroWatchLabel.Text);
        }
        else
        {
            HeroWatchLabel.Text = "Смотреть";
            AutomationProperties.SetName(HeroWatchButton, HeroWatchLabel.Text);
        }
    }

    private void SelectHeroFromCard(object sender)
    {
        if (!_uiReady || _isClosing || _suppressBrowseBringIntoView)
            return;
        if (HomeView.Visibility != Visibility.Visible || DetailOverlay.Visibility == Visibility.Visible)
            return;
        if (sender is FrameworkElement element && element.DataContext is FilmCardVm card)
        {
            SetHeroFilm(card.Film);
            if (_currentBrowse is { } state && IsCurrentBrowse(state) && state.Section == "home")
                state.HeroFilmId = card.Film.Id;
        }
    }

    private void PosterCard_MouseEnter(object sender, MouseEventArgs e) => SelectHeroFromCard(sender);

    private void PosterCard_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        SelectHeroFromCard(sender);
        RememberBrowseCardFocus(sender);
    }

    private async void HeroWatch_Click(object sender, RoutedEventArgs e)
    {
        if (_heroFilm is not { } film || _isClosing)
            return;
        if (!film.Anime)
        {
            var plan = HeroPlaybackPlan(film);
            await PlayCinemaOnlineAsync(film, plan.Season, plan.Episode, plan.StartMs);
            return;
        }
        OpenDetailForFilm(film, HeroWatchButton);
    }

    private void HeroDetails_Click(object sender, RoutedEventArgs e)
    {
        if (_heroFilm is not null)
            OpenDetailForFilm(_heroFilm, HeroDetailsButton);
    }

    private (int Season, int Episode, long StartMs) HeroPlaybackPlan(Film film)
    {
        if (!film.Series)
            return (0, 0, StartMsFor(film, 0, 0));

        var progress = StateStore.GetProgress(film.Id);
        var season = progress is { Season: >= 1 } ? progress.Season : Math.Max(1, film.Season);
        var episode = progress is { Episode: >= 1 } ? progress.Episode : 1;
        return (season, episode, StartMsFor(film, season, episode));
    }

    private async Task PlayCinemaOnlineAsync(Film film, int season, int episode, long startMs)
    {
        if (_isClosing || _cinemaPlaybackActive)
            return;

        if (DetailOverlay.Visibility != Visibility.Visible || _detailClosing)
            OpenDetailForFilm(film, Keyboard.FocusedElement ?? HeroWatchButton);
        if (DetailOverlay.Visibility != Visibility.Visible || _detailClosing)
            return;

        _cinemaPlaybackActive = true;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _cinemaPlaybackCts = cts;
        bool site = _currentSourceTab == "site";
        try
        {
            if (site)
            {
                SiteError.Visibility = Visibility.Collapsed;
                SiteWatchButton.IsEnabled = false;
                if (!_sitePreparation.IsCompleted)
                {
                    SiteWatchButton.Content = "Открываем плеер…";
                    await _sitePreparation.WaitAsync(cts.Token);
                    cts.Token.ThrowIfCancellationRequested();
                }
                await CinemaPlayback.PlayAsync(this, film, season, episode, startMs,
                    (position, duration) => OnPlaybackProgress(film, season, episode, position, duration), cts.Token);
                return;
            }
            int revision = _selectionRevision, tab = _sourceTabVersion, detail = _detailOpenVersion;
            if (!_onlineLoaded || _onlineOptions.Count == 0)
                await LoadCinemaOnlineOptionsAsync();
            if (cts.IsCancellationRequested || _isClosing || _detailClosing || _currentSourceTab != "online"
                || revision != _selectionRevision || tab != _sourceTabVersion || detail != _detailOpenVersion
                || !IsCurrentSelection(film, season, episode)) return;
            if (_filteredOnline.FirstOrDefault() is not { } option)
            {
                string message = OnlineErrorPanel.Visibility == Visibility.Visible
                    ? (OnlineErrorHint.Visibility == Visibility.Visible ? OnlineErrorHint.Text : OnlineErrorTitle.Text)
                    : _onlineOptions.Count == 0 ? OnlineEmptyTitle.Text : "Сбросьте фильтры качества и озвучки.";
                DetailJumpToPlayerButton_Click(this, new RoutedEventArgs());
                ShowToast(message, ToastKind.Info, 5000);
                return;
            }
            var ready = await ReadyForPlaybackAsync(film, season, episode, option, cts.Token);
            if (ready is null) return;
            if (PlaybackHost.IsActive(this)) PlaybackHost.Stop(this);
            await PlaybackHost.PlayAsync(this, PlaybackTitle(film, season, episode), ready, startMs,
                (positionMs, durationMs) => OnPlaybackProgress(film, season, episode, positionMs, durationMs), cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _isClosing)
        {
            // Просмотр прерван уходом со страницы или закрытием окна.
        }
        catch (Exception ex)
        {
            if (site && !_isClosing && !cts.IsCancellationRequested && _currentSourceTab == "site"
                && IsCurrentSelection(film, season, episode))
            {
                SiteError.Text = ex.Message == CinemaPlayback.LegalUnavailableMessage ? ex.Message
                    : ShortError(ex.Message) + " Другие варианты доступны на вкладке «Провайдеры».";
                SiteError.Visibility = Visibility.Visible;
                SiteOtherButton.BringIntoView();
                SiteOtherButton.Focus();
                ShowToast(SiteError.Text, ToastKind.Error, 5600);
            }
            else if (!site && !_isClosing)
                ShowToast(ex is CinemaPlayback.PageUnavailableException ? ex.Message
                    : "Не удалось включить онлайн-просмотр. " + ShortError(ex.Message), ToastKind.Error, 5600);
        }
        finally
        {
            if (ReferenceEquals(_cinemaPlaybackCts, cts))
                _cinemaPlaybackCts = null;
            _cinemaPlaybackActive = false;
            if (site)
            {
                SiteWatchButton.Content = "Открыть плеер";
                SiteWatchButton.IsEnabled = true;
            }
            if (!_isClosing)
            {
                PersistState(showError: true);
                RefreshAfterPlayback();
            }
        }
    }

    private void HeroFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (_heroFilm is not null)
            ToggleFavorite(_heroFilm);
    }

    private void UpdateContinueShelf()
    {
        if (!_uiReady)
            return;

        UpdateLocalFavorites();
        _continueItems.Clear();
        foreach (var entry in StateStore.GetProgressEntries().DistinctBy(p => p.Film!.Id).Take(8))
            _continueItems.Add(new ContinueItemVm(entry));

        var hasItems = _continueItems.Count > 0;
        ContinueShelf.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        ContinueCountText.Text = hasItems
            ? $"{_continueItems.Count} {UiText.Plural(_continueItems.Count, "фильм", "фильма", "фильмов")}"
            : string.Empty;
    }

    private void ContinueCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is ContinueItemVm item)
            OpenDetailForFilm(item.Film, element);
    }

    // =====================================================================
    // Карточки и избранное
    // =====================================================================

    private void PosterCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is FilmCardVm card)
            OpenDetailForFilm(card.Film, element);
    }

    private void PosterFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is FilmCardVm card)
            ToggleFavorite(card.Film);
    }

    private void ToggleFavorite(Film film)
    {
        var title = UiText.Title(film);
        var added = StateStore.ToggleFavorite(film);

        RefreshCardStates();
        PersistState(showError: true);
        ShowToast(
            added ? $"«{title}» добавлен в избранное" : $"«{title}» убран из избранного",
            added ? ToastKind.Success : ToastKind.Info,
            3200);

        if (_currentSection == "favorites" && DetailOverlay.Visibility != Visibility.Visible)
        {
            ShowFavoritesSection();
            _ = Dispatcher.BeginInvoke(new Action(FocusAfterFavoritesChange), DispatcherPriority.Loaded);
        }
    }

    private void UpdateLocalFavorites()
    {
        var items = StateStore.GetFavorites().Take(5).Select(f => new FilmCardVm(f)).ToArray();
        if (HomeFavoriteList.ItemsSource is FilmCardVm[] current &&
            current.Select(c => c.Film.Id).SequenceEqual(items.Select(c => c.Film.Id))) return;
        HomeFavoriteList.ItemsSource = items;
        HomeFavorites.Visibility = items.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshCardStates()
    {
        UpdateLocalFavorites();
        foreach (var card in _homeItems)
            card.Refresh();
        foreach (var card in _catalogItems)
            card.Refresh();
        RefreshHeroState();
        RefreshDetailFavoriteButton();
        UpdateDetailWatchLabel();
    }

    private void RefreshDetailFavoriteButton()
    {
        if (_detailFilm is null)
            return;
        var favorite = StateStore.IsFavorite(_detailFilm.Id);
        DetailFavOutline.Visibility = favorite ? Visibility.Collapsed : Visibility.Visible;
        DetailFavFill.Visibility = favorite ? Visibility.Visible : Visibility.Collapsed;
        DetailFavoriteLabel.Text = favorite ? "В избранном" : "В избранное";
        AutomationProperties.SetName(DetailFavoriteButton, favorite ? "Убрать из избранного" : "В избранное");
    }

    private void FocusAfterFavoritesChange()
    {
        if (EmptyPanel.Visibility == Visibility.Visible)
        {
            EmptyActionButton.Focus();
            return;
        }
        var first = FindFirstPosterButton(CatalogGrid);
        if (first is not null)
            first.Focus();
        else
            NavFavorites.Focus();
    }

    // =====================================================================
    // Карточка фильма: открытие, закрытие, статическое содержимое
    // =====================================================================

    private void OpenDetailForFilm(Film film, IInputElement? invoker)
    {
        if (!_uiReady || _isClosing || (DetailOverlay.Visibility == Visibility.Visible && !_detailClosing))
            return;

        var continuingOpen = _detailClosing;
        if (continuingOpen)
            CancelDetailCloseMotion();
        DetailOverlay.IsHitTestVisible = true;

        _detailOpenVersion++;
        _detailReturnFocus = invoker ?? Keyboard.FocusedElement;
        _detailFilm = film;
        RememberBrowseFocus(film.Id, invoker);

        CancelDetailOperations();

        _selectedProvider = "aniliberty";
        _voiceFilter = null;
        _qualityFilter = null;

        var progress = StateStore.GetProgress(film.Id);
        InitializeDetailSelection(film, progress);
        ResetEpisodePicker(film);
        PopulateDetailStatic(film);
        ResetOnlineUi();
        ClearTorrentResults();
        SetTorrentState(TorrentUiState.Idle);

        ProviderTsm.Visibility = film.Series ? Visibility.Visible : Visibility.Collapsed;
        TabOnline.Visibility = Visibility.Visible;
        TabSite.Visibility = film.Anime ? Visibility.Collapsed : Visibility.Visible;
        SiteError.Visibility = Visibility.Collapsed;
        SourceTabsPanel.Visibility = Visibility.Visible;
        DetailSourcesSection.Visibility = Visibility.Visible;
        DetailSourcesTitle.Visibility = Visibility.Visible;
        SetProviderChecked("aniliberty");

        DetailScroll.ScrollToTop();
        UpdateDetailSizing();
        DetailOverlay.Visibility = Visibility.Visible;
        ShellGrid.IsEnabled = false;
        _detailOpenContinues = continuingOpen;
        AnimateDetailOpen();

        SetSourceTab("online");

        RefreshDetailFavoriteButton();
        StartEpisodePicker(film);
        UpdateDetailWatchLabel();
        PrioritizePrefetchForCurrentDetail();

        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (DetailOverlay.Visibility == Visibility.Visible)
                QuickWatchButton.Focus();
        }), DispatcherPriority.Input);

        _ = EnsureOnlineLoadedAsync();
    }


    private void CloseDetail()
    {
        if (DetailOverlay.Visibility != Visibility.Visible || _detailClosing)
            return;

        _cinemaPlaybackCts?.Cancel();
        PlaybackHost.Stop(this);
        BeginDetailCloseMotion();
    }

    private void RestoreFocusAfterDetail(IInputElement? preferred)
    {
        if (_isClosing)
            return;

        if (preferred is FrameworkElement element && element.IsLoaded && element.IsVisible && element.IsEnabled)
        {
            if (FocusBrowseElement(element))
                return;
        }

        if (SectionView.Visibility == Visibility.Visible)
        {
            var remembered = FindPosterButtonForFilm(_currentBrowse?.FocusFilmId);
            if (remembered is not null && FocusBrowseElement(remembered))
                return;
            var first = FindFirstPosterButton(CatalogGrid);
            if (first is not null)
            {
                FocusBrowseElement(first);
                return;
            }
        }
        else if (HomeView.Visibility == Visibility.Visible)
        {
            var remembered = FindPosterButtonForFilm(_currentBrowse?.FocusFilmId, _currentBrowse);
            if (remembered is not null && FocusBrowseElement(remembered))
                return;
            var first = FindFirstPosterButton(HomeGrid);
            if (first is not null)
            {
                FocusBrowseElement(first);
                return;
            }
        }

        SearchBox.Focus();
    }

    private void AnimateDetailOpen()
    {
        Motion.PlayDetailOpen(DetailOverlay, DetailCard, _detailOpenContinues);
        _detailOpenContinues = false;
    }

    private void InitializeDetailSelection(Film film, ProgressEntry? progress)
    {
        if (!film.Series)
        {
            _selectedSeason = 0;
            _selectedEpisode = 0;
            return;
        }

        var baseSeason = BaseSeason(film);
        if (film.Anime)
        {
            var count = KnownEpisodeCount(film);
            _selectedSeason = baseSeason;
            if (count > 0)
            {
                _selectedEpisode = progress is not null && progress.Episode >= 1
                    ? Math.Clamp(progress.Episode, 1, count)
                    : 1;
            }
            else
            {
                _selectedEpisode = progress is not null && progress.Episode is >= 1 and <= MaxEpisode
                    ? progress.Episode
                    : 1;
            }
            return;
        }

        // Обычный сериал: каталог может знать только первый сезон,
        // поэтому сохранённые сезон и серия восстанавливаются как есть.
        if (progress is not null
            && progress.Season is >= 1 and <= MaxSeason
            && progress.Episode is >= 1 and <= MaxEpisode)
        {
            _selectedSeason = progress.Season;
            _selectedEpisode = progress.Episode;
        }
        else
        {
            _selectedSeason = baseSeason;
            _selectedEpisode = 1;
        }
    }

    private static int BaseSeason(Film film) => Math.Max(1, film.Season);

    private static int KnownEpisodeCount(Film film)
    {
        if (!film.Series)
            return 1;
        return film.Episodes <= 0 ? 0 : Math.Clamp(film.Episodes, 1, MaxEpisode);
    }

    private static int AnimeManualEpisodeLimit(Film film) =>
        film.Episodes <= 0 ? MaxEpisode : KnownEpisodeCount(film);

    private void PopulateDetailStatic(Film film)
    {
        var title = UiText.Title(film);
        var original = OriginalText(film);
        var overview = OverviewText(film);

        DetailPoster.SourceUrl = UiText.Poster(film);
        DetailPoster.Title = title;
        PrepareDetailWideArt(film, title);

        DetailKindText.Text = UiText.Kind(film);
        DetailRatingBadge.Visibility = film.Rating > 0 ? Visibility.Visible : Visibility.Collapsed;
        DetailRatingText.Text = film.Rating > 0 ? film.Rating.ToString("0.0", CultureInfo.InvariantCulture) : string.Empty;

        DetailTitle.Text = title;
        DetailOriginal.Text = original;
        DetailOriginal.Visibility = original.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        DetailOverview.Text = overview;
        DetailOverview.SetResourceReference(
            TextBlock.ForegroundProperty,
            string.IsNullOrWhiteSpace(film.Overview) ? "CaptionBrush" : "MilkBrush");
        ResetDetailOverview();

        DetailEpisodeSection.Visibility = film.Series ? Visibility.Visible : Visibility.Collapsed;
        ShowManualEpisodeError(null);
        UpdateDetailEpisodeInfo(film);
        PrepareDetailGallery(film);
    }

    private void UpdateDetailEpisodeInfo(Film film)
    {
        var facts = FormatDetailFacts(film);
        DetailFacts.Text = facts;
        DetailFacts.Visibility = facts.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (!film.Series)
        {
            DetailEpisodeSummary.Text = string.Empty;
            return;
        }

        var known = KnownEpisodeCount(film);
        if (film.Anime)
        {
            DetailEpisodeSummary.Text = known <= 0
                ? $"Сезон {_selectedSeason} · серия {_selectedEpisode}"
                : $"Сезон {_selectedSeason} · серия {_selectedEpisode} из {known}";
            return;
        }

        var listReady = _episodeOptions.Count > 0 && _episodeOptionsSeason == _selectedSeason;
        var summary = $"Сезон {_selectedSeason} · серия {_selectedEpisode}";
        if (listReady)
        {
            if (!_episodeOptions.Contains(_selectedEpisode))
                summary += " · выбрано вручную";
            else if (IsCompleteEpisodeSequence(_episodeOptions))
                summary = $"Сезон {_selectedSeason} · серия {_selectedEpisode} из {_episodeOptions.Count}";
        }
        DetailEpisodeSummary.Text = summary;
    }

    private void CancelSeasonLoad()
    {
        _seasonLoadGeneration++;
        var cts = _seasonLoadCts;
        _seasonLoadCts = null;
        try { cts?.Cancel(); } catch { }
    }

    private void CancelEpisodeLoad()
    {
        _episodeLoadGeneration++;
        var cts = _episodeLoadCts;
        _episodeLoadCts = null;
        try { cts?.Cancel(); } catch { }
    }

    private void CancelEpisodePickerLoads()
    {
        CancelSeasonLoad();
        CancelEpisodeLoad();
    }

    private void ResetEpisodePicker(Film film)
    {
        CancelEpisodePickerLoads();
        _seasonOptions = new List<int>();
        _episodeOptions = new List<int>();
        _episodeRanges = new List<EpisodeRange>();
        _episodeOptionsSeason = 0;
        _activeRangeIndex = 0;
        _seasonDataUnavailable = false;
        _manualEpisodeSelection = false;

        ClearSeasonTabs();
        ClearEpisodeRanges();
        ClearEpisodeButtons();
        EpisodeLoadingPanel.Visibility = Visibility.Collapsed;
        EpisodeLoadingText.Text = string.Empty;
        DetailEpisodeNote.Text = string.Empty;
        DetailEpisodeNote.Visibility = Visibility.Collapsed;
        ManualJumpToggle.IsChecked = false;
        ManualJumpBody.Visibility = Visibility.Collapsed;
        ManualJumpSection.Visibility = Visibility.Collapsed;
        ManualJumpToggle.Visibility = Visibility.Collapsed;
        ShowManualEpisodeError(null);
        SyncManualJumpControls(film);
    }

    private void StartEpisodePicker(Film film)
    {
        if (!film.Series || _isClosing)
            return;
        if (film.Anime)
        {
            PopulateAnimeEpisodes(film);
            return;
        }
        StartSeasonsLoad(film);
    }

    private void StartSeasonsLoad(Film film)
    {
        CancelSeasonLoad();
        CancelEpisodeLoad();
        _seasonOptions = new List<int>();
        _episodeOptions = new List<int>();
        _episodeRanges = new List<EpisodeRange>();
        _episodeOptionsSeason = 0;
        _activeRangeIndex = 0;
        _seasonDataUnavailable = false;
        ClearSeasonTabs();
        ClearEpisodePageVisuals();
        EpisodeLoadingPanel.Visibility = Visibility.Visible;
        EpisodeLoadingText.Text = "Загружаем сезоны…";
        ManualJumpToggle.Visibility = Visibility.Collapsed;
        CollapseManualJump();
        ManualJumpSection.Visibility = Visibility.Collapsed;
        ShowManualEpisodeError(null);

        var generation = _seasonLoadGeneration;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _seasonLoadCts = cts;
        _ = LoadSeasonsAsync(film, generation, cts);
    }

    private async Task LoadSeasonsAsync(Film film, int generation, CancellationTokenSource cts)
    {
        var selectionRevision = _selectionRevision;
        try
        {
            IReadOnlyList<int> raw;
            try
            {
                raw = await SeasonService.SeasonsAsync(film, cts.Token);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                raw = Array.Empty<int>();
            }

            if (!IsCurrentSeasonLoad(film, generation, cts))
                return;

            var seasons = NormalizeEpisodeNumbers(raw, 1, MaxSeason);
            if (seasons.Count == 0)
            {
                _seasonOptions = new List<int>();
                _seasonDataUnavailable = true;
                ShowSeasonDataUnavailable(film);
                return;
            }

            _seasonDataUnavailable = false;
            var savedSelection = SavedProgressFor(film, _selectedSeason, _selectedEpisode) is not null;
            var selectionChanged = _selectionRevision != selectionRevision;
            var preserveSelection = savedSelection || selectionChanged;
            if (preserveSelection)
            {
                if (_selectedSeason >= 1 && _selectedSeason <= MaxSeason && !seasons.Contains(_selectedSeason))
                {
                    seasons.Add(_selectedSeason);
                    seasons.Sort();
                }
            }
            else
            {
                var firstSeason = seasons[0];
                var firstEpisode = DefaultEpisodeForSeason(film, firstSeason);
                if (_selectedSeason != firstSeason || _selectedEpisode != firstEpisode)
                {
                    _selectedSeason = firstSeason;
                    _selectedEpisode = firstEpisode;
                    OnEpisodeChanged();
                }
            }
            _seasonOptions = seasons;
            EpisodeLoadingPanel.Visibility = Visibility.Collapsed;
            EpisodeLoadingText.Text = string.Empty;
            RenderSeasonTabs();
            ManualJumpToggle.Visibility = Visibility.Visible;
            StartEpisodesLoad(film, _selectedSeason,
                keepSelectedIfMissing: preserveSelection,
                collapseManual: false);
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(_seasonLoadCts, cts))
                _seasonLoadCts = null;
        }
    }

    private bool IsCurrentSeasonLoad(Film film, int generation, CancellationTokenSource cts) =>
        !_isClosing && !cts.IsCancellationRequested && generation == _seasonLoadGeneration
        && _detailFilm is not null && ReferenceEquals(_detailFilm, film)
        && film.Series && !film.Anime;

    private void StartEpisodesLoad(Film film, int season, bool keepSelectedIfMissing, bool collapseManual)
    {
        CancelEpisodeLoad();
        ClearEpisodePageVisuals();
        if (collapseManual)
            CollapseManualJump();
        EpisodeLoadingPanel.Visibility = Visibility.Visible;
        EpisodeLoadingText.Text = $"Загружаем серии сезона {season}…";
        ManualJumpToggle.Visibility = Visibility.Visible;
        ManualJumpSection.Visibility = Visibility.Collapsed;
        DetailEpisodeNote.Text = string.Empty;
        DetailEpisodeNote.Visibility = Visibility.Collapsed;
        ShowManualEpisodeError(null);

        var generation = _episodeLoadGeneration;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _episodeLoadCts = cts;
        _ = LoadEpisodesAsync(film, season, keepSelectedIfMissing, generation, cts);
    }

    private async Task LoadEpisodesAsync(Film film, int season, bool keepSelectedIfMissing,
        int generation, CancellationTokenSource cts)
    {
        var selectionRevision = _selectionRevision;
        try
        {
            IReadOnlyList<int> raw;
            try
            {
                raw = await SeasonService.EpisodesAsync(film, season, cts.Token);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                raw = Array.Empty<int>();
            }

            if (!IsCurrentEpisodeLoad(film, season, generation, cts))
                return;

            var episodes = NormalizeEpisodeNumbers(raw, 1, MaxEpisode);
            if (episodes.Count == 0)
            {
                ShowEpisodesUnavailable(film);
                return;
            }

            var keepSelected = keepSelectedIfMissing || _selectionRevision != selectionRevision;
            var selectionChanged = false;
            if (!keepSelected && !episodes.Contains(_selectedEpisode))
            {
                _selectedEpisode = episodes[0];
                selectionChanged = true;
            }

            _episodeOptions = episodes;
            _episodeOptionsSeason = season;
            _episodeRanges = BuildEpisodeRanges(episodes);
            _activeRangeIndex = FindRangeIndexForEpisode(_selectedEpisode);
            if (_activeRangeIndex < 0)
                _activeRangeIndex = 0;

            EpisodeLoadingPanel.Visibility = Visibility.Collapsed;
            EpisodeLoadingText.Text = string.Empty;
            RenderEpisodeRanges();
            RenderEpisodeButtons(film, scrollSelected: true);
            ManualJumpToggle.Visibility = Visibility.Visible;
            UpdateDetailEpisodeInfo(film);
            SyncManualJumpControls(film);
            if (selectionChanged)
            {
                OnEpisodeChanged();
            }
            else
            {
                SyncEpisodePickerSelection(film);
                UpdateDetailWatchLabel();
                UpdateEpisodePickerChrome(film);
            }
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(_episodeLoadCts, cts))
                _episodeLoadCts = null;
        }
    }

    private bool IsCurrentEpisodeLoad(Film film, int season, int generation, CancellationTokenSource cts) =>
        !_isClosing && !cts.IsCancellationRequested && generation == _episodeLoadGeneration
        && _detailFilm is not null && ReferenceEquals(_detailFilm, film)
        && film.Series && !film.Anime && _selectedSeason == season;

    private void ShowSeasonDataUnavailable(Film film)
    {
        EpisodeLoadingPanel.Visibility = Visibility.Collapsed;
        EpisodeLoadingText.Text = string.Empty;
        ClearSeasonTabs();
        ClearEpisodePageVisuals();
        UpdateDetailEpisodeInfo(film);
        UpdateEpisodePickerChrome(film);
        SyncManualJumpControls(film);
        UpdateDetailWatchLabel();
    }

    private void ShowEpisodesUnavailable(Film film)
    {
        EpisodeLoadingPanel.Visibility = Visibility.Collapsed;
        EpisodeLoadingText.Text = string.Empty;
        ClearEpisodePageVisuals();
        UpdateDetailEpisodeInfo(film);
        UpdateEpisodePickerChrome(film);
        SyncManualJumpControls(film);
        UpdateDetailWatchLabel();
    }

    private void PopulateAnimeEpisodes(Film film)
    {
        var season = BaseSeason(film);
        _selectedSeason = season;
        _seasonOptions = new List<int> { season };
        _episodeOptions = new List<int>();
        _episodeRanges = new List<EpisodeRange>();
        _episodeOptionsSeason = 0;
        _activeRangeIndex = 0;
        _seasonDataUnavailable = false;
        _manualEpisodeSelection = false;
        EpisodeLoadingPanel.Visibility = Visibility.Collapsed;
        EpisodeLoadingText.Text = string.Empty;
        ManualJumpToggle.Visibility = Visibility.Visible;
        RenderSeasonTabs();

        var known = KnownEpisodeCount(film);
        if (known > 0)
        {
            var episodes = new List<int>(known);
            for (var i = 1; i <= known; i++)
                episodes.Add(i);
            _episodeOptions = episodes;
            _episodeOptionsSeason = season;
            _episodeRanges = BuildEpisodeRanges(episodes);
            _activeRangeIndex = FindRangeIndexForEpisode(_selectedEpisode);
            if (_activeRangeIndex < 0)
                _activeRangeIndex = 0;
            RenderEpisodeRanges();
            RenderEpisodeButtons(film, scrollSelected: true);
        }
        else
        {
            ClearEpisodeRanges();
            ClearEpisodeButtons();
        }

        UpdateDetailEpisodeInfo(film);
        SyncManualJumpControls(film);
        SyncEpisodePickerSelection(film);
        UpdateDetailWatchLabel();
        UpdateEpisodePickerChrome(film);
    }

    private static List<int> NormalizeEpisodeNumbers(IReadOnlyList<int>? raw, int min, int max)
    {
        var result = new List<int>();
        if (raw is null)
            return result;
        foreach (var value in raw)
        {
            if (value >= min && value <= max)
                result.Add(value);
        }
        return result.Distinct().OrderBy(value => value).ToList();
    }

    private static bool IsCompleteEpisodeSequence(IReadOnlyList<int> episodes)
    {
        if (episodes.Count == 0)
            return false;
        for (var i = 0; i < episodes.Count; i++)
        {
            if (episodes[i] != i + 1)
                return false;
        }
        return true;
    }

    private static List<EpisodeRange> BuildEpisodeRanges(IReadOnlyList<int> episodes)
    {
        var ranges = new List<EpisodeRange>();
        if (episodes.Count == 0)
            return ranges;
        var size = EpisodeRangeSize(episodes.Count);
        for (var offset = 0; offset < episodes.Count; offset += size)
        {
            var count = Math.Min(size, episodes.Count - offset);
            var chunk = new List<int>(count);
            for (var i = 0; i < count; i++)
                chunk.Add(episodes[offset + i]);
            ranges.Add(new EpisodeRange(chunk[0], chunk[^1], chunk));
        }
        return ranges;
    }

    private static int EpisodeRangeSize(int count)
    {
        if (count <= 50)
            return 50;
        var size = 50;
        while (size < 400 && (count + size - 1) / size > 30)
            size *= 2;
        return size;
    }

    private int FindRangeIndexForEpisode(int episode)
    {
        for (var i = 0; i < _episodeRanges.Count; i++)
        {
            if (_episodeRanges[i].First <= episode && episode <= _episodeRanges[i].Last
                && _episodeRanges[i].Episodes.Contains(episode))
                return i;
        }
        return -1;
    }

    private void ClearSeasonTabs()
    {
        _suppressSeasonTabs = true;
        try
        {
            _seasonTabs.Clear();
            SeasonTabsPanel.Children.Clear();
        }
        finally
        {
            _suppressSeasonTabs = false;
        }
        SeasonTabsRegion.Visibility = Visibility.Collapsed;
        SeasonScrollPrevButton.Visibility = Visibility.Collapsed;
        SeasonScrollNextButton.Visibility = Visibility.Collapsed;
    }

    private void ClearEpisodeRanges()
    {
        _suppressEpisode = true;
        try
        {
            _episodeRangeChips.Clear();
            EpisodeRangePanel.Children.Clear();
        }
        finally
        {
            _suppressEpisode = false;
        }
        EpisodeRangeScroll.Visibility = Visibility.Collapsed;
    }

    private void ClearEpisodeButtons()
    {
        _suppressEpisode = true;
        try
        {
            _episodeButtons.Clear();
            DetailEpisodePanel.Children.Clear();
        }
        finally
        {
            _suppressEpisode = false;
        }
        DetailEpisodeScroll.Visibility = Visibility.Collapsed;
    }

    private void ClearEpisodePageVisuals()
    {
        _episodeOptions = new List<int>();
        _episodeRanges = new List<EpisodeRange>();
        _episodeOptionsSeason = 0;
        _activeRangeIndex = 0;
        ClearEpisodeRanges();
        ClearEpisodeButtons();
        DetailEpisodeNote.Text = string.Empty;
        DetailEpisodeNote.Visibility = Visibility.Collapsed;
    }

    private void RenderSeasonTabs()
    {
        ClearSeasonTabs();
        if (_seasonOptions.Count == 0)
            return;
        var style = (Style)FindResource("SeasonTabStyle");
        _suppressSeasonTabs = true;
        RadioButton? selected = null;
        try
        {
            foreach (var season in _seasonOptions)
            {
                var value = season;
                var tab = new RadioButton
                {
                    Content = $"Сезон {value.ToString(CultureInfo.InvariantCulture)}",
                    Tag = value,
                    GroupName = "SeasonTabsGroup",
                    Style = style,
                    IsChecked = value == _selectedSeason,
                };
                AutomationProperties.SetName(tab, $"Сезон {value.ToString(CultureInfo.InvariantCulture)}");
                tab.Checked += SeasonTab_Checked;
                tab.PreviewKeyDown += SeasonTab_PreviewKeyDown;
                SeasonTabsPanel.Children.Add(tab);
                _seasonTabs.Add(tab);
                if (value == _selectedSeason)
                    selected = tab;
            }
        }
        finally
        {
            _suppressSeasonTabs = false;
        }
        SeasonTabsRegion.Visibility = Visibility.Visible;
        if (selected is not null)
        {
            var target = selected;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (target.IsLoaded)
                    target.BringIntoView();
                UpdateSeasonScrollButtons();
            }), DispatcherPriority.Loaded);
        }
        else
        {
            _ = Dispatcher.BeginInvoke(new Action(UpdateSeasonScrollButtons), DispatcherPriority.Loaded);
        }
    }

    private void SyncSeasonTabSelection()
    {
        var changed = false;
        _suppressSeasonTabs = true;
        try
        {
            foreach (var tab in _seasonTabs)
            {
                if (tab.Tag is not int season)
                    continue;
                var shouldCheck = season == _selectedSeason;
                if (tab.IsChecked != shouldCheck)
                {
                    tab.IsChecked = shouldCheck;
                    changed = true;
                }
            }
        }
        finally
        {
            _suppressSeasonTabs = false;
        }
        if (!changed)
            return;
        var selected = _seasonTabs.FirstOrDefault(tab => tab.IsChecked == true);
        if (selected is not null)
        {
            var target = selected;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (target.IsLoaded)
                    target.BringIntoView();
                UpdateSeasonScrollButtons();
            }), DispatcherPriority.Loaded);
        }
    }

    private void RenderEpisodeRanges()
    {
        ClearEpisodeRanges();
        if (_episodeRanges.Count <= 1)
            return;
        var style = (Style)FindResource("EpisodeRangeStyle");
        _suppressEpisode = true;
        RadioButton? selected = null;
        try
        {
            for (var i = 0; i < _episodeRanges.Count; i++)
            {
                var range = _episodeRanges[i];
                var index = i;
                var label = range.First == range.Last
                    ? range.First.ToString(CultureInfo.InvariantCulture)
                    : $"{range.First.ToString(CultureInfo.InvariantCulture)}–{range.Last.ToString(CultureInfo.InvariantCulture)}";
                var chip = new RadioButton
                {
                    Content = label,
                    Tag = index,
                    GroupName = "EpisodeRangeGroup",
                    Style = style,
                    IsChecked = index == _activeRangeIndex,
                    ToolTip = $"Серии {label}",
                };
                AutomationProperties.SetName(chip, $"Серии {label}");
                chip.Checked += EpisodeRangeChip_Checked;
                chip.PreviewKeyDown += EpisodeRangeChip_PreviewKeyDown;
                EpisodeRangePanel.Children.Add(chip);
                _episodeRangeChips.Add(chip);
                if (index == _activeRangeIndex)
                    selected = chip;
            }
        }
        finally
        {
            _suppressEpisode = false;
        }
        EpisodeRangeScroll.Visibility = Visibility.Visible;
        if (selected is not null)
        {
            var target = selected;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (target.IsLoaded)
                    target.BringIntoView();
            }), DispatcherPriority.Loaded);
        }
    }

    private void RenderEpisodeButtons(Film film, bool scrollSelected)
    {
        ClearEpisodeButtons();
        if (_episodeRanges.Count == 0)
            return;
        _activeRangeIndex = Math.Clamp(_activeRangeIndex, 0, _episodeRanges.Count - 1);
        var range = _episodeRanges[_activeRangeIndex];
        var style = (Style)FindResource("EpisodeNumberStyle");
        _suppressEpisode = true;
        RadioButton? selected = null;
        try
        {
            foreach (var episode in range.Episodes)
            {
                var progress = StateStore.GetProgress(film.Id, _selectedSeason, episode);
                var resumable = ResumableProgress(film, progress, _selectedSeason, episode);
                var chip = new RadioButton
                {
                    Content = episode.ToString(CultureInfo.InvariantCulture),
                    Tag = episode,
                    GroupName = "EpisodeGroup",
                    Style = style,
                    IsChecked = episode == _selectedEpisode,
                    ToolTip = resumable is not null
                        ? $"Серия {episode} · продолжить с {UiText.FormatTime(resumable.PositionMs)}"
                        : $"Серия {episode}",
                };
                AutomationProperties.SetName(chip, resumable is not null
                    ? $"Серия {episode}, продолжить с {UiText.FormatTime(resumable.PositionMs)}"
                    : $"Серия {episode}");
                chip.Checked += EpisodeChip_Checked;
                chip.PreviewKeyDown += EpisodeChip_PreviewKeyDown;
                DetailEpisodePanel.Children.Add(chip);
                _episodeButtons.Add(chip);
                if (episode == _selectedEpisode)
                    selected = chip;
            }
        }
        finally
        {
            _suppressEpisode = false;
        }
        DetailEpisodeScroll.Visibility = Visibility.Visible;
        if (scrollSelected && selected is not null)
        {
            var target = selected;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (target.IsLoaded && target.IsChecked == true)
                    target.BringIntoView();
            }), DispatcherPriority.Loaded);
        }
    }

    private void SyncEpisodePickerSelection(Film film)
    {
        SyncSeasonTabSelection();
        if (!film.Series || _episodeRanges.Count == 0)
            return;

        var rangeIndex = FindRangeIndexForEpisode(_selectedEpisode);
        if (rangeIndex >= 0 && rangeIndex != _activeRangeIndex)
        {
            _activeRangeIndex = rangeIndex;
            _suppressEpisode = true;
            try
            {
                foreach (var chip in _episodeRangeChips)
                {
                    if (chip.Tag is int index)
                        chip.IsChecked = index == _activeRangeIndex;
                }
            }
            finally
            {
                _suppressEpisode = false;
            }
            RenderEpisodeButtons(film, scrollSelected: true);
            return;
        }

        _suppressEpisode = true;
        try
        {
            foreach (var chip in _episodeButtons)
            {
                if (chip.Tag is int episode)
                    chip.IsChecked = episode == _selectedEpisode;
            }
            foreach (var chip in _episodeRangeChips)
            {
                if (chip.Tag is int index)
                    chip.IsChecked = index == _activeRangeIndex;
            }
        }
        finally
        {
            _suppressEpisode = false;
        }

        var selectedChip = _episodeButtons.FirstOrDefault(chip => chip.Tag is int ep && ep == _selectedEpisode);
        if (selectedChip is not null)
        {
            var target = selectedChip;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (target.IsLoaded && target.IsChecked == true)
                    target.BringIntoView();
            }), DispatcherPriority.Loaded);
        }
    }

    private void UpdateEpisodePickerChrome(Film film)
    {
        if (!film.Series || EpisodeLoadingPanel.Visibility == Visibility.Visible)
            return;
        var listReady = _episodeOptionsSeason == _selectedSeason;
        var hasEpisodes = listReady && _episodeOptions.Count > 0;
        var selectedListed = hasEpisodes && _episodeOptions.Contains(_selectedEpisode);
        var seasonDataMissing = !film.Anime && _seasonDataUnavailable;

        if (!hasEpisodes)
        {
            DetailEpisodeScroll.Visibility = Visibility.Collapsed;
            EpisodeRangeScroll.Visibility = Visibility.Collapsed;
        }

        string? note = null;
        if (!hasEpisodes)
        {
            if (film.Anime)
            {
                note = _manualEpisodeSelection
                    ? "Число серий релиза неизвестно."
                    : "Число серий релиза неизвестно — укажите серию в ручном переходе.";
            }
            else if (_seasonOptions.Count == 0)
            {
                note = _manualEpisodeSelection
                    ? "Не удалось получить список сезонов и серий."
                    : "Не удалось получить список сезонов и серий — укажите сезон и серию в ручном переходе.";
            }
            else
            {
                note = _manualEpisodeSelection
                    ? $"Для сезона {_selectedSeason} нет списка серий."
                    : $"Для сезона {_selectedSeason} нет списка серий — укажите серию в ручном переходе.";
            }
        }
        else if (!selectedListed)
        {
            note = _manualEpisodeSelection
                ? $"Серия {_selectedEpisode} выбрана вручную — в списке сезона её нет."
                : $"Серия {_selectedEpisode} выбрана вне списка — выберите серию в сетке или измените номер в ручном переходе.";
        }
        else if (seasonDataMissing)
        {
            note = "Список сезонов недоступен — сезон можно указать в ручном переходе.";
        }

        DetailEpisodeNote.Text = note ?? string.Empty;
        DetailEpisodeNote.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
        var needsManual = !hasEpisodes || !selectedListed || seasonDataMissing;
        if (needsManual)
        {
            ManualJumpToggle.Visibility = Visibility.Visible;
            ManualJumpSection.Visibility = Visibility.Visible;
        }
        else
        {
            CollapseManualJump();
            ManualJumpSection.Visibility = Visibility.Collapsed;
        }
    }

    private void CollapseManualJump()
    {
        if (ManualJumpToggle.IsChecked == true)
            ManualJumpToggle.IsChecked = false;
        ManualJumpBody.Visibility = Visibility.Collapsed;
    }

    private void SelectSeason(Film film, int season)
    {
        if (season < 1 || season > MaxSeason)
            return;
        _selectedSeason = season;
        _selectedEpisode = DefaultEpisodeForSeason(film, season);
        _manualEpisodeSelection = false;
        _selectionRevision++;
        StartEpisodesLoad(film, season,
            keepSelectedIfMissing: SavedProgressFor(film, season, _selectedEpisode) is not null,
            collapseManual: true);
        OnEpisodeChanged();
    }

    private int DefaultEpisodeForSeason(Film film, int season)
    {
        foreach (var progress in StateStore.GetProgressEntries())
        {
            if (progress.Film is null || !string.Equals(progress.Film.Id, film.Id, StringComparison.Ordinal))
                continue;
            if (progress.Season != season || progress.Episode is < 1 or > MaxEpisode)
                continue;
            if (SavedProgressFor(film, season, progress.Episode) is not null)
                return progress.Episode;
        }
        return 1;
    }

    private void SeasonTab_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressSeasonTabs || _detailFilm is not { } film || !film.Series)
            return;
        if (sender is not RadioButton tab || tab.Tag is not int season || season == _selectedSeason)
            return;
        SelectSeason(film, season);
    }

    private void EpisodeChip_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressEpisode || _detailFilm is not { } film)
            return;
        if (sender is RadioButton chip && chip.Tag is int episode)
        {
            if (episode == _selectedEpisode)
                return;
            _selectedEpisode = episode;
            _manualEpisodeSelection = false;
            _selectionRevision++;
            OnEpisodeChanged();
        }
    }

    private void EpisodeRangeChip_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressEpisode || _detailFilm is not { Series: true } film)
            return;
        if (sender is RadioButton chip && chip.Tag is int index && index >= 0 && index < _episodeRanges.Count)
        {
            if (index == _activeRangeIndex)
                return;
            _activeRangeIndex = index;
            RenderEpisodeButtons(film, scrollSelected: true);
        }
    }

    private void SeasonTab_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_detailFilm is not { } film || sender is not RadioButton tab || tab.Tag is not int season)
            return;
        var index = _seasonOptions.IndexOf(season);
        if (index < 0)
            return;
        int targetIndex;
        switch (e.Key)
        {
            case Key.Left:
                targetIndex = Math.Max(0, index - 1);
                break;
            case Key.Right:
                targetIndex = Math.Min(_seasonOptions.Count - 1, index + 1);
                break;
            case Key.Home:
                targetIndex = 0;
                break;
            case Key.End:
                targetIndex = _seasonOptions.Count - 1;
                break;
            case Key.Down:
                e.Handled = true;
                FocusEpisodeButtonForActiveRange();
                return;
            case Key.Enter:
                e.Handled = true;
                if (tab.IsChecked != true)
                    tab.IsChecked = true;
                return;
            default:
                return;
        }
        if (targetIndex < 0 || targetIndex >= _seasonOptions.Count)
            return;
        e.Handled = true;
        var targetSeason = _seasonOptions[targetIndex];
        var targetTab = _seasonTabs.FirstOrDefault(t => t.Tag is int value && value == targetSeason);
        if (targetTab is not null)
            MoveRadioSelection(targetTab);
    }

    private void EpisodeRangeChip_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_detailFilm is not { } film || sender is not RadioButton chip || chip.Tag is not int index)
            return;
        var count = _episodeRangeChips.Count;
        if (count == 0)
            return;
        int targetIndex;
        switch (e.Key)
        {
            case Key.Left:
            case Key.Up:
                targetIndex = Math.Max(0, index - 1);
                break;
            case Key.Right:
            case Key.Down:
                targetIndex = Math.Min(count - 1, index + 1);
                break;
            case Key.Home:
                targetIndex = 0;
                break;
            case Key.End:
                targetIndex = count - 1;
                break;
            case Key.Enter:
                e.Handled = true;
                if (chip.IsChecked != true)
                    chip.IsChecked = true;
                return;
            default:
                return;
        }
        if (targetIndex < 0 || targetIndex >= count)
            return;
        e.Handled = true;
        var target = _episodeRangeChips[targetIndex];
        if (target.IsChecked != true)
            target.IsChecked = true;
        target.Focus();
        target.BringIntoView();
    }

    private void EpisodeChip_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_detailFilm is not { } film || sender is not RadioButton chip || chip.Tag is not int episode)
            return;
        var index = _episodeButtons.IndexOf(chip);
        if (index < 0)
            return;
        var count = _episodeButtons.Count;
        int targetIndex;
        switch (e.Key)
        {
            case Key.Left:
                targetIndex = index - 1;
                if (targetIndex < 0)
                    return;
                break;
            case Key.Right:
                targetIndex = index + 1;
                if (targetIndex >= count)
                    return;
                break;
            case Key.Up:
                targetIndex = index - GetEpisodeGridColumns();
                if (targetIndex < 0)
                {
                    e.Handled = true;
                    FocusSelectedSeasonTab();
                    return;
                }
                break;
            case Key.Down:
                targetIndex = index + GetEpisodeGridColumns();
                if (targetIndex >= count)
                    return;
                break;
            case Key.Home:
                targetIndex = 0;
                break;
            case Key.End:
                targetIndex = count - 1;
                break;
            case Key.Enter:
                e.Handled = true;
                if (chip.IsChecked != true)
                    chip.IsChecked = true;
                return;
            default:
                return;
        }
        if (targetIndex < 0 || targetIndex >= count)
            return;
        e.Handled = true;
        var target = _episodeButtons[targetIndex];
        if (target.IsChecked != true)
            target.IsChecked = true;
        target.Focus();
        target.BringIntoView();
    }

    private static void MoveRadioSelection(RadioButton target)
    {
        if (target.IsChecked != true)
            target.IsChecked = true;
        target.Focus();
        target.BringIntoView();
    }

    private int GetEpisodeGridColumns()
    {
        var width = DetailEpisodePanel.ActualWidth;
        if (width <= 0)
            return 8;
        return Math.Max(1, (int)Math.Floor(width / 60.0));
    }

    private void FocusEpisodeButtonForActiveRange()
    {
        var target = _episodeButtons.FirstOrDefault(button => button.IsChecked == true)
            ?? _episodeButtons.FirstOrDefault();
        if (target is null)
            return;
        target.Focus();
        target.BringIntoView();
    }

    private void FocusSelectedSeasonTab()
    {
        var target = _seasonTabs.FirstOrDefault(tab => tab.IsChecked == true) ?? _seasonTabs.FirstOrDefault();
        if (target is null)
            return;
        target.Focus();
        target.BringIntoView();
    }

    private void UpdateSeasonScrollButtons()
    {
        if (SeasonTabsRegion.Visibility != Visibility.Visible || SeasonScrollViewer.ScrollableWidth <= 0.5)
        {
            SeasonScrollPrevButton.Visibility = Visibility.Collapsed;
            SeasonScrollNextButton.Visibility = Visibility.Collapsed;
            return;
        }
        SeasonScrollPrevButton.Visibility = Visibility.Visible;
        SeasonScrollNextButton.Visibility = Visibility.Visible;
        SeasonScrollPrevButton.IsEnabled = SeasonScrollViewer.HorizontalOffset > 0.5;
        SeasonScrollNextButton.IsEnabled = SeasonScrollViewer.HorizontalOffset < SeasonScrollViewer.ScrollableWidth - 0.5;
    }

    private void ScrollSeasonTabs(int direction)
    {
        var step = Math.Max(120, SeasonScrollViewer.ViewportWidth * 0.65);
        var target = Math.Clamp(SeasonScrollViewer.HorizontalOffset + direction * step, 0, SeasonScrollViewer.ScrollableWidth);
        SeasonScrollViewer.ScrollToHorizontalOffset(target);
        UpdateSeasonScrollButtons();
    }

    private void SeasonScrollPrev_Click(object sender, RoutedEventArgs e) => ScrollSeasonTabs(-1);

    private void SeasonScrollNext_Click(object sender, RoutedEventArgs e) => ScrollSeasonTabs(1);

    private void SeasonScroll_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateSeasonScrollButtons();

    private void SeasonTabsRegion_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateSeasonScrollButtons();

    private void SeasonScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (SeasonScrollViewer.ScrollableWidth <= 0.5)
            return;
        SeasonScrollViewer.ScrollToHorizontalOffset(Math.Clamp(
            SeasonScrollViewer.HorizontalOffset - e.Delta * 0.65,
            0, SeasonScrollViewer.ScrollableWidth));
        e.Handled = true;
    }

    private static void SetManualBoxText(TextBox box, string text)
    {
        if (!string.Equals(box.Text, text, StringComparison.Ordinal))
            box.Text = text;
    }

    private void SyncManualJumpControls(Film film)
    {
        var isRegularSeries = film.Series && !film.Anime;
        var isAnimeSeries = film.Series && film.Anime;
        ManualEpisodePanel.Visibility = isRegularSeries ? Visibility.Visible : Visibility.Collapsed;
        AnimeManualPanel.Visibility = isAnimeSeries ? Visibility.Visible : Visibility.Collapsed;
        ManualJumpToggle.Content = isAnimeSeries
            ? "Указать серию вручную"
            : "Указать сезон и серию вручную";
        ManualJumpToggle.ToolTip = isAnimeSeries
            ? "Ручной переход к серии"
            : "Ручной переход к сезону и серии";
        SetManualBoxText(ManualSeasonBox, isRegularSeries ? _selectedSeason.ToString(CultureInfo.InvariantCulture) : string.Empty);
        SetManualBoxText(ManualEpisodeBox, isRegularSeries ? _selectedEpisode.ToString(CultureInfo.InvariantCulture) : string.Empty);
        SetManualBoxText(AnimeEpisodeBox, isAnimeSeries ? _selectedEpisode.ToString(CultureInfo.InvariantCulture) : string.Empty);
        if (isRegularSeries)
        {
            AnimeManualHint.Text = $"Сезон 1–{MaxSeason}, серия 1–{MaxEpisode}; можно сразу перейти к нужному номеру.";
            AnimeManualHint.Visibility = Visibility.Visible;
        }
        else if (isAnimeSeries)
        {
            var known = KnownEpisodeCount(film);
            AnimeManualHint.Text = known > 0
                ? $"Всего в релизе {known} {UiText.Plural(known, "серия", "серии", "серий")}. Введите номер серии от 1 до {known}."
                : $"Число серий релиза неизвестно. Введите номер серии от 1 до {MaxEpisode}.";
            AnimeManualHint.Visibility = Visibility.Visible;
        }
        else
        {
            AnimeManualHint.Text = string.Empty;
            AnimeManualHint.Visibility = Visibility.Collapsed;
        }
        ShowManualEpisodeError(null);
    }

    private void ShowManualEpisodeError(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            ManualEpisodeError.Text = string.Empty;
            ManualEpisodeError.Visibility = Visibility.Collapsed;
        }
        else
        {
            ManualEpisodeError.Text = message;
            ManualEpisodeError.Visibility = Visibility.Visible;
        }
    }

    private static bool TryParseManualBox(TextBox box, int min, int max, out int value)
    {
        value = 0;
        var text = (box.Text ?? string.Empty).Trim();
        if (text.Length == 0 || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value))
            return false;
        return value >= min && value <= max;
    }

    private void ManualNumeric_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        e.Handled = e.Text.Any(ch => ch < '0' || ch > '9');
    }

    private void ManualNumberBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox box)
            box.SelectAll();
    }

    private void ManualJumpToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (ManualJumpBody is null)
            return;
        ManualJumpBody.Visibility = ManualJumpToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (ManualJumpToggle.IsChecked != true || _detailFilm is not { } film)
            return;
        SyncManualJumpControls(film);
        var box = film.Anime ? AnimeEpisodeBox : ManualSeasonBox;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!box.IsLoaded)
                return;
            box.Focus();
            box.SelectAll();
        }), DispatcherPriority.Input);
    }

    private void ManualBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        if (!ApplyManualSelection())
            FocusManualSelectionInput();
    }

    private void ManualGo_Click(object sender, RoutedEventArgs e)
    {
        if (!ApplyManualSelection())
            FocusManualSelectionInput();
    }

    private bool ApplyManualSelection()
    {
        if (_detailFilm is not { Series: true } film)
            return true;
        if (ManualJumpSection.Visibility != Visibility.Visible || ManualJumpToggle.IsChecked != true)
            return true;
        return ApplyManualJumpSelection();
    }

    private bool ApplyManualJumpSelection()
    {
        if (_detailFilm is not { } film || !film.Series)
            return true;
        var anime = film.Anime;
        var season = _selectedSeason;
        if (!anime && !TryParseManualBox(ManualSeasonBox, 1, MaxSeason, out season))
        {
            ShowManualEpisodeError($"Номер сезона — целое число от 1 до {MaxSeason}.");
            return false;
        }
        var episodeMax = anime ? AnimeManualEpisodeLimit(film) : MaxEpisode;
        var episodeBox = anime ? AnimeEpisodeBox : ManualEpisodeBox;
        if (!TryParseManualBox(episodeBox, 1, episodeMax, out var episode))
        {
            ShowManualEpisodeError($"Номер серии — целое число от 1 до {episodeMax}.");
            return false;
        }

        ShowManualEpisodeError(null);
        var seasonChanged = season != _selectedSeason;
        if (!seasonChanged && episode == _selectedEpisode)
        {
            _manualEpisodeSelection = true;
            UpdateDetailEpisodeInfo(film);
            SyncManualJumpControls(film);
            UpdateEpisodePickerChrome(film);
            CollapseManualJump();
            return true;
        }

        _selectedSeason = season;
        _selectedEpisode = episode;
        _manualEpisodeSelection = true;
        _selectionRevision++;
        if (!anime && seasonChanged && _seasonOptions.Count > 0 && !_seasonOptions.Contains(season))
        {
            _seasonOptions.Add(season);
            _seasonOptions.Sort();
            RenderSeasonTabs();
        }
        if (seasonChanged)
        {
            StartEpisodesLoad(film, season, keepSelectedIfMissing: true, collapseManual: false);
            OnEpisodeChanged();
        }
        else
        {
            OnEpisodeChanged();
        }
        CollapseManualJump();
        return true;
    }

    private void FocusManualSelectionInput()
    {
        if (_detailFilm is not { Series: true } film)
            return;
        if (ManualJumpToggle.Visibility != Visibility.Visible)
            ManualJumpToggle.Visibility = Visibility.Visible;
        if (ManualJumpSection.Visibility != Visibility.Visible)
            ManualJumpSection.Visibility = Visibility.Visible;
        if (ManualJumpToggle.IsChecked != true)
            ManualJumpToggle.IsChecked = true;
        ManualJumpBody.Visibility = Visibility.Visible;
        var box = film.Anime
            ? AnimeEpisodeBox
            : (TryParseManualBox(ManualSeasonBox, 1, MaxSeason, out _) ? ManualEpisodeBox : ManualSeasonBox);
        box.Focus();
        box.SelectAll();
    }

    private void OnEpisodeChanged()
    {
        if (_detailFilm is not { } film)
            return;

        _cinemaPlaybackCts?.Cancel();
        if (PlaybackHost.IsActive(this))
            PlaybackHost.Stop(this);

        UpdateDetailEpisodeInfo(film);
        SyncManualJumpControls(film);
        if (film.Series)
            SyncEpisodePickerSelection(film);
        UpdateEpisodePickerChrome(film);
        UpdateDetailWatchLabel();
        PrioritizePrefetchForCurrentDetail();

        SiteError.Visibility = Visibility.Collapsed;
        var refreshTorrents = _torrentsEngaged && _currentSourceTab == "torrents";
        CancelTorrentSearch();
        CancelTorrentOpen();
        ClearTorrentResults();
        SetTorrentState(TorrentUiState.Idle);

        ResetOnlineUi();
        if (!film.Anime || _currentSourceTab == "online")
            _ = EnsureOnlineLoadedAsync();
        if (refreshTorrents)
        {
            _ = RunTorrentSearchAsync(film, film.Series ? _selectedSeason : 0, film.Series ? _selectedEpisode : 0, focusLoading: false);
        }
        else if (_currentSourceTab == "torrents" && (film.Anime || DetailSourcesSection.Visibility == Visibility.Visible))
        {
            SetTorrentState(TorrentUiState.Cancelled);
        }
    }

    private static string OriginalText(Film film)
    {
        var original = (film.Original ?? string.Empty).Trim();
        var title = (film.Title ?? string.Empty).Trim();
        if (original.Length == 0)
            return string.Empty;
        return string.Equals(original, title, StringComparison.OrdinalIgnoreCase) ? string.Empty : original;
    }

    private static string OverviewText(Film film) =>
        string.IsNullOrWhiteSpace(film.Overview) ? "Описание пока не добавлено." : film.Overview.Trim();

    private void UpdateDetailWatchLabel()
    {
        UpdateDetailPreviewState();
    }

    // =====================================================================
    // Вкладки источников и провайдеры
    // =====================================================================

    private void SourceTab_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressSourceTab || _detailFilm is null)
            return;
        if (sender is not RadioButton tab || tab.Tag is not string key)
            return;

        SwitchSourcePanel(key);
        if (key is "online" or "site")
        {
            StopTorrentsView();
            if (_detailFilm.Anime)
                _ = EnsureOnlineLoadedAsync();
        }
        else if (key == "torrents")
        {
            _torrentsEngaged = true;
            _ = SearchTorrentsAsync();
        }
    }

    private void SetSourceTab(string tab)
    {
        if (_detailFilm is null)
            return;

        _suppressSourceTab = true;
        try
        {
            TabOnline.IsChecked = tab == "online";
            TabSite.IsChecked = tab == "site";
            TabTorrents.IsChecked = tab == "torrents";
        }
        finally
        {
            _suppressSourceTab = false;
        }
        SwitchSourcePanel(tab);
        if (tab != "torrents")
            StopTorrentsView();
    }

    private void SwitchSourcePanel(string tab)
    {
        var previousTab = _currentSourceTab;
        if (previousTab != tab)
        {
            _cinemaPlaybackCts?.Cancel();
            _sourceTabVersion++;
        }
        _currentSourceTab = tab;
        SitePanel.Visibility = tab == "site" ? Visibility.Visible : Visibility.Collapsed;
        OnlinePanel.Visibility = tab == "online" ? Visibility.Visible : Visibility.Collapsed;
        TorrentsPanel.Visibility = tab == "torrents" ? Visibility.Visible : Visibility.Collapsed;
        ApplyOnlinePanelMode(_detailFilm);
        UpdateDetailPreviewState();
    }

    private void Provider_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressProvider || _detailFilm is not { Anime: true } film)
            return;
        if (sender is not RadioButton radio || radio.Tag is not string provider)
            return;
        if (provider == "tsm" && !film.Series)
            return;
        if (_selectedProvider == provider)
            return;

        _selectedProvider = provider;
        _ = LoadOnlineAsync();
    }

    private void SetProviderChecked(string provider)
    {
        _suppressProvider = true;
        try
        {
            ProviderAniLiberty.IsChecked = provider == "aniliberty";
            ProviderAnimeVost.IsChecked = provider == "animevost";
            ProviderTsm.IsChecked = provider == "tsm";
        }
        finally
        {
            _suppressProvider = false;
        }
    }

    // =====================================================================
    // Онлайн-варианты
    // =====================================================================

    private void ResetOnlineCopy(Film? film)
    {
        var anime = film?.Anime != false;
        if (anime)
        {
            OnlineErrorTitle.Text = "Не удалось получить онлайн-варианты.";
            OnlineErrorHint.Text = "Проверьте подключение или выберите другого провайдера.";
            OnlineEmptyTitle.Text = "У выбранного провайдера нет вариантов для этой серии.";
            OnlineEmptyHint.Text = "Попробуйте другого провайдера, другую серию или иной источник.";
        }
        else
        {
            OnlineErrorTitle.Text = "Не удалось получить варианты озвучки и качества.";
            OnlineErrorHint.Text = "Повторите попытку позже.";
            OnlineEmptyTitle.Text = "Доступных видеопотоков не найдено.";
            OnlineEmptyHint.Text = "Повторите поиск или выберите другой источник.";
        }
        OnlineErrorHint.Visibility = Visibility.Visible;
        OnlineEmptyHint.Visibility = Visibility.Visible;
    }

    private void ResetOnlineUi()
    {
        CancelResolve();
        _sourceFilter = null;
        SourceFilterPanel.Children.Clear();
        SourceFilterSection.Visibility = Visibility.Collapsed;
        _onlineLoaded = false;
        _onlineLoading = false;
        _onlineLoadTask = null;
        _onlineOptions.Clear();
        _filteredOnline = Array.Empty<StreamOption>();
        UpdateQuickWatchInfo();
        _onlineRows.Clear();
        _voiceFilter = null;
        _qualityFilter = null;
        VoiceFilterPanel.Children.Clear();
        QualityFilterPanel.Children.Clear();
        OnlineContentPanel.Visibility = Visibility.Collapsed;
        OnlineErrorPanel.Visibility = Visibility.Collapsed;
        OnlineEmptyPanel.Visibility = Visibility.Collapsed;
        OnlineLoadingPanel.Visibility = Visibility.Collapsed;
        OnlineNoMatchPanel.Visibility = Visibility.Collapsed;
        OnlineOptionsList.Visibility = Visibility.Collapsed;
        VoiceFilterSection.Visibility = Visibility.Collapsed;
        QualityFilterSection.Visibility = Visibility.Collapsed;
        if (QualityVoiceButton is not null)
            QualityVoiceButton.IsEnabled = true;
        ResetOnlineCopy(_detailFilm);
        ApplyOnlinePanelMode(_detailFilm);
    }

    private void CancelResolve()
    {
        _resolveGeneration++;
        var cts = _resolveCts;
        _resolveCts = null;
        try { cts?.Cancel(); } catch { }
    }

    private async Task EnsureOnlineLoadedAsync()
    {
        if (_detailFilm is not { } film || _isClosing || _detailClosing)
            return;

        if (_onlineLoaded)
            return;

        if (_onlineLoading && _onlineLoadTask is not null)
        {
            try { await _onlineLoadTask; } catch { }
            return;
        }

        if (film.Anime)
            await LoadOnlineAsync();
        else
            await LoadCinemaOnlineOptionsAsync();
    }

    private async Task LoadOnlineAsync()
    {
        if (_detailFilm is not { Anime: true } film || _isClosing)
            return;

        CancelResolve();
        var generation = _resolveGeneration;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _resolveCts = cts;

        var provider = string.IsNullOrWhiteSpace(_selectedProvider) ? "aniliberty" : _selectedProvider;
        if (provider == "tsm" && !film.Series)
            provider = "aniliberty";
        var episode = film.Series ? _selectedEpisode : 0;

        _onlineLoaded = false;
        _onlineLoading = true;
        _onlineOptions.Clear();
        _filteredOnline = Array.Empty<StreamOption>();
        UpdateQuickWatchInfo();
        _onlineRows.Clear();
        _voiceFilter = null;
        _qualityFilter = null;
        VoiceFilterPanel.Children.Clear();
        QualityFilterPanel.Children.Clear();
        VoiceFilterSection.Visibility = Visibility.Collapsed;
        QualityFilterSection.Visibility = Visibility.Collapsed;
        OnlineNoMatchPanel.Visibility = Visibility.Collapsed;
        OnlineOptionsList.Visibility = Visibility.Collapsed;
        OnlineContentPanel.Visibility = Visibility.Collapsed;
        OnlineErrorPanel.Visibility = Visibility.Collapsed;
        OnlineEmptyPanel.Visibility = Visibility.Collapsed;
        OnlineLoadingPanel.Visibility = Visibility.Visible;

        var task = LoadOnlineCoreAsync(film, episode, provider, generation, cts);
        _onlineLoadTask = task;
        await task;
    }

    private async Task LoadOnlineCoreAsync(Film film, int episode, string provider, int generation, CancellationTokenSource cts)
    {
        try
        {
            IReadOnlyList<StreamOption>? raw;
            try
            {
                raw = await AnimeService.ResolveAsync(film, episode, provider, cts.Token);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                if (_isClosing || generation != _resolveGeneration || !IsCurrentFilm(film, episode))
                    return;
                _onlineLoaded = true;
                _onlineLoading = false;
                OnlineLoadingPanel.Visibility = Visibility.Collapsed;
                OnlineContentPanel.Visibility = Visibility.Collapsed;
                OnlineEmptyPanel.Visibility = Visibility.Collapsed;
                OnlineErrorPanel.Visibility = Visibility.Visible;
                return;
            }

            if (_isClosing || cts.IsCancellationRequested || generation != _resolveGeneration || !IsCurrentFilm(film, episode))
                return;

            var clean = new List<StreamOption>();
            if (raw is not null)
            {
                foreach (var option in raw)
                {
                    if (option is null || string.IsNullOrWhiteSpace(option.Url))
                        continue;
                    clean.Add(option);
                }
            }

            _onlineOptions.Clear();
            _onlineOptions.AddRange(clean);
            _onlineLoaded = true;
            _onlineLoading = false;

            OnlineLoadingPanel.Visibility = Visibility.Collapsed;
            OnlineErrorPanel.Visibility = Visibility.Collapsed;
            if (clean.Count == 0)
            {
                OnlineContentPanel.Visibility = Visibility.Collapsed;
                OnlineEmptyPanel.Visibility = Visibility.Visible;
                return;
            }

            OnlineEmptyPanel.Visibility = Visibility.Collapsed;
            OnlineContentPanel.Visibility = Visibility.Visible;
            BuildOnlineFilterControls();
        }
        catch (Exception)
        {
            if (!_isClosing && generation == _resolveGeneration && IsCurrentFilm(film, episode))
            {
                _onlineLoaded = true;
                _onlineLoading = false;
                OnlineLoadingPanel.Visibility = Visibility.Collapsed;
                OnlineContentPanel.Visibility = Visibility.Collapsed;
                OnlineEmptyPanel.Visibility = Visibility.Collapsed;
                OnlineErrorPanel.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(_resolveCts, cts))
                _resolveCts = null;
        }
    }

    private bool IsCurrentFilm(Film film, int episode)
    {
        if (_detailFilm is null || _detailFilm.Id != film.Id)
            return false;
        if (film.Series && _selectedEpisode != episode)
            return false;
        return true;
    }

    private async void QualityVoice_Click(object sender, RoutedEventArgs e)
    {
        await LoadCinemaOnlineOptionsAsync();
    }

    private async Task LoadCinemaOnlineOptionsAsync()
    {
        if (_detailFilm is not { Anime: false } film || _isClosing || _detailClosing)
            return;
        if (_onlineLoading && _onlineLoadTask is not null)
        {
            try { await _onlineLoadTask; } catch { }
            return;
        }

        var season = film.Series ? _selectedSeason : 0;
        var episode = film.Series ? _selectedEpisode : 0;
        var openVersion = _detailOpenVersion;
        var selectionRevision = _selectionRevision;

        ResetOnlineUi();
        var generation = _resolveGeneration;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _resolveCts = cts;

        _onlineLoading = true;
        OnlineLoadingPanel.Visibility = Visibility.Visible;
        QualityVoiceButton.IsEnabled = false;

        var task = LoadCinemaOnlineCoreAsync(film, season, episode, openVersion, selectionRevision, generation, cts);
        _onlineLoadTask = task;
        await task;
    }

    // The list belongs to the selected episode, even while another source tab is visible.
    private bool IsCinemaOnlineCurrent(Film film, int season, int episode, int openVersion,
        int selectionRevision, int generation, CancellationTokenSource cts)
    {
        return !_isClosing
            && !_detailClosing
            && openVersion == _detailOpenVersion
            && ReferenceEquals(_detailFilm, film)
            && selectionRevision == _selectionRevision
            && generation == _resolveGeneration
            && ReferenceEquals(_resolveCts, cts)
            && !cts.IsCancellationRequested
            && IsCurrentSelection(film, season, episode);
    }

    private static bool IsLegalUnavailableError(Exception ex)
    {
        var message = ex.Message ?? string.Empty;
        return string.Equals(message.Trim(), CinemaPlayback.LegalUnavailableMessage, StringComparison.Ordinal)
            || message.Contains("правообладател", StringComparison.OrdinalIgnoreCase);
    }

    private async Task LoadCinemaOnlineCoreAsync(Film film, int season, int episode, int openVersion,
        int selectionRevision, int generation, CancellationTokenSource cts)
    {
        try
        {
            IReadOnlyList<StreamOption>? raw = null;
            Exception? failure = null;
            try
            {
                raw = await CinemaPlayback.ResolveOptionsAsync(this, film, season, episode, cts.Token);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            if (!IsCinemaOnlineCurrent(film, season, episode, openVersion, selectionRevision, generation, cts))
                return;

            _onlineLoaded = true;
            _onlineLoading = false;
            OnlineLoadingPanel.Visibility = Visibility.Collapsed;
            QualityVoiceButton.IsEnabled = true;

            if (failure is not null)
            {
                if (IsLegalUnavailableError(failure))
                {
                    OnlineErrorTitle.Text = CinemaPlayback.LegalUnavailableMessage;
                    OnlineErrorHint.Text = string.Empty;
                    OnlineErrorHint.Visibility = Visibility.Collapsed;
                }
                else
                {
                    OnlineErrorTitle.Text = "Не удалось получить варианты озвучки и качества.";
                    OnlineErrorHint.Text = failure is CinemaPlayback.PageUnavailableException
                        ? failure.Message : "Повторите попытку позже.";
                    OnlineErrorHint.Visibility = Visibility.Visible;
                }
                OnlineContentPanel.Visibility = Visibility.Collapsed;
                OnlineEmptyPanel.Visibility = Visibility.Collapsed;
                OnlineErrorPanel.Visibility = Visibility.Visible;
                return;
            }

            var clean = new List<StreamOption>();
            if (raw is not null)
            {
                foreach (var option in raw)
                {
                    if (option is null || string.IsNullOrWhiteSpace(option.Url))
                        continue;
                    clean.Add(option);
                }
            }

            _onlineOptions.Clear();
            _onlineOptions.AddRange(clean);
            OnlineErrorPanel.Visibility = Visibility.Collapsed;
            if (clean.Count == 0)
            {
                OnlineContentPanel.Visibility = Visibility.Collapsed;
                OnlineEmptyTitle.Text = "Доступных видеопотоков не найдено.";
                OnlineEmptyHint.Text = "Повторите поиск или выберите другой источник.";
                OnlineEmptyHint.Visibility = Visibility.Visible;
                OnlineEmptyPanel.Visibility = Visibility.Visible;
                return;
            }

            OnlineEmptyPanel.Visibility = Visibility.Collapsed;
            OnlineContentPanel.Visibility = Visibility.Visible;
            BuildOnlineFilterControls();
        }
        catch (Exception)
        {
            if (IsCinemaOnlineCurrent(film, season, episode, openVersion, selectionRevision, generation, cts))
            {
                _onlineLoaded = true;
                _onlineLoading = false;
                OnlineLoadingPanel.Visibility = Visibility.Collapsed;
                OnlineContentPanel.Visibility = Visibility.Collapsed;
                OnlineEmptyPanel.Visibility = Visibility.Collapsed;
                OnlineErrorTitle.Text = "Не удалось получить варианты озвучки и качества.";
                OnlineErrorHint.Text = "Повторите попытку позже.";
                OnlineErrorHint.Visibility = Visibility.Visible;
                OnlineErrorPanel.Visibility = Visibility.Visible;
                QualityVoiceButton.IsEnabled = true;
            }
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(_resolveCts, cts))
                _resolveCts = null;
        }
    }

    /// <summary>Проверяет, что карточка всё ещё открыта на тех же сезоне и серии.</summary>
    private bool IsCurrentSelection(Film film, int season, int episode)
    {
        if (_detailFilm is null || _detailFilm.Id != film.Id)
            return false;
        if (!film.Series)
            return season == 0 && episode == 0;
        return _selectedSeason == season && _selectedEpisode == episode;
    }

    private static RadioButton CreateFilterChip(string text, Style style, bool isChecked, string groupName)
    {
        var chip = new RadioButton
        {
            Content = text,
            GroupName = groupName,
            Style = style,
            Height = 32,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = 13,
            Margin = new Thickness(0, 0, 7, 7),
            IsChecked = isChecked,
        };
        AutomationProperties.SetName(chip, text);
        return chip;
    }

    private void BuildOnlineFilterControls()
    {
        _sourceFilter = null;
        SourceFilterPanel.Children.Clear();
        var providers = _onlineOptions.Select(o => o.Source?.Provider).OfType<string>().Distinct().ToArray();
        SourceFilterSection.Visibility = providers.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (providers.Length > 1)
        {
            var style = (Style)FindResource("ChoiceChipStyle");
            foreach (var provider in providers.Cast<string?>().Prepend(null))
            {
                var chip = CreateFilterChip(provider ?? "Все источники", style, provider is null, "VideoSourceFilter");
                chip.Checked += (_, _) =>
                {
                    if (_suppressOnlineFilters) return;
                    _sourceFilter = provider;
                    BuildVoiceAndQualityFilters();
                };
                SourceFilterPanel.Children.Add(chip);
            }
        }
        BuildVoiceAndQualityFilters();
    }

    private IEnumerable<StreamOption> SelectedSourceOptions() =>
        _onlineOptions.Where(o => _sourceFilter is null || o.Source?.Provider == _sourceFilter);

    private void BuildVoiceAndQualityFilters()
    {
        var options = SelectedSourceOptions().ToArray();
        _voiceFilter = null;
        _qualityFilter = null;
        VoiceFilterPanel.Children.Clear();
        QualityFilterPanel.Children.Clear();

        var style = (Style)FindResource("ChoiceChipStyle");
        var nonEmptyStudios = options
            .Select(o => (o.Studio ?? string.Empty).Trim())
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var hasBlankStudio = options.Any(o => string.IsNullOrWhiteSpace(o.Studio));
        var showVoice = nonEmptyStudios.Count > 1 || (nonEmptyStudios.Count >= 1 && hasBlankStudio);

        VoiceFilterSection.Visibility = showVoice ? Visibility.Visible : Visibility.Collapsed;
        _suppressOnlineFilters = true;
        try
        {
            if (showVoice)
            {
                var allVoice = CreateFilterChip("Все озвучки", style, true, "VoiceFilter");
                allVoice.Checked += (_, _) =>
                {
                    if (_suppressOnlineFilters) return;
                    _voiceFilter = null;
                    ApplyOnlineFilters();
                };
                VoiceFilterPanel.Children.Add(allVoice);

                var keys = new List<string>(nonEmptyStudios);
                if (hasBlankStudio)
                    keys.Add(BlankStudioKey);
                foreach (var key in keys)
                {
                    var value = key;
                    var chip = CreateFilterChip(value, style, false, "VoiceFilter");
                    chip.Checked += (_, _) =>
                    {
                        if (_suppressOnlineFilters) return;
                        _voiceFilter = value;
                        ApplyOnlineFilters();
                    };
                    VoiceFilterPanel.Children.Add(chip);
                }
            }

            var heights = options
                .Select(UiText.QualityHeight)
                .Where(h => h.HasValue)
                .Select(h => QualityTier(h!.Value))
                .Distinct()
                .OrderByDescending(h => h)
                .ToList();
            var showQuality = heights.Count > 1;
            QualityFilterSection.Visibility = showQuality ? Visibility.Visible : Visibility.Collapsed;
            if (showQuality)
            {
                var allQuality = CreateFilterChip("Любое качество", style, true, "QualityFilter");
                allQuality.Checked += (_, _) =>
                {
                    if (_suppressOnlineFilters) return;
                    _qualityFilter = null;
                    ApplyOnlineFilters();
                };
                QualityFilterPanel.Children.Add(allQuality);

                foreach (var height in heights)
                {
                    var key = $"≈{height}p";
                    var chip = CreateFilterChip(key, style, false, "QualityFilter");
                    chip.Checked += (_, _) =>
                    {
                        if (_suppressOnlineFilters) return;
                        _qualityFilter = key;
                        ApplyOnlineFilters();
                    };
                    QualityFilterPanel.Children.Add(chip);
                }
            }
        }
        finally
        {
            _suppressOnlineFilters = false;
        }

        ApplyOnlineFilters();
    }

    private static string OnlineStudioKey(StreamOption option)
    {
        var studio = (option.Studio ?? string.Empty).Trim();
        return studio.Length > 0 ? studio : BlankStudioKey;
    }

    private void ApplyOnlineFilters()
    {
        if (_detailFilm is null)
            return;

        IEnumerable<StreamOption> query = SelectedSourceOptions();
        if (VoiceFilterSection.Visibility == Visibility.Visible && _voiceFilter is not null)
            query = query.Where(o => string.Equals(OnlineStudioKey(o), _voiceFilter, StringComparison.OrdinalIgnoreCase));
        if (QualityFilterSection.Visibility == Visibility.Visible && _qualityFilter is not null)
            query = query.Where(o => UiText.QualityHeight(o) is int h && $"≈{QualityTier(h)}p" == _qualityFilter);

        var saved = StateStore.LastDirect;
        var list = query.OrderBy(o => o.Source?.RuntimeRank ?? 0)
            .ThenByDescending(o => saved != null && o.Preference == saved).ToList();
        _filteredOnline = list;
        UpdateQuickWatchInfo();
        _showAllOptions = false;
        RenderOnlineOptions();
    }

    internal static int QualityTier(int h) => h switch
    {
        >= 1800 => 2160, >= 1260 => 1440, >= 900 => 1080, >= 600 => 720,
        >= 420 => 480, >= 300 => 360, >= 200 => 240, _ => 144
    };

    private bool _showAllOptions;
    private void ToggleOptions_Click(object sender, RoutedEventArgs e)
    {
        _showAllOptions = !_showAllOptions;
        RenderOnlineOptions();
    }

    private void RenderOnlineOptions()
    {
        var list = _filteredOnline;
        var grouped = list.GroupBy(o => (OnlineStudioKey(o).ToUpperInvariant(),
            UiText.QualityHeight(o) is int h ? QualityTier(h) : 0)).Select(g => g.First()).ToList();
        bool compact = list.Count > 3 && grouped.Count < list.Count && list.Any(o => o.Source != null);
        ToggleOptions.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        ToggleOptions.Content = _showAllOptions ? "Свернуть варианты" : $"Все варианты ({list.Count})";
        OnlineOptionsScroll.ScrollToTop();
        _onlineRows.Clear();
        foreach (var option in compact && !_showAllOptions ? grouped : list)
            _onlineRows.Add(new OnlineOptionRow(option));

        OnlineOptionsList.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        OnlineNoMatchPanel.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnlineRetry_Click(object sender, RoutedEventArgs e)
    {
        if (_detailFilm is { Anime: true })
            _ = LoadOnlineAsync();
        else if (_detailFilm is { Anime: false })
            _ = LoadCinemaOnlineOptionsAsync();
    }

    private void ResetOnlineFilters_Click(object sender, RoutedEventArgs e)
    {
        if (_onlineOptions.Count > 0)
            BuildOnlineFilterControls();
    }

    private bool IsCurrentOnlineRow(OnlineOptionRow? row)
    {
        if (row is null || !_onlineRows.Contains(row))
            return false;
        return _onlineOptions.Any(option => ReferenceEquals(option, row.Option));
    }

    private async void OnlineOption_Click(object sender, RoutedEventArgs e)
    {
        if (_detailFilm is not { } film || _isClosing || _detailClosing || _currentSourceTab != "online")
            return;
        if (sender is FrameworkElement element && element.DataContext is OnlineOptionRow row && IsCurrentOnlineRow(row))
            await PlayOnlineAsync(film, row.Option);
    }

    private async Task<StreamOption?> ReadyForPlaybackAsync(Film film, int season, int episode,
        StreamOption option, CancellationToken ct)
    {
        int play = ++_onlinePlayRevision, tab = _sourceTabVersion, revision = _selectionRevision, detail = _detailOpenVersion;
        bool Current() => play == _onlinePlayRevision && tab == _sourceTabVersion && revision == _selectionRevision
            && detail == _detailOpenVersion && !_detailClosing && !_isClosing && !ct.IsCancellationRequested
            && _currentSourceTab == "online" && IsCurrentSelection(film, season, episode)
            && _filteredOnline.Any(o => ReferenceEquals(o, option));
        try
        {
            var ready = await DirectStreams.Default.RefreshAsync(option, ct);
            return Current() ? ready : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (CinemaPlayback.PageUnavailableException ex)
        {
            if (Current()) ShowToast(ex.Message, ToastKind.Error, 5000);
            return null;
        }
    }

    private async Task PlayOnlineAsync(Film film, StreamOption option)
    {
        if (_detailFilm is null || _detailFilm.Id != film.Id || _isClosing || _detailClosing)
            return;

        var seasonBefore = film.Series ? _selectedSeason : 0;
        var episodeBefore = film.Series ? _selectedEpisode : 0;
        if (!ApplyManualSelection())
        {
            FocusManualSelectionInput();
            return;
        }

        var season = film.Series ? _selectedSeason : 0;
        var episode = film.Series ? _selectedEpisode : 0;
        // Нажатый вариант относился к прежней серии — после смены номера список уже перезагружается.
        if (film.Series && (season != seasonBefore || episode != episodeBefore))
            return;
        if (!IsCurrentSelection(film, season, episode))
            return;
        if (_currentSourceTab != "online"
            || !_onlineOptions.Any(o => ReferenceEquals(o, option))
            || !_onlineRows.Any(row => ReferenceEquals(row.Option, option)))
            return;

        var source = await ReadyForPlaybackAsync(film, season, episode, option, _lifetimeCts.Token);
        if (source is null) return;
        if (string.IsNullOrWhiteSpace(source.Label)) source = source with { Label = "Онлайн" };
        if (PlaybackHost.IsActive(this))
            PlaybackHost.Stop(this);
        await PlayMediaAsync(film, season, episode, PlaybackTitle(film, season, episode), source, StartMsFor(film, season, episode));
    }

    // =====================================================================
    // Торренты: поиск по явному действию, запуск сразу по выбору раздачи
    // =====================================================================

    private void SetTorrentState(TorrentUiState state)
    {
        TorrentLoadingPanel.Visibility = state == TorrentUiState.Loading ? Visibility.Visible : Visibility.Collapsed;
        TorrentCancelledPanel.Visibility = state == TorrentUiState.Cancelled ? Visibility.Visible : Visibility.Collapsed;
        TorrentErrorPanel.Visibility = state == TorrentUiState.Error ? Visibility.Visible : Visibility.Collapsed;
        TorrentEmptyPanel.Visibility = state == TorrentUiState.Empty ? Visibility.Visible : Visibility.Collapsed;
        TorrentResultsPanel.Visibility = state == TorrentUiState.Results ? Visibility.Visible : Visibility.Collapsed;
        TorrentOpeningPanel.Visibility = state == TorrentUiState.Opening ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CancelTorrentSearch()
    {
        _torrentSearchGeneration++;
        var cts = _torrentSearchCts;
        _torrentSearchCts = null;
        try { cts?.Cancel(); } catch { }
    }

    private void CancelTorrentOpen()
    {
        _torrentOpenGeneration++;
        var cts = _torrentOpenCts;
        _torrentOpenCts = null;
        try { cts?.Cancel(); } catch { }
    }

    private void ClearTorrentResults()
    {
        _torrentResults.Clear();
        _torrentRows.Clear();
        TorrentCountText.Text = string.Empty;
        TorrentFilteredEmptyPanel.Visibility = Visibility.Collapsed;
        TorrentListScroll.Visibility = Visibility.Visible;
    }

    private void ApplyTorrentFilter()
    {
        var visible = new List<TorrentRowVm>(_torrentResults.Count);
        foreach (var row in _torrentResults)
        {
            if (_hideZeroSeeders && row.Choice.Seeds == 0)
                continue;
            visible.Add(row);
        }

        _torrentRows.Clear();
        foreach (var row in visible)
            _torrentRows.Add(row);

        var total = _torrentResults.Count;
        TorrentCountText.Text = visible.Count == total
            ? $"Найдено: {total}"
            : $"Показано: {visible.Count} из {total}";
        TorrentListScroll.Visibility = visible.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        TorrentFilteredEmptyPanel.Visibility = total > 0 && visible.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void HideZeroSeeders_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressTorrentFilter || !_uiReady)
            return;
        CommitHideZeroSeeders(HideZeroSeedersCheckBox.IsChecked == true);
    }

    private void ShowAllTorrents_Click(object sender, RoutedEventArgs e)
    {
        if (HideZeroSeedersCheckBox.IsChecked != true)
            return;
        HideZeroSeedersCheckBox.IsChecked = false;
    }

    private void StopTorrentsView()
    {
        CancelTorrentSearch();
        CancelTorrentOpen();
        _torrentsEngaged = false;
        ClearTorrentResults();
        SetTorrentState(TorrentUiState.Idle);
    }

    private void CancelDetailOperations()
    {
        CancelDetailPrefetch();
        CancelResolve();
        StopTorrentsView();
        CancelEpisodePickerLoads();
    }

    private async void TorrentSearch_Click(object sender, RoutedEventArgs e) => await SearchTorrentsAsync();

    private async Task SearchTorrentsAsync()
    {
        if (_detailFilm is not { } film || _isClosing)
            return;

        var seasonBefore = film.Series ? _selectedSeason : 0;
        var episodeBefore = film.Series ? _selectedEpisode : 0;
        if (!ApplyManualSelection())
        {
            FocusManualSelectionInput();
            return;
        }

        var season = film.Series ? _selectedSeason : 0;
        var episode = film.Series ? _selectedEpisode : 0;
        if (film.Series && (season != seasonBefore || episode != episodeBefore)
            && _torrentsEngaged && _currentSourceTab == "torrents")
        {
            return;
        }

        _torrentsEngaged = true;
        await RunTorrentSearchAsync(film, season, episode, focusLoading: true);
    }

    private async Task RunTorrentSearchAsync(Film film, int season, int episode, bool focusLoading)
    {
        if (_detailFilm is null || _isClosing)
            return;

        CancelTorrentSearch();
        var generation = _torrentSearchGeneration;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _torrentSearchCts = cts;

        ClearTorrentResults();
        SetTorrentState(TorrentUiState.Loading);
        if (focusLoading)
            FocusLater(CancelTorrentSearchButton);

        try
        {
            var choices = await TorrentService.SearchAsync(film, season, episode, cts.Token);
            if (_isClosing || cts.IsCancellationRequested || generation != _torrentSearchGeneration)
                return;
            if (!IsCurrentSelection(film, season, episode) || !_torrentsEngaged || _currentSourceTab != "torrents")
                return;

            _torrentResults.Clear();
            if (choices is not null)
            {
                foreach (var choice in choices)
                {
                    if (choice is not null)
                        _torrentResults.Add(new TorrentRowVm(choice));
                }
            }

            if (_torrentResults.Count > 0)
            {
                ApplyTorrentFilter();
                SetTorrentState(TorrentUiState.Results);
                _ = Dispatcher.BeginInvoke(new Action(FocusFirstTorrentButton), DispatcherPriority.Loaded);
            }
            else
            {
                _torrentRows.Clear();
                TorrentCountText.Text = string.Empty;
                TorrentFilteredEmptyPanel.Visibility = Visibility.Collapsed;
                TorrentListScroll.Visibility = Visibility.Visible;
                SetTorrentState(TorrentUiState.Empty);
                FocusLater(TorrentEmptyRetryButton);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Поиск отменён пользователем, сменой серии или закрытием карточки.
        }
        catch (Exception)
        {
            if (!_isClosing && generation == _torrentSearchGeneration && IsCurrentSelection(film, season, episode)
                && _torrentsEngaged && _currentSourceTab == "torrents")
            {
                ClearTorrentResults();
                SetTorrentState(TorrentUiState.Error);
                FocusLater(TorrentRetryButton);
            }
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(_torrentSearchCts, cts))
                _torrentSearchCts = null;
        }
    }

    private void CancelTorrentSearch_Click(object sender, RoutedEventArgs e)
    {
        CancelTorrentSearch();
        if (_detailFilm is null || _currentSourceTab != "torrents")
            return;
        _torrentsEngaged = false;
        ClearTorrentResults();
        SetTorrentState(TorrentUiState.Cancelled);
        FocusLater(TorrentCancelledRetryButton);
    }

    private void CancelTorrentOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_detailFilm is null)
            return;
        CancelTorrentOpen();
        RestoreTorrentPanelAfterOpen();
    }

    private void RestoreTorrentPanelAfterOpen()
    {
        if (_detailFilm is not { } film || _isClosing)
            return;
        if (!_torrentsEngaged || _currentSourceTab != "torrents")
            return;
        if (_torrentRows.Count > 0)
        {
            SetTorrentState(TorrentUiState.Results);
            _ = Dispatcher.BeginInvoke(new Action(FocusFirstTorrentButton), DispatcherPriority.Loaded);
        }
        else
        {
            _ = RunTorrentSearchAsync(film, film.Series ? _selectedSeason : 0, film.Series ? _selectedEpisode : 0, focusLoading: true);
        }
    }

    private async void TorrentChoice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not TorrentRowVm row)
            return;
        if (_detailFilm is not { } film || _isClosing)
            return;

        var seasonBefore = _selectedSeason;
        var episodeBefore = _selectedEpisode;
        if (!ApplyManualSelection())
        {
            FocusManualSelectionInput();
            return;
        }
        // Если выбор сезона/серии изменился, список раздач уже обновляется и устарел.
        if (seasonBefore != _selectedSeason || episodeBefore != _selectedEpisode)
            return;

        await OpenTorrentChoiceAsync(row.Choice);
    }

    private void TorrentDownload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not TorrentRowVm row)
            return;
        if (_detailFilm is not { } film || _isClosing || _detailClosing)
            return;
        if (_currentSourceTab != "torrents" || !_torrentsEngaged || !_torrentResults.Contains(row))
            return;

        var seasonBefore = _selectedSeason;
        var episodeBefore = _selectedEpisode;
        if (!ApplyManualSelection())
        {
            FocusManualSelectionInput();
            return;
        }
        if (seasonBefore != _selectedSeason || episodeBefore != _selectedEpisode)
            return;
        var season = film.Series ? _selectedSeason : 0;
        var episode = film.Series ? _selectedEpisode : 0;
        if (!IsCurrentSelection(film, season, episode))
            return;
        if (!_torrentResults.Contains(row))
            return;

        _downloadManager.StartTorrent(film, season, episode, row.Choice);
    }

    private async Task OpenTorrentChoiceAsync(TorrentChoice choice)
    {
        if (_detailFilm is not { } film || _isClosing)
            return;

        CancelTorrentSearch();
        CancelTorrentOpen();
        var generation = _torrentOpenGeneration;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _torrentOpenCts = cts;

        var season = film.Series ? _selectedSeason : 0;
        var episode = film.Series ? _selectedEpisode : 0;

        SetTorrentState(TorrentUiState.Opening);
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (CancelTorrentOpenButton.IsLoaded)
                CancelTorrentOpenButton.Focus();
        }), DispatcherPriority.Input);

        TorrentSession? session = null;
        try
        {
            session = await TorrentService.OpenAsync(film, season, episode, choice,
                (files, token) => ChooseTorrentVideoAsync(film, season, episode, generation, cts, files, token),
                cts.Token);
            if (_isClosing || cts.IsCancellationRequested || generation != _torrentOpenGeneration)
                return;
            if (!IsCurrentSelection(film, season, episode))
                return;
            if (session is null || string.IsNullOrWhiteSpace(session.Url))
                throw new InvalidOperationException("Движок не вернул адрес потока.");

            var label = string.IsNullOrWhiteSpace(choice.Label) ? "Торрент" : $"Торрент · {Shorten(choice.Label.Trim(), 80)}";
            var source = new StreamOption(label, session.Url, choice.Height, choice.Studio ?? string.Empty);
            if (PlaybackHost.IsActive(this))
                PlaybackHost.Stop(this);
            await PlayMediaAsync(film, season, episode, PlaybackTitle(film, season, episode), source, StartMsFor(film, season, episode));
        }
        catch (OperationCanceledException)
        {
            // Отмена открытия или выбора видео: без ошибки возвращаемся к раздачам.
        }
        catch (Exception ex)
        {
            if (!_isClosing && generation == _torrentOpenGeneration && IsCurrentSelection(film, season, episode))
                ShowToast("Не удалось запустить торрент. " + ShortError(ex.Message), ToastKind.Error, 5200);
        }
        finally
        {
            if (ReferenceEquals(_torrentOpenCts, cts))
                _torrentOpenCts = null;
            cts.Dispose();

            // Сессия живёт ровно столько, сколько открыт плеер.
            if (session is not null)
            {
                try { await session.DisposeAsync(); } catch { }
            }

            if (!_isClosing && generation == _torrentOpenGeneration && IsCurrentSelection(film, season, episode) && _currentSourceTab == "torrents")
                RestoreTorrentPanelAfterOpen();
        }
    }

    private async Task<int?> ChooseTorrentVideoAsync(Film film, int season, int episode, int generation,
        CancellationTokenSource openCts, IReadOnlyList<TorrentVideoChoice> files, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || openCts.IsCancellationRequested)
            return null;
        try
        {
            return await Dispatcher.InvokeAsync(() =>
            {
                if (files is not { Count: > 0 } ||
                    !IsTorrentVideoChoiceCurrent(film, season, episode, generation, openCts, ct))
                    return (int?)null;

                var episodeLabel = film.Series ? $"Сезон {season} · серия {episode}" : "Фильм";
                var dialog = new TorrentVideoDialog(UiText.Title(film), episodeLabel, files, ct)
                {
                    Owner = this,
                };
                dialog.ShowDialog();
                if (dialog.SelectedIndex is not int index ||
                    !IsTorrentVideoChoiceCurrent(film, season, episode, generation, openCts, ct))
                    return (int?)null;
                return (int?)index;
            });
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (InvalidOperationException) when (_isClosing || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return null;
        }
    }

    private bool IsTorrentVideoChoiceCurrent(Film film, int season, int episode, int generation,
        CancellationTokenSource openCts, CancellationToken ct)
    {
        return !_isClosing && !ct.IsCancellationRequested && !openCts.IsCancellationRequested &&
            generation == _torrentOpenGeneration && ReferenceEquals(_torrentOpenCts, openCts) &&
            IsCurrentSelection(film, season, episode) && _currentSourceTab == "torrents";
    }

    // =====================================================================
    // Запуск плеера и прогресс
    // =====================================================================

    private bool IsAnimeWatchCurrent(AnimeWatchRequest request)
    {
        return !_isClosing
            && !_detailClosing
            && _detailOpenVersion == request.DetailOpenVersion
            && ReferenceEquals(_detailFilm, request.Film)
            && _currentSourceTab == "online"
            && _sourceTabVersion == request.SourceTabVersion
            && _resolveGeneration == request.ResolveVersion
            && string.Equals(_selectedProvider, request.Provider, StringComparison.Ordinal)
            && _selectionRevision == request.SelectionRevision
            && IsCurrentSelection(request.Film, request.Season, request.Episode);
    }

    private async void DetailWatch_Click(object sender, RoutedEventArgs e)
    {
        if (_detailFilm is not { } film || _isClosing)
            return;
        if (_currentSourceTab == "torrents")
            return;

        if (!ApplyManualSelection())
        {
            FocusManualSelectionInput();
            DetailEpisodeSection.BringIntoView();
            return;
        }

        if (film.Anime)
        {
            if (_currentSourceTab != "online")
                return;
            var request = new AnimeWatchRequest(
                film,
                _detailOpenVersion,
                _sourceTabVersion,
                _resolveGeneration,
                _selectedProvider,
                film.Series ? _selectedSeason : 0,
                film.Series ? _selectedEpisode : 0,
                _selectionRevision);
            if (_animeWatchPending == request)
                return;
            var generation = ++_animeWatchGeneration;
            _animeWatchPending = request;
            try
            {
                await EnsureOnlineLoadedAsync();
                if (generation != _animeWatchGeneration || !IsAnimeWatchCurrent(request))
                    return;

                var option = _filteredOnline.FirstOrDefault();
                if (option is null)
                {
                    if (_onlineOptions.Count > 0)
                        ShowToast("С выбранными озвучкой и качеством вариантов нет. Сбросьте фильтры.", ToastKind.Info, 4000);
                    else if (OnlineErrorPanel.Visibility == Visibility.Visible)
                        ShowToast("Не удалось загрузить онлайн-варианты. Нажмите «Повторить».", ToastKind.Error, 4200);
                    else if (OnlineEmptyPanel.Visibility == Visibility.Visible)
                        ShowToast("У выбранного провайдера нет вариантов. Попробуйте другого провайдера или раздачу.", ToastKind.Info, 4400);
                    return;
                }

                await PlayOnlineAsync(film, option);
            }
            finally
            {
                if (generation == _animeWatchGeneration)
                    _animeWatchPending = null;
            }
            return;
        }

        var season = film.Series ? _selectedSeason : 0;
        var episode = film.Series ? _selectedEpisode : 0;
        await PlayCinemaOnlineAsync(film, season, episode, StartMsFor(film, season, episode));
    }

    private void DetailFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (_detailFilm is not null)
            ToggleFavorite(_detailFilm);
    }

    private void DownloadsButton_Click(object sender, RoutedEventArgs e) => _downloadManager.Show();

    private void OnlineDownload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not OnlineOptionRow row)
            return;
        if (_detailFilm is not { } film || _isClosing || _detailClosing || _currentSourceTab != "online")
            return;

        var seasonBefore = _selectedSeason;
        var episodeBefore = _selectedEpisode;
        if (!ApplyManualSelection())
        {
            FocusManualSelectionInput();
            return;
        }
        if (seasonBefore != _selectedSeason || episodeBefore != _selectedEpisode)
            return;
        var season = film.Series ? _selectedSeason : 0;
        var episode = film.Series ? _selectedEpisode : 0;
        if (!IsCurrentSelection(film, season, episode))
            return;
        if (!IsCurrentOnlineRow(row))
            return;

        _downloadManager.StartOnline(film, season, episode, row.Option);
    }

    private void DetailClose_Click(object sender, RoutedEventArgs e) => CloseDetail();

    private static ProgressEntry? ResumableProgress(Film film, ProgressEntry? entry, int season, int episode)
    {
        if (entry is null || entry.DurationMs <= 0 || entry.PositionMs < StateStore.ResumeThresholdMs)
            return null;
        if (film.Series && (entry.Season != season || entry.Episode != episode))
            return null;
        return entry;
    }

    private static ProgressEntry? SavedProgressFor(Film film, int season, int episode) =>
        ResumableProgress(film, StateStore.GetProgress(film.Id, season, episode), season, episode);

    private long StartMsFor(Film film, int season, int episode)
    {
        var entry = SavedProgressFor(film, season, episode);
        if (entry is null)
            return 0;
        var maxStart = Math.Max(0d, entry.DurationMs - 1000d);
        return (long)Math.Round(Math.Clamp(entry.PositionMs, 0d, maxStart));
    }

    private static string PlaybackTitle(Film film, int season, int episode)
    {
        var title = UiText.Title(film);
        if (!film.Series)
            return title;
        return season > 1 ? $"{title} — сезон {season}, серия {episode}" : $"{title} — серия {episode}";
    }

    private async Task PlayMediaAsync(Film? film, int season, int episode, string title, StreamOption source, long startMs)
    {
        if (_isClosing)
            return;

        var returnFocus = Keyboard.FocusedElement;
        var trackProgress = film is not null;
        try
        {
            Action<long, long> callback = film is null
                ? (_, _) => { }
                : (positionMs, durationMs) => OnPlaybackProgress(film, season, episode, positionMs, durationMs);

            await PlaybackHost.PlayAsync(this, title, source, startMs, callback, _lifetimeCts.Token);
        }
        catch (Exception ex)
        {
            if (!_isClosing)
                ShowToast("Не удалось открыть плеер. " + ShortError(ex.Message), ToastKind.Error, 5200);
        }
        finally
        {
            if (!_isClosing)
            {
                if (trackProgress)
                {
                    PersistState(showError: true);
                    RefreshAfterPlayback();
                }
                FocusLater(returnFocus);
            }
        }
    }

    private void OnPlaybackProgress(Film film, int season, int episode, long positionMs, long durationMs)
    {
        if (film is null)
            return;

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(
                new Action(() => OnPlaybackProgress(film, season, episode, positionMs, durationMs)),
                DispatcherPriority.Background);
            return;
        }

        if (durationMs <= 0)
            return;

        StateStore.UpdateProgress(film, season, episode, positionMs, durationMs);
        if (_isClosing)
            return;
        ScheduleSave();
    }

    private void ScheduleSave()
    {
        if (_isClosing)
            return;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void RefreshAfterPlayback()
    {
        if (_currentSourceTab == "online" && _filteredOnline.Count > 1 && StateStore.LastDirect is { } saved)
        {
            _filteredOnline = _filteredOnline.OrderBy(o => o.Source?.RuntimeRank ?? 0)
                .ThenByDescending(o => o.Preference == saved).ToArray();
        }
        UpdateContinueShelf();
        RefreshCardStates();
        RefreshBrowseAfterPlayback();
    }

    // =====================================================================
    // Сохранение, уведомления, фокус, вспомогательные методы
    // =====================================================================

    private void PersistState(bool showError)
    {
        if (StateStore.SaveNow(out var error))
            return;

        if (showError && !_isClosing)
            ShowToast("Не удалось сохранить данные: " + ShortError(error), ToastKind.Error, 5600);
    }

    private void ShowToast(string message, ToastKind kind = ToastKind.Info, double durationMs = 3600)
    {
        if (!_uiReady || _isClosing || string.IsNullOrWhiteSpace(message))
            return;

        _toastTimer.Stop();
        ToastText.Text = message;
        ToastDot.Fill = kind switch
        {
            ToastKind.Success => SuccessDotBrush,
            ToastKind.Error => DangerDotBrush,
            _ => (Brush)FindResource("AccentBrush"),
        };

        ToastHost.Visibility = Visibility.Visible;
        ToastHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        });
        _toastTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1500, durationMs));
        _toastTimer.Start();
    }

    private void HideToast()
    {
        if (ToastHost.Visibility != Visibility.Visible)
            return;

        var fade = new DoubleAnimation(ToastHost.Opacity, 0, TimeSpan.FromMilliseconds(160));
        fade.Completed += (_, _) =>
        {
            if (_toastTimer.IsEnabled)
                return;
            ToastHost.BeginAnimation(OpacityProperty, null);
            ToastHost.Opacity = 0;
            ToastHost.Visibility = Visibility.Collapsed;
        };
        ToastHost.BeginAnimation(OpacityProperty, fade);
    }

    private void FocusLater(IInputElement? element)
    {
        if (element is null)
            return;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_isClosing)
                return;
            if (element is not FrameworkElement fe || !fe.IsLoaded || !fe.IsVisible || !fe.IsEnabled)
                return;
            Keyboard.Focus(fe);
        }), DispatcherPriority.Input);
    }

    private static string Shorten(string text, int maxLength)
    {
        if (text.Length <= maxLength)
            return text;
        return text[..Math.Max(0, maxLength - 1)].TrimEnd() + "…";
    }

    private static string ShortError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return "неизвестная ошибка.";
        var singleLine = string.Join(" ", message.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (singleLine.Length == 0)
            return "неизвестная ошибка.";
        return singleLine.Length > 140 ? singleLine[..139].TrimEnd() + "…" : singleLine;
    }

    private static T? FindVisualChild<T>(DependencyObject? parent, string? name = null) where T : FrameworkElement
    {
        if (parent is null)
            return null;
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match && (name is null || match.Name == name))
                return match;
            var nested = FindVisualChild<T>(child, name);
            if (nested is not null)
                return nested;
        }
        return null;
    }

    private static Button? FindFirstPosterButton(ItemsControl grid)
    {
        if (grid.Items.Count == 0)
            return null;
        if (grid.ItemContainerGenerator.ContainerFromIndex(0) is not DependencyObject container)
        {
            grid.UpdateLayout();
            container = grid.ItemContainerGenerator.ContainerFromIndex(0);
        }
        if (container is null)
            return null;
        return FindVisualChild<Button>(container, "CardButton") ?? FindVisualChild<Button>(container);
    }

    private void FocusFirstTorrentButton()
    {
        if (TorrentResultsPanel.Visibility != Visibility.Visible)
            return;
        if (TorrentList.Items.Count == 0 || TorrentListScroll.Visibility != Visibility.Visible)
        {
            if (HideZeroSeedersCheckBox.IsLoaded)
                HideZeroSeedersCheckBox.Focus();
            return;
        }

        if (TorrentList.ItemContainerGenerator.ContainerFromIndex(0) is not DependencyObject container)
        {
            TorrentList.UpdateLayout();
            container = TorrentList.ItemContainerGenerator.ContainerFromIndex(0);
        }

        var button = container is null ? null : FindVisualChild<Button>(container);
        if (button is not null && button.IsLoaded)
            button.Focus();
        else if (TorrentList.IsLoaded)
            TorrentList.Focus();
    }

    // =====================================================================
    // Клавиатура
    // =====================================================================

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (PlaybackHost.IsActive(this))
            return;
        if (!_uiReady)
            return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key is Key.Escape or Key.BrowserBack)
        {
            if (DetailOverlay.Visibility == Visibility.Visible)
            {
                if (TryHandleDetailBackKey())
                {
                    e.Handled = true;
                    return;
                }
                CloseDetail();
                e.Handled = true;
                return;
            }

            if (SearchBox.IsKeyboardFocusWithin)
            {
                if (SearchBox.Text.Length > 0)
                {
                    e.Handled = true;
                    await ClearSearchAsync(refocusSearch: true);
                }
                else
                {
                    e.Handled = true;
                    NavHome.Focus();
                }
                return;
            }
        }

        if (DetailOverlay.Visibility == Visibility.Visible)
            return;

        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && (key == Key.K || key == Key.F))
        {
            FocusSearch();
            e.Handled = true;
            return;
        }

        if (key == Key.F5)
        {
            e.Handled = true;
            await RefreshCurrentAsync();
            return;
        }

        if (key == Key.Left && (Keyboard.Modifiers & ModifierKeys.Alt) != 0)
        {
            e.Handled = true;
            if (_currentSection == "search")
                await ClearSearchAsync(refocusSearch: false);
            else if (_currentSection != "home")
                await LoadCatalogAsync("home", string.Empty);
            return;
        }

        if (key == Key.Home && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            e.Handled = true;
            await LoadCatalogAsync("home", string.Empty);
        }
    }

    private void Window_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (!_uiReady || _isClosing || e.Text != "/")
            return;
        if (DetailOverlay.Visibility == Visibility.Visible)
            return;
        if (Keyboard.FocusedElement is TextBox)
            return;

        FocusSearch();
        e.Handled = true;
    }
}
