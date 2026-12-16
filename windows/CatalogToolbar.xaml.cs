using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Vesper;

public partial class CatalogToolbar : UserControl
{
    private static readonly CubicEase PanelEase = CreatePanelEase();
    private static readonly string[] CanonicalGenres =
    {
        "Аниме", "Боевик", "Биография", "Военный", "Вестерн", "Детектив", "Детский", "Документальный",
        "Драма", "Игра", "История", "Комедия", "Концерт", "Короткометражка", "Криминал", "Мелодрама",
        "Мультфильм", "Музыка", "Мюзикл", "Новости", "Приключения", "Реальное ТВ", "Семейный", "Спорт",
        "Ток-шоу", "Триллер", "Ужасы", "Фильм-нуар", "Фантастика", "Фэнтези",
    };

    private static readonly string[] CanonicalCountries =
    {
        "Австралия", "Аргентина", "Бразилия", "Великобритания", "Германия", "Индия", "Испания",
        "Италия", "Канада", "Китай", "Корея Южная", "Нидерланды", "Польша", "Россия", "СССР", "США",
        "Турция", "Франция", "Швеция", "Япония",
    };

    private static readonly Dictionary<string, string> CanonicalGenreMap =
        CanonicalGenres.ToDictionary(value => value, value => value, StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> CanonicalCountryMap =
        CanonicalCountries.ToDictionary(value => value, value => value, StringComparer.OrdinalIgnoreCase);

    private static readonly StringComparer OptionOrder = StringComparer.Create(CultureInfo.GetCultureInfo("ru-RU"), true);

    private sealed record FilterChipOption(string Value, string Label);
    private sealed record CountrySelection(string[] Yes, string[] No);

    private CatalogFilter _filter = new();
    private string _section = "movies";
    private List<Film> _films = new();
    private bool _panelOpen;
    private bool _suppress;
    private bool _initialized;
    private FilterChipOption[] _genreOptions = Array.Empty<FilterChipOption>();
    private FilterChipOption[] _countryOptions = Array.Empty<FilterChipOption>();
    private readonly Dictionary<string, ToggleButton> _genreChips = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ToggleButton> _countryChips = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CountrySelection> _savedCountries = new(StringComparer.Ordinal);
    private readonly List<RadioButton> _ratingChips = new();
    private readonly TranslateTransform _panelShift = new();
    private string _lastRegularSection = "movies";
    private Brush _errorYearBorder = Brushes.Red;
    private int _panelMotionVersion;
    private bool _panelCloseAnimating;

    internal event Action<CatalogFilter>? Changed;
    internal event Action<string>? SectionChanged;

    public CatalogToolbar()
    {
        InitializeComponent();
        FilterPanel.RenderTransform = _panelShift;
        _errorYearBorder = (Brush)FindResource("CtDangerBrush");
        BuildRatingChips();
        _initialized = true;
        Configure("movies", new CatalogFilter(), Array.Empty<Film>());
    }

    internal void Configure(string section, CatalogFilter filter, IEnumerable<Film> films)
    {
        string newSection = (section ?? string.Empty).Trim().ToLowerInvariant();
        CatalogFilter incoming = filter ?? new CatalogFilter();
        string previousSection = _section;
        bool wasAnime = IsAnimeSection(previousSection);
        bool anime = IsAnimeSection(newSection);
        string[] incomingYes = CopyValues(incoming.Yes);
        string[] incomingNo = CopyValues(incoming.No);
        bool incomingHasCountries = HasValues(incomingYes) || HasValues(incomingNo);

        if (anime)
        {
            if (!wasAnime)
            {
                string[] currentYes = CopyValues(_filter.Yes);
                string[] currentNo = CopyValues(_filter.No);
                if (HasValues(currentYes) || HasValues(currentNo))
                    SaveCountries(previousSection, currentYes, currentNo);
                else
                    SaveCountries(previousSection, incomingYes, incomingNo);
            }
            else if (incomingHasCountries && !_savedCountries.ContainsKey(_lastRegularSection))
            {
                SaveCountries(_lastRegularSection, incomingYes, incomingNo);
            }
            incoming = incoming with { Yes = Array.Empty<string>(), No = Array.Empty<string>() };
        }
        else
        {
            _lastRegularSection = newSection;
            if (wasAnime)
            {
                if (incomingHasCountries)
                {
                    SaveCountries(newSection, incomingYes, incomingNo);
                }
                else if (_savedCountries.TryGetValue(newSection, out CountrySelection? saved))
                {
                    incoming = incoming with { Yes = CopyValues(saved.Yes), No = CopyValues(saved.No) };
                }
            }
            else if (incomingHasCountries)
            {
                SaveCountries(newSection, incomingYes, incomingNo);
            }
            else
            {
                _savedCountries.Remove(newSection);
            }
        }

        _section = newSection;
        _filter = incoming;
        _films = films is null ? new List<Film>() : films.Where(film => film is not null).ToList();
        bool keepYearInput = YearArea.IsKeyboardFocusWithin;

        WithSuppressed(() =>
        {
            UpdateSectionVisuals();
            UpdateCountryVisibility();
            UpdateSortVisual();
            if (!keepYearInput)
            {
                SetYearInputs(_filter);
                ClearYearError();
            }
            UpdateOptionLists();
            UpdateFilterVisuals();
        });
    }

    private static bool IsAnimeSection(string section) =>
        section is "anime" or "anime-movies" or "anime-series";

    private bool ShowsCountries => !IsAnimeSection(_section);

    private string FiltersBaseTooltip => ShowsCountries
        ? "Фильтры по жанру, стране, году и рейтингу"
        : "Фильтры по жанру, году и рейтингу";

    private static string[] CopyValues(string[]? values) =>
        values is { Length: > 0 } ? values.ToArray() : Array.Empty<string>();

    private static bool HasValues(string[]? values) =>
        values is not null && values.Any(value => !string.IsNullOrWhiteSpace(value));

    private void SaveCountries(string section, string[]? yes, string[]? no)
    {
        if (section.Length == 0) return;
        string[] copyYes = CopyValues(yes);
        string[] copyNo = CopyValues(no);
        if (!HasValues(copyYes) && !HasValues(copyNo))
        {
            _savedCountries.Remove(section);
            return;
        }
        _savedCountries[section] = new CountrySelection(copyYes, copyNo);
    }

    private void UpdateCountryVisibility()
    {
        bool visible = ShowsCountries;
        Visibility visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        CountryArea.Visibility = visibility;
        CountryHeader.Visibility = visibility;
        CountrySummaryText.Visibility = visibility;
        CountryScroll.Visibility = visibility;
        CountryPanel.Visibility = visibility;
        CountryColumn.Width = visible ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        GenreArea.Margin = visible ? new Thickness(0, 0, 10, 0) : new Thickness(0);
    }

    private void WithSuppressed(Action action)
    {
        bool previous = _suppress;
        _suppress = true;
        try
        {
            action();
        }
        finally
        {
            _suppress = previous;
        }
    }

    private void UpdateSectionVisuals()
    {
        bool movies = _section is "movies" or "anime-movies";
        bool series = _section is "series" or "anime-series";
        if (!movies && !series)
        {
            SectionSwitchHost.Visibility = Visibility.Collapsed;
            RegularSectionTab.IsChecked = false;
            AnimeSectionTab.IsChecked = false;
            return;
        }

        SectionSwitchHost.Visibility = Visibility.Visible;
        RegularSectionTab.Content = movies ? "Фильмы" : "Сериалы";
        RegularSectionTab.ToolTip = movies ? "Показывать фильмы" : "Показывать сериалы";
        AnimeSectionTab.ToolTip = "Показывать аниме";
        RegularSectionTab.IsChecked = _section == (movies ? "movies" : "series");
        AnimeSectionTab.IsChecked = _section == (movies ? "anime-movies" : "anime-series");
    }

    private void UpdateSortVisual()
    {
        int sort = Math.Clamp(_filter.Sort, 0, 3);
        if (!SortBox.IsDropDownOpen && SortBox.SelectedIndex != sort)
            SortBox.SelectedIndex = sort;
    }

    private void SetYearInputs(CatalogFilter filter)
    {
        string from = filter.Start > 0 ? filter.Start.ToString(CultureInfo.InvariantCulture) : string.Empty;
        string to = filter.End > 0 ? filter.End.ToString(CultureInfo.InvariantCulture) : string.Empty;
        WithSuppressed(() =>
        {
            if (YearFromBox.Text != from) YearFromBox.Text = from;
            if (YearToBox.Text != to) YearToBox.Text = to;
        });
    }

    private void UpdateOptionLists()
    {
        Dictionary<string, string> genres = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> countries = new(StringComparer.OrdinalIgnoreCase);

        void AddGenre(string? raw)
        {
            string value = GenreValue(raw);
            if (value.Length > 0) genres.TryAdd(value, value);
        }

        void AddCountry(string? raw)
        {
            string value = CountryValue(raw);
            if (value.Length > 0) countries.TryAdd(value, value);
        }

        foreach (string genre in CanonicalGenres) AddGenre(genre);
        foreach (string country in CanonicalCountries) AddCountry(country);
        foreach (Film film in _films)
        {
            foreach (string genre in film.Genres ?? Array.Empty<string>()) AddGenre(genre);
            foreach (string country in film.Countries ?? Array.Empty<string>()) AddCountry(country);
        }
        AddSelected(_filter.Include, AddGenre);
        AddSelected(_filter.Exclude, AddGenre);
        AddSelected(_filter.Yes, AddCountry);
        AddSelected(_filter.No, AddCountry);

        FilterChipOption[] newGenres = genres.Values
            .Select(value => new FilterChipOption(value, GenreLabel(value)))
            .OrderBy(option => option.Label, OptionOrder)
            .ThenBy(option => option.Value, OptionOrder)
            .ToArray();
        FilterChipOption[] newCountries = countries.Values
            .Select(value => new FilterChipOption(value, CountryLabel(value)))
            .OrderBy(option => option.Label, OptionOrder)
            .ThenBy(option => option.Value, OptionOrder)
            .ToArray();

        if (!newGenres.SequenceEqual(_genreOptions))
        {
            RebuildChips(GenrePanel, GenreScroll, _genreChips, newGenres);
            _genreOptions = newGenres;
        }
        if (!newCountries.SequenceEqual(_countryOptions))
        {
            RebuildChips(CountryPanel, CountryScroll, _countryChips, newCountries);
            _countryOptions = newCountries;
        }
    }

    private static string GenreValue(string? raw)
    {
        string normalized = CatalogFilterNames.NormalizeGenre(raw);
        if (normalized.Length == 0) return string.Empty;
        return CanonicalGenreMap.TryGetValue(normalized, out string? canonical) ? canonical : normalized;
    }

    private static string CountryValue(string? raw)
    {
        string normalized = CatalogFilterNames.NormalizeCountry(raw);
        if (normalized.Length == 0) return string.Empty;
        return CanonicalCountryMap.TryGetValue(normalized, out string? canonical) ? canonical : normalized;
    }

    private static string GenreLabel(string? raw) => GenreValue(raw);

    private static string CountryLabel(string? raw) => CatalogFilterNames.Label(CountryValue(raw), true);

    private static void AddSelected(string[]? values, Action<string?> add)
    {
        if (values is null) return;
        foreach (string value in values) add(value);
    }

    private void RebuildChips(WrapPanel panel, ScrollViewer scroll, Dictionary<string, ToggleButton> map, FilterChipOption[] options)
    {
        ToggleButton? focused = panel.Children.OfType<ToggleButton>().FirstOrDefault(chip => chip.IsKeyboardFocused);
        string? focusedValue = focused?.Tag as string;
        double offset = scroll.VerticalOffset;
        Style style = (Style)FindResource("CtOptionToggle");

        WithSuppressed(() =>
        {
            panel.Children.Clear();
            map.Clear();
            foreach (FilterChipOption option in options)
            {
                ToggleButton chip = new()
                {
                    Style = style,
                    Content = option.Label,
                    Tag = option.Value,
                    IsThreeState = true,
                };
                chip.Click += OptionChip_Click;
                map[option.Value] = chip;
                panel.Children.Add(chip);
            }
        });

        if (focusedValue is not null && map.TryGetValue(focusedValue, out ToggleButton? restored))
            restored.Focus();
        if (offset > 0) scroll.ScrollToVerticalOffset(offset);
    }

    private void BuildRatingChips()
    {
        RatingPanel.Children.Clear();
        _ratingChips.Clear();
        Style style = (Style)FindResource("CtChipRadio");
        (int Value, string Label, string Description)[] options =
        {
            (0, "Любой", "Любой рейтинг"),
            (5, "От 5", "Рейтинг от 5 из 10"),
            (6, "От 6", "Рейтинг от 6 из 10"),
            (7, "От 7", "Рейтинг от 7 из 10"),
            (8, "От 8", "Рейтинг от 8 из 10"),
            (9, "От 9", "Рейтинг от 9 из 10"),
        };
        foreach ((int value, string label, string description) in options)
        {
            RadioButton chip = new()
            {
                Style = style,
                Content = label,
                Tag = value,
                GroupName = "CtRating",
                ToolTip = description,
            };
            AutomationProperties.SetName(chip, description);
            chip.Click += RatingChip_Click;
            _ratingChips.Add(chip);
            RatingPanel.Children.Add(chip);
        }
    }

    private void UpdateFilterVisuals()
    {
        WithSuppressed(() =>
        {
            int count = _filter.Count;
            FiltersButton.Tag = count > 0 ? count.ToString(CultureInfo.InvariantCulture) : null;
            AutomationProperties.SetName(FiltersButton, count > 0 ? $"Фильтры, выбрано условий: {count}" : "Фильтры");
            FiltersButton.IsChecked = _panelOpen;
            SyncFilterPanelState();
            FiltersButton.ToolTip = _panelOpen
                ? "Свернуть панель фильтров"
                : count > 0
                    ? $"{FiltersBaseTooltip}\nАктивных условий: {count}"
                    : FiltersBaseTooltip;
            FreshToggle.IsChecked = _filter.Fresh;

            foreach (RadioButton chip in _ratingChips)
                chip.IsChecked = chip.Tag is int rating && rating == _filter.Rating;

            string[] include = _filter.Include ?? Array.Empty<string>();
            string[] exclude = _filter.Exclude ?? Array.Empty<string>();
            string[] yes = _filter.Yes ?? Array.Empty<string>();
            string[] no = _filter.No ?? Array.Empty<string>();

            foreach (KeyValuePair<string, ToggleButton> pair in _genreChips)
                UpdateChipVisual(pair.Value, pair.Key, false, include, exclude);
            foreach (KeyValuePair<string, ToggleButton> pair in _countryChips)
                UpdateChipVisual(pair.Value, pair.Key, true, yes, no);

            GenreSummaryText.Text = Summary(include, exclude, false);
            CountrySummaryText.Text = Summary(yes, no, true);
        });
    }

    private static void UpdateChipVisual(ToggleButton chip, string value, bool country, string[] include, string[] exclude)
    {
        bool included = CatalogFilterNames.Contains(include, value, country);
        bool excluded = CatalogFilterNames.Contains(exclude, value, country);
        chip.IsChecked = included ? true : excluded ? null : false;
        string label = country ? CountryLabel(value) : GenreLabel(value);
        string state = included ? ", включено" : excluded ? ", исключено" : string.Empty;
        AutomationProperties.SetName(chip, label + state);
        chip.ToolTip = included
            ? $"{label}: включено. Нажмите, чтобы исключить."
            : excluded
                ? $"{label}: исключено. Нажмите, чтобы снять."
                : $"{label}. Нажмите, чтобы включить.";
    }

    private const string IncludedMark = "+";
    private const string ExcludedMark = "\u2212";

    private static string Summary(string[] include, string[] exclude, bool country)
    {
        List<string> parts = new();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string value in include)
        {
            string key = CatalogFilterNames.Normalize(value, country);
            if (key.Length == 0 || !seen.Add(IncludedMark + key)) continue;
            parts.Add(IncludedMark + (country ? CountryLabel(value) : GenreLabel(value)));
        }
        foreach (string value in exclude)
        {
            string key = CatalogFilterNames.Normalize(value, country);
            if (key.Length == 0 || !seen.Add(ExcludedMark + key)) continue;
            string label = country ? CountryLabel(value) : GenreLabel(value);
            parts.Add(ExcludedMark + label);
        }
        return parts.Count == 0 ? "все" : string.Join(", ", parts);
    }

