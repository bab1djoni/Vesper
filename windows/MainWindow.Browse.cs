using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Vesper;

public partial class MainWindow
{
    private enum BrowseEmptyAction { Retry, ClearSearch, ResetFilters }

    private sealed class BrowseState
    {
        public BrowseState(string section)
        {
            Section = section;
        }

        public string Section { get; }
        public string Query = string.Empty;
        public CatalogFilter Filter = new();
        public CatalogPager Pager = new();
        public bool CompletedFirstLoad;
        public int LoadGeneration;
        public int FilterRevision;
        public int RenderRevision;
        public double ScrollOffset;
        public string? FocusFilmId;
        public bool FocusInGrid;
        public string? HeroFilmId;
    }

    private readonly Dictionary<string, BrowseState> _browseStates = new(StringComparer.Ordinal);
    private BrowseState? _currentBrowse;
    private CancellationTokenSource? _browseLoadCts;
    private BrowseState? _browseLoadOwner;
    private bool _browseChromeInHome;
    private double _posterRefreshOffset = double.NaN;
    private bool _suppressBrowseBringIntoView;
    private bool _suppressBrowseToolbar;
    private int _detailOpenVersion;
    private bool _browseViewRestoring;
    private int _browseRestoreVersion;
    private BrowseEmptyAction _browseEmptyAction = BrowseEmptyAction.Retry;

    private static bool IsBrowseSection(string section) =>
        section is "home" or "movies" or "series" or "anime-movies" or "anime-series" or "search";

    private static bool IsSearchReturnSection(string section) =>
        section is "home" or "history" or "favorites" or "settings" or "movies" or "series" or "anime-movies" or "anime-series";

    private bool IsCurrentBrowse(BrowseState? state) =>
        state is not null && ReferenceEquals(_currentBrowse, state) && !_isClosing
        && string.Equals(_currentSection, state.Section, StringComparison.Ordinal)
        && (state.Section == "home"
            ? HomeView.Visibility == Visibility.Visible || LoadingPanel.Visibility == Visibility.Visible
            : SectionView.Visibility == Visibility.Visible);

    // =====================================================================
    // Главная
    // =====================================================================

    private void PlaceBrowseChrome(bool home)
    {
        if (_browseChromeInHome == home)
            return;

        if (home)
        {
            SectionToolbarHost.Children.Remove(BrowseToolbar);
            SectionEmptyHost.Children.Remove(BrowseEmptyPanel);
            SectionFooterHost.Children.Remove(BrowseFooter);
            HomeToolbarHost.Children.Add(BrowseToolbar);
            HomeEmptyHost.Children.Add(BrowseEmptyPanel);
            HomeFooterHost.Children.Add(BrowseFooter);
        }
        else
        {
            HomeToolbarHost.Children.Remove(BrowseToolbar);
            HomeEmptyHost.Children.Remove(BrowseEmptyPanel);
            HomeFooterHost.Children.Remove(BrowseFooter);
            SectionToolbarHost.Children.Add(BrowseToolbar);
            SectionEmptyHost.Children.Add(BrowseEmptyPanel);
            SectionFooterHost.Children.Add(BrowseFooter);
        }
        _browseChromeInHome = home;
    }

    private void EnsureHomeHero(BrowseState state, IReadOnlyList<Film> display)
    {
        if (display.Count == 0)
            return;

        ShowSlides(state, display);
    }

