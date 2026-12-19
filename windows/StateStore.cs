using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Vesper;

internal sealed record WatchSource(string Tab, string? Provider = null, string? Voice = null,
    int Height = 0, string? Release = null, int? FileIndex = null, string? Quality = null)
{
    internal static WatchSource From(StreamOption row) =>
        new("online", row.Source?.Provider ?? row.AnimeProvider, row.Studio, row.Height);

    internal StreamOption? Match(IEnumerable<StreamOption> rows) =>
        rows.Where(r => (r.Source?.Provider ?? r.AnimeProvider) == Provider && r.Studio == Voice)
            .OrderBy(r => Math.Abs((long)r.Height - Height)).FirstOrDefault();
}

/// <summary>Сохранённая позиция просмотра одного фильма или серии.</summary>
internal sealed class ProgressEntry
{
    public Film? Film { get; set; }
    public double PositionMs { get; set; }
    public double DurationMs { get; set; }
    public int Season { get; set; }
    public int Episode { get; set; }
    public WatchSource? Source { get; set; }
    public long UpdatedUtc { get; set; }
}

/// <summary>Сохранённая отметка о завершённом просмотре фильма или серии.</summary>
internal sealed class WatchedEntry
{
    public Film? Film { get; set; }
    public int Season { get; set; }
    public int Episode { get; set; }
    public long CompletedUtc { get; set; }
    public bool PerEpisode { get; set; }
}

internal sealed class StoreData
{
    public int Version { get; set; } = 1;
    public string? DownloadDirectory { get; set; }
    public bool? HideZeroSeeders { get; set; }
    public string? LastDirect { get; set; }
    public string? Theme { get; set; }
    public List<Film> Favorites { get; set; } = new();
    public List<ProgressEntry> Progress { get; set; } = new();
    public List<WatchedEntry> Watched { get; set; } = new();
}

/// <summary>
/// Локальное хранилище избранного и истории просмотра.
/// Все операции безопасны при ошибках ввода-вывода: приложение не падает,
/// а текст ошибки можно показать пользователю.
/// </summary>
internal static class StateStore
{
    public const long ResumeThresholdMs = 5_000;
    public const double FinishedFraction = 0.97;
    private const int MaxProgressEntries = 500;
    private const int MaxWatchedEntries = 500;

    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static StoreData _data = new();
    private static bool _loaded;

    public static string DataDirectory
    {
        get
        {
            var custom = Environment.GetEnvironmentVariable("VESPER_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(custom))
                return custom;
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(local))
                local = Path.GetTempPath();
            return Path.Combine(local, "Vesper");
        }
    }

    public static string StateFile => Path.Combine(DataDirectory, "state.json");
    public static string CacheDirectory => Path.Combine(DataDirectory, "cache", "posters");
    public static string? LoadWarning { get; private set; }
    public static string? LastError { get; private set; }

