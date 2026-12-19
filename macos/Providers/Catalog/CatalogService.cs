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

    private sealed record SearchPart(List<Film> Films, bool Ok, bool HasMore, int Priority)
    {
        internal static SearchPart Failed(int priority) => new(new List<Film>(), false, false, priority);
    }

    private sealed record RankedFilm(Film Film, int Priority, int Order);

    private sealed class FilmKeys
    {
        private readonly HashSet<string> keys = new(StringComparer.Ordinal);

        internal bool Add(Film film)
        {
            if (film == null || string.IsNullOrWhiteSpace(film.Id) || string.IsNullOrWhiteSpace(film.Title)) return false;
            List<string> filmKeys = KeysOf(film);
            foreach (string key in filmKeys)
                if (keys.Contains(key)) return false;
            foreach (string key in filmKeys) keys.Add(key);
            return true;
        }

        private static List<string> KeysOf(Film film)
        {
            string year = film.Year.ToString(CultureInfo.InvariantCulture);
            string type = film.Series ? "s:" : "m:";
            List<string> list = new(4)
            {
                "id:" + film.Id,
                type + year + ":" + CatalogText.Normalized(film.Title)
            };
            if (film.Anime && film.Shiki > 0)
                list.Add("shiki:" + type + year + ":" + film.Shiki.ToString(CultureInfo.InvariantCulture));
            if (film.Anime && film.Liberty > 0)
                list.Add("lib:" + film.Liberty.ToString(CultureInfo.InvariantCulture));
            return list;
        }
    }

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
        if (name == "search" && !CatalogText.TryParseQuery(rawQuery, out _, out _))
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

    private static async Task<SearchPart> RunSearchPart(
        Func<CancellationToken, Task<SearchPart>> load, CancellationToken caller, CancellationToken ct, int priority)
    {
        caller.ThrowIfCancellationRequested();
        try
        {
            SearchPart part = await load(ct).ConfigureAwait(false);
            caller.ThrowIfCancellationRequested();
            return part;
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return SearchPart.Failed(priority);
        }
    }

    private static void AppendUnique(List<Film> output, FilmKeys keys, IEnumerable<Film> films)
    {
        foreach (Film film in films)
        {
            if (!keys.Add(film)) continue;
            output.Add(film);
        }
    }

    private static bool HasExactFilterValue(string[]? values)
    {
        return values != null && values.Any(value => !string.IsNullOrWhiteSpace(value));
    }

    private static bool MatchesFilter(Film film, CatalogFilter filter)
    {
        if (film.Rating < filter.Rating) return false;
        if (filter.Start > 0 && film.Year < filter.Start) return false;
        if (filter.End > 0 && (film.Year == 0 || film.Year > filter.End)) return false;
        string[] include = CatalogFilterNames.Usable(filter.Include);
        string[] exclude = CatalogFilterNames.Usable(filter.Exclude);
        string[] yes = CatalogFilterNames.Usable(filter.Yes);
        string[] no = CatalogFilterNames.Usable(filter.No);
        string[] genres = film.Genres ?? Array.Empty<string>();
        string[] countries = film.Countries ?? Array.Empty<string>();
        if (include.Length > 0 && !genres.Any(genre => include.Any(item => CatalogFilterNames.SameGenre(item, genre)))) return false;
        if (exclude.Length > 0 && genres.Any(genre => exclude.Any(item => CatalogFilterNames.SameGenre(item, genre)))) return false;
        if (yes.Length > 0 && !countries.Any(country => yes.Any(item => CatalogFilterNames.SameCountry(item, country)))) return false;
        if (no.Length > 0 && countries.Any(country => no.Any(item => CatalogFilterNames.SameCountry(item, country)))) return false;
        return true;
    }

    private static List<Film> FilterFilms(IEnumerable<Film> films, CatalogFilter filter)
    {
        if (filter.Count == 0 || (filter.Count == 1 && filter.Fresh)) return films.ToList();
        List<Film> result = new();
        foreach (Film film in films)
            if (MatchesFilter(film, filter)) result.Add(film);
        return result;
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
            for (int i = 0; i < batchResults.Length && output.Count < target; i++)
            {
                Film? film = batchResults[i];
                if (film != null) output.Add(film);
            }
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
                if (!MatchesFilter(film, filter)) return;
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

        List<Film> merged = new();
        FilmKeys keys = new();
        AppendUnique(merged, keys, feed.Films);
        AppendUnique(merged, keys, zona.Films);
        List<Film> filtered = FilterFilms(merged, filter);
        bool allOk = zona.Ok;
        if (!feed.Ok && zona.Films.Count == 0) allOk = false;
        bool hasMore = zona.HasMore || !allOk;
        return new PageCore(filtered, hasMore, allOk);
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
                var first = FilterFilms((await ready.ConfigureAwait(false)).Films, filter);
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

        List<Film> merged = new();
        FilmKeys keys = new();
        AppendUnique(merged, keys, feedMovies.Films);
        AppendUnique(merged, keys, feedSeries.Films);
        AppendUnique(merged, keys, movies.Films);
        AppendUnique(merged, keys, anime.Films);
        AppendUnique(merged, keys, series.Films);
        List<Film> filtered = FilterFilms(merged, filter);
        bool allOk = movies.Ok && series.Ok && anime.Ok;
        if ((!feedMovies.Ok || !feedSeries.Ok) && movies.Films.Count == 0 && series.Films.Count == 0 && anime.Films.Count == 0)
            allOk = false;
        bool hasMore = movies.HasMore || series.HasMore || anime.HasMore || !allOk;
        return new PageCore(filtered, hasMore, allOk);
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
            return new PageCore(FilterFilms(primary.Films, filter), primary.HasMore, true);
        }
        if (primary.Ok && page > 1)
        {
            return new PageCore(new List<Film>(), primary.HasMore, true);
        }
        SourcePage fallback = await RunSource(
            t => LoadShikimoriFallbackPageAsync(movies, page, filter, t), caller, ct).ConfigureAwait(false);
        if (fallback.Films.Count > 0)
        {
            return new PageCore(
                FilterFilms(fallback.Films, filter),
                fallback.HasMore || !fallback.Ok,
                fallback.Ok);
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
            List<Film> merged = new();
            FilmKeys keys = new();
            AppendUnique(merged, keys, series.Films);
            AppendUnique(merged, keys, movies.Films);
            List<Film> filtered = FilterFilms(merged, filter);
            bool allOk = series.Ok && movies.Ok;
            bool hasMore = series.HasMore || movies.HasMore || !allOk;
            return new PageCore(filtered, hasMore, allOk);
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
        List<Film> fallbackMerged = new();
        FilmKeys fallbackKeys = new();
        AppendUnique(fallbackMerged, fallbackKeys, fbSeries.Films);
        AppendUnique(fallbackMerged, fallbackKeys, fbMovies.Films);
        List<Film> fallbackFiltered = FilterFilms(fallbackMerged, filter);
        if (fallbackMerged.Count > 0)
        {
            bool fbOk = fbSeries.Ok && fbMovies.Ok;
            return new PageCore(fallbackFiltered, fbSeries.HasMore || fbMovies.HasMore || !fbOk, fbOk);
        }
        bool confirmedEmpty = series.Ok && movies.Ok && fbSeries.Ok && fbMovies.Ok;
        bool hasMoreFinal = series.HasMore || movies.HasMore || fbSeries.HasMore || fbMovies.HasMore || !confirmedEmpty;
        return new PageCore(new List<Film>(), hasMoreFinal, confirmedEmpty);
    }

    private static async Task<PageCore> LoadSearchPageAsync(
        string query, int page, CatalogFilter filter, CancellationToken caller, CancellationToken ct)
    {
        if (!CatalogText.TryParseQuery(query, out string text, out int year))
            return new PageCore(new List<Film>(), false, true);
        IReadOnlyList<string> tokens = CatalogText.Tokens(text);

        Task<SearchPart> zonaTask = page == 1
            ? RunSearchPart(t => SearchZonaAsync(text, year, tokens, t), caller, ct, 4)
            : Task.FromResult(new SearchPart(new List<Film>(), true, false, 4));
        Task<SearchPart> libTask = page == 1
            ? RunSearchPart(t => SearchAniLibertyAsync(text, year, t), caller, ct, 5)
            : Task.FromResult(new SearchPart(new List<Film>(), true, false, 5));
        Task<SearchPart> feedTask = RunSearchPart(
            t => SearchFeedAsync(text, year, tokens, page, t), caller, ct, 3);
        Task<SearchPart> rutubeTask = page == 1
            ? RunSearchPart(t => SearchRutubeAsync(text, year, t), caller, ct, 1)
            : Task.FromResult(new SearchPart(new List<Film>(), true, false, 1));
        Task<SearchPart> shikiTask = RunSearchPart(
            t => SearchShikimoriAsync(text, year, page, filter, t), caller, ct, 2);

        SearchPart zona = await zonaTask.ConfigureAwait(false);
        SearchPart lib = await libTask.ConfigureAwait(false);
        SearchPart feed = await feedTask.ConfigureAwait(false);
        SearchPart shiki = await shikiTask.ConfigureAwait(false);
        SearchPart rutube = await rutubeTask.ConfigureAwait(false);
        caller.ThrowIfCancellationRequested();

        List<RankedFilm> candidates = new();
        int order = 0;
        foreach (SearchPart part in new[] { lib, zona, feed, shiki, rutube })
        {
            foreach (Film film in part.Films)
                candidates.Add(new RankedFilm(film, part.Priority, order++));
        }

        // Choose the richest duplicate first (AniLiberty > zona > release feed > Shikimori-only).
        candidates.Sort((a, b) =>
        {
            int compare = b.Priority.CompareTo(a.Priority);
            if (compare != 0) return compare;
            compare = (b.Film.Backdrop.Length > 0).CompareTo(a.Film.Backdrop.Length > 0);
            if (compare != 0) return compare;
            compare = (b.Film.Poster.Length > 0).CompareTo(a.Film.Poster.Length > 0);
            if (compare != 0) return compare;
            return a.Order.CompareTo(b.Order);
        });
        FilmKeys keys = new();
        List<RankedFilm> unique = new();
        foreach (RankedFilm entry in candidates)
            if (keys.Add(entry.Film)) unique.Add(entry);

        unique.Sort((a, b) =>
        {
            int compare = MatchQuality(a.Film, text).CompareTo(MatchQuality(b.Film, text));
            if (compare != 0) return compare;
            compare = b.Priority.CompareTo(a.Priority);
            if (compare != 0) return compare;
            return a.Order.CompareTo(b.Order);
        });
        List<Film> output = FilterFilms(unique.Select(entry => entry.Film), filter);

        bool allOk;
        if (page == 1)
        {
            allOk = zona.Ok && feed.Ok && lib.Ok;
        }
        else
        {
            allOk = shiki.Ok && feed.Ok;
        }
        bool optionalFailure = page == 1 && !shiki.Ok;
        bool hasMore = zona.HasMore || lib.HasMore || feed.HasMore || shiki.HasMore || !allOk || optionalFailure;
        return new PageCore(output, hasMore, allOk);
    }

    private static async Task<SearchPart> SearchRutubeAsync(string text, int year, CancellationToken ct)
    {
        var matches = await RutubeCatalog.SearchAsync(text, ct).ConfigureAwait(false);
        var films = new List<Film>();
        foreach (var row in matches)
        {
            if (row.Poster.Length == 0 || !CatalogText.ContainsAll(CatalogText.Normalized(row.Title), CatalogText.Tokens(text))
                || (year > 0 && row.Year != year) || (row.Season > 1)) continue;
            films.Add(new Film("rutube-" + row.Id, row.Title, "", row.Year, row.Season > 0, false,
                row.Poster, row.Poster, "", row.Rating));
        }
        return new SearchPart(films, true, false, 1);
    }

    private static async Task<SearchPart> SearchZonaAsync(
        string text, int year, IReadOnlyList<string> tokens, CancellationToken ct)
    {
        (List<ZonaCard> cards, bool ok, _) = await ZonaCatalog.SearchPageAsync(text, year, 1, ct).ConfigureAwait(false);
        if (!ok) return SearchPart.Failed(4);
        (List<Film> films, bool detailsOk) = await ResolveZonaDetailsAsync(cards, false, ct).ConfigureAwait(false);
        List<Film> filtered = new();
        foreach (Film film in films)
        {
            if (string.IsNullOrWhiteSpace(film.Poster)) continue;
            if (year > 0 && film.Year != year) continue;
            string haystack = CatalogText.Normalized(film.Title + " " + film.Original);
            if (!CatalogText.ContainsAll(haystack, tokens)) continue;
            filtered.Add(film);
        }
        return new SearchPart(filtered, detailsOk, false, 4);
    }

    private static async Task<SearchPart> SearchAniLibertyAsync(string text, int year, CancellationToken ct)
    {
        (List<Film> films, bool ok, bool hasMore) =
            await AniLibertyCatalog.SearchPageAsync(text, year, 1, ct).ConfigureAwait(false);
        return new SearchPart(films, ok, hasMore, 5);
    }

    private static async Task<SearchPart> SearchShikimoriAsync(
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
        return new SearchPart(films, ok, hasMore, 2);
    }

    private static async Task<SearchPart> SearchFeedAsync(
        string text, int year, IReadOnlyList<string> tokens, int page, CancellationToken ct)
    {
        Task<(List<CatalogFeedItem> Items, bool Ok)> movieTask = CatalogReleaseFeed.GetAsync(false, 0, ct);
        Task<(List<CatalogFeedItem> Items, bool Ok)> seriesTask = CatalogReleaseFeed.GetAsync(true, 0, ct);
        (List<CatalogFeedItem> Items, bool Ok) movies = await movieTask.ConfigureAwait(false);
        (List<CatalogFeedItem> Items, bool Ok) series = await seriesTask.ConfigureAwait(false);
        bool ok = movies.Ok || series.Ok;

        List<CatalogFeedItem> hits = new();
        hits.AddRange(CatalogReleaseFeed.Filter(movies.Items, tokens, year));
        hits.AddRange(CatalogReleaseFeed.Filter(series.Items, tokens, year));
        HashSet<string> seenIds = new(StringComparer.Ordinal);
        HashSet<string> seenKeys = new(StringComparer.Ordinal);
        List<CatalogFeedItem> uniqueHits = new();
        foreach (CatalogFeedItem item in hits.OrderByDescending(item => item.FreshTicks))
        {
            if (!seenIds.Add(item.FilmId)) continue;
            string key = (item.Series ? "s:" : "m:") + item.Year.ToString(CultureInfo.InvariantCulture) + ":" +
                         CatalogText.Normalized(item.Title);
            if (!seenKeys.Add(key)) continue;
            uniqueHits.Add(item);
        }

        if (uniqueHits.Count < 3 && year == 0 && text.Length > 0)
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
                foreach (CatalogFeedItem item in CatalogReleaseFeed.Filter(extra.Result.Items, tokens, year))
                {
                    if (!seenIds.Add(item.FilmId)) continue;
                    string key = (item.Series ? "s:" : "m:") + item.Year.ToString(CultureInfo.InvariantCulture) + ":" +
                                 CatalogText.Normalized(item.Title);
                    if (!seenKeys.Add(key)) continue;
                    uniqueHits.Add(item);
                }
            }
            uniqueHits = uniqueHits.OrderByDescending(item => item.FreshTicks).ToList();
        }

        const int feedPageSize = 10;
        int start = (page - 1) * feedPageSize;
        if (start >= uniqueHits.Count) return new SearchPart(new List<Film>(), ok, false, 3);
        List<CatalogFeedItem> slice = uniqueHits.Skip(start).Take(feedPageSize).ToList();
        bool hasMore = uniqueHits.Count > start + slice.Count;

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
        return new SearchPart(films, ok && artworkOk, hasMore, 3);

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

    private static int MatchQuality(Film film, string text)
    {
        string query = CatalogText.Normalized(text);
        if (query.Length == 0) return 0;
        string title = CatalogText.Normalized(film.Title);
        string original = CatalogText.Normalized(film.Original);
        if (title == query || original == query) return 0;
        if (title.StartsWith(query, StringComparison.Ordinal) || original.StartsWith(query, StringComparison.Ordinal)) return 1;
        if (title.Contains(query, StringComparison.Ordinal) || original.Contains(query, StringComparison.Ordinal)) return 2;
        return 3;
    }
}