    private void ClearYearError()
    {
        if (YearErrorText.Visibility != Visibility.Collapsed)
            YearErrorText.Visibility = Visibility.Collapsed;
        YearErrorText.Text = string.Empty;
        YearFromBox.ClearValue(Control.BorderBrushProperty);
        YearToBox.ClearValue(Control.BorderBrushProperty);
    }

    private void ShowYearError(string message)
    {
        YearErrorText.Text = message;
        YearErrorText.Visibility = Visibility.Visible;
        YearFromBox.BorderBrush = _errorYearBorder;
        YearToBox.BorderBrush = _errorYearBorder;
    }

    private void ClosePanel(bool focusButton)
    {
        _panelOpen = false;
        WithSuppressed(() =>
        {
            FiltersButton.IsChecked = false;
            HideFilterPanelAnimated();
            SetYearInputs(_filter);
            ClearYearError();
        });
        FiltersButton.ToolTip = _filter.Count > 0
            ? $"{FiltersBaseTooltip}\nАктивных условий: {_filter.Count}"
            : FiltersBaseTooltip;
        if (focusButton) FiltersButton.Focus();
    }

    private void FiltersButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _suppress) return;
        bool open = FiltersButton.IsChecked == true;
        if (open == _panelOpen) return;
        if (open)
        {
            _panelOpen = true;
            ShowFilterPanelAnimated();
            FiltersButton.ToolTip = "Свернуть панель фильтров";
        }
        else
        {
            ClosePanel(focusButton: false);
        }
    }

    private void SyncFilterPanelState()
    {
        if (_panelOpen)
        {
            if (FilterPanel.Visibility != Visibility.Visible || FilterPanelClip.Visibility != Visibility.Visible)
                FinishFilterPanelOpen();
            return;
        }
        if (!_panelCloseAnimating)
            FinishFilterPanelClosed();
    }

    private void ClearPanelAnimations()
    {
        FilterPanelClip.BeginAnimation(FrameworkElement.HeightProperty, null);
        FilterPanel.BeginAnimation(UIElement.OpacityProperty, null);
        _panelShift.BeginAnimation(TranslateTransform.YProperty, null);
    }

    private void FinishFilterPanelOpen()
    {
        _panelCloseAnimating = false;
        ClearPanelAnimations();
        FilterPanel.Visibility = Visibility.Visible;
        FilterPanelClip.Visibility = Visibility.Visible;
        FilterPanelClip.Height = double.NaN;
        FilterPanel.Opacity = 1;
        _panelShift.Y = 0;
    }

    private void FinishFilterPanelClosed()
    {
        _panelCloseAnimating = false;
        ClearPanelAnimations();
        FilterPanelClip.Height = 0;
        FilterPanelClip.Visibility = Visibility.Collapsed;
        FilterPanel.Visibility = Visibility.Collapsed;
        FilterPanel.Opacity = 1;
        _panelShift.Y = 0;
    }

    private double MeasureFilterPanelHeight()
    {
        var width = FilterPanelClip.ActualWidth > 0 ? FilterPanelClip.ActualWidth : ActualWidth;
        if (width <= 0)
            return double.NaN;
        FilterPanel.Measure(new Size(width, double.PositiveInfinity));
        return FilterPanel.DesiredSize.Height;
    }

    private void ShowFilterPanelAnimated()
    {
        var version = ++_panelMotionVersion;
        _panelCloseAnimating = false;
        FilterPanel.Visibility = Visibility.Visible;
        FilterPanelClip.Visibility = Visibility.Visible;
        if (!SystemParameters.ClientAreaAnimation)
        {
            FinishFilterPanelOpen();
            return;
        }

        var startHeight = FilterPanelClip.Height;
        if (double.IsNaN(startHeight))
            startHeight = FilterPanelClip.ActualHeight > 0 ? FilterPanelClip.ActualHeight : 0;
        var targetHeight = MeasureFilterPanelHeight();
        if (double.IsNaN(targetHeight) || targetHeight <= 0)
        {
            FinishFilterPanelOpen();
            return;
        }
        if (startHeight <= 0.01)
        {
            ClearPanelAnimations();
            FilterPanel.Opacity = 0;
            _panelShift.Y = -6;
        }

        var fromOpacity = FilterPanel.Opacity;
        var fromY = _panelShift.Y;
        void CompleteOpen()
        {
            if (version != _panelMotionVersion || !_panelOpen)
                return;
            FinishFilterPanelOpen();
        }
        AnimatePanelValue(FilterPanelClip, FrameworkElement.HeightProperty, startHeight, targetHeight, 190, CompleteOpen);
        AnimatePanelValue(FilterPanel, UIElement.OpacityProperty, fromOpacity, 1, 190);
        AnimatePanelValue(_panelShift, TranslateTransform.YProperty, fromY, 0, 190);
    }

    private void HideFilterPanelAnimated()
    {
        var version = ++_panelMotionVersion;
        if (!SystemParameters.ClientAreaAnimation || FilterPanel.Visibility != Visibility.Visible || FilterPanelClip.Visibility != Visibility.Visible)
        {
            FinishFilterPanelClosed();
            return;
        }

        var startHeight = FilterPanelClip.Height;
        if (double.IsNaN(startHeight))
            startHeight = FilterPanelClip.ActualHeight;
        if (startHeight <= 0.01)
        {
            FinishFilterPanelClosed();
            return;
        }

        var fromOpacity = FilterPanel.Opacity;
        var fromY = _panelShift.Y;
        _panelCloseAnimating = true;
        void CompleteClose()
        {
            if (version != _panelMotionVersion || _panelOpen)
                return;
            FinishFilterPanelClosed();
        }
        AnimatePanelValue(FilterPanelClip, FrameworkElement.HeightProperty, startHeight, 0, 170, CompleteClose);
        AnimatePanelValue(FilterPanel, UIElement.OpacityProperty, fromOpacity, 0, 170);
        AnimatePanelValue(_panelShift, TranslateTransform.YProperty, fromY, -4, 170);
    }

    private static CubicEase CreatePanelEase()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private static DoubleAnimation PanelAnimation(double from, double to, double ms)
    {
        return new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = PanelEase,
            FillBehavior = FillBehavior.HoldEnd,
        };
    }

    private static void AnimatePanelValue(UIElement target, DependencyProperty property, double from, double to, double ms, Action? completed = null)
    {
        var animation = PanelAnimation(from, to, ms);
        if (completed is not null)
            animation.Completed += (_, _) => completed();
        target.BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private static void AnimatePanelValue(Animatable target, DependencyProperty property, double from, double to, double ms)
    {
        target.BeginAnimation(property, PanelAnimation(from, to, ms), HandoffBehavior.SnapshotAndReplace);
    }

    private void Done_Click(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _suppress) return;
        ClosePanel(focusButton: true);
    }

    private void Toolbar_KeyDown(object sender, KeyEventArgs e)
    {
        if (!_initialized || e.Handled) return;
        if (e.Key == Key.Escape && _panelOpen)
        {
            bool fromPanel = FilterPanel.IsKeyboardFocusWithin;
            ClosePanel(focusButton: fromPanel);
            e.Handled = true;
        }
    }

    private void SectionTab_Click(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _suppress || sender is not RadioButton tab) return;
        bool anime = ReferenceEquals(tab, AnimeSectionTab);
        string? target;
        if (_section is "movies" or "anime-movies")
            target = anime ? "anime-movies" : "movies";
        else if (_section is "series" or "anime-series")
            target = anime ? "anime-series" : "series";
        else
        {
            UpdateSectionVisuals();
            return;
        }
        if (target == _section) return;
        SectionChanged?.Invoke(target);
    }

    private void SortBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _suppress) return;
        int sort = SortBox.SelectedIndex;
        if (sort < 0 || sort > 3 || _filter.Sort == sort) return;
        _filter = _filter with { Sort = sort };
        UpdateFilterVisuals();
        Changed?.Invoke(_filter);
    }

    private void RatingChip_Click(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _suppress || sender is not RadioButton chip || chip.Tag is not int rating) return;
        if (_filter.Rating == rating) return;
        _filter = _filter with { Rating = rating };
        UpdateFilterVisuals();
        Changed?.Invoke(_filter);
    }

    private void OptionChip_Click(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _suppress || sender is not ToggleButton chip || chip.Tag is not string value) return;
        bool isGenre = _genreChips.TryGetValue(value, out ToggleButton? genreChip) && ReferenceEquals(genreChip, chip);
        bool isCountry = !isGenre && _countryChips.TryGetValue(value, out ToggleButton? countryChip) && ReferenceEquals(countryChip, chip);
        if (!isGenre && !isCountry) return;
        if (isCountry && !ShowsCountries)
        {
            UpdateFilterVisuals();
            return;
        }

        string[] include = isGenre
            ? _filter.Include ?? Array.Empty<string>()
            : _filter.Yes ?? Array.Empty<string>();
        string[] exclude = isGenre
            ? _filter.Exclude ?? Array.Empty<string>()
            : _filter.No ?? Array.Empty<string>();
        bool country = isCountry;
        string canonical = country ? CountryValue(value) : GenreValue(value);
        if (canonical.Length == 0) return;

        bool? state = chip.IsChecked;
        if (state == true)
        {
            include = CatalogFilterNames.Remove(include, canonical, country).Append(canonical).ToArray();
            exclude = CatalogFilterNames.Remove(exclude, canonical, country);
        }
        else if (state is null)
        {
            exclude = CatalogFilterNames.Remove(exclude, canonical, country).Append(canonical).ToArray();
            include = CatalogFilterNames.Remove(include, canonical, country);
        }
        else
        {
            include = CatalogFilterNames.Remove(include, canonical, country);
            exclude = CatalogFilterNames.Remove(exclude, canonical, country);
        }

        _filter = isGenre
            ? _filter with { Include = include, Exclude = exclude }
            : _filter with { Yes = include, No = exclude };
        if (isCountry) SaveCountries(_section, _filter.Yes, _filter.No);
        UpdateFilterVisuals();
        Changed?.Invoke(_filter);
    }

    private void FreshToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _suppress) return;
        bool fresh = FreshToggle.IsChecked == true;
        if (_filter.Fresh == fresh) return;
        _filter = _filter with { Fresh = fresh };
        UpdateFilterVisuals();
        Changed?.Invoke(_filter);
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _suppress) return;
        bool hadConditions = _filter.Count > 0;
        if (!hadConditions)
        {
            WithSuppressed(() =>
            {
                SetYearInputs(_filter);
                ClearYearError();
            });
            return;
        }
        _filter = new CatalogFilter { Sort = Math.Clamp(_filter.Sort, 0, 3) };
        if (ShowsCountries) _savedCountries.Remove(_section);
        WithSuppressed(() =>
        {
            SetYearInputs(_filter);
            ClearYearError();
            UpdateFilterVisuals();
        });
        Changed?.Invoke(_filter);
    }

    private static string SanitizeYearText(string raw)
    {
        Span<char> digits = stackalloc char[4];
        int count = 0;
        foreach (char ch in raw)
        {
            if (ch < '0' || ch > '9') continue;
            if (count == 4) break;
            digits[count++] = ch;
        }
        return count == 0 ? string.Empty : new string(digits[..count]);
    }

    private static int MaxYear => DateTime.Now.Year + 3;

    private static bool TryParseYear(string? text, out int year)
    {
        if (string.IsNullOrEmpty(text))
        {
            year = 0;
            return true;
        }
        if (text.Length != 4)
        {
            year = 0;
            return false;
        }
        foreach (char ch in text)
        {
            if (ch < '0' || ch > '9')
            {
                year = 0;
                return false;
            }
        }
        int value = int.Parse(text, CultureInfo.InvariantCulture);
        if (value < 1888 || value > MaxYear)
        {
            year = 0;
            return false;
        }
        year = value;
        return true;
    }

    private bool YearTextsMatchFilter()
    {
        string from = _filter.Start > 0 ? _filter.Start.ToString(CultureInfo.InvariantCulture) : string.Empty;
        string to = _filter.End > 0 ? _filter.End.ToString(CultureInfo.InvariantCulture) : string.Empty;
        return YearFromBox.Text == from && YearToBox.Text == to;
    }

    private void TryCommitYears(bool final)
    {
        string fromText = YearFromBox.Text ?? string.Empty;
        string toText = YearToBox.Text ?? string.Empty;
        if (!final && ((fromText.Length > 0 && fromText.Length < 4) || (toText.Length > 0 && toText.Length < 4)))
            return;

        bool fromOk = TryParseYear(fromText, out int start);
        bool toOk = TryParseYear(toText, out int end);
        if (!fromOk || !toOk)
        {
            if (!fromOk) ShowYearError($"Год «от» должен быть от 1888 до {MaxYear}");
            else ShowYearError($"Год «до» должен быть от 1888 до {MaxYear}");
            return;
        }
        if (end > 0 && start > end)
        {
            ShowYearError("Начальный год должен быть не позже конечного");
            return;
        }

        ClearYearError();
        if (_filter.Start == start && _filter.End == end) return;
        _filter = _filter with { Start = start, End = end };
        UpdateFilterVisuals();
        Changed?.Invoke(_filter);
    }

    private void YearBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        e.Handled = e.Text.Any(ch => ch < '0' || ch > '9');
    }

    private void YearBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_initialized || _suppress || sender is not TextBox box) return;
        string raw = box.Text ?? string.Empty;
        string clean = SanitizeYearText(raw);
        if (!string.Equals(clean, raw, StringComparison.Ordinal))
        {
            int caret = box.CaretIndex;
            WithSuppressed(() =>
            {
                box.Text = clean;
                box.CaretIndex = Math.Min(caret, clean.Length);
            });
        }
        string text = box.Text ?? string.Empty;
        if (text.Length > 0 && text.Length < 4) return;
        TryCommitYears(final: false);
    }

    private void YearBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_initialized || _suppress) return;
        if (e.Key == Key.Enter)
        {
            TryCommitYears(final: true);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            bool pending = !YearTextsMatchFilter();
            SetYearInputs(_filter);
            ClearYearError();
            if (!pending) ClosePanel(focusButton: true);
            e.Handled = true;
        }
    }

    private void YearBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_initialized) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!_initialized || _suppress) return;
            if (YearArea.IsKeyboardFocusWithin) return;
            WithSuppressed(() =>
            {
                SetYearInputs(_filter);
                ClearYearError();
            });
        }));
    }
}