    public static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_loaded)
                return;
            LoadCore();
        }
    }

    private static void LoadCore()
    {
        _loaded = true;
        LoadWarning = null;
        LastError = null;
        _data = new StoreData();

        try
        {
            var path = StateFile;
            if (!File.Exists(path))
                return;

            var json = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
                return;

            var loaded = JsonSerializer.Deserialize<StoreData>(json, JsonOptions);
            if (loaded is null)
                return;

            _data = Sanitize(loaded);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
                                       or NotSupportedException or ArgumentException)
        {
            TryBackupBrokenState();
            _data = new StoreData();
            LoadWarning = "Не удалось прочитать сохранённые данные. Избранное и история начаты заново.";
            LastError = ex.Message;
        }
        catch (Exception ex)
        {
            _data = new StoreData();
            LoadWarning = "Не удалось загрузить сохранённые данные.";
            LastError = ex.Message;
        }
    }

    private static StoreData Sanitize(StoreData source)
    {
        var clean = new StoreData { Version = 1, HideZeroSeeders = source.HideZeroSeeders, Theme = KnownTheme(source.Theme) };
        if (source.LastDirect is { Length: > 0 and <= 200 }) clean.LastDirect = source.LastDirect;
        if (source.DownloadDirectory is { Length: > 0 } directory && Path.IsPathFullyQualified(directory)
            && directory.IndexOfAny(Path.GetInvalidPathChars()) < 0)
            clean.DownloadDirectory = directory;
        var favoriteIds = new HashSet<string>(StringComparer.Ordinal);
        if (source.Favorites is not null)
        {
            foreach (var raw in source.Favorites)
            {
                var film = NormalizeFilm(raw);
                if (film is null || !favoriteIds.Add(film.Id))
                    continue;
                clean.Favorites.Add(film);
            }
        }

        if (source.Progress is not null)
        {
            var byTrack = new Dictionary<(string FilmId, int Season, int Episode), ProgressEntry>();
            foreach (var raw in source.Progress)
            {
                if (raw is null)
                    continue;
                var film = NormalizeFilm(raw.Film);
                if (film is null)
                    continue;

                var duration = raw.DurationMs;
                var position = raw.PositionMs;
                if (double.IsNaN(duration) || double.IsInfinity(duration) || duration <= 0)
                    continue;
                if (double.IsNaN(position) || double.IsInfinity(position) || position <= 0)
                    continue;
                if (position < ResumeThresholdMs || position >= duration * FinishedFraction)
                    continue;

                var season = Math.Max(0, raw.Season);
                var episode = Math.Max(0, raw.Episode);
                var entry = new ProgressEntry
                {
                    Film = film,
                    PositionMs = Math.Min(position, duration),
                    DurationMs = duration,
                    Season = season,
                    Episode = episode,
                    Source = raw.Source,
                    UpdatedUtc = raw.UpdatedUtc,
                };

                var key = TrackKey(film, season, episode);
                if (!byTrack.TryGetValue(key, out var existing) || existing.UpdatedUtc < entry.UpdatedUtc)
                    byTrack[key] = entry;
            }

            clean.Progress = byTrack.Values
                .OrderByDescending(e => e.UpdatedUtc)
                .Take(MaxProgressEntries)
                .ToList();
        }

        if (source.Watched is not null)
        {
            var byTrack = new Dictionary<(string FilmId, int Season, int Episode), WatchedEntry>();
            foreach (var raw in source.Watched)
            {
                if (raw is null)
                    continue;
                var film = NormalizeFilm(raw.Film);
                if (film is null)
                    continue;

                var season = Math.Max(0, raw.Season);
                var episode = Math.Max(0, raw.Episode);
                var entry = new WatchedEntry
                {
                    Film = film,
                    Season = season,
                    Episode = episode,
                    CompletedUtc = raw.CompletedUtc,
                    PerEpisode = film.Series && raw.PerEpisode,
                };

                var key = TrackKey(film, season, episode);
                if (!byTrack.TryGetValue(key, out var existing))
                {
                    byTrack[key] = entry;
                }
                else if (existing.CompletedUtc <= entry.CompletedUtc)
                {
                    entry.PerEpisode = entry.PerEpisode || existing.PerEpisode;
                    byTrack[key] = entry;
                }
                else
                {
                    existing.PerEpisode = existing.PerEpisode || entry.PerEpisode;
                }
            }

            clean.Watched = byTrack.Values
                .OrderByDescending(e => e.CompletedUtc)
                .Take(MaxWatchedEntries)
                .ToList();
        }

        return clean;
    }

    private static (string FilmId, int Season, int Episode) TrackKey(Film film, int season, int episode)
    {
        var id = film.Id.Trim();
        return film.Series
            ? (id, Math.Max(0, season), Math.Max(0, episode))
            : (id, 0, 0);
    }

    private static Film? NormalizeFilm(Film? film)
    {
        if (film is null || string.IsNullOrWhiteSpace(film.Id))
            return null;

        static string Clean(string? value) => value ?? string.Empty;

        return film with
        {
            Id = Clean(film.Id).Trim(),
            Title = Clean(film.Title),
            Original = Clean(film.Original),
            Poster = Clean(film.Poster),
            Backdrop = Clean(film.Backdrop),
            Overview = Clean(film.Overview),
            Year = Math.Max(0, film.Year),
            Rating = double.IsNaN(film.Rating) || double.IsInfinity(film.Rating) ? 0 : film.Rating,
            Episodes = Math.Max(0, film.Episodes),
            Season = Math.Max(0, film.Season),
            Shiki = Math.Max(0, film.Shiki),
            Liberty = Math.Max(0, film.Liberty),
        };
    }

    private static void TryBackupBrokenState()
    {
        try
        {
            var path = StateFile;
            if (!File.Exists(path))
                return;
            Directory.CreateDirectory(DataDirectory);
            var backup = Path.Combine(DataDirectory, $"state.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.Move(path, backup, overwrite: true);
        }
        catch
        {
            // Резервная копия — необязательный шаг; не мешает запуску приложения.
        }
    }

    public static IReadOnlyList<Film> GetFavorites()
    {
        EnsureLoaded();
        lock (Gate)
        {
            return _data.Favorites.ToList();
        }
    }

    public static bool IsFavorite(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;
        EnsureLoaded();
        lock (Gate)
        {
            return _data.Favorites.Any(f => string.Equals(f.Id, id, StringComparison.Ordinal));
        }
    }

    public static bool ToggleFavorite(Film film)
    {
        EnsureLoaded();
        lock (Gate)
        {
            var index = _data.Favorites.FindIndex(f => string.Equals(f.Id, film.Id, StringComparison.Ordinal));
            if (index >= 0)
            {
                _data.Favorites.RemoveAt(index);
                return false;
            }

            _data.Favorites.Insert(0, NormalizeFilm(film) ?? film);
            return true;
        }
    }

    public static bool IsWatched(string filmId)
    {
        if (string.IsNullOrWhiteSpace(filmId))
            return false;
        EnsureLoaded();
        lock (Gate)
        {
            var entries = WatchedEntriesLocked(filmId);
            if (entries.Count == 0)
                return false;

            var film = entries.OrderByDescending(w => w.CompletedUtc).First().Film!;
            return IsWatchedCore(film, entries);
        }
    }

    public static bool IsFilmWatched(Film film)
    {
        if (film is null || string.IsNullOrWhiteSpace(film.Id))
            return false;
        EnsureLoaded();
        lock (Gate)
        {
            var entries = WatchedEntriesLocked(film.Id.Trim());
            return entries.Count > 0 && IsWatchedCore(film, entries);
        }
    }

    private static List<WatchedEntry> WatchedEntriesLocked(string filmId)
    {
        return _data.Watched
            .Where(w => w.Film is not null && string.Equals(w.Film.Id, filmId, StringComparison.Ordinal))
            .ToList();
    }

    private static bool IsWatchedCore(Film film, IReadOnlyList<WatchedEntry> entries)
    {
        if (!film.Series)
            return true;
        return IsSeriesComplete(film, entries);
    }

    private static bool IsSeriesComplete(Film film, IReadOnlyList<WatchedEntry> entries)
    {
        if (!film.Anime)
            return false;
        int total = film.Episodes;
        if (total <= 0)
            return false;

        var season = Math.Max(0, film.Season);
        var watchedEpisodes = new HashSet<int>();
        foreach (var entry in entries)
        {
            if (!entry.PerEpisode || entry.Film is null)
                continue;
            if (!entry.Film.Series || !entry.Film.Anime)
                continue;
            if (entry.Season != season)
                continue;
            if (entry.Episode < 1 || entry.Episode > total)
                continue;
            watchedEpisodes.Add(entry.Episode);
        }

        return watchedEpisodes.Count >= total;
    }

    public static ProgressEntry? GetProgress(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        EnsureLoaded();
        lock (Gate)
        {
            var entry = _data.Progress
                .Where(p => p.Film is not null && string.Equals(p.Film.Id, id, StringComparison.Ordinal))
                .OrderByDescending(p => p.UpdatedUtc)
                .FirstOrDefault();
            return CopyProgress(entry);
        }
    }

    public static ProgressEntry? GetProgress(string? id, int season, int episode)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        EnsureLoaded();
        lock (Gate)
        {
            var entry = _data.Progress
                .Where(p => p.Film is not null && string.Equals(p.Film.Id, id, StringComparison.Ordinal))
                .OrderByDescending(p => p.UpdatedUtc)
                .FirstOrDefault(p =>
                {
                    var film = p.Film!;
                    return TrackKey(film, p.Season, p.Episode) == TrackKey(film, season, episode);
                });
            return CopyProgress(entry);
        }
    }

    private static ProgressEntry? CopyProgress(ProgressEntry? entry)
    {
        if (entry?.Film is null)
            return null;
        return new ProgressEntry
        {
            Film = entry.Film,
            PositionMs = entry.PositionMs,
            DurationMs = entry.DurationMs,
            Season = entry.Season,
            Episode = entry.Episode,
            Source = entry.Source,
            UpdatedUtc = entry.UpdatedUtc,
        };
    }

    public static ProgressEntry[] History()
    {
        EnsureLoaded();
        lock (Gate)
        {
            var completed = _data.Watched.Where(w => w.Film != null).Select(w => new ProgressEntry
            {
                Film = w.Film, Season = w.Season, Episode = w.Episode, UpdatedUtc = w.CompletedUtc
            });
            return GetProgressEntries().Concat(completed).OrderByDescending(p => p.UpdatedUtc)
                .DistinctBy(p => TrackKey(p.Film!, p.Season, p.Episode)).Take(500).ToArray();
        }
    }

    public static void Forget(ProgressEntry entry)
    {
        EnsureLoaded();
        lock (Gate)
        {
            var key = TrackKey(entry.Film!, entry.Season, entry.Episode);
            _data.Progress.RemoveAll(p => p.Film != null && TrackKey(p.Film, p.Season, p.Episode) == key);
            _data.Watched.RemoveAll(p => p.Film != null && TrackKey(p.Film, p.Season, p.Episode) == key);
        }
    }

    public static IReadOnlyList<ProgressEntry> GetProgressEntries()
    {
        EnsureLoaded();
        lock (Gate)
        {
            return _data.Progress
                .Where(p => p.Film is not null && p.DurationMs > 0 && p.PositionMs >= ResumeThresholdMs)
                .OrderByDescending(p => p.UpdatedUtc)
                .Select(p => new ProgressEntry
                {
                    Film = p.Film,
                    PositionMs = p.PositionMs,
                    DurationMs = p.DurationMs,
                    Season = p.Season,
                    Episode = p.Episode,
                    Source = p.Source,
                    UpdatedUtc = p.UpdatedUtc,
                })
                .ToList();
        }
    }

    /// <summary>
    /// Обновляет позицию. Позиции короче порога не затирают сохранённый прогресс,
    /// а почти досмотренный фильм убирается из «Продолжить просмотр».
    /// </summary>
    public static void UpdateProgress(Film film, int season, int episode, long positionMs, long durationMs, WatchSource? source = null)
    {
        var normalized = NormalizeFilm(film);
        if (normalized is null)
            return;
        EnsureLoaded();

        lock (Gate)
        {
            // Пока длительность неизвестна (поток ещё открывается), ничего не меняем.
            if (durationMs <= 0)
                return;

            var duration = (double)durationMs;
            var position = Math.Clamp((double)positionMs, 0d, duration);
            var safeSeason = Math.Max(0, season);
            var safeEpisode = Math.Max(0, episode);
            var key = TrackKey(normalized, safeSeason, safeEpisode);
            var existing = _data.Progress.FirstOrDefault(p =>
                p.Film is not null && TrackKey(p.Film, p.Season, p.Episode) == key);

            if (position >= duration * FinishedFraction)
            {
                if (existing is not null)
                    _data.Progress.Remove(existing);
                RememberWatched(normalized, safeSeason, safeEpisode);
                return;
            }

            if (position < ResumeThresholdMs)
                return;

            var entry = existing ?? new ProgressEntry();
            entry.Film = normalized;
            entry.Source = source;
            entry.PositionMs = position;
            entry.DurationMs = duration;
            entry.Season = safeSeason;
            entry.Episode = safeEpisode;
            entry.UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            _data.Progress.Remove(entry);
            _data.Progress.Insert(0, entry);
            if (_data.Progress.Count > MaxProgressEntries)
                _data.Progress.RemoveRange(MaxProgressEntries, _data.Progress.Count - MaxProgressEntries);
        }
    }

    private static void RememberWatched(Film film, int season, int episode)
    {
        var normalized = NormalizeFilm(film);
        if (normalized is null)
            return;

        var safeSeason = Math.Max(0, season);
        var safeEpisode = Math.Max(0, episode);
        var key = TrackKey(normalized, safeSeason, safeEpisode);
        var existing = _data.Watched.FirstOrDefault(w =>
            w.Film is not null && TrackKey(w.Film, w.Season, w.Episode) == key);
        if (existing is not null)
            _data.Watched.Remove(existing);

        _data.Watched.Insert(0, new WatchedEntry
        {
            Film = normalized,
            Season = safeSeason,
            Episode = safeEpisode,
            CompletedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PerEpisode = normalized.Series,
        });
        if (_data.Watched.Count > MaxWatchedEntries)
            _data.Watched.RemoveRange(MaxWatchedEntries, _data.Watched.Count - MaxWatchedEntries);
    }

    internal static string? DownloadDirectory
    {
        get
        {
            EnsureLoaded();
            lock (Gate) return _data.DownloadDirectory;
        }
    }

    internal static bool SaveDownloadDirectory(string? directory)
    {
        EnsureLoaded();
        lock (Gate)
        {
            string? previous = _data.DownloadDirectory;
            _data.DownloadDirectory = directory;
            if (SaveNow(out _)) return true;
            _data.DownloadDirectory = previous;
            return false;
        }
    }

    /// <summary>Скрывать раздачи с нулём сидов. Если настройка ещё не сохранялась, она включена.</summary>
    internal static bool HideZeroSeeders
    {
        get
        {
            EnsureLoaded();
            lock (Gate) return _data.HideZeroSeeders ?? true;
        }
    }

    internal static string? LastDirect
    {
        get { EnsureLoaded(); lock (Gate) return _data.LastDirect; }
    }

    internal static void RememberDirect(StreamOption option)
    {
        if (option.Preference is not { Length: > 0 and <= 200 } value) return;
        EnsureLoaded();
        lock (Gate) _data.LastDirect = value;
    }

    internal static string Theme
    {
        get
        {
            EnsureLoaded();
            lock (Gate) return string.IsNullOrEmpty(_data.Theme) ? "graphite" : _data.Theme;
        }
    }

    internal static bool SaveTheme(string theme)
    {
        EnsureLoaded();
        var known = KnownTheme(theme);
        if (known is null)
            return false;
        lock (Gate)
        {
            string? previous = _data.Theme;
            _data.Theme = known;
            if (SaveNow(out _)) return true;
            _data.Theme = previous;
            return false;
        }
    }

    private static string? KnownTheme(string? theme) => theme switch
    {
        "graphite" or "black" or "cool" or "soft" or "warm" or "indigo" => theme,
        _ => null,
    };

    internal static bool SaveHideZeroSeeders(bool hide)
    {
        EnsureLoaded();
        lock (Gate)
        {
            bool? previous = _data.HideZeroSeeders;
            _data.HideZeroSeeders = hide;
            if (SaveNow(out _)) return true;
            _data.HideZeroSeeders = previous;
            return false;
        }
    }

    public static bool SaveNow(out string? error)
    {
        EnsureLoaded();
        lock (Gate)
        {
            error = null;
            var path = StateFile;
            var temp = path + ".tmp";
            try
            {
                Directory.CreateDirectory(DataDirectory);
                var json = JsonSerializer.Serialize(_data, JsonOptions);
                File.WriteAllText(temp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(temp, path, overwrite: true);
                LastError = null;
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                error = ex.Message;
                try
                {
                    if (File.Exists(temp))
                        File.Delete(temp);
                }
                catch
                {
                    // Игнорируем: главное — сообщить исходную ошибку сохранения.
                }
                return false;
            }
        }
    }
}
