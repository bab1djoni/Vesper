using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace Vesper;

internal sealed record CatalogPage(IReadOnlyList<Film> Items, bool HasMore);

/// <summary>
/// Russian-language catalog for Vesper: fresh releases (ReleaseFeed) with CinemaWeb artwork,
/// anime from AniLiberty with verified Russian voiceover, and Shikimori/Anime365 checks.
/// Public entry point: <see cref="LoadAsync"/>; paged entry point: <see cref="LoadPageAsync"/>.
/// </summary>
public static class CatalogService
{
    private static readonly TimeSpan SectionTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SearchTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StaleResultAge = TimeSpan.FromDays(30);

    private static readonly string[] KnownSections =
    {
        "home", "movies", "series", "anime", "anime-movies", "anime-series", "search"
    };
    private static readonly ConcurrentDictionary<string, MemoryResult> Memory = new(StringComparer.Ordinal);

    private sealed record MemoryResult(CatalogPage Page, long Expires, long Saved);

    private sealed record PageCore(List<Film> Items, bool HasMore, bool AllOk);

    private sealed record SourcePage(List<Film> Films, bool HasMore, bool Ok);

    private static async Task<PageCore> ComposeAsync(
        string section, int page, CatalogFilter filter, CancellationToken caller,
        (string Name, SourcePage Source)[] parts, string query = "", int year = 0)
    {
        var items = parts.SelectMany(part => part.Source.Films).ToList();
        var result = await CatalogCore.CallAsync("page", w =>
        {
            w.WriteString("section", section);
            w.WriteNumber("page", page);
            w.WriteString("query", query);
            w.WriteNumber("year", year);
            CatalogCore.WriteFilter(w, filter);
            w.WriteStartArray("sources");
            foreach (var (name, source) in parts)
            {
                w.WriteStartObject();
                w.WriteString("name", name);
                w.WriteBoolean("ok", source.Ok);
                w.WriteBoolean("more", source.HasMore);
                w.WriteNumber("count", source.Films.Count);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            CatalogCore.WriteItems(w, items);
        }, caller).ConfigureAwait(false);
        return new PageCore(CatalogCore.Select(result, items), result.GetProperty("hasMore").GetBoolean(),
            result.GetProperty("allOk").GetBoolean());
    }

    private static Task<List<Film>> FilterPageAsync(List<Film> films, CatalogFilter filter, CancellationToken ct)
        => CatalogCore.FilterAsync(films, filter with { Sort = 0, Fresh = false }, null, ct);

    /// <summary>
    /// Loads a catalog section. Sections: home, movies, series, anime, anime-movies, anime-series, search.
    /// Never throws on network failures: returns cached (including stale offline) or partial data.
    /// Propagates <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled.
    /// </summary>
    public static async Task<IReadOnlyList<Film>> LoadAsync(string section, string query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string name = NormalizeSection(section);
        if (Array.IndexOf(KnownSections, name) < 0) return Array.Empty<Film>();
        string rawQuery = NormalizeQuery(query);
        try
        {
            CatalogPage page = await LoadPageAsync(name, rawQuery, 1, new CatalogFilter(), ct).ConfigureAwait(false);
            return page.Items;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            string scope = ScopeKey(CatalogText.Fold(rawQuery), 1, new CatalogFilter());
            if (CatalogCache.TryLoad(name, scope, StaleResultAge, out IReadOnlyList<Film> old, out _) && old.Count > 0)
                return old;
            return Array.Empty<Film>();
        }
    }

    /// <summary>
    /// Loads one provider page (page starts at 1). Returns only real provider pages, never a slice
    /// of the first page. A source failure is never reported as the end of the catalog: partial
    /// pages keep HasMore=true and a total failure throws IOException unless a stale cache exists.
    /// </summary>
    internal static async Task<CatalogPage> LoadPageAsync(
        string section, string query, int page, CatalogFilter filter, CancellationToken ct,
        IProgress<IReadOnlyList<Film>>? preview = null)
    {
        ct.ThrowIfCancellationRequested();
        string name = NormalizeSection(section);
        if (Array.IndexOf(KnownSections, name) < 0)
            return new CatalogPage(Array.Empty<Film>(), false);
        string rawQuery = NormalizeQuery(query);
        if (name == "search" && rawQuery.Length == 0)
            return new CatalogPage(Array.Empty<Film>(), false);
        filter ??= new CatalogFilter();
        page = Math.Max(1, page);
        string queryKey = CatalogText.Fold(rawQuery);
        string scope = ScopeKey(queryKey, page, filter);
        string memoryKey = name + "|" + scope;
        TimeSpan ttl = name == "search" ? SearchTtl : SectionTtl;

        long now = Environment.TickCount64;
        MemoryResult? stale = null;
        if (Memory.TryGetValue(memoryKey, out MemoryResult? hit))
        {
            if (hit.Expires > now) return hit.Page;
            stale = hit;
            Memory.TryRemove(memoryKey, out _);
        }
        if (!CatalogHttp.Refresh && CatalogCache.TryLoad(name, scope, ttl, out IReadOnlyList<Film> fresh, out bool freshHasMore))
        {
            CatalogPage cached = new(fresh, freshHasMore);
            RememberMemory(memoryKey, cached, ttl);
            return cached;
        }

        PageCore? core = null;
        try
        {
            core = await LoadCorePageAsync(name, rawQuery, page, filter, ct, preview).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            core = null;
        }
        ct.ThrowIfCancellationRequested();

        if (core != null && core.AllOk)
        {
            IReadOnlyList<Film> items = core.Items.AsReadOnly();
            CatalogPage result = new(items, core.HasMore);
            RememberMemory(memoryKey, result, ttl);
            if (items.Count > 0) CatalogCache.Save(name, scope, core.Items, core.HasMore);
            return result;
        }
        if (core != null && core.Items.Count > 0)
        {
            // Partial result from a live source: retryable and never mistaken for the end.
            return new CatalogPage(core.Items.AsReadOnly(), true);
        }

        if (stale != null && stale.Page.Items.Count > 0 && IsFresh(stale.Saved, StaleResultAge))
            return stale.Page;
        if (CatalogCache.TryLoad(name, scope, StaleResultAge, out IReadOnlyList<Film> old, out bool oldHasMore) &&
            old.Count > 0)
            return new CatalogPage(old, oldHasMore);
        throw new IOException("Каталог недоступен");
    }

    internal static void ClearMemory()
    {
        Memory.Clear();
    }

    private static string NormalizeSection(string? section)
    {
        return (section ?? string.Empty).Trim().ToLowerInvariant();
    }

    private static string NormalizeQuery(string? query)
    {
        string raw = CatalogText.Clean(query);
        if (raw.Length > 120) raw = raw.Substring(0, 120).Trim();
        return raw;
    }

    private static string ScopeKey(string queryKey, int page, CatalogFilter filter)
    {
        StringBuilder builder = new();
        builder.Append("q=").Append(Uri.EscapeDataString(queryKey));
        builder.Append("|p=").Append(page.ToString(CultureInfo.InvariantCulture));
        builder.Append("|f=");
        builder.Append("s").Append(filter.Start.ToString(CultureInfo.InvariantCulture));
        builder.Append(",e").Append(filter.End.ToString(CultureInfo.InvariantCulture));
        builder.Append(",r").Append(filter.Rating.ToString(CultureInfo.InvariantCulture));
        builder.Append(",o").Append(filter.Sort.ToString(CultureInfo.InvariantCulture));
        builder.Append(",w").Append(filter.Fresh ? "1" : "0");
        builder.Append(",i").Append(ArrayKey(filter.Include));
        builder.Append(",x").Append(ArrayKey(filter.Exclude));
        builder.Append(",y").Append(ArrayKey(filter.Yes));
        builder.Append(",n").Append(ArrayKey(filter.No));
        return builder.ToString();
    }

    private static string ArrayKey(string[]? values)
    {
        if (values == null || values.Length == 0) return string.Empty;
        string[] canonical = values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(CatalogText.Clean)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
        if (canonical.Length == 0) return string.Empty;
        return string.Join(",", canonical.Select(Uri.EscapeDataString));
    }

    private static bool IsFresh(long savedMs, TimeSpan maxAge)
    {
        long age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - savedMs;
        return age >= -60_000 && age <= (long)maxAge.TotalMilliseconds;
    }

    private static void RememberMemory(string key, CatalogPage page, TimeSpan ttl)
    {
        long now = Environment.TickCount64;
        if (Memory.Count > 128)
        {
            foreach (KeyValuePair<string, MemoryResult> pair in Memory)
                if (pair.Value.Expires <= now) Memory.TryRemove(pair.Key, out _);
            if (Memory.Count > 128) Memory.Clear();
        }
        Memory[key] = new MemoryResult(
            page, now + (long)ttl.TotalMilliseconds, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private static async Task<PageCore> LoadCorePageAsync(
        string section, string query, int page, CatalogFilter filter, CancellationToken caller, IProgress<IReadOnlyList<Film>>? preview)
    {
        using var session = CatalogCore.BeginPage();
        int budgetMs = section switch
        {
            "home" => 18000,
            "movies" => 15000,
            "series" => 15000,
            "anime" => 18000,
            "anime-movies" => 15000,
            "anime-series" => 15000,
            _ => 15000
        };
        using CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(caller);
        budget.CancelAfter(budgetMs);
        CancellationToken ct = budget.Token;
        try
        {
            return section switch
            {
                "home" => await LoadHomePageAsync(page, filter, caller, ct, preview).ConfigureAwait(false),
                "movies" => await LoadRegularPageAsync(false, page, filter, caller, ct).ConfigureAwait(false),
                "series" => await LoadRegularPageAsync(true, page, filter, caller, ct).ConfigureAwait(false),
                "anime" => await LoadAnimeBundlePageAsync(page, filter, caller, ct).ConfigureAwait(false),
                "anime-movies" => await LoadAnimeKindPageAsync(true, page, filter, caller, ct).ConfigureAwait(false),
                "anime-series" => await LoadAnimeKindPageAsync(false, page, filter, caller, ct).ConfigureAwait(false),
                "search" => await LoadSearchPageAsync(query, page, filter, caller, ct).ConfigureAwait(false),
                _ => new PageCore(new List<Film>(), false, true)
            };
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
            throw;
        }
    }

    private static async Task<SourcePage> RunSource(
        Func<CancellationToken, Task<SourcePage>> load, CancellationToken caller, CancellationToken ct)
    {
        caller.ThrowIfCancellationRequested();
        try
        {
            SourcePage page = await load(ct).ConfigureAwait(false);
            caller.ThrowIfCancellationRequested();
            return page;
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return new SourcePage(new List<Film>(), false, false);
        }
    }

    private static bool HasExactFilterValue(string[]? values)
    {
        return values != null && values.Any(value => !string.IsNullOrWhiteSpace(value));
    }

    private static List<Film> WithRequiredArtwork(IEnumerable<Film> films, bool requireBackdrop)
    {
        List<Film> result = new();
        foreach (Film film in films)
        {
            if (string.IsNullOrWhiteSpace(film.Poster)) continue;
            if (requireBackdrop && string.IsNullOrWhiteSpace(film.Backdrop)) continue;
            result.Add(film);
        }
        return result;
    }

    private static async Task<(List<Film> Films, bool Ok)> ResolveZonaDetailsAsync(
        IReadOnlyList<ZonaCard> cards, bool requireBackdrop, CancellationToken ct)
    {
        if (cards.Count == 0) return (new List<Film>(), true);
        Film?[] results = new Film?[cards.Count];
        int failed = 0;
        using SemaphoreSlim gate = new(12, 12);
        List<Task> tasks = new(cards.Count);
        for (int i = 0; i < cards.Count; i++)
        {
            int index = i;
            tasks.Add(Work(index));
        }
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        List<Film> films = new();
        for (int i = 0; i < results.Length; i++)
        {
            Film? film = results[i];
            if (film == null) continue;
            if (requireBackdrop && string.IsNullOrWhiteSpace(film.Backdrop)) continue;
            films.Add(film);
        }
        return (films, failed == 0);

        async Task Work(int index)
        {
            bool acquired = false;
            try
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                acquired = true;
                (Film film, bool ok) = await ZonaCatalog.TryGetFilmAsync(cards[index], ct).ConfigureAwait(false);
                if (!ok)
                {
                    Interlocked.Increment(ref failed);
                    return;
                }
                if (string.IsNullOrWhiteSpace(film.Poster)) return;
                results[index] = film;
            }
            catch (Exception)
            {
                Interlocked.Increment(ref failed);
            }
            finally
            {
                if (acquired) gate.Release();
            }
        }
    }

    private static async Task<SourcePage> LoadZonaPageSourceAsync(
        bool series, int page, CatalogFilter filter, bool requireBackdrop, CancellationToken ct)
    {
        if (HasExactFilterValue(filter.Include) || HasExactFilterValue(filter.Yes))
            await ZonaCatalog.EnsureFiltersAsync(series, ct).ConfigureAwait(false);
        string filterPath = ZonaCatalog.FilterPath(filter);
        (List<ZonaCard> cards, bool ok, bool hasMore) =
            await ZonaCatalog.GetListPageAsync(series, page, filterPath, ct).ConfigureAwait(false);
        if (!ok) return new SourcePage(new List<Film>(), false, false);
        (List<Film> films, bool detailsOk) =
            await ResolveZonaDetailsAsync(cards, requireBackdrop, ct).ConfigureAwait(false);
        return new SourcePage(films, hasMore, detailsOk);
    }

    private static async Task<SourcePage> LoadFeedSupplementAsync(
        bool series, int target, CatalogFilter filter, CancellationToken ct)
    {
        if (target <= 0) return new SourcePage(new List<Film>(), false, true);
        (List<CatalogFeedItem> items, bool ok) =
            await CatalogReleaseFeed.GetAsync(series, 0, ct).ConfigureAwait(false);
        if (!ok) return new SourcePage(new List<Film>(), false, false);
        if (items.Count == 0) return new SourcePage(new List<Film>(), false, true);

        List<Film> output = new();
        const int batchSize = 8;
        const int maxAttempts = 64;
        int attempts = 0;
        int successes = 0;
        int networkFailures = 0;
        using SemaphoreSlim gate = new(6, 6);
        while (attempts < Math.Min(items.Count, maxAttempts) && output.Count < target)
        {
            int start = attempts;
            int take = Math.Min(batchSize, Math.Min(items.Count - start, maxAttempts - start));
            attempts += take;
            Film?[] batchResults = new Film?[take];
            List<Task> tasks = new(take);
            for (int i = 0; i < take; i++)
            {
                int index = i;
                CatalogFeedItem item = items[start + i];
                tasks.Add(Work(index, item, batchResults));
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
            var candidates = batchResults.OfType<Film>().ToList();
            var matches = await FilterPageAsync(candidates, filter, ct).ConfigureAwait(false);
            output.AddRange(matches.Take(target - output.Count));
            if (Volatile.Read(ref networkFailures) > 0) break;
        }
        bool sourceOk = networkFailures == 0 || successes > 0;
        return new SourcePage(output, false, sourceOk);

        async Task Work(int index, CatalogFeedItem item, Film?[] batchResults)
        {
            bool acquired = false;
            if (Volatile.Read(ref networkFailures) > 0) return;
            try
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                acquired = true;
                if (Volatile.Read(ref networkFailures) > 0) return;
                (ZonaDetail? art, bool artworkOk) =
                    await ZonaCatalog.ResolveArtworkAttemptAsync(item.Title, item.Year, item.Series, ct).ConfigureAwait(false);
                if (!artworkOk)
                {
                    Interlocked.Increment(ref networkFailures);
                    return;
                }
                Interlocked.Increment(ref successes);
                if (art == null) return;
                Film film = CatalogReleaseFeed.ToFilm(item, art);
                if (string.IsNullOrWhiteSpace(film.Poster) || string.IsNullOrWhiteSpace(film.Backdrop)) return;
                batchResults[index] = film;
            }
            catch (Exception)
            {
                Interlocked.Increment(ref networkFailures);
            }
            finally
            {
                if (acquired) gate.Release();
            }
        }
    }

    private static async Task<PageCore> LoadRegularPageAsync(
        bool series, int page, CatalogFilter filter, CancellationToken caller, CancellationToken ct)
    {
        Task<SourcePage> zonaTask = RunSource(t => LoadZonaPageSourceAsync(series, page, filter, true, t), caller, ct);
        Task<SourcePage> feedTask = page == 1
            ? RunSource(t => LoadFeedSupplementAsync(series, series ? 8 : 12, filter, t), caller, ct)
            : Task.FromResult(new SourcePage(new List<Film>(), false, true));

        SourcePage zona = await zonaTask.ConfigureAwait(false);
        SourcePage feed = await feedTask.ConfigureAwait(false);
        caller.ThrowIfCancellationRequested();

        return await ComposeAsync(series ? "series" : "movies", page, filter, caller,
            [("zona", zona), ("feed", feed)]).ConfigureAwait(false);
    }

    private static async Task<PageCore> LoadHomePageAsync(
        int page, CatalogFilter filter, CancellationToken caller, CancellationToken ct, IProgress<IReadOnlyList<Film>>? preview)
    {
        Task<SourcePage> movieTask = RunSource(t => LoadZonaPageSourceAsync(false, page, filter, true, t), caller, ct);
        Task<SourcePage> seriesTask = RunSource(t => LoadZonaPageSourceAsync(true, page, filter, true, t), caller, ct);
        Task<SourcePage> animeTask = RunSource(
            t => LoadHomeAnimeSourceAsync(page, filter, caller, t), caller, ct);
        Task<SourcePage> feedMoviesTask = page == 1
            ? RunSource(t => LoadFeedSupplementAsync(false, 4, filter, t), caller, ct)
            : Task.FromResult(new SourcePage(new List<Film>(), false, true));
        Task<SourcePage> feedSeriesTask = page == 1
            ? RunSource(t => LoadFeedSupplementAsync(true, 4, filter, t), caller, ct)
            : Task.FromResult(new SourcePage(new List<Film>(), false, true));

        if (page == 1 && preview != null)
        {
            var pending = new List<Task<SourcePage>> { feedMoviesTask, feedSeriesTask, movieTask, seriesTask, animeTask };
            while (pending.Count > 0)
            {
                var ready = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(ready);
                var first = await FilterPageAsync((await ready.ConfigureAwait(false)).Films, filter, caller).ConfigureAwait(false);
                if (first.Count == 0) continue;
                preview.Report(first);
                break;
            }
        }

        SourcePage movies = await movieTask.ConfigureAwait(false);
        SourcePage series = await seriesTask.ConfigureAwait(false);
        SourcePage anime = await animeTask.ConfigureAwait(false);
        SourcePage feedMovies = await feedMoviesTask.ConfigureAwait(false);
        SourcePage feedSeries = await feedSeriesTask.ConfigureAwait(false);
        caller.ThrowIfCancellationRequested();

        return await ComposeAsync("home", page, filter, caller,
            [("movies", movies), ("series", series), ("anime", anime), ("feedMovies", feedMovies), ("feedSeries", feedSeries)])
            .ConfigureAwait(false);
    }

    private static async Task<SourcePage> LoadHomeAnimeSourceAsync(
        int page, CatalogFilter filter, CancellationToken caller, CancellationToken ct)
    {
        PageCore core = await LoadAnimeKindPageAsync(false, page, filter, caller, ct).ConfigureAwait(false);
        return new SourcePage(core.Items, core.HasMore, core.AllOk);
    }

    private static async Task<SourcePage> LoadAniLibertyKindPageAsync(
        bool movies, int page, CatalogFilter filter, CancellationToken ct)
    {
        string? genreId = await AniLibertyCatalog.GenreFilterAsync(filter, ct).ConfigureAwait(false);
        (List<Film> films, bool ok, bool hasMore) =
            await AniLibertyCatalog.CatalogPageAsync(movies, page, 30, genreId, ct).ConfigureAwait(false);
        if (!ok) return new SourcePage(new List<Film>(), false, false);
        List<Film> artwork = WithRequiredArtwork(films, false);
        return new SourcePage(artwork, hasMore, true);
    }

    private static async Task<SourcePage> LoadShikimoriFallbackPageAsync(
        bool movies, int page, CatalogFilter filter, CancellationToken ct)
    {
        string? genreId = await ShikimoriCatalog.GenreFilterAsync(filter, ct).ConfigureAwait(false);
        int year = filter.Start > 0 && filter.Start == filter.End && filter.Start is >= 1900 and <= 2100
            ? filter.Start
            : 0;
        (List<Film> films, bool ok, bool hasMore) =
            await ShikimoriCatalog.PopularVerifiedPageAsync(!movies, 28, year, page, genreId, ct).ConfigureAwait(false);
        return new SourcePage(films, hasMore, ok);
    }

    private static async Task<PageCore> LoadAnimeKindPageAsync(
        bool movies, int page, CatalogFilter filter, CancellationToken caller, CancellationToken ct)
    {
        SourcePage primary = await RunSource(
            t => LoadAniLibertyKindPageAsync(movies, page, filter, t), caller, ct).ConfigureAwait(false);
        if (primary.Ok && primary.Films.Count > 0)
        {
            return await ComposeAsync(movies ? "anime-movies" : "anime-series", page, filter, caller,
                [("anime", primary)]).ConfigureAwait(false);
        }
        if (primary.Ok && page > 1)
        {
            return new PageCore(new List<Film>(), primary.HasMore, true);
        }
        SourcePage fallback = await RunSource(
            t => LoadShikimoriFallbackPageAsync(movies, page, filter, t), caller, ct).ConfigureAwait(false);
        if (fallback.Films.Count > 0)
        {
            return await ComposeAsync(movies ? "anime-movies" : "anime-series", page, filter, caller,
                [("anime", fallback)]).ConfigureAwait(false);
        }
        if (primary.Ok && fallback.Ok)
        {
            return new PageCore(
                new List<Film>(),
                primary.HasMore || fallback.HasMore,
                true);
        }
        return new PageCore(new List<Film>(), true, false);
    }

    private static async Task<PageCore> LoadAnimeBundlePageAsync(
        int page, CatalogFilter filter, CancellationToken caller, CancellationToken ct)
    {
        Task<SourcePage> seriesTask = RunSource(
            t => LoadAniLibertyKindPageAsync(false, page, filter, t), caller, ct);
        Task<SourcePage> moviesTask = RunSource(
            t => LoadAniLibertyKindPageAsync(true, page, filter, t), caller, ct);
        SourcePage series = await seriesTask.ConfigureAwait(false);
        SourcePage movies = await moviesTask.ConfigureAwait(false);
        caller.ThrowIfCancellationRequested();
        if ((series.Ok && series.Films.Count > 0) || (movies.Ok && movies.Films.Count > 0))
        {
            return await ComposeAsync("anime", page, filter, caller,
                [("series", series), ("movies", movies)]).ConfigureAwait(false);
        }
        if (series.Ok && movies.Ok && page > 1)
        {
            return new PageCore(new List<Film>(), series.HasMore || movies.HasMore, true);
        }
        Task<SourcePage> fbSeriesTask = RunSource(
            t => LoadShikimoriFallbackPageAsync(false, page, filter, t), caller, ct);
        Task<SourcePage> fbMoviesTask = RunSource(
            t => LoadShikimoriFallbackPageAsync(true, page, filter, t), caller, ct);
        SourcePage fbSeries = await fbSeriesTask.ConfigureAwait(false);
        SourcePage fbMovies = await fbMoviesTask.ConfigureAwait(false);
        caller.ThrowIfCancellationRequested();
        if (fbSeries.Films.Count > 0 || fbMovies.Films.Count > 0)
        {
            return await ComposeAsync("anime", page, filter, caller,
                [("series", fbSeries), ("movies", fbMovies)]).ConfigureAwait(false);
        }
        bool confirmedEmpty = series.Ok && movies.Ok && fbSeries.Ok && fbMovies.Ok;
        bool hasMoreFinal = series.HasMore || movies.HasMore || fbSeries.HasMore || fbMovies.HasMore || !confirmedEmpty;
        return new PageCore(new List<Film>(), hasMoreFinal, confirmedEmpty);
    }

    private static async Task<PageCore> LoadSearchPageAsync(
        string query, int page, CatalogFilter filter, CancellationToken caller, CancellationToken ct)
    {
        var (text, year) = await CatalogText.ParseQueryAsync(query, caller).ConfigureAwait(false);
        Task<SourcePage> First(Func<CancellationToken, Task<SourcePage>> search)
            => page == 1 ? RunSource(search, caller, ct) : Task.FromResult(new SourcePage([], false, true));

        int zonaYear = year == 0 && filter.Start == filter.End ? filter.Start : year;
        var zona = First(t => SearchZonaAsync(text, zonaYear, t));
        var lib = First(t => SearchAniLibertyAsync(text, year, t));
        var feed = RunSource(t => SearchFeedAsync(text, year, page, t), caller, ct);
        var rutube = First(t => SearchRutubeAsync(text, year, t));
        var shiki = RunSource(t => SearchShikimoriAsync(text, year, page, filter, t), caller, ct);

        return await ComposeAsync("search", page, filter, caller,
            [("zona", await zona.ConfigureAwait(false)), ("liberty", await lib.ConfigureAwait(false)),
             ("feed", await feed.ConfigureAwait(false)), ("shiki", await shiki.ConfigureAwait(false)),
             ("rutube", await rutube.ConfigureAwait(false))], text, year).ConfigureAwait(false);
    }

    private static async Task<SourcePage> SearchRutubeAsync(string text, int year, CancellationToken ct) =>
        new(await RutubeCatalog.SearchAsync(text, year, ct).ConfigureAwait(false), false, true);

    private static async Task<SourcePage> SearchZonaAsync(
        string text, int year, CancellationToken ct)
    {
        (List<ZonaCard> cards, bool ok, _) = await ZonaCatalog.SearchPageAsync(text, year, 1, ct).ConfigureAwait(false);
        if (!ok) return new SourcePage([], false, false);
        (List<Film> films, bool detailsOk) = await ResolveZonaDetailsAsync(cards, false, ct).ConfigureAwait(false);
        return new SourcePage(films, false, detailsOk);
    }

    private static async Task<SourcePage> SearchAniLibertyAsync(string text, int year, CancellationToken ct)
    {
        (List<Film> films, bool ok, bool hasMore) =
            await AniLibertyCatalog.SearchPageAsync(text, year, 1, ct).ConfigureAwait(false);
        return new SourcePage(films, hasMore, ok);
    }

    private static async Task<SourcePage> SearchShikimoriAsync(
        string text, int year, int page, CatalogFilter filter, CancellationToken ct)
    {
        HashSet<string> earlierIds = new(StringComparer.Ordinal);
        HashSet<string> earlierKeys = new(StringComparer.Ordinal);
        if (page > 1)
        {
            try
            {
                (List<Film> firstLib, bool firstLibOk, _) =
                    await AniLibertyCatalog.SearchPageAsync(text, year, 1, ct).ConfigureAwait(false);
                if (firstLibOk)
                    foreach (Film film in firstLib) earlierIds.Add(film.Id);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
            }
            try
            {
                (List<ZonaCard> firstZona, bool firstZonaOk, _) =
                    await ZonaCatalog.SearchPageAsync(text, year, 1, ct).ConfigureAwait(false);
                if (firstZonaOk)
                {
                    foreach (ZonaCard card in firstZona)
                    {
                        string key = (card.Series ? "s:" : "m:") + card.Year.ToString(CultureInfo.InvariantCulture) +
                                     ":" + CatalogText.Normalized(card.Title);
                        earlierKeys.Add(key);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
            }
        }
        string? genreId = await ShikimoriCatalog.GenreFilterAsync(filter, ct).ConfigureAwait(false);
        (List<Film> films, bool ok, bool hasMore) =
            await ShikimoriCatalog.SearchVerifiedPageAsync(text, year, page, int.MaxValue, genreId, ct)
                .ConfigureAwait(false);
        if (ok && films.Count > 0)
        {
            films = films.Where(film => !string.IsNullOrWhiteSpace(film.Poster)).ToList();
            if (earlierIds.Count > 0)
                films = films.Where(film => !earlierIds.Contains(film.Id)).ToList();
            if (earlierKeys.Count > 0)
            {
                films = films.Where(film =>
                {
                    string key = (film.Series ? "s:" : "m:") + film.Year.ToString(CultureInfo.InvariantCulture) +
                                 ":" + CatalogText.Normalized(film.Title);
                    return !earlierKeys.Contains(key);
                }).ToList();
            }
        }
        return new SourcePage(films, hasMore, ok);
    }

    private static async Task<SourcePage> SearchFeedAsync(
        string text, int year, int page, CancellationToken ct)
    {
        Task<(List<CatalogFeedItem> Items, bool Ok)> movieTask = CatalogReleaseFeed.GetAsync(false, 0, ct);
        Task<(List<CatalogFeedItem> Items, bool Ok)> seriesTask = CatalogReleaseFeed.GetAsync(true, 0, ct);
        (List<CatalogFeedItem> Items, bool Ok) movies = await movieTask.ConfigureAwait(false);
        (List<CatalogFeedItem> Items, bool Ok) series = await seriesTask.ConfigureAwait(false);
        bool ok = movies.Ok || series.Ok;

        var hits = movies.Items.Concat(series.Items).ToList();
        int primary = hits.Count;
        Task<System.Text.Json.JsonElement> Match() => CatalogCore.CallAsync("feed", w =>
        {
            w.WriteString("query", text);
            w.WriteNumber("year", year);
            w.WriteNumber("page", page);
            w.WriteNumber("primary", primary);
            w.WriteStartArray("items");
            foreach (var hit in hits)
            {
                w.WriteStartObject();
                w.WriteString("id", hit.FilmId);
                w.WriteString("title", hit.Title);
                w.WriteNumber("year", hit.Year);
                w.WriteBoolean("series", hit.Series);
                w.WriteNumber("freshTicks", hit.FreshTicks);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }, ct);

        var matches = await Match().ConfigureAwait(false);
        if (matches.GetProperty("extra").GetBoolean())
        {
            Task<(List<CatalogFeedItem> Items, bool Ok)>[] extras =
            {
                CatalogReleaseFeed.GetNamedAsync("legends_id", null, ct),
                CatalogReleaseFeed.GetNamedAsync("cartoons_id", null, ct),
                CatalogReleaseFeed.GetNamedAsync("cartoons_tv_id", null, ct)
            };
            try
            {
                await Task.WhenAll(extras).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
            foreach (Task<(List<CatalogFeedItem> Items, bool Ok)> extra in extras)
            {
                if (!extra.IsCompletedSuccessfully || !extra.Result.Ok) continue;
                hits.AddRange(extra.Result.Items);
            }
            if (hits.Count > primary) matches = await Match().ConfigureAwait(false);
        }
        var slice = CatalogCore.Select(matches, hits);
        bool hasMore = matches.GetProperty("hasMore").GetBoolean();

        Film?[] results = new Film?[slice.Count];
        int failures = 0;
        using SemaphoreSlim gate = new(6, 6);
        List<Task> tasks = new(slice.Count);
        for (int i = 0; i < slice.Count; i++)
        {
            int index = i;
            tasks.Add(Work(index));
        }
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        List<Film> films = results.Where(film => film != null).Select(film => film!).ToList();
        bool artworkOk = failures == 0;
        return new SourcePage(films, hasMore, ok && artworkOk);

        async Task Work(int index)
        {
            CatalogFeedItem item = slice[index];
            bool acquired = false;
            try
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                acquired = true;
                (ZonaDetail? art, bool resolveOk) =
                    await ZonaCatalog.ResolveArtworkAttemptAsync(item.Title, item.Year, item.Series, ct).ConfigureAwait(false);
                if (!resolveOk)
                {
                    Interlocked.Increment(ref failures);
                    return;
                }
                if (art == null) return;
                Film film = CatalogReleaseFeed.ToFilm(item, art);
                if ((film.Genres?.Length ?? 0) == 0) return;
                results[index] = film;
            }
            catch (Exception)
            {
                Interlocked.Increment(ref failures);
            }
            finally
            {
                if (acquired) gate.Release();
            }
        }
    }
}