    private void ShowHomeContent(BrowseState state, IReadOnlyList<Film> display)
    {
        var wasHidden = HomeView.Visibility != Visibility.Visible;
        if (wasHidden)
        {
            HideContentOverlays();
            SectionView.Visibility = Visibility.Collapsed;
            HomeView.Visibility = Visibility.Visible;
            BrowseToolbar.Visibility = Visibility.Visible;
            Motion.RevealWithShift(HomeView, Motion.SectionShift, Motion.SectionMs);
            UpdateContinueShelf();
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isClosing || !IsCurrentBrowse(state))
                    return;
                UpdateResponsiveLayout();
                UpdateCardWidth();
                PosterGate.Refresh();
            }), DispatcherPriority.Loaded);
        }

        HeroCard.Visibility = display.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EnsureHomeHero(state, display);
        PosterGate.ScheduleRefresh();
    }

    // =====================================================================
    // Навигация по каталогу, пагинация и фильтры
    // =====================================================================

    private async Task LoadCatalogAsync(string section, string query)
    {
        if (_isClosing)
            return;

        query ??= string.Empty;
        if (section == "search")
        {
            if (_currentSection != "search" && IsSearchReturnSection(_currentSection))
                _searchOrigin = _currentSection;
        }
        else if (section != "favorites" && section != "history" && !IsBrowseSection(section))
        {
            section = "home";
            query = string.Empty;
        }

        if (section == "history") { ShowHistory(); return; }
        if (section == "favorites")
        {
            ShowFavoritesSection();
            return;
        }

        var toolbarHadFocus = BrowseToolbar.IsKeyboardFocusWithin;
        CaptureCurrentBrowsePosition();
        var previousSection = _currentSection;
        var state = GetOrCreateBrowseState(section, query);
        var restoreOffset = state.ScrollOffset;
        CancelBrowseLoad();
        _currentBrowse = state;
        _currentSection = section;
        _currentQuery = state.Query;
        SetNavChecked(section);
        var isHome = section == "home";
        var sectionChanged = !string.Equals(previousSection, section, StringComparison.Ordinal);
        PlaceBrowseChrome(isHome);

        var initialHomeLoad = isHome && state.Pager.PagesLoaded == 0 && !state.CompletedFirstLoad;
        var restoreVersion = BeginBrowseViewRestore();
        try
        {
            if (initialHomeLoad)
            {
                if (_continueItems.Count == 0 && HomeFavorites.Visibility != Visibility.Visible)
                    ShowLoadingState("home", string.Empty);
                else
                {
                    HideContentOverlays();
                    HomeView.Visibility = Visibility.Visible;
                    SectionView.Visibility = HeroCard.Visibility = Visibility.Collapsed;
                    BrowseToolbar.Visibility = Visibility.Visible;
                    SyncBrowseToolbar(state);
                }
            }
            else
            {
                HideContentOverlays();
                HomeView.Visibility = isHome ? Visibility.Visible : Visibility.Collapsed;
                SectionView.Visibility = isHome ? Visibility.Collapsed : Visibility.Visible;
                HideSettingsView();
                BrowseToolbar.Visibility = Visibility.Visible;
                BrowseEmptyPanel.Visibility = Visibility.Collapsed;

                _suppressGridReveal = sectionChanged;
                try
                {
                    if (!await RenderBrowseListAsync(state, preserveLivePosition: false)) return;
                }
                finally
                {
                    _suppressGridReveal = false;
                }
                UpdateBrowseFooter(state);
                SyncBrowseToolbar(state);
                if (sectionChanged)
                    Motion.RevealWithShift(isHome ? HomeView : SectionView, Motion.SectionShift, Motion.SectionMs);

                await RestoreBrowsePositionAsync(state, restoreOffset, restoreFocus: !toolbarHadFocus);
                if (!IsCurrentBrowse(state))
                    return;
                if (toolbarHadFocus)
                    FocusBrowseToolbarLater();
            }
        }
        finally
        {
            EndBrowseViewRestore(restoreVersion);
        }

        if (!IsCurrentBrowse(state))
            return;
        if (initialHomeLoad
            || (!state.CompletedFirstLoad && state.Pager.PagesLoaded == 0 && !state.Pager.HasError))
        {
            await RunBrowseLoadLoopAsync(state);
        }
        else if (state.Pager.CanAutoLoad && IsNearBrowseBottom())
        {
            await RunBrowseLoadLoopAsync(state);
        }
    }

    private int BeginBrowseViewRestore()
    {
        _browseViewRestoring = true;
        return ++_browseRestoreVersion;
    }

    private void EndBrowseViewRestore(int version)
    {
        if (version == _browseRestoreVersion)
            _browseViewRestoring = false;
    }

    private BrowseState GetOrCreateBrowseState(string section, string query)
    {
        if (!_browseStates.TryGetValue(section, out var state))
        {
            state = new BrowseState(section);
            _browseStates[section] = state;
        }

        if (section == "search")
        {
            if (!string.Equals(state.Query, query, StringComparison.Ordinal))
            {
                ResetBrowseStateData(state, keepFilter: true);
                state.Query = query;
            }
        }
        else
        {
            state.Query = string.Empty;
        }
        return state;
    }

    private static void ResetBrowseStateData(BrowseState state, bool keepFilter)
    {
        state.Pager = new CatalogPager();
        state.CompletedFirstLoad = false;
        state.ScrollOffset = 0;
        state.FocusFilmId = null;
        state.FocusInGrid = false;
        state.HeroFilmId = null;
        state.FilterRevision++;
        if (!keepFilter)
            state.Filter = new CatalogFilter();
    }

    private void CancelBrowseLoad()
    {
        var owner = _browseLoadOwner;
        _browseLoadOwner = null;
        var cts = _browseLoadCts;
        _browseLoadCts = null;
        if (owner is not null)
        {
            owner.LoadGeneration++;
            owner.Pager.IsLoading = false;
        }
        try { cts?.Cancel(); } catch { }
    }

    private void SyncBrowseToolbar(BrowseState state)
    {
        if (!IsCurrentBrowse(state) || !IsBrowseSection(state.Section))
            return;

        BrowseToolbar.Visibility = Visibility.Visible;
        var hadFocus = BrowseToolbar.IsKeyboardFocusWithin;
        _suppressBrowseToolbar = true;
        try
        {
            BrowseToolbar.Configure(state.Section, state.Filter, state.Pager.Films);
        }
        finally
        {
            _suppressBrowseToolbar = false;
        }
        if (hadFocus && !BrowseToolbar.IsKeyboardFocusWithin)
            FocusBrowseToolbarLater();
    }

    private void BrowseToolbar_Changed(CatalogFilter filter)
    {
        if (_suppressBrowseToolbar || _isClosing)
            return;
        if (_currentBrowse is not { } state || !IsCurrentBrowse(state))
            return;

        state.Filter = filter ?? new CatalogFilter();
        var revision = ++state.FilterRevision;
        var focusToolbar = BrowseToolbar.IsKeyboardFocusWithin;
        _ = ApplyToolbarFilterChangeAsync(state, revision, focusToolbar);
    }

    private async Task ApplyToolbarFilterChangeAsync(BrowseState state, int revision, bool focusToolbar)
    {
        // Даём элементу фильтра закрыть всплывающее окно до перестройки выдачи.
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Input);
        if (_isClosing || !IsCurrentBrowse(state) || state.FilterRevision != revision)
            return;

        await ReloadBrowseStateAsync(state, keepFilter: true, resetScroll: true, preserveGridFocus: false, focusToolbar: focusToolbar);
    }

    private void BrowseToolbar_SectionChanged(string section)
    {
        if (_suppressBrowseToolbar || _isClosing)
            return;
        if (section is not ("movies" or "series" or "anime-movies" or "anime-series"))
            return;
        if (string.Equals(section, _currentSection, StringComparison.Ordinal))
            return;

        _ = LoadCatalogAsync(section, string.Empty);
    }

    private async Task ReloadBrowseStateAsync(BrowseState state, bool keepFilter, bool resetScroll,
        bool preserveGridFocus, bool focusToolbar)
    {
        if (_isClosing || !IsCurrentBrowse(state))
            return;

        var isHome = state.Section == "home";
        var grid = isHome ? HomeGrid : CatalogGrid;
        var gridHadFocus = false;
        string? focusedId = null;
        if (preserveGridFocus)
        {
            gridHadFocus = grid.IsKeyboardFocusWithin;
            if (gridHadFocus)
                focusedId = FocusedCatalogFilmId();
        }

        CancelBrowseLoad();
        state.Pager = new CatalogPager();
        state.CompletedFirstLoad = false;
        if (!keepFilter)
            state.Filter = new CatalogFilter();
        if (resetScroll)
            state.ScrollOffset = 0;
        state.FocusFilmId = preserveGridFocus ? (focusedId ?? state.FocusFilmId) : null;
        state.FocusInGrid = preserveGridFocus && gridHadFocus;

        var restoreVersion = BeginBrowseViewRestore();
        try
        {
            if (isHome)
            {
                _homeItems.Clear();
                _homeFilms = new List<Film>();
            }
            else
            {
                _catalogItems.Clear();
                _catalogFilms = new List<Film>();
                SetSectionHeader(state.Section, 0);
            }
            BrowseEmptyPanel.Visibility = Visibility.Collapsed;
            if (resetScroll)
            {
                MainScroll.ScrollToTop();
                MainScroll.UpdateLayout();
            }
            UpdateBrowseFooter(state);
            SyncBrowseToolbar(state);
            if (focusToolbar && !BrowseToolbar.IsKeyboardFocusWithin)
                FocusBrowseToolbarLater();
            PosterGate.ScheduleRefresh();
        }
        finally
        {
            EndBrowseViewRestore(restoreVersion);
        }

        await RunBrowseLoadLoopAsync(state);
        if (!IsCurrentBrowse(state) || !preserveGridFocus || !gridHadFocus)
            return;

        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        if (!IsCurrentBrowse(state))
            return;
        if (!string.IsNullOrEmpty(focusedId))
        {
            var button = FindPosterButtonForFilm(focusedId, state);
            if (button is not null && FocusBrowseElement(button))
                return;
        }
        var first = FindFirstPosterButton(grid);
        if (first is not null && (Keyboard.FocusedElement is null || Keyboard.FocusedElement == this))
            FocusBrowseElement(first);
    }

    private async Task RefreshBrowseAsync()
    {
        if (_currentBrowse is not { } state || !IsCurrentBrowse(state))
            return;
        await ReloadBrowseStateAsync(state, keepFilter: true, resetScroll: true, preserveGridFocus: true, focusToolbar: false);
    }

    private async Task RetryCurrentBrowseAsync()
    {
        if (_currentBrowse is not { } state || !IsCurrentBrowse(state))
            return;
        if (state.Pager.IsLoading || state.Pager.Finished && !state.Pager.FilterFailed)
            return;

        var retryHadFocus = BrowseRetryButton.IsKeyboardFocusWithin;
        var grid = state.Section == "home" ? HomeGrid : CatalogGrid;
        if (state.Pager.FilterFailed)
        {
            if (!await RenderBrowseListAsync(state, preserveLivePosition: true)) return;
            SyncBrowseToolbar(state);
            UpdateBrowseFooter(state);
            KickBrowseFillFromViewport();
        }
        else await RunBrowseLoadLoopAsync(state);
        if (!retryHadFocus || !IsCurrentBrowse(state) || state.Pager.IsLoading)
            return;
        if (Keyboard.FocusedElement is FrameworkElement focused && focused.IsVisible)
            return;
        var first = FindFirstPosterButton(grid);
        if (first is not null)
            FocusBrowseElement(first);
        else
            FocusBrowseToolbarLater();
    }

    private async Task ResetBrowseFilterAsync()
    {
        if (_currentBrowse is not { } state || !IsCurrentBrowse(state))
            return;
        state.Filter = new CatalogFilter();
        state.FilterRevision++;
        await ReloadBrowseStateAsync(state, keepFilter: true, resetScroll: true, preserveGridFocus: false, focusToolbar: false);
        if (_isClosing || !IsCurrentBrowse(state))
            return;
        var isHome = state.Section == "home";
        var view = isHome ? (FrameworkElement)HomeView : SectionView;
        if (Keyboard.FocusedElement is FrameworkElement focused && focused.IsVisible && view.IsAncestorOf(focused))
            return;
        var first = FindFirstPosterButton(isHome ? HomeGrid : CatalogGrid);
        if (first is not null)
            FocusBrowseElement(first);
        else
            FocusBrowseToolbarLater();
    }

    private void BrowseRetry_Click(object sender, RoutedEventArgs e) => _ = RetryCurrentBrowseAsync();

    private async void BrowseEmptyAction_Click(object sender, RoutedEventArgs e)
    {
        switch (_browseEmptyAction)
        {
            case BrowseEmptyAction.ClearSearch:
                await ClearSearchAsync(refocusSearch: false);
                if (IsLoaded)
                    _ = Dispatcher.BeginInvoke(() => { if (SearchBox.IsLoaded) SearchBox.Focus(); }, DispatcherPriority.Input);
                break;
            case BrowseEmptyAction.ResetFilters:
                await ResetBrowseFilterAsync();
                break;
            default:
                await RefreshBrowseAsync();
                break;
        }
    }

    private async Task RunBrowseLoadLoopAsync(BrowseState state)
    {
        if (_isClosing || !IsCurrentBrowse(state))
            return;
        if (state.Pager.IsLoading || state.Pager.Finished)
            return;

        CancelBrowseLoad();
        var pager = state.Pager;
        var generation = ++state.LoadGeneration;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _browseLoadCts = cts;
        _browseLoadOwner = state;
        pager.BeginLoad();
        UpdateBrowseFooter(state);

        try
        {
            while (!_isClosing)
            {
                if (state.LoadGeneration != generation || !ReferenceEquals(state.Pager, pager)
                    || cts.IsCancellationRequested || !IsCurrentBrowse(state))
                    return;
                if (DetailOverlay.Visibility == Visibility.Visible)
                    return;

                var pageNumber = pager.NextPage;
                var detailVersion = _detailOpenVersion;
                CatalogPage? page;
                try
                {
                    IProgress<IReadOnlyList<Film>>? preview = null;
                    if (state.Section == "home" && pageNumber == 1 && !state.CompletedFirstLoad)
                        preview = new Progress<IReadOnlyList<Film>>(first =>
                        {
                            if (_isClosing || state.CompletedFirstLoad || state.LoadGeneration != generation
                                || !pager.IsLoading || cts.IsCancellationRequested || !IsCurrentBrowse(state)) return;
                            if (_homeItems.Count > 0 && first.Count <= _homeItems.Count) return;
                            if (!_homeItems.Select(item => item.Film.Id).SequenceEqual(first.Take(_homeItems.Count).Select(f => f.Id)))
                                _homeItems.Clear();
                            foreach (var film in first.Skip(_homeItems.Count)) _homeItems.Add(new FilmCardVm(film));
                            _homeFilms = first.ToList();
                            ShowHomeContent(state, first);
                            UpdateBrowseFooter(state);
                        });
                    page = await CatalogService.LoadPageAsync(state.Section, state.Query, pageNumber, state.Filter, cts.Token, preview);
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (_isClosing || cts.IsCancellationRequested || state.LoadGeneration != generation
                        || !ReferenceEquals(state.Pager, pager))
                        return;
                    if (IsCurrentBrowse(state))
                    {
                        pager.Fail("Не удалось загрузить каталог. Проверьте подключение к интернету и попробуйте ещё раз.");
                        if (state.Section == "home" && pager.PagesLoaded == 0 && HomeView.Visibility != Visibility.Visible)
                            ShowCatalogError("home", ex);
                        else
                            UpdateBrowseFooter(state);
                    }
                    return;
                }

                if (_isClosing || cts.IsCancellationRequested || state.LoadGeneration != generation
                    || !ReferenceEquals(state.Pager, pager) || !IsCurrentBrowse(state))
                    return;
                if (state.Section == "home" && pageNumber == 1 && !state.CompletedFirstLoad)
                {
                    // Keep the first visible cards in place while the rest arrive.
                    var order = _homeItems.Select((item, index) => (item.Film.Id, index))
                        .ToLookup(x => x.Id, x => x.index);
                    page = page with { Items = page.Items.OrderBy(f => order[f.Id].DefaultIfEmpty(int.MaxValue).First()).ToArray() };
                }
                else if (DetailOverlay.Visibility == Visibility.Visible || detailVersion != _detailOpenVersion)
                    return;

                var added = pager.ApplyPage(page);
                state.CompletedFirstLoad = true;
                if (!await RenderBrowseListAsync(state, preserveLivePosition: true, cts.Token)) return;
                UpdateBrowseFooter(state);
                if (added > 0)
                    SyncBrowseToolbar(state);

                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
                if (_isClosing || cts.IsCancellationRequested || state.LoadGeneration != generation
                    || !ReferenceEquals(state.Pager, pager) || !IsCurrentBrowse(state))
                    return;
                if (DetailOverlay.Visibility == Visibility.Visible)
                    return;
                if (pager.Finished || pager.HasError)
                    return;
                MainScroll.UpdateLayout();
                bool primeNext = pager.PagesLoaded == 1 && state.Section != "search";
                if (!primeNext && !IsNearBrowseBottom())
                    return;
            }
        }
        finally
        {
            if (state.LoadGeneration == generation && ReferenceEquals(state.Pager, pager))
            {
                pager.IsLoading = false;
                if (ReferenceEquals(_browseLoadCts, cts))
                {
                    _browseLoadCts = null;
                    _browseLoadOwner = null;
                }
                if (IsCurrentBrowse(state))
                    UpdateBrowseFooter(state);
            }
            else if (ReferenceEquals(_browseLoadCts, cts))
            {
                _browseLoadCts = null;
                _browseLoadOwner = null;
            }
            cts.Dispose();
        }
    }

    private async Task<bool> RenderBrowseListAsync(BrowseState state, bool preserveLivePosition, CancellationToken ct = default)
    {
        if (!IsCurrentBrowse(state)) return false;
        var pager = state.Pager;
        var revision = ++state.RenderRevision;
        var filter = state.Filter;
        bool Current() => !_isClosing && !ct.IsCancellationRequested && IsCurrentBrowse(state) &&
            state.RenderRevision == revision && ReferenceEquals(state.Pager, pager) && state.Filter == filter;

        IReadOnlyList<Film> display = pager.Films;
        if (display.Count > 0 && (filter.Fresh || filter.Sort != 0))
        {
            var films = display.ToArray();
            try
            {
                display = await Task.Run(() =>
                {
                    var watched = filter.Fresh ? StateStore.CompletedIds(films) : null;
                    var result = PlaybackCore.Call(new
                    {
                        op = "catalog.order", filter.Sort,
                        rows = films.Select(f => new { f.Year, f.Rating, f.Title, watched = watched?.Contains(f.Id) == true })
                    });
                    return CatalogCore.Select(result, films);
                }, ct);
            }
            catch (Exception)
            {
                if (Current())
                {
                    pager.FilterFailed = true;
                    UpdateBrowseFooter(state);
                }
                return false;
            }
            if (!Current()) return false;
        }
        pager.FilterFailed = false;
        var isHome = state.Section == "home";
        var grid = isHome ? HomeGrid : CatalogGrid;
        IList<FilmCardVm> items = isHome ? _homeItems : _catalogItems;
        var liveScroll = MainScroll.VerticalOffset;
        var gridHadFocus = grid.IsKeyboardFocusWithin;
        var focusedId = gridHadFocus ? FocusedCatalogFilmId() : null;
        var appendOnly = IsAppendOnlyUpdate(items, display);
        var itemsBefore = items.Count;
        var homeWasHidden = isHome && HomeView.Visibility != Visibility.Visible;

        if (appendOnly)
        {
            for (var i = items.Count; i < display.Count; i++)
                items.Add(new FilmCardVm(display[i]));
            if (preserveLivePosition)
            {
                MainScroll.ScrollToVerticalOffset(liveScroll);
                ScheduleScrollAndFocusRestore(state, liveScroll, gridHadFocus ? focusedId : null);
            }
        }
        else
        {
            items.Clear();
            foreach (var film in display)
                items.Add(new FilmCardVm(film));
            if (preserveLivePosition)
            {
                MainScroll.ScrollToVerticalOffset(liveScroll);
                ScheduleScrollAndFocusRestore(state, liveScroll, gridHadFocus ? focusedId : null);
            }
        }

        if (isHome)
        {
            _homeFilms = display.ToList();
            ShowHomeContent(state, display);
        }
        else
        {
            _catalogFilms = display.ToList();
            SetSectionHeader(state.Section, items.Count);
        }
        if (gridHadFocus && !string.IsNullOrEmpty(focusedId))
        {
            state.FocusFilmId = focusedId;
            state.FocusInGrid = true;
        }
        var revealGrid = display.Count > 0
            && (itemsBefore == 0 || !appendOnly)
            && !_suppressGridReveal
            && !homeWasHidden;
        if (revealGrid)
            Motion.RevealWithShift(grid, Motion.GridShift, Motion.GridMs);
        return true;
    }

    private bool IsAppendOnlyUpdate(IList<FilmCardVm> items, IReadOnlyList<Film> display)
    {
        if (items.Count > display.Count)
            return false;
        for (var i = 0; i < items.Count; i++)
        {
            if (!string.Equals(items[i].Id, display[i].Id, StringComparison.Ordinal)
                || !Equals(items[i].Film, display[i]))
                return false;
        }
        return true;
    }

    private void UpdateBrowseFooter(BrowseState state)
    {
        if (!IsCurrentBrowse(state) || !IsBrowseSection(state.Section))
            return;

        var offset = MainScroll.VerticalOffset;
        UpdateBrowseFooterVisuals(state);
        if (!IsCurrentBrowse(state))
            return;
        MainScroll.UpdateLayout();
        if (Math.Abs(MainScroll.VerticalOffset - offset) > 0.01)
        {
            MainScroll.ScrollToVerticalOffset(Math.Clamp(offset, 0, Math.Max(0, MainScroll.ScrollableHeight)));
            MainScroll.UpdateLayout();
        }
    }

    private void UpdateBrowseFooterVisuals(BrowseState state)
    {
        var pager = state.Pager;
        var hasItems = (state.Section == "home" ? _homeItems.Count : _catalogItems.Count) > 0;

        HomeCatalogSpinner.Visibility = state.Section == "home" && pager.IsLoading && hasItems && pager.PagesLoaded == 0
            ? Visibility.Visible : Visibility.Collapsed;
        if (pager.IsLoading)
        {
            BrowseEmptyPanel.Visibility = Visibility.Collapsed;
            BrowseFooter.Visibility = Visibility.Visible;
            BrowseSpinner.Visibility = Visibility.Visible;
            BrowseRetryButton.Visibility = Visibility.Collapsed;
            BrowseFooterText.Text = pager.PagesLoaded > 0 ? "Загружаем ещё…" : "Загружаем каталог…";
            return;
        }

        if (pager.HasError)
        {
            BrowseEmptyPanel.Visibility = Visibility.Collapsed;
            BrowseFooter.Visibility = Visibility.Visible;
            BrowseSpinner.Visibility = Visibility.Collapsed;
            BrowseRetryButton.Visibility = Visibility.Visible;
            BrowseFooterText.Text = pager.FilterFailed ? "Не удалось применить фильтры каталога." : hasItems
                ? "Не удалось загрузить продолжение. Уже загруженные карточки сохранены."
                : "Не удалось загрузить каталог. Проверьте подключение и повторите попытку.";
            return;
        }

        BrowseFooter.Visibility = Visibility.Collapsed;
        BrowseRetryButton.Visibility = Visibility.Collapsed;
        if (!pager.Finished || hasItems || !state.CompletedFirstLoad)
        {
            BrowseEmptyPanel.Visibility = Visibility.Collapsed;
            return;
        }

        ShowBrowseEmpty(state);
    }

    private void ShowBrowseEmpty(BrowseState state)
    {
        var filtered = !IsDefaultCatalogFilter(state.Filter);
        if (state.Section == "search" && !filtered)
        {
            BrowseEmptyTitle.Text = "Ничего не нашлось";
            BrowseEmptyDetail.Text = "Проверьте раскладку или попробуйте другое название.";
            _browseEmptyAction = BrowseEmptyAction.ClearSearch;
            BrowseEmptyActionButton.Content = "Очистить поиск";
        }
        else if (filtered)
        {
            BrowseEmptyTitle.Text = "Нет совпадений по фильтрам";
            BrowseEmptyDetail.Text = "Среди загруженных карточек нет подходящих. Измените условия или сбросьте фильтры.";
            _browseEmptyAction = BrowseEmptyAction.ResetFilters;
            BrowseEmptyActionButton.Content = "Сбросить фильтры";
        }
        else if (state.Section == "home")
        {
            BrowseEmptyTitle.Text = "Каталог пока пуст";
            BrowseEmptyDetail.Text = "Попробуйте обновить подборку чуть позже.";
            _browseEmptyAction = BrowseEmptyAction.Retry;
            BrowseEmptyActionButton.Content = "Обновить";
        }
        else
        {
            BrowseEmptyTitle.Text = "Здесь пока ничего нет";
            BrowseEmptyDetail.Text = "В этом разделе пока нет карточек. Попробуйте обновить его чуть позже.";
            _browseEmptyAction = BrowseEmptyAction.Retry;
            BrowseEmptyActionButton.Content = "Обновить";
        }

        BrowseEmptyActionButton.Visibility = Visibility.Visible;
        BrowseEmptyPanel.Visibility = Visibility.Visible;
    }

    private static bool IsDefaultCatalogFilter(CatalogFilter? filter)
    {
        if (filter is null)
            return true;
        if (filter.Start != 0 || filter.End != 0 || filter.Rating != 0 || filter.Sort != 0 || filter.Fresh)
            return false;
        return IsEmptyFilterList(filter.Include) && IsEmptyFilterList(filter.Exclude)
            && IsEmptyFilterList(filter.Yes) && IsEmptyFilterList(filter.No);
    }

    private static bool IsEmptyFilterList(string[]? values) => values is null || values.Length == 0;

    private void HideBrowseChrome()
    {
        BrowseToolbar.Visibility = Visibility.Collapsed;
        BrowseEmptyPanel.Visibility = Visibility.Collapsed;
        BrowseFooter.Visibility = Visibility.Collapsed;
        BrowseRetryButton.Visibility = Visibility.Collapsed;
    }

    // =====================================================================
    // Позиция прокрутки и фокус
    // =====================================================================

    private void MainScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource != MainScroll) return;
        if (!_uiReady || _isClosing || _browseViewRestoring)
            return;
        if (_currentBrowse is not { } state || !IsCurrentBrowse(state))
            return;

        state.ScrollOffset = MainScroll.VerticalOffset;
        // Posters preload 600 DIPs beyond the viewport. Avoid walking every
        // unloaded card on every intermediate frame of a wheel animation.
        if (double.IsNaN(_posterRefreshOffset) || Math.Abs(_posterRefreshOffset - state.ScrollOffset) >= 120 ||
            e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0 || e.ViewportWidthChange != 0)
        {
            _posterRefreshOffset = state.ScrollOffset;
            PosterGate.ScheduleRefresh();
        }
        if (DetailOverlay.Visibility == Visibility.Visible)
            return;
        if (!state.CompletedFirstLoad || !state.Pager.CanAutoLoad)
            return;
        // Автоподгрузка только по реальной прокрутке, а не из-за перестройки layout/футера.
        if (e.VerticalChange == 0 || e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0)
            return;
        if (!IsNearBrowseBottom())
            return;

        _ = RunBrowseLoadLoopAsync(state);
    }

    private void KickBrowseFillFromViewport()
    {
        if (!_uiReady || _isClosing || _browseViewRestoring)
            return;
        if (_currentBrowse is not { } state || !IsCurrentBrowse(state))
            return;
        if (!state.CompletedFirstLoad || !state.Pager.CanAutoLoad)
            return;
        if (DetailOverlay.Visibility == Visibility.Visible)
            return;
        if (!IsNearBrowseBottom())
            return;

        _ = RunBrowseLoadLoopAsync(state);
    }

    private void MainScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta >= 0)
            return;
        if (!_uiReady || _isClosing || _browseViewRestoring)
            return;
        if (_currentBrowse is not { } state || !IsCurrentBrowse(state))
            return;
        if (!state.CompletedFirstLoad || !state.Pager.CanAutoLoad)
            return;
        if (DetailOverlay.Visibility == Visibility.Visible)
            return;
        if (!IsNearBrowseBottom())
            return;

        _ = RunBrowseLoadLoopAsync(state);
    }

    private bool IsNearBrowseBottom()
    {
        var extent = MainScroll.ExtentHeight;
        var viewport = MainScroll.ViewportHeight;
        if (double.IsNaN(extent) || double.IsInfinity(extent) || extent <= 0)
            return true;
        if (double.IsNaN(viewport) || double.IsInfinity(viewport) || viewport <= 0)
            return true;
        if (extent <= viewport)
            return true;
        return MainScroll.VerticalOffset > 0 &&
            MainScroll.VerticalOffset + viewport >= extent - viewport * CatalogHttp.AheadScreens;
    }

    private async Task RestoreBrowsePositionAsync(BrowseState state, double offset, bool restoreFocus)
    {
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        if (!IsCurrentBrowse(state))
            return;
        MainScroll.UpdateLayout();
        MainScroll.ScrollToVerticalOffset(Math.Clamp(offset, 0, Math.Max(0, MainScroll.ScrollableHeight)));
        MainScroll.UpdateLayout();
        state.ScrollOffset = MainScroll.VerticalOffset;
        PosterGate.ScheduleRefresh();
        if (!restoreFocus || !state.FocusInGrid || string.IsNullOrEmpty(state.FocusFilmId))
            return;
        var button = FindPosterButtonForFilm(state.FocusFilmId, state);
        if (button is not null)
            FocusBrowseElement(button);
    }

    private void ScheduleScrollAndFocusRestore(BrowseState state, double scrollOffset, string? focusFilmId)
    {
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsCurrentBrowse(state))
                return;
            MainScroll.UpdateLayout();
            MainScroll.ScrollToVerticalOffset(Math.Clamp(scrollOffset, 0, Math.Max(0, MainScroll.ScrollableHeight)));
            MainScroll.UpdateLayout();
            state.ScrollOffset = MainScroll.VerticalOffset;
            PosterGate.ScheduleRefresh();
            if (string.IsNullOrEmpty(focusFilmId))
                return;
            if (DetailOverlay.Visibility == Visibility.Visible)
                return;
            var button = FindPosterButtonForFilm(focusFilmId, state);
            if (button is not null)
                FocusBrowseElement(button);
        }), DispatcherPriority.Loaded);
    }

    private void ContentRoot_RequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        if (_suppressBrowseBringIntoView)
            e.Handled = true;
    }

    private bool FocusBrowseElement(FrameworkElement element)
    {
        if (!element.IsLoaded || !element.IsVisible || !element.IsEnabled)
            return false;
        var offset = MainScroll.VerticalOffset;
        _suppressBrowseBringIntoView = true;
        try
        {
            element.Focus();
            if (!element.IsKeyboardFocused)
                Keyboard.Focus(element);
            if (Math.Abs(MainScroll.VerticalOffset - offset) > 0.01)
            {
                MainScroll.ScrollToVerticalOffset(offset);
                MainScroll.UpdateLayout();
            }
        }
        finally
        {
            _suppressBrowseBringIntoView = false;
        }
        return element.IsKeyboardFocused;
    }

    private void FocusBrowseToolbarLater()
    {
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_isClosing || BrowseToolbar.Visibility != Visibility.Visible)
                return;
            if (BrowseToolbar.IsKeyboardFocusWithin)
                return;
            var offset = MainScroll.VerticalOffset;
            _suppressBrowseBringIntoView = true;
            try
            {
                if (!BrowseToolbar.Focus())
                    TryFocusFirstFocusable(BrowseToolbar);
                if (Math.Abs(MainScroll.VerticalOffset - offset) > 0.01)
                {
                    MainScroll.ScrollToVerticalOffset(offset);
                    MainScroll.UpdateLayout();
                }
            }
            finally
            {
                _suppressBrowseBringIntoView = false;
            }
        }), DispatcherPriority.Input);
    }

    private static bool TryFocusFirstFocusable(DependencyObject parent)
    {
        if (parent is UIElement element && element.Focusable && element.IsVisible && element.IsEnabled)
        {
            if (element.Focus())
                return true;
        }
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            if (TryFocusFirstFocusable(VisualTreeHelper.GetChild(parent, i)))
                return true;
        }
        return false;
    }

    private void RememberBrowseCardFocus(object sender)
    {
        if (_currentBrowse is not { } state || !IsCurrentBrowse(state))
            return;
        if (sender is FrameworkElement element && element.DataContext is FilmCardVm card)
        {
            state.FocusFilmId = card.Film.Id;
            state.FocusInGrid = true;
        }
    }

    private void RememberBrowseFocus(string filmId, IInputElement? invoker)
    {
        if (_currentBrowse is not { } state || !IsCurrentBrowse(state))
            return;
        if (invoker is FrameworkElement element && element.DataContext is FilmCardVm card
            && string.Equals(card.Film.Id, filmId, StringComparison.Ordinal))
        {
            state.FocusFilmId = filmId;
            state.FocusInGrid = true;
        }
    }

    private void CaptureCurrentBrowsePosition()
    {
        if (_currentBrowse is not { } state || !IsCurrentBrowse(state))
            return;
        state.ScrollOffset = MainScroll.VerticalOffset;
        var grid = state.Section == "home" ? HomeGrid : CatalogGrid;
        if (grid.IsKeyboardFocusWithin)
        {
            var focusedId = FocusedCatalogFilmId();
            if (!string.IsNullOrEmpty(focusedId))
            {
                state.FocusFilmId = focusedId;
                state.FocusInGrid = true;
            }
        }
    }

    private static string? FocusedCatalogFilmId()
    {
        return Keyboard.FocusedElement is FrameworkElement element && element.DataContext is FilmCardVm card
            ? card.Film.Id
            : null;
    }

    private Button? FindPosterButtonForFilm(string? filmId, BrowseState? state = null)
    {
        if (string.IsNullOrEmpty(filmId))
            return null;
        state ??= _currentBrowse;
        var isHome = state?.Section == "home";
        var grid = isHome ? HomeGrid : CatalogGrid;
        IList<FilmCardVm> items = isHome ? _homeItems : _catalogItems;
        if (grid.Items.Count == 0)
            return null;
        for (var i = 0; i < items.Count; i++)
        {
            if (!string.Equals(items[i].Id, filmId, StringComparison.Ordinal))
                continue;
            if (grid.ItemContainerGenerator.ContainerFromIndex(i) is not DependencyObject container)
            {
                grid.UpdateLayout();
                container = grid.ItemContainerGenerator.ContainerFromIndex(i);
            }
            if (container is null)
                return null;
            return FindVisualChild<Button>(container, "CardButton") ?? FindVisualChild<Button>(container);
        }
        return null;
    }

    private void RefreshBrowseAfterPlayback() => _ = RefreshWatchedAsync();

    private async Task RefreshWatchedAsync()
    {
        if (_currentBrowse is not { } state || !IsCurrentBrowse(state))
            return;
        if (!state.Filter.Fresh || state.Pager.Films.Count == 0)
            return;
        if (!await RenderBrowseListAsync(state, preserveLivePosition: true)) return;
        UpdateBrowseFooter(state);
        KickBrowseFillFromViewport();
    }
}

