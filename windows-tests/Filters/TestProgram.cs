using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Vesper;

internal static class TestProgram
{
    private static readonly string[] CatalogGenreOptions =
    {
        "Аниме", "Боевик", "Биография", "Военный", "Вестерн", "Детектив", "Детский", "Документальный",
        "Драма", "Игра", "История", "Комедия", "Концерт", "Короткометражка", "Криминал", "Мелодрама",
        "Мультфильм", "Музыка", "Мюзикл", "Новости", "Приключения", "Реальное ТВ", "Семейный", "Спорт",
        "Ток-шоу", "Триллер", "Ужасы", "Фильм-нуар", "Фантастика", "Фэнтези",
    };

    private static int _failures;

    [STAThread]
    private static int Main()
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }

        Run("filter-defaults-contract", FilterDefaultsContract);
        Run("filter-watched-fresh", FilterWatchedFresh);
        Run("filter-rating-year", FilterRatingYear);
        Run("filter-genres-countries", FilterGenresCountries);
        Run("filter-real-names-case-insensitive", FilterRealNamesCaseInsensitive);
        Run("filter-sort", FilterSort);
        Run("filter-combined-and-apply-integration", FilterCombinedAndToolbarIntegration);
        Run("toolbar-configure-silent-and-keeps-panel", ToolbarConfigureSilentAndKeepsPanel);
        Run("toolbar-keeps-focused-year-input-on-update", ToolbarKeepsFocusedYearInputOnUpdate);
        Run("toolbar-year-rating-sort-fresh-reset", ToolbarYearRatingSortFreshReset);
        Run("toolbar-options-cycle-country-dynamic", ToolbarOptionsCycleCountryDynamic);
        Run("toolbar-catalog-genres-no-duplicates", ToolbarCatalogGenresNoDuplicates);
        Run("toolbar-real-names-include-exclude-counter", ToolbarRealNamesIncludeExcludeCounter);
        Run("toolbar-section-switch", ToolbarSectionSwitch);
        Run("toolbar-country-visibility-sections", ToolbarCountryVisibilitySections);
        Run("toolbar-anime-strips-hidden-countries", ToolbarAnimeStripsHiddenCountries);
        Run("toolbar-anime-roundtrip-keeps-country", ToolbarAnimeRoundtripKeepsCountry);
        Run("toolbar-native-checked-visuals-after-reconfigure", ToolbarNativeCheckedVisualsAfterReconfigure);
        Run("toolbar-layout-1024", ToolbarLayoutAt1024);
        Run("toolbar-layout-1024-anime", ToolbarLayoutAt1024Anime);

        Console.WriteLine(_failures == 0 ? "ALL PASS" : _failures + " FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            Console.WriteLine("PASS " + name);
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine("FAIL " + name + ": " + ex);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static Film MakeFilm(
        string id,
        string title,
        int year,
        double rating,
        string[]? genres = null,
        string[]? countries = null) =>
        new(id, title, title, year, false, false, string.Empty, string.Empty, string.Empty, rating)
        {
            Genres = genres ?? Array.Empty<string>(),
            Countries = countries ?? Array.Empty<string>(),
        };

    private static bool Same(string[] actual, params string[] expected) =>
        actual.SequenceEqual(expected, StringComparer.Ordinal);

    private static void FilterDefaultsContract()
    {
        CatalogFilter filter = new();
        Assert(filter.Start == 0 && filter.End == 0 && filter.Rating == 0 && filter.Sort == 0, "numeric defaults");
        Assert(!filter.Fresh, "fresh default");
        Assert(filter.Include is { Length: 0 } && filter.Exclude is { Length: 0 } &&
               filter.Yes is { Length: 0 } && filter.No is { Length: 0 }, "empty array defaults");
        Assert(filter.Count == 0, "count default");

        Assert(typeof(CatalogFilter).GetProperty("Ready") == null, "Ready property must be removed");
        MethodInfo? apply = typeof(CatalogFilter).GetMethod(
            "Apply",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert(apply is not null, "Apply method missing");
        ParameterInfo[] parameters = apply!.GetParameters();
        Assert(parameters.Length == 2, "Apply must take two parameters");
        Assert(parameters[0].ParameterType == typeof(IEnumerable<Film>), "first parameter must be IEnumerable<Film>");
        Assert(parameters[1].ParameterType == typeof(Func<string, bool>), "second parameter must be Func<string,bool>");
        Assert(apply.ReturnType == typeof(IReadOnlyList<Film>), "Apply return type");

        Film[] films = { MakeFilm("1", "Первый", 2000, 7), MakeFilm("2", "Второй", 2001, 8) };
        IReadOnlyList<Film> all = new CatalogFilter().Apply(films, _ => throw new Exception("watched must not run"));
        Assert(all.Select(f => f.Id).SequenceEqual(new[] { "1", "2" }), "default apply keeps all in order");
    }

    private static void FilterWatchedFresh()
    {
        Film[] films =
        {
            MakeFilm("a", "Альфа", 2000, 7),
            MakeFilm("b", "Бета", 2001, 7),
            MakeFilm("c", "Гамма", 2002, 7),
        };
        HashSet<string> watched = new(StringComparer.Ordinal) { "a", "c" };
        List<string> calls = new();
        IReadOnlyList<Film> fresh = new CatalogFilter { Fresh = true }
            .Apply(films, id => { calls.Add(id); return watched.Contains(id); });
        Assert(fresh.Select(f => f.Id).SequenceEqual(new[] { "b" }), "fresh filters watched ids");
        Assert(calls.SequenceEqual(new[] { "a", "b", "c" }), "watched must be called with film ids");

        IReadOnlyList<Film> all = new CatalogFilter().Apply(films, _ => true);
        Assert(all.Count == 3, "fresh off keeps watched films");
    }

    private static void FilterRatingYear()
    {
        Film[] films =
        {
            MakeFilm("zero", "Нулевой", 0, 0),
            MakeFilm("a", "Старый", 1990, 6.5),
            MakeFilm("b", "Средний", 2000, 8.0),
            MakeFilm("c", "Новый", 2010, 9.1),
        };
        Assert(new CatalogFilter { Rating = 8 }.Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "b", "c" }),
            "rating threshold inclusive");
        Assert(new CatalogFilter { Rating = 0 }.Apply(films, _ => false).Count == 4, "rating zero keeps all");
        Assert(new CatalogFilter { Start = 2000 }.Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "b", "c" }),
            "start inclusive and drops year zero");
        Assert(new CatalogFilter { End = 2000 }.Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "a", "b" }),
            "end inclusive and drops year zero");
        Assert(new CatalogFilter { Start = 1995, End = 2005 }.Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "b" }),
            "year range");
        Assert(new CatalogFilter { Start = 2000, End = 2000 }.Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "b" }),
            "single year range");
    }

    private static void FilterGenresCountries()
    {
        Film[] films =
        {
            MakeFilm("1", "Один", 2000, 7, new[] { "Драма", "Мелодрама" }, new[] { "Россия", "Франция" }),
            MakeFilm("2", "Два", 2001, 7, new[] { "Комедия" }, new[] { "США" }),
            MakeFilm("3", "Три", 2002, 7, new[] { "Драма" }, new[] { "США", "Канада" }),
            MakeFilm("4", "Четыре", 2003, 7, Array.Empty<string>(), Array.Empty<string>()),
        };
        Assert(new CatalogFilter { Include = new[] { "Драма", "Комедия" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "1", "2", "3" }), "include any");
        Assert(new CatalogFilter { Include = new[] { "Драма" }, Exclude = new[] { "Мелодрама" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "3" }), "exclude overrides include");
        Assert(new CatalogFilter { Exclude = new[] { "Комедия" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "1", "3", "4" }), "exclude genre");
        Assert(new CatalogFilter { Yes = new[] { "США" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "2", "3" }), "country yes");
        Assert(new CatalogFilter { Yes = new[] { "США", "Франция" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "1", "2", "3" }), "country yes any");
        Assert(new CatalogFilter { Yes = new[] { "США" }, No = new[] { "Канада" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "2" }), "country no overrides yes");
        Assert(new CatalogFilter { Include = new[] { "Драма" }, Yes = new[] { "США" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "3" }), "genre and country both apply");
        Assert(new CatalogFilter { No = new[] { "США" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "1", "4" }), "country no only");
        Assert(new CatalogFilter { Include = new[] { "драма" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "1", "3" }), "genre comparison ignores case");
        Assert(new CatalogFilter { Exclude = new[] { "ДРАМА" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "2", "4" }), "genre exclude ignores case");
        Assert(new CatalogFilter { Yes = new[] { "сша" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "2", "3" }), "country comparison ignores case");
        Assert(new CatalogFilter { No = new[] { "канада" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "1", "2", "4" }), "country exclude ignores case");
    }

    private static void FilterRealNamesCaseInsensitive()
    {
        Film[] films =
        {
            MakeFilm("short", "Короткая", 2020, 7, new[] { "Короткометражка" }, new[] { "Корея Южная" }),
            MakeFilm("short-lower", "Короткая два", 2021, 7, new[] { "короткометражка" }, new[] { "корея южная" }),
            MakeFilm("reality", "Реальное ТВ", 2019, 7, new[] { "Реальное ТВ" }, new[] { "Россия" }),
            MakeFilm("reality-lower", "Реалити", 2019, 7, new[] { "реальное тв" }, new[] { "Россия" }),
            MakeFilm("anime", "Аниме", 2018, 7, new[] { "аниме" }, new[] { "Япония" }),
            MakeFilm("drama", "Драма", 2017, 7, new[] { "Драма" }, new[] { "Франция" }),
        };
        string[] expectedShort = { "short", "short-lower" };
        string[] expectedReality = { "reality", "reality-lower" };
        string[] withoutShort = { "reality", "reality-lower", "anime", "drama" };
        string[] withoutReality = { "short", "short-lower", "anime", "drama" };

        Assert(new CatalogFilter { Include = new[] { "Короткометражка" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(expectedShort), "real short genre include");
        Assert(new CatalogFilter { Include = new[] { "Короткий метр" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(expectedShort), "legacy short genre alias include");
        Assert(new CatalogFilter { Exclude = new[] { "Короткометражка" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(withoutShort), "real short genre exclude");
        Assert(new CatalogFilter { Exclude = new[] { "Короткий метр" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(withoutShort), "legacy short genre alias exclude");

        Assert(new CatalogFilter { Include = new[] { "Реальное ТВ" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(expectedReality), "real reality genre include");
        Assert(new CatalogFilter { Include = new[] { "Реалити" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(expectedReality), "legacy reality genre alias include");
        Assert(new CatalogFilter { Exclude = new[] { "Реальное ТВ" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(withoutReality), "real reality genre exclude");
        Assert(new CatalogFilter { Exclude = new[] { "Реалити" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(withoutReality), "legacy reality genre alias exclude");

        Assert(new CatalogFilter { Include = new[] { "Аниме" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "anime" }), "anime genre case-insensitive");
        Assert(new CatalogFilter { Include = new[] { "аниме" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "anime" }), "anime genre lower-case filter");
        Assert(new CatalogFilter { Exclude = new[] { "Аниме" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "short", "short-lower", "reality", "reality-lower", "drama" }),
            "anime genre exclude");

        Assert(new CatalogFilter { Yes = new[] { "Корея Южная" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(expectedShort), "server country key include");
        Assert(new CatalogFilter { Yes = new[] { "Южная Корея" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(expectedShort), "natural country label include");
        Assert(new CatalogFilter { Yes = new[] { "корея южная" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(expectedShort), "country include ignores case");
        Assert(new CatalogFilter { No = new[] { "Корея Южная" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(withoutShort), "server country key exclude");
        Assert(new CatalogFilter { No = new[] { "Южная Корея" } }
            .Apply(films, _ => false).Select(f => f.Id).SequenceEqual(withoutShort), "natural country label exclude");

        CatalogFilter combined = new()
        {
            Include = new[] { "Короткий метр", "Короткометражка", "короткометражка" },
            Yes = new[] { "Южная Корея", "Корея Южная", "корея южная" },
        };
        Assert(combined.Count == 2, "count deduplicates equivalent names ignoring case and aliases");
        Assert(combined.Apply(films, _ => false).Select(f => f.Id).SequenceEqual(expectedShort), "combined alias filter");
    }

    private static void FilterSort()
    {
        Film[] films =
        {
            MakeFilm("a", "яблоко", 2000, 7.0),
            MakeFilm("b", "Арбуз", 2010, 9.0),
            MakeFilm("c", "Банан", 2010, 7.0),
            MakeFilm("d", "апельсин", 1990, 9.0),
        };
        Assert(new CatalogFilter { Sort = 0 }.Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "a", "b", "c", "d" }),
            "sort 0 keeps input order");
        Assert(new CatalogFilter { Sort = 1 }.Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "b", "c", "a", "d" }),
            "sort 1 by year desc stable");
        Assert(new CatalogFilter { Sort = 2 }.Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "b", "d", "a", "c" }),
            "sort 2 by rating desc stable");
        Assert(new CatalogFilter { Sort = 3 }.Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "d", "b", "c", "a" }),
            "sort 3 by title ignore case");
        Assert(new CatalogFilter { Sort = 99 }.Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "a", "b", "c", "d" }),
            "unknown sort falls back to input order");
    }

    private static void FilterCombinedAndToolbarIntegration()
    {
        Film[] films =
        {
            MakeFilm("1", "Старый боевик", 1995, 7.2, new[] { "Боевик" }, new[] { "США" }),
            MakeFilm("2", "Новая драма", 2015, 8.4, new[] { "Драма" }, new[] { "Россия" }),
            MakeFilm("3", "Свежая драма", 2020, 7.8, new[] { "Драма" }, new[] { "Россия" }),
            MakeFilm("4", "Другая драма", 2021, 9.0, new[] { "Драма" }, new[] { "Франция" }),
        };
        CatalogFilter filter = new()
        {
            Start = 2010,
            End = 2021,
            Rating = 8,
            Sort = 1,
            Fresh = true,
            Include = new[] { "Драма" },
            Yes = new[] { "Россия", "Франция" },
        };
        HashSet<string> watched = new() { "3" };
        IReadOnlyList<Film> result = filter.Apply(films, id => watched.Contains(id));
        Assert(result.Select(f => f.Id).SequenceEqual(new[] { "4", "2" }), "combined filter and sort");
        Assert(filter.Count == 6, "count includes arrays, year, rating, fresh; excludes sort");

        using ToolbarHost host = new();
        List<CatalogFilter> changed = new();
        host.Toolbar.Changed += value => changed.Add(value);
        host.Toolbar.Configure("movies", new CatalogFilter(), films);
        host.OpenPanel();
        ToggleButton drama = host.Chip("GenrePanel", "Драма");
        Assert(host.Find<RadioButton>("RegularSectionTab").Content as string == "Фильмы", "movies tab label");
        drama.IsChecked = true;
        host.Click(drama);
        Assert(changed.Count == 1 && Same(changed[0].Include, "Драма"), "chip produces filter");
        IReadOnlyList<Film> applied = changed[0].Apply(films, _ => false);
        Assert(applied.Count == 3 && applied.All(f => f.Genres.Contains("Драма")), "toolbar filter applies to films");
    }

    private static void ToolbarConfigureSilentAndKeepsPanel()
    {
        using ToolbarHost host = new();
        CatalogToolbar toolbar = host.Toolbar;
        List<CatalogFilter> changed = new();
        List<string> sections = new();
        toolbar.Changed += value => changed.Add(value);
        toolbar.SectionChanged += target => sections.Add(target);

        Film[] films = { MakeFilm("1", "Фильм", 2010, 7.5, new[] { "Драма" }, new[] { "Россия" }) };
        CatalogFilter configured = new()
        {
            Start = 1990,
            End = 2020,
            Rating = 7,
            Sort = 2,
            Fresh = true,
            Include = new[] { "Драма" },
        };
        toolbar.Configure("movies", configured, films);
        Assert(changed.Count == 0 && sections.Count == 0, "Configure must not raise events");
        Assert(host.Find<ComboBox>("SortBox").SelectedIndex == 2, "sort reflected");
        Assert(host.Find<TextBox>("YearFromBox").Text == "1990", "start year reflected");
        Assert(host.Find<TextBox>("YearToBox").Text == "2020", "end year reflected");
        Assert(host.Find<ToggleButton>("FreshToggle").IsChecked == true, "fresh reflected");
        Assert((string?)host.Find<ToggleButton>("FiltersButton").Tag == "4", "filter count badge reflected");
        Assert(host.Find<Border>("FilterPanel").Visibility == Visibility.Collapsed, "panel closed by default");

        host.OpenPanel();
        Assert(host.Find<Border>("FilterPanel").Visibility == Visibility.Visible, "panel opens on click");
        Assert(changed.Count == 0 && sections.Count == 0, "opening panel must not raise events");

        Film[] updated = films.Append(MakeFilm("2", "Второй", 2021, 8.0, new[] { "Комедия" }, new[] { "США" })).ToArray();
        toolbar.Configure("movies", configured, updated);
        Assert(host.Find<Border>("FilterPanel").Visibility == Visibility.Visible, "Configure must keep open panel");
        Assert(changed.Count == 0 && sections.Count == 0, "Configure with open panel stays silent");
    }

    private static void ToolbarKeepsFocusedYearInputOnUpdate()
    {
        using ToolbarHost host = new();
        CatalogToolbar toolbar = host.Toolbar;
        List<CatalogFilter> changed = new();
        toolbar.Changed += value => changed.Add(value);
        toolbar.Configure("movies", new CatalogFilter(), Array.Empty<Film>());
        host.OpenPanel();

        TextBox from = host.Find<TextBox>("YearFromBox");
        TextBox to = host.Find<TextBox>("YearToBox");
        Assert(host.FocusControl(from), "year input could not take keyboard focus");
        from.Text = "20";
        from.CaretIndex = 1;
        Assert(changed.Count == 0, "incomplete year must not emit filter");

        toolbar.Configure("movies", new CatalogFilter { Start = 2000 }, new[] { MakeFilm("1", "Фильм", 2005, 7) });
        Assert(host.Find<Border>("FilterPanel").Visibility == Visibility.Visible, "panel must stay open during data update");
        Assert(from.Text == "20", "focused year text must not be overwritten");
        Assert(from.CaretIndex == 1, "caret in open input must be preserved");
        Assert(from.IsKeyboardFocused, "focus must stay in the open input");
        Assert(changed.Count == 0, "data update while typing must stay silent");

        Assert(host.FocusControl(host.Find<ToggleButton>("FreshToggle")), "could not move focus");
        Pump();
        Assert(from.Text == "2000", "invalid pending input reverts to filter on blur");

        toolbar.Configure("movies", new CatalogFilter(), Array.Empty<Film>());
        Assert(from.Text == "" && to.Text == "", "unfocused inputs sync from filter");
    }

    private static void ToolbarYearRatingSortFreshReset()
    {
        using ToolbarHost host = new();
        CatalogToolbar toolbar = host.Toolbar;
        List<CatalogFilter> changed = new();
        toolbar.Changed += value => changed.Add(value);
        toolbar.Configure("movies", new CatalogFilter(), Array.Empty<Film>());
        host.OpenPanel();

        TextBox from = host.Find<TextBox>("YearFromBox");
        TextBox to = host.Find<TextBox>("YearToBox");
        TextBlock error = host.Find<TextBlock>("YearErrorText");
        ToggleButton fresh = host.Find<ToggleButton>("FreshToggle");
        ToggleButton filtersButton = host.Find<ToggleButton>("FiltersButton");
        ComboBox sort = host.Find<ComboBox>("SortBox");

        from.Text = "2000";
        Assert(changed.Count == 1 && changed[^1].Start == 2000 && changed[^1].End == 0, "start year change");
        to.Text = "2010";
        Assert(changed.Count == 2 && changed[^1].Start == 2000 && changed[^1].End == 2010, "end year change");
        from.Text = "2020";
        Assert(changed.Count == 2, "inverted range must not emit filter");
        Assert(error.Visibility == Visibility.Visible, "inverted range shows error");
        to.Text = "2025";
        Assert(changed.Count == 3 && changed[^1].Start == 2020 && changed[^1].End == 2025, "range corrected");
        Assert(error.Visibility == Visibility.Collapsed, "error clears after correction");
        from.Text = "";
        Assert(changed.Count == 4 && changed[^1].Start == 0 && changed[^1].End == 2025, "empty start means open range");

        RadioButton rating8 = host.Rating("От 8");
        rating8.IsChecked = true;
        host.Click(rating8);
        Assert(changed.Count == 5 && changed[^1].Rating == 8, "rating chip");

        sort.SelectedIndex = 3;
        Assert(changed.Count == 6 && changed[^1].Sort == 3, "sort selection");

        fresh.IsChecked = true;
        host.Click(fresh);
        Assert(changed.Count == 7 && changed[^1].Fresh, "fresh toggle");
        Assert((string?)filtersButton.Tag == "3", "count includes open end, rating and fresh");

        Button reset = host.Find<Button>("ResetButton");
        host.Click(reset);
        Assert(changed.Count == 8, "reset emits filter");
        CatalogFilter result = changed[^1];
        Assert(result.Start == 0 && result.End == 0 && result.Rating == 0 && !result.Fresh, "reset clears conditions");
        Assert(result.Include.Length == 0 && result.Exclude.Length == 0 && result.Yes.Length == 0 && result.No.Length == 0, "reset clears arrays");
        Assert(result.Sort == 3, "reset keeps chosen sort");
        Assert(sort.SelectedIndex == 3, "sort box still shows chosen sort");
        Assert(from.Text == "" && to.Text == "", "reset clears year inputs");
        Assert(fresh.IsChecked == false, "reset clears fresh toggle");
        Assert(host.Rating("Любой").IsChecked == true, "reset selects any rating");
        Assert(filtersButton.Tag is null, "reset clears count badge");
        Assert(host.Find<Border>("FilterPanel").Visibility == Visibility.Visible, "reset keeps filter panel open");
    }

    private static void ToolbarOptionsCycleCountryDynamic()
    {
        using ToolbarHost host = new();
        CatalogToolbar toolbar = host.Toolbar;
        List<CatalogFilter> changed = new();
        toolbar.Changed += value => changed.Add(value);
        toolbar.Configure("movies", new CatalogFilter(), Array.Empty<Film>());
        host.OpenPanel();

        WrapPanel genrePanel = host.Find<WrapPanel>("GenrePanel");
        WrapPanel countryPanel = host.Find<WrapPanel>("CountryPanel");
        Assert(genrePanel.Children.OfType<ToggleButton>().Count() >= 20, "enough genre options before pagination");
        Assert(countryPanel.Children.OfType<ToggleButton>().Count() >= 20, "enough country options before pagination");

        ToggleButton drama = host.Chip("GenrePanel", "Драма");
        ToggleButton russia = host.Chip("CountryPanel", "Россия");
        ToggleButton filtersButton = host.Find<ToggleButton>("FiltersButton");
        TextBlock genreSummary = host.Find<TextBlock>("GenreSummaryText");
        TextBlock countrySummary = host.Find<TextBlock>("CountrySummaryText");

        RealClick(drama);
        Assert(changed.Count == 1 && Same(changed[^1].Include, "Драма") && changed[^1].Exclude.Length == 0, "include genre");
        Assert((string?)filtersButton.Tag == "1" && genreSummary.Text.Contains("Драма"), "include summary and count");
        Assert(drama.IsChecked == true, "included chip state");

        RealClick(drama);
        Assert(changed.Count == 2 && changed[^1].Include.Length == 0 && Same(changed[^1].Exclude, "Драма"), "exclude genre");
        Assert(genreSummary.Text == "\u2212Драма", "exclude summary");
        Assert(drama.IsChecked is null, "excluded chip state");

        RealClick(drama);
        Assert(changed.Count == 3 && changed[^1].Include.Length == 0 && changed[^1].Exclude.Length == 0, "clear genre");
        Assert(genreSummary.Text == "все" && filtersButton.Tag is null, "cleared summary and badge");
        Assert(drama.IsChecked == false, "neutral chip state");

        RealClick(russia);
        Assert(changed.Count == 4 && Same(changed[^1].Yes, "Россия") && changed[^1].No.Length == 0, "include country");
        RealClick(russia);
        Assert(changed.Count == 5 && changed[^1].Yes.Length == 0 && Same(changed[^1].No, "Россия"), "exclude country");
        Assert(countrySummary.Text == "\u2212Россия", "country exclude summary");

        Film[] films =
        {
            MakeFilm("x", "X", 2020, 8.0, new[] { "Свой жанр" }, new[] { "Своя страна" }),
        };
        CatalogFilter configured = new()
        {
            Include = new[] { "Неизвестный жанр" },
            Yes = new[] { "Атлантида" },
        };
        toolbar.Configure("movies", configured, films);
        Assert(changed.Count == 5, "Configure stays silent when options grow");
        Assert(host.Chip("GenrePanel", "Свой жанр") is not null, "film genre added to options");
        Assert(host.Chip("GenrePanel", "Неизвестный жанр") is not null, "selected genre kept in options");
        Assert(host.Chip("CountryPanel", "Своя страна") is not null, "film country added to options");
        Assert(host.Chip("CountryPanel", "Атлантида") is not null, "selected country kept in options");
        Assert(host.Chip("GenrePanel", "Неизвестный жанр").IsChecked == true, "selected genre shown as included");
        Assert(host.Chip("CountryPanel", "Атлантида").IsChecked == true, "selected country shown as included");
        Assert(host.Chip("GenrePanel", "Свой жанр").IsChecked == false, "unselected new genre neutral");
    }

    private static void ToolbarCatalogGenresNoDuplicates()
    {
        using ToolbarHost host = new();
        CatalogToolbar toolbar = host.Toolbar;
        List<CatalogFilter> changed = new();
        toolbar.Changed += value => changed.Add(value);
        toolbar.Configure("movies", new CatalogFilter(), Array.Empty<Film>());
        host.OpenPanel();

        WrapPanel genrePanel = host.Find<WrapPanel>("GenrePanel");
        WrapPanel countryPanel = host.Find<WrapPanel>("CountryPanel");
        string[] genreLabels = genrePanel.Children.OfType<ToggleButton>().Select(chip => chip.Content as string ?? string.Empty).ToArray();
        string[] countryLabels = countryPanel.Children.OfType<ToggleButton>().Select(chip => chip.Content as string ?? string.Empty).ToArray();

        Assert(genreLabels.Length == CatalogGenreOptions.Length, "genre options count matches catalog option genre list: " + genreLabels.Length);
        foreach (string expected in CatalogGenreOptions)
            Assert(genreLabels.Count(value => string.Equals(value, expected, StringComparison.OrdinalIgnoreCase)) == 1,
                "catalog genre option missing or duplicated: " + expected);
        Assert(genreLabels.Distinct(StringComparer.OrdinalIgnoreCase).Count() == genreLabels.Length, "no duplicate genre labels ignoring case");
        Assert(genreLabels.Contains("Короткометражка") && !genreLabels.Contains("Короткий метр"), "real short genre label replaces stale label");
        Assert(genreLabels.Contains("Реальное ТВ") && !genreLabels.Contains("Реалити"), "real reality genre label replaces stale label");
        Assert(countryLabels.Contains("Южная Корея") && !countryLabels.Contains("Корея Южная"), "Korea uses natural Russian display label");
        Assert(countryLabels.Distinct(StringComparer.OrdinalIgnoreCase).Count() == countryLabels.Length, "no duplicate country labels ignoring case");

        ToggleButton korea = host.Chip("CountryPanel", "Южная Корея");
        Assert((string?)korea.Tag == "Корея Южная", "Korea chip stores catalog server key");

        Film[] films =
        {
            MakeFilm("a", "A", 2020, 7,
                new[] { "короткометражка", "Короткий метр", "реалити", "аниме", "драма" },
                new[] { "корея южная", "Южная Корея", "Корея Южная" }),
            MakeFilm("b", "B", 2020, 7,
                new[] { "Короткометражка", "Реальное ТВ", "Аниме", "Драма" },
                new[] { "Корея Южная" }),
            MakeFilm("c", "C", 2020, 7, new[] { "Свой жанр" }, new[] { "Своя страна" }),
            MakeFilm("d", "D", 2020, 7, new[] { "свой жанр" }, new[] { "своя страна" }),
        };
        CatalogFilter configured = new()
        {
            Include = new[] { "Короткий метр", "реалити", "аниме" },
            Yes = new[] { "Южная Корея" },
        };
        toolbar.Configure("movies", configured, films);
        Assert(changed.Count == 0, "Configure with real and alias names stays silent");

        genreLabels = genrePanel.Children.OfType<ToggleButton>().Select(chip => chip.Content as string ?? string.Empty).ToArray();
        countryLabels = countryPanel.Children.OfType<ToggleButton>().Select(chip => chip.Content as string ?? string.Empty).ToArray();
        Assert(genreLabels.Length == CatalogGenreOptions.Length + 1, "known film genres merge into canonical options");
        Assert(genreLabels.Count(value => string.Equals(value, "Свой жанр", StringComparison.OrdinalIgnoreCase)) == 1, "unknown film genre deduplicates ignoring case");
        Assert(genreLabels.Count(value => string.Equals(value, "Аниме", StringComparison.OrdinalIgnoreCase)) == 1, "anime genre is not duplicated");
        Assert(countryLabels.Count(value => string.Equals(value, "Южная Корея", StringComparison.OrdinalIgnoreCase)) == 1, "Korea options are not duplicated");
        Assert(countryLabels.Count(value => string.Equals(value, "Своя страна", StringComparison.OrdinalIgnoreCase)) == 1, "unknown film country deduplicates ignoring case");
        Assert(!countryLabels.Contains("Корея Южная"), "server Korea key never becomes a second option");

        ToggleButton shortChip = host.Chip("GenrePanel", "Короткометражка");
        ToggleButton realityChip = host.Chip("GenrePanel", "Реальное ТВ");
        ToggleButton animeChip = host.Chip("GenrePanel", "Аниме");
        Assert((string?)shortChip.Tag == "Короткометражка" && shortChip.IsChecked == true, "short genre alias selects canonical chip");
        Assert((string?)realityChip.Tag == "Реальное ТВ" && realityChip.IsChecked == true, "reality genre alias selects canonical chip");
        Assert((string?)animeChip.Tag == "Аниме" && animeChip.IsChecked == true, "anime alias selects canonical chip");
        Assert(host.Chip("CountryPanel", "Южная Корея").IsChecked == true, "natural Korea alias selects chip");

        TextBlock genreSummary = host.Find<TextBlock>("GenreSummaryText");
        TextBlock countrySummary = host.Find<TextBlock>("CountrySummaryText");
        ToggleButton filtersButton = host.Find<ToggleButton>("FiltersButton");
        Assert(genreSummary.Text.Contains("Короткометражка") && genreSummary.Text.Contains("Реальное ТВ") && genreSummary.Text.Contains("Аниме"),
            "genre summary uses canonical names: " + genreSummary.Text);
        Assert(countrySummary.Text == "+Южная Корея", "country summary uses natural label: " + countrySummary.Text);
        Assert((string?)filtersButton.Tag == "4", "counter reflects unique selected conditions");
    }

    private static void ToolbarRealNamesIncludeExcludeCounter()
    {
        using ToolbarHost host = new();
        CatalogToolbar toolbar = host.Toolbar;
        List<CatalogFilter> changed = new();
        toolbar.Changed += value => changed.Add(value);
        Film[] films =
        {
            MakeFilm("short", "Короткая", 2020, 7, new[] { "Короткометражка" }, new[] { "Корея Южная" }),
            MakeFilm("reality", "Реальное ТВ", 2020, 7, new[] { "Реальное ТВ" }, new[] { "Россия" }),
            MakeFilm("other", "Другое", 2020, 7, new[] { "Драма" }, new[] { "США" }),
        };
        toolbar.Configure("movies", new CatalogFilter(), films);
        host.OpenPanel();

        ToggleButton filtersButton = host.Find<ToggleButton>("FiltersButton");
        TextBlock genreSummary = host.Find<TextBlock>("GenreSummaryText");
        TextBlock countrySummary = host.Find<TextBlock>("CountrySummaryText");

        ToggleButton shortChip = host.Chip("GenrePanel", "Короткометражка");
        Assert((string?)shortChip.Tag == "Короткометражка", "short genre chip stores catalog value");
        RealClick(shortChip);
        Assert(changed.Count == 1 && Same(changed[^1].Include, "Короткометражка") && changed[^1].Exclude.Length == 0, "short genre include uses real value");
        Assert((string?)filtersButton.Tag == "1" && genreSummary.Text == "+Короткометражка", "short genre include counter and summary");
        Assert(changed[^1].Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "short" }), "short genre include filters local films");
        RealClick(shortChip);
        Assert(changed.Count == 2 && changed[^1].Include.Length == 0 && Same(changed[^1].Exclude, "Короткометражка"), "short genre exclude uses real value");
        Assert((string?)filtersButton.Tag == "1" && genreSummary.Text == "\u2212Короткометражка", "short genre exclude counter and summary");
        Assert(changed[^1].Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "reality", "other" }), "short genre exclude filters local films");
        RealClick(shortChip);
        Assert(changed.Count == 3 && changed[^1].Include.Length == 0 && changed[^1].Exclude.Length == 0 && filtersButton.Tag is null && genreSummary.Text == "все",
            "short genre clears");

        ToggleButton realityChip = host.Chip("GenrePanel", "Реальное ТВ");
        Assert((string?)realityChip.Tag == "Реальное ТВ", "reality genre chip stores catalog value");
        RealClick(realityChip);
        Assert(changed.Count == 4 && Same(changed[^1].Include, "Реальное ТВ"), "reality genre include uses real value");
        Assert(changed[^1].Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "reality" }), "reality genre include filters local films");
        RealClick(realityChip);
        Assert(changed.Count == 5 && changed[^1].Include.Length == 0 && Same(changed[^1].Exclude, "Реальное ТВ"), "reality genre exclude uses real value");
        Assert(changed[^1].Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "short", "other" }), "reality genre exclude filters local films");
        RealClick(realityChip);
        Assert(changed.Count == 6 && changed[^1].Include.Length == 0 && changed[^1].Exclude.Length == 0, "reality genre clears");

        WrapPanel countryPanel = host.Find<WrapPanel>("CountryPanel");
        string[] countryLabels = countryPanel.Children.OfType<ToggleButton>().Select(chip => chip.Content as string ?? string.Empty).ToArray();
        Assert(countryLabels.Contains("Южная Корея") && !countryLabels.Contains("Корея Южная"), "country button label stays natural");
        ToggleButton korea = host.Chip("CountryPanel", "Южная Корея");
        Assert((string?)korea.Tag == "Корея Южная", "Korea chip stores server key");
        RealClick(korea);
        Assert(changed.Count == 7 && Same(changed[^1].Yes, "Корея Южная") && changed[^1].No.Length == 0, "Korea include uses server key");
        Assert((string?)filtersButton.Tag == "1" && countrySummary.Text == "+Южная Корея", "Korea include counter and natural summary");
        Assert(changed[^1].Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "short" }), "Korea include filters local films");
        RealClick(korea);
        Assert(changed.Count == 8 && changed[^1].Yes.Length == 0 && Same(changed[^1].No, "Корея Южная"), "Korea exclude uses server key");
        Assert((string?)filtersButton.Tag == "1" && countrySummary.Text == "\u2212Южная Корея", "Korea exclude counter and natural summary");
        Assert(changed[^1].Apply(films, _ => false).Select(f => f.Id).SequenceEqual(new[] { "reality", "other" }), "Korea exclude filters local films");
        RealClick(korea);
        Assert(changed.Count == 9 && changed[^1].Yes.Length == 0 && changed[^1].No.Length == 0 && filtersButton.Tag is null, "Korea clears");

        CatalogFilter configured = new()
        {
            Include = new[] { "Реальное ТВ" },
            Exclude = new[] { "Короткометражка" },
            Yes = new[] { "Корея Южная" },
            No = new[] { "Россия" },
        };
        toolbar.Configure("movies", configured, films);
        Assert(changed.Count == 9, "Configure with real values stays silent");
        Assert(host.Chip("GenrePanel", "Реальное ТВ").IsChecked == true, "real included genre chip checked");
        Assert(host.Chip("GenrePanel", "Короткометражка").IsChecked is null, "real excluded genre chip indeterminate");
        Assert(host.Chip("CountryPanel", "Южная Корея").IsChecked == true, "real included country chip checked");
        Assert(host.Chip("CountryPanel", "Россия").IsChecked is null, "real excluded country chip indeterminate");
        Assert(genreSummary.Text == "+Реальное ТВ, \u2212Короткометражка", "genre summary uses real names");
        Assert(countrySummary.Text == "+Южная Корея, \u2212Россия", "country summary uses natural labels");
        Assert((string?)filtersButton.Tag == "4", "counter counts real selected conditions");
    }

    private static void ToolbarSectionSwitch()
    {
        using ToolbarHost host = new();
        CatalogToolbar toolbar = host.Toolbar;
        List<string> sections = new();
        List<CatalogFilter> changed = new();
        toolbar.SectionChanged += target => sections.Add(target);
        toolbar.Changed += value => changed.Add(value);

        RadioButton regular = host.Find<RadioButton>("RegularSectionTab");
        RadioButton anime = host.Find<RadioButton>("AnimeSectionTab");
        Border switcher = host.Find<Border>("SectionSwitchHost");

        toolbar.Configure("movies", new CatalogFilter(), Array.Empty<Film>());
        Assert(switcher.Visibility == Visibility.Visible, "section switch visible for movies");
        Assert(regular.Content as string == "Фильмы" && anime.Content as string == "Аниме", "movies labels");
        Assert(regular.IsChecked == true && anime.IsChecked == false, "movies active");
        anime.IsChecked = true;
        host.Click(anime);
        Assert(sections.SequenceEqual(new[] { "anime-movies" }), "movies to anime-movies");

        toolbar.Configure("anime-movies", new CatalogFilter(), Array.Empty<Film>());
        Assert(anime.IsChecked == true && regular.IsChecked == false, "anime-movies active");
        anime.IsChecked = true;
        host.Click(anime);
        Assert(sections.Count == 1, "clicking active anime tab is silent");
        regular.IsChecked = true;
        host.Click(regular);
        Assert(sections.SequenceEqual(new[] { "anime-movies", "movies" }), "anime-movies to movies");

        toolbar.Configure("series", new CatalogFilter(), Array.Empty<Film>());
        Assert(regular.Content as string == "Сериалы" && anime.Content as string == "Аниме", "series labels");
        Assert(regular.IsChecked == true, "series active");
        anime.IsChecked = true;
        host.Click(anime);
        Assert(sections[^1] == "anime-series", "series to anime-series");

        toolbar.Configure("anime-series", new CatalogFilter(), Array.Empty<Film>());
        regular.IsChecked = true;
        host.Click(regular);
        Assert(sections[^1] == "series", "anime-series to series");
        Assert(changed.Count == 0, "section switching must not raise Changed");

        toolbar.Configure("search", new CatalogFilter(), Array.Empty<Film>());
        Assert(switcher.Visibility == Visibility.Collapsed, "section switch hidden outside catalog sections");
    }

    private static void ToolbarCountryVisibilitySections()
    {
        using ToolbarHost host = new();
        CatalogToolbar toolbar = host.Toolbar;
        Film[] films =
        {
            MakeFilm("1", "Фильм", 2010, 7.5, new[] { "Драма" }, new[] { "Россия" }),
        };
        host.OpenPanel();

        string[] countryParts = { "CountryArea", "CountryHeader", "CountrySummaryText", "CountryScroll", "CountryPanel" };
        foreach (string section in new[] { "anime", "anime-movies", "anime-series" })
        {
            toolbar.Configure(section, new CatalogFilter(), films);
            Pump();
            host.Window.UpdateLayout();
            Pump();
            foreach (string part in countryParts)
                Assert(host.Find<FrameworkElement>(part).Visibility == Visibility.Collapsed, section + " hides " + part);
            Assert(!host.Find<FrameworkElement>("CountryScroll").IsVisible, section + " country block not visible");
            Assert(host.Find<FrameworkElement>("CountrySummaryText").Visibility == Visibility.Collapsed, section + " hides country summary");
            Assert(host.Find<FrameworkElement>("OptionHint").Visibility == Visibility.Visible, section + " keeps the single option hint");
            Assert(host.Find<FrameworkElement>("GenreScroll").IsVisible, section + " keeps genre block visible");
            Assert(host.Find<FrameworkElement>("GenrePanel").IsVisible, section + " keeps genre options visible");
            Assert(host.Find<FrameworkElement>("GenreScroll").ActualWidth > 600, section + " genre block spans free width");
        }

        foreach (string section in new[] { "home", "movies", "series", "search", "favorites", "" })
        {
            toolbar.Configure(section, new CatalogFilter(), films);
            Pump();
            host.Window.UpdateLayout();
            Pump();
            foreach (string part in countryParts)
                Assert(host.Find<FrameworkElement>(part).Visibility == Visibility.Visible, section + " shows " + part);
            Assert(host.Find<FrameworkElement>("CountryScroll").IsVisible, section + " country block visible");
            Assert(host.Find<FrameworkElement>("OptionHint").Visibility == Visibility.Visible, section + " keeps the single option hint");
            Assert(host.Find<FrameworkElement>("CountryArea").ActualWidth > 150, section + " keeps country column width");
            Assert(host.Chip("CountryPanel", "Россия") is not null, section + " keeps country options");
        }

        ToggleButton filtersButton = host.Find<ToggleButton>("FiltersButton");
        host.Click(host.Find<Button>("DoneButton"));
        toolbar.Configure("home", new CatalogFilter(), films);
        Assert((filtersButton.ToolTip as string)!.Contains("стране", StringComparison.Ordinal),
            "regular tooltip keeps country filter");
        toolbar.Configure("anime-movies", new CatalogFilter(), films);
        Assert(!(filtersButton.ToolTip as string)!.Contains("стране", StringComparison.Ordinal),
            "anime tooltip omits country filter");
        host.OpenPanel();
    }

    private static void ToolbarAnimeStripsHiddenCountries()
    {
        using ToolbarHost host = new();
        CatalogToolbar toolbar = host.Toolbar;
        List<CatalogFilter> changed = new();
        toolbar.Changed += value => changed.Add(value);
        Film[] films =
        {
            MakeFilm("1", "Аниме", 2010, 7.5, new[] { "Драма" }, Array.Empty<string>()),
        };
        CatalogFilter stale = new()
        {
            Include = new[] { "Драма" },
            Yes = new[] { "Россия" },
            No = new[] { "США" },
        };
        toolbar.Configure("anime-movies", stale, films);
        Assert(changed.Count == 0, "anime Configure stays silent");
        host.OpenPanel();
        ToggleButton filtersButton = host.Find<ToggleButton>("FiltersButton");
        Assert(filtersButton.Tag as string == "1", "hidden country conditions are not counted");
        host.Find<TextBox>("YearFromBox").Text = "2010";
        Assert(changed.Count == 1, "year edit emits once");
        CatalogFilter emitted = changed[^1];
        Assert(emitted.Start == 2010 && Same(emitted.Include, "Драма"), "visible conditions stay");
        Assert(emitted.Yes.Length == 0 && emitted.No.Length == 0, "hidden Yes/No are stripped from emitted filter");
        Assert((string?)filtersButton.Tag == "2", "badge counts only visible anime conditions");
        Assert(emitted.Apply(films, _ => false).Count == 1, "stripped anime filter keeps films without countries");

        ToggleButton hiddenCountry = host.Chip("CountryPanel", "Россия");
        RealClick(hiddenCountry);
        Assert(changed.Count == 1, "hidden country chip cannot emit filter in anime");
        Assert(hiddenCountry.IsChecked == false, "hidden country chip resets to neutral");
        Assert(filtersButton.Tag as string == "2", "hidden chip leaves badge unchanged");
    }

    private static void ToolbarAnimeRoundtripKeepsCountry()
    {
        using ToolbarHost host = new();
        CatalogToolbar toolbar = host.Toolbar;
        List<CatalogFilter> changed = new();
        toolbar.Changed += value => changed.Add(value);
        Film[] films =
        {
            MakeFilm("1", "Фильм", 2010, 7.5, new[] { "Драма" }, new[] { "Россия" }),
            MakeFilm("2", "Аниме", 2011, 8.0, new[] { "Драма" }, Array.Empty<string>()),
        };
        toolbar.Configure("movies", new CatalogFilter(), films);
        host.OpenPanel();
        RealClick(host.Chip("CountryPanel", "Россия"));
        Assert(changed.Count == 1 && Same(changed[^1].Yes, "Россия"), "movies selects country");
        CatalogFilter moviesFilter = changed[^1];

        toolbar.Configure("anime-movies", moviesFilter, films);
        Assert(host.Find<FrameworkElement>("CountryScroll").Visibility == Visibility.Collapsed, "anime hides countries");
        Assert(host.Find<ToggleButton>("FiltersButton").Tag is null, "anime ignores carried movie country count");
        RealClick(host.Chip("GenrePanel", "Драма"));
        Assert(changed.Count == 2, "anime genre emits filter");
        CatalogFilter animeFilter = changed[^1];
        Assert(Same(animeFilter.Include, "Драма") && animeFilter.Yes.Length == 0 && animeFilter.No.Length == 0,
            "anime emission has no invisible countries");
        Assert(animeFilter.Apply(films, _ => false).Any(film => film.Id == "2"), "anime result is not blocked by countries");

        toolbar.Configure("movies", animeFilter, films);
        Assert(host.Find<FrameworkElement>("CountryScroll").Visibility == Visibility.Visible, "returning movie section shows countries");
        Assert(host.Chip("CountryPanel", "Россия").IsChecked == true, "returning movie section restores chosen country");
        Assert(host.Find<TextBlock>("CountrySummaryText").Text.Contains("Россия"), "returning movie section restores country summary");
        Assert((string?)host.Find<ToggleButton>("FiltersButton").Tag == "2", "restored country and genre both counted");
        RealClick(host.Chip("GenrePanel", "Драма"));
        Assert(changed.Count == 3 && Same(changed[^1].Yes, "Россия"), "restored country remains in later movie filters");

        toolbar.Configure("anime-series", new CatalogFilter { Yes = new[] { "США" } }, films);
        Assert(host.Find<FrameworkElement>("CountryScroll").Visibility == Visibility.Collapsed, "anime-series hides countries");
        toolbar.Configure("series", new CatalogFilter(), films);
        Assert(host.Find<FrameworkElement>("CountryScroll").Visibility == Visibility.Visible, "series shows countries");
        Assert(host.Find<TextBlock>("CountrySummaryText").Text == "все", "series does not inherit movie country");
        Assert(host.Chip("CountryPanel", "США").IsChecked == false, "series country chips start neutral");

        toolbar.Configure("anime-movies", moviesFilter, films);
        toolbar.Configure("movies", moviesFilter, films);
        Assert(host.Chip("CountryPanel", "Россия").IsChecked == true, "explicit movie filter roundtrip keeps country checked");
    }

    private static void ToolbarNativeCheckedVisualsAfterReconfigure()
    {
        using ToolbarHost host = new(width: 900);
        CatalogToolbar toolbar = host.Toolbar;
        List<CatalogFilter> changed = new();
        toolbar.Changed += value => changed.Add(value);
        Film[] films =
        {
            MakeFilm("1", "Боевик", 1995, 7.2, new[] { "Боевик" }, new[] { "Великобритания" }),
            MakeFilm("2", "Детектив", 2015, 8.4, new[] { "Детектив" }, new[] { "Германия" }),
            MakeFilm("3", "Болгарский", 2020, 7.8, new[] { "Драма" }, new[] { "Болгария", "Венгрия", "Гонконг" }),
        };
        CatalogFilter full = new()
        {
            Start = 1990,
            End = 2026,
            Rating = 6,
            Fresh = true,
            Include = new[] { "Боевик" },
            Exclude = new[] { "Детектив" },
            Yes = new[] { "Великобритания" },
            No = new[] { "Германия" },
        };

        toolbar.Configure("movies", new CatalogFilter(), Array.Empty<Film>());
        host.OpenPanel();
        Pump();
        host.Window.UpdateLayout();
        Pump();
        toolbar.Configure("movies", full, films);
        Pump();
        host.Window.UpdateLayout();
        Pump();
        AssertCheckedVisuals(host, toolbar);

        for (int i = 0; i < 4; i++)
        {
            toolbar.Configure("movies", i % 2 == 0
                ? new CatalogFilter { Include = new[] { "Драма" }, Yes = new[] { "Германия" } }
                : full, films);
        }
        toolbar.Configure("movies", full, films);
        Pump();
        host.Window.UpdateLayout();
        Pump();
        AssertCheckedVisuals(host, toolbar);

        host.Click(host.Find<Button>("DoneButton"));
        toolbar.Configure("movies", full, films);
        host.OpenPanel();
        Pump();
        host.Window.UpdateLayout();
        Pump();
        AssertCheckedVisuals(host, toolbar);

        toolbar.Configure("anime-movies", full, films);
        Pump();
        host.Window.UpdateLayout();
        Pump();
        Assert(host.Find<FrameworkElement>("CountryScroll").Visibility == Visibility.Collapsed, "anime hides country list");
        toolbar.Configure("movies", full, films);
        Pump();
        host.Window.UpdateLayout();
        Pump();
        AssertCheckedVisuals(host, toolbar);
        Assert(changed.Count == 0, "visual checks must not raise Changed");
    }

    private static void AssertCheckedVisuals(ToolbarHost host, CatalogToolbar toolbar)
    {
        ToggleButton uk = host.Chip("CountryPanel", "Великобритания");
        ToggleButton germany = host.Chip("CountryPanel", "Германия");
        ToggleButton action = host.Chip("GenrePanel", "Боевик");
        ToggleButton detective = host.Chip("GenrePanel", "Детектив");
        ToggleButton drama = host.Chip("GenrePanel", "Драма");
        Assert(uk.IsChecked == true && germany.IsChecked is null, "country states");
        Assert(action.IsChecked == true && detective.IsChecked is null && drama.IsChecked == false, "genre states");
        AssertOptionVisual(uk, "included country", true);
        AssertOptionVisual(germany, "excluded country", null);
        AssertOptionVisual(action, "included genre", true);
        AssertOptionVisual(detective, "excluded genre", null);
        AssertOptionVisual(drama, "neutral genre", false);

        RadioButton rating = host.Rating("От 6");
        RadioButton any = host.Rating("Любой");
        Assert(rating.IsChecked == true && any.IsChecked == false, "rating states");
        Assert(VisualPartVisible(rating, "SelectedSurface"), "rating selected background");
        Assert(!VisualPartVisible(any, "SelectedSurface"), "neutral rating has no selected background");

        ToggleButton fresh = host.Find<ToggleButton>("FreshToggle");
        Assert(fresh.IsChecked == true && VisualPartVisible(fresh, "SelectedSurface") && VisualPartVisible(fresh, "CheckGlyph"),
            "fresh selected background and single check");

        ToggleButton filtersButton = host.Find<ToggleButton>("FiltersButton");
        Assert(filtersButton.IsChecked == true && VisualPartVisible(filtersButton, "SelectedSurface"), "open filters button background");

        RadioButton moviesTab = host.Find<RadioButton>("RegularSectionTab");
        Assert(moviesTab.IsChecked == true && VisualPartVisible(moviesTab, "SelectedSurface"), "active section tab background");

        Assert(host.Find<TextBlock>("GenreSummaryText").Text == "+Боевик, \u2212Детектив", "genre summary signs");
        Assert(host.Find<TextBlock>("CountrySummaryText").Text == "+Великобритания, \u2212Германия", "country summary signs");

        TextBlock hint = host.Find<TextBlock>("OptionHint");
        Assert(!string.IsNullOrWhiteSpace(hint.Text), "single option hint");
        Assert(toolbar.FindName("CountryHint") is null, "duplicate country hint removed");
        ScrollViewer genreScroll = host.Find<ScrollViewer>("GenreScroll");
        ScrollViewer countryScroll = host.Find<ScrollViewer>("CountryScroll");
        Point genreStart = genreScroll.TranslatePoint(new Point(0, 0), toolbar);
        Point countryStart = countryScroll.TranslatePoint(new Point(0, 0), toolbar);
        Assert(Math.Abs(genreStart.Y - countryStart.Y) < 0.5, "genre and country lists start aligned");
    }

    private static void AssertOptionVisual(ToggleButton chip, string label, bool? state)
    {
        bool surface = VisualPartVisible(chip, "StateSurface");
        bool check = VisualPartVisible(chip, "CheckGlyph");
        bool cross = VisualPartVisible(chip, "CrossGlyph");
        Assert(surface == (state is not false), label + " background visible");
        Assert(check == (state == true), label + " check glyph state");
        Assert(cross == (state is null), label + " cross glyph state");
        Assert(!(check && cross), label + " must show exactly one glyph");
    }

    private static FrameworkElement? VisualPart(Control control, string name)
    {
        control.ApplyTemplate();
        return control.Template?.FindName(name, control) as FrameworkElement;
    }

    private static bool VisualPartVisible(Control control, string name)
    {
        FrameworkElement? part = VisualPart(control, name);
        return part is not null && part.Visibility == Visibility.Visible && part.Opacity > 0.01;
    }

    private static void ToolbarLayoutAt1024Anime()
    {
        using ToolbarHost host = new(width: 740);
        CatalogToolbar toolbar = host.Toolbar;
        toolbar.Configure("anime-movies", new CatalogFilter { Include = new[] { "Драма" } }, new[]
        {
            MakeFilm("1", "Аниме", 2010, 7.5, new[] { "Драма" }, Array.Empty<string>()),
        });
        host.OpenPanel();
        Pump();
        host.Window.UpdateLayout();
        Pump();

        Border panel = host.Find<Border>("FilterPanel");
        ScrollViewer genreScroll = host.Find<ScrollViewer>("GenreScroll");
        ScrollViewer countryScroll = host.Find<ScrollViewer>("CountryScroll");
        Assert(panel.Visibility == Visibility.Visible, "anime panel visible");
        Assert(!countryScroll.IsVisible, "anime country column removed from layout");
        Assert(genreScroll.ActualWidth >= panel.ActualWidth - 40,
            "anime genre column takes full panel width instead of leaving empty space: " + genreScroll.ActualWidth + "/" + panel.ActualWidth);
        ComboBox sort = host.Find<ComboBox>("SortBox");
        Point sortPos = sort.TranslatePoint(new Point(0, 0), toolbar);
        Assert(sortPos.X >= 0 && sortPos.X + sort.ActualWidth <= toolbar.ActualWidth + 0.5, "sort box still inside toolbar");
        Button done = host.Find<Button>("DoneButton");
        Point donePos = done.TranslatePoint(new Point(0, 0), panel);
        Assert(donePos.X >= 0 && donePos.X + done.ActualWidth <= panel.ActualWidth + 0.5, "done button still inside panel");
    }

    private static void ToolbarLayoutAt1024()
    {
        using ToolbarHost host = new(width: 740);
        CatalogToolbar toolbar = host.Toolbar;
        toolbar.Configure("series", new CatalogFilter { Fresh = true }, new[]
        {
            MakeFilm("1", "Фильм", 2010, 7.5, new[] { "Драма", "Боевик" }, new[] { "Россия", "США" }),
        });
        host.OpenPanel();
        Pump();
        host.Window.UpdateLayout();
        Pump();

        Assert(toolbar.ActualWidth <= 741 && toolbar.ActualWidth > 600, "toolbar takes content width: " + toolbar.ActualWidth);
        WrapPanel mainRow = host.Find<WrapPanel>("MainRow");
        Assert(mainRow.ActualHeight <= 48, "main toolbar fits one compact row at 1024: " + mainRow.ActualHeight);
        Border panel = host.Find<Border>("FilterPanel");
        Assert(panel.ActualWidth > 0 && panel.ActualWidth <= toolbar.ActualWidth + 0.5, "filter panel fits width");
        Assert(panel.Visibility == Visibility.Visible, "panel visible");

        ComboBox sort = host.Find<ComboBox>("SortBox");
        Point sortPos = sort.TranslatePoint(new Point(0, 0), toolbar);
        Assert(sortPos.X >= 0 && sortPos.X + sort.ActualWidth <= toolbar.ActualWidth + 0.5, "sort box inside toolbar");
        Button done = host.Find<Button>("DoneButton");
        Point donePos = done.TranslatePoint(new Point(0, 0), panel);
        Assert(donePos.X >= 0 && donePos.X + done.ActualWidth <= panel.ActualWidth + 0.5, "done button inside panel");
        WrapPanel genres = host.Find<WrapPanel>("GenrePanel");
        WrapPanel countries = host.Find<WrapPanel>("CountryPanel");
        Assert(genres.ActualWidth > 150 && countries.ActualWidth > 150, "two option columns have room");
    }

    private static void RealClick(ButtonBase button)
    {
        MethodInfo? onClick = typeof(ButtonBase).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic);
        onClick!.Invoke(button, null);
        Pump();
    }

    private static void Pump()
    {
        DispatcherFrame frame = new();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

}

internal sealed class ToolbarHost : IDisposable
{
    public Window Window { get; }
    public CatalogToolbar Toolbar { get; }

    public ToolbarHost(double width = 740)
    {
        Toolbar = new CatalogToolbar();
        Window = new Window
        {
            Width = width,
            Height = 720,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize,
            Content = new Border { Child = Toolbar },
        };
        Window.Show();
        Window.Activate();
        TestProgramPump();
        Window.UpdateLayout();
    }

    public T Find<T>(string name) where T : class
    {
        return (T)(Toolbar.FindName(name) ?? throw new Exception("Control not found: " + name));
    }

    public void OpenPanel()
    {
        ToggleButton filters = Find<ToggleButton>("FiltersButton");
        filters.IsChecked = true;
        Click(filters);
        TestProgramPump();
    }

    public void Click(ButtonBase button)
    {
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        TestProgramPump();
    }

    public ToggleButton Chip(string panelName, string label)
    {
        WrapPanel panel = Find<WrapPanel>(panelName);
        return panel.Children.OfType<ToggleButton>().FirstOrDefault(chip => chip.Content as string == label)
            ?? throw new Exception("Chip not found: " + panelName + "/" + label);
    }

    public RadioButton Rating(string label)
    {
        WrapPanel panel = Find<WrapPanel>("RatingPanel");
        return panel.Children.OfType<RadioButton>().FirstOrDefault(chip => chip.Content as string == label)
            ?? throw new Exception("Rating chip not found: " + label);
    }

    public bool FocusControl(UIElement element)
    {
        Window.Activate();
        TestProgramPump();
        element.Focus();
        TestProgramPump();
        return element.IsKeyboardFocused;
    }

    private static void TestProgramPump()
    {
        DispatcherFrame frame = new();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    public void Dispose()
    {
        Window.Close();
        TestProgramPump();
    }
}