/// <summary>
/// Загружает постеры карточек только рядом с видимой областью прокрутки.
/// </summary>
public static class PosterGate
{
    private const double PreloadMarginPx = 600;

    private sealed class Entry
    {
        public Entry(VesperPoster poster) => Poster = new WeakReference<VesperPoster>(poster);
        public WeakReference<VesperPoster> Poster { get; }
        public bool Activated;
    }

    private static readonly List<Entry> Entries = new();
    private static bool _refreshScheduled;

    public static readonly DependencyProperty UrlProperty = DependencyProperty.RegisterAttached(
        "Url", typeof(string), typeof(PosterGate), new PropertyMetadata(string.Empty, OnUrlChanged));

    public static string GetUrl(DependencyObject element) => (string)element.GetValue(UrlProperty);

    public static void SetUrl(DependencyObject element, string value) => element.SetValue(UrlProperty, value);

    internal static void AttachViewport(ScrollViewer scroll)
    {
        ScheduleRefresh();
    }

    internal static void ScheduleRefresh()
    {
        if (_refreshScheduled)
            return;
        var dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
            return;
        _refreshScheduled = true;
        dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _refreshScheduled = false;
            Refresh();
        }));
    }

    internal static void Refresh()
    {
        for (var i = Entries.Count - 1; i >= 0; i--)
        {
            var entry = Entries[i];
            if (!entry.Poster.TryGetTarget(out var poster) || !poster.IsLoaded)
            {
                Entries.RemoveAt(i);
                continue;
            }
            if (entry.Activated)
                continue;
            var url = GetUrl(poster);
            if (string.IsNullOrWhiteSpace(url))
                continue;
            var scroll = FindAncestorScrollViewer(poster);
            if (scroll is null || !scroll.IsLoaded)
                continue;
            var viewport = scroll.ViewportHeight;
            if (double.IsNaN(viewport) || viewport <= 0)
                viewport = scroll.ActualHeight;
            if (double.IsNaN(viewport) || viewport <= 0)
                continue;
            if (!IsNearViewport(poster, scroll, viewport))
                continue;
            entry.Activated = true;
            if (!string.Equals(poster.SourceUrl, url, StringComparison.Ordinal))
                poster.SourceUrl = url;
        }
    }

    private static ScrollViewer? FindAncestorScrollViewer(DependencyObject element)
    {
        DependencyObject? current = element;
        while (current is not null)
        {
            if (current is ScrollViewer scroll)
                return scroll;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private static void OnUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not VesperPoster poster)
            return;
        var entry = FindEntry(poster);
        if (entry is null)
        {
            entry = new Entry(poster);
            Entries.Add(entry);
            poster.Loaded += Poster_Loaded;
            poster.Unloaded += Poster_Unloaded;
        }
        entry.Activated = false;
        if (poster.IsLoaded)
        {
            if (!string.IsNullOrEmpty(poster.SourceUrl))
                poster.SourceUrl = string.Empty;
            ScheduleRefresh();
        }
    }

    private static void Poster_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not VesperPoster poster)
            return;
        var entry = FindEntry(poster);
        if (entry is null)
        {
            entry = new Entry(poster);
            Entries.Add(entry);
        }
        entry.Activated = false;
        ScheduleRefresh();
    }

    private static void Poster_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not VesperPoster poster)
            return;
        for (var i = Entries.Count - 1; i >= 0; i--)
        {
            if (!Entries[i].Poster.TryGetTarget(out var target) || ReferenceEquals(target, poster))
                Entries.RemoveAt(i);
        }
    }

    private static Entry? FindEntry(VesperPoster poster)
    {
        for (var i = Entries.Count - 1; i >= 0; i--)
        {
            if (!Entries[i].Poster.TryGetTarget(out var target))
            {
                Entries.RemoveAt(i);
                continue;
            }
            if (ReferenceEquals(target, poster))
                return Entries[i];
        }
        return null;
    }

    private static bool IsNearViewport(VesperPoster poster, ScrollViewer scroll, double viewportHeight)
    {
        try
        {
            if (!poster.IsDescendantOf(scroll))
                return false;
            var origin = poster.TransformToAncestor(scroll).Transform(new Point(0, 0));
            var height = poster.ActualHeight > 0 ? poster.ActualHeight : 240;
            return origin.Y + height >= -PreloadMarginPx && origin.Y <= viewportHeight + PreloadMarginPx;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
