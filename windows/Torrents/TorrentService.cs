using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vesper;

/// <summary>Строка результата поиска локального torrent-движка.</summary>
internal sealed record TorrentRow(
    string Id,
    string Provider,
    string Audio,
    IReadOnlyList<string> Studios,
    string Codec,
    int Height,
    int Seeds,
    string SelectionJson);

internal sealed record TorrentVideoChoice(int Index, string Name, long Size);

internal sealed class TorrentStudioGroup
{
    public string Name { get; }
    public string Key { get; }
    public List<TorrentRow> Releases { get; } = new();

    public TorrentStudioGroup(string name, string key)
    {
        Name = name;
        Key = key;
    }
}

/// <summary>Проверенный запрос к каталогу движка.</summary>
internal sealed class TorrentQuery
{
    public string Title { get; }
    public string Original { get; }
    public int Year { get; }
    public int Season { get; }
    public int Episode { get; }
    public bool Anime { get; }
    public int Shiki { get; }
    public int Liberty { get; }
    public byte[] QueryJson { get; }
    public string ContextKey { get; }

    private TorrentQuery(string title, string original, int year, int season, int episode, bool anime, int shiki, int liberty)
    {
        Title = title;
        Original = original;
        Year = year;
        Season = season;
        Episode = episode;
        Anime = anime;
        Shiki = shiki;
        Liberty = liberty;
        QueryJson = BuildQueryJson();
        ContextKey = Encoding.UTF8.GetString(QueryJson);
    }

    public static TorrentQuery Create(Film film, int season, int episode)
    {
        if (film is null) throw new ArgumentNullException(nameof(film));
        string title = (film.Title ?? "").Trim();
        string original = (film.Original ?? "").Trim();
        if (title.Length == 0 || !title.Any(c => char.IsLetterOrDigit(c)) ||
            Encoding.UTF8.GetByteCount(title) > 1024 || Encoding.UTF8.GetByteCount(original) > 1024)
            throw new ArgumentException("Проверьте название фильма", nameof(film));
        if (film.Year != 0 && (film.Year < 1870 || film.Year > 2200))
            throw new ArgumentException("Проверьте год выпуска", nameof(film));
        if (film.Series && (season < 1 || season > 999 || episode < 1 || episode > 99999))
            throw new ArgumentException("Проверьте сезон и серию", nameof(season));
        int s = film.Series ? season : 0;
        int e = film.Series ? episode : 0;
        bool anime = film.Anime;
        int shiki = anime ? Math.Max(0, film.Shiki) : 0;
        int liberty = anime ? Math.Max(0, film.Liberty) : 0;
        return new TorrentQuery(title, original, film.Year, s, e, anime, shiki, liberty);
    }

    private byte[] BuildQueryJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("title", Title);
            writer.WriteString("original", Original);
            writer.WriteNumber("year", Year);
            writer.WriteNumber("season", Season);
            writer.WriteNumber("episode", Episode);
            writer.WriteBoolean("chiq", false);
            if (Anime)
            {
                writer.WriteBoolean("anime", true);
                writer.WriteNumber("shiki", Shiki);
                writer.WriteNumber("liberty", Liberty);
            }
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    public byte[] BuildSearchRequest(string origin)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("op", "search");
            writer.WriteString("origin", origin);
            writer.WritePropertyName("query");
            writer.WriteRawValue(QueryJson, skipInputValidation: true);
            writer.WriteString("id", "");
            writer.WriteEndObject();
        }
        stream.WriteByte((byte)'\n');
        return stream.ToArray();
    }

    public byte[] BuildPlayRequest(string origin, string id, string selectionJson, bool allowFileChoice = false)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("op", "play");
            writer.WriteString("origin", origin);
            writer.WritePropertyName("query");
            writer.WriteRawValue(QueryJson, skipInputValidation: true);
            writer.WriteString("id", id);
            if (selectionJson.Length > 0)
            {
                writer.WritePropertyName("selection");
                writer.WriteRawValue(Encoding.UTF8.GetBytes(selectionJson), skipInputValidation: true);
            }
            if (allowFileChoice) writer.WriteBoolean("allowFileChoice", true);
            writer.WriteEndObject();
        }
        stream.WriteByte((byte)'\n');
        return stream.ToArray();
    }
}

/// <summary>
/// Поиск раздач с русской озвучкой и открытие потока через локальный движок Vesper.
/// Обмен с vesper-engine.exe идёт только по stdin/stdout, без shell и внешнего сервера.
/// </summary>
public static class TorrentService
{
    internal static TimeSpan SearchTimeout = TimeSpan.FromSeconds(20);
    internal static TimeSpan PlayTimeout = TimeSpan.FromSeconds(75);
    internal static TimeSpan VideoChoiceTimeout = TimeSpan.FromSeconds(165);

    private const string Origin = "https://jac.red";
    private const int MaxResults = 100;
    private const int MaxItemsScanned = 512;
    private const int MaxVideoChoices = 2048;
    private const int MaxVideoNameLength = 512;
    private const string NoVideoChoicesMessage = "В раздаче не найдено подходящих видео. Выберите другую раздачу";

    private static readonly Regex LocalIdPattern = new(@"\Alocal_[A-Za-z0-9_-]{43}\z", RegexOptions.CultureInvariant);
    private static readonly Regex RussianAudioPattern = new(
        @"\A(?:Русский (?:дубляж|многоголосый|двухголосый|одноголосый)|Русская озвучка)\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex StudioPattern = new(
        @"\A[\p{L}0-9][\p{L}0-9 _()+.×-]{0,40}\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex JacRedPattern = new(
        @"\AJacRed · [A-Za-z0-9][A-Za-z0-9._-]{0,34}\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex ControlPattern = new(@"[\p{Cc}\p{Cf}]+", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> SafeVideoExtensions = new(StringComparer.Ordinal)
    {
        ".mkv", ".mp4", ".avi", ".m4v", ".webm", ".mov", ".ts", ".m2ts", ".mpg", ".mpeg",
    };

    internal static TimeSpan SearchCacheTtl = TimeSpan.FromMinutes(2);
    internal static int SearchCacheCapacity = 32;
    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, SearchCacheEntry> SearchCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, InFlightSearch> InFlightSearches = new(StringComparer.Ordinal);

    private sealed class SearchCacheEntry
    {
        public IReadOnlyList<TorrentChoice> Choices { get; init; } = Array.Empty<TorrentChoice>();
        public Dictionary<string, string> Rows { get; init; } = new(StringComparer.Ordinal);
        public long SavedAt { get; init; }
        public long LastUsed { get; set; }
    }

    private sealed class InFlightSearch
    {
        public InFlightSearch(string key, TorrentQuery query)
        {
            Key = key;
            Query = query;
        }

        public string Key { get; }
        public TorrentQuery Query { get; }
        public CancellationTokenSource Cts { get; } = new();
        public Task<IReadOnlyList<TorrentChoice>> Task { get; set; } = null!;
        public int Waiters { get; set; }
        public bool Completed { get; set; }
    }

    private static string ContextKeyOf(Film film, TorrentQuery query) =>
        (film.Id ?? string.Empty) + "\u001f" + query.ContextKey;

    internal static void ClearCaches()
    {
        lock (CacheGate)
        {
            SearchCache.Clear();
        }
    }

    /// <summary>Ищет раздачи для фильма (season=episode=0) или серии сериала.</summary>
    public static async Task<IReadOnlyList<TorrentChoice>> SearchAsync(Film film, int season, int episode, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (film is null) throw new ArgumentNullException(nameof(film));
        TorrentQuery query = TorrentQuery.Create(film, season, episode);
        string key = ContextKeyOf(film, query);
        InFlightSearch flight;
        lock (CacheGate)
        {
            if (TryGetCachedLocked(key, out IReadOnlyList<TorrentChoice> cached))
                return cached;
            if (!InFlightSearches.TryGetValue(key, out flight!))
            {
                flight = new InFlightSearch(key, query);
                InFlightSearches[key] = flight;
                flight.Task = Task.Run(() => RunSharedSearchAsync(flight));
                _ = flight.Task.ContinueWith(static task => { _ = task.Exception; },
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            flight.Waiters++;
        }

        bool released = false;
        try
        {
            return await flight.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            bool canceledFlight = ReleaseWaiter(flight);
            released = true;
            if (canceledFlight)
            {
                try { await flight.Task.ConfigureAwait(false); } catch { }
            }
            throw new OperationCanceledException(ct);
        }
        finally
        {
            if (!released)
                ReleaseWaiter(flight);
        }
    }

    private static async Task<IReadOnlyList<TorrentChoice>> RunSharedSearchAsync(InFlightSearch flight)
    {
        try
        {
            flight.Cts.Token.ThrowIfCancellationRequested();
            byte[] request = flight.Query.BuildSearchRequest(Origin);
            TorrentEngineProcess engine = TorrentEngineProcess.Start();
            byte[] line;
            try
            {
                line = await engine.SendAndReceiveLineAsync(request, SearchTimeout, flight.Cts.Token).ConfigureAwait(false);
            }
            finally
            {
                await engine.DisposeAsync().ConfigureAwait(false);
            }
            List<TorrentRow> rows = ParseSearch(line);
            IReadOnlyList<TorrentChoice> choices = StoreSearchResult(flight.Key, rows);
            CompleteFlight(flight);
            return choices;
        }
        catch
        {
            CompleteFlight(flight);
            throw;
        }
    }

    private static IReadOnlyList<TorrentChoice> StoreSearchResult(string key, List<TorrentRow> rows)
    {
        IReadOnlyList<TorrentChoice> choices = BuildChoices(rows).ToArray();
        lock (CacheGate)
        {
            if (choices.Count == 0)
            {
                SearchCache.Remove(key);
                return choices;
            }
            long now = Environment.TickCount64;
            double ttlMs = Math.Clamp(SearchCacheTtl.TotalMilliseconds, 0d, int.MaxValue);
            PruneExpiredLocked(now, ttlMs);
            int capacity = Math.Max(0, SearchCacheCapacity);
            if (!SearchCache.ContainsKey(key) && capacity > 0 && SearchCache.Count >= capacity)
            {
                string? oldestKey = null;
                long oldestUsed = long.MaxValue;
                foreach (KeyValuePair<string, SearchCacheEntry> pair in SearchCache)
                {
                    if (pair.Value.LastUsed < oldestUsed)
                    {
                        oldestUsed = pair.Value.LastUsed;
                        oldestKey = pair.Key;
                    }
                }
                if (oldestKey is not null)
                    SearchCache.Remove(oldestKey);
            }
            if (ttlMs > 0 && capacity > 0)
            {
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (TorrentRow row in rows)
                {
                    if (row.SelectionJson.Length > 0)
                        map[row.Id] = row.SelectionJson;
                }
                SearchCache[key] = new SearchCacheEntry
                {
                    Choices = choices,
                    Rows = map,
                    SavedAt = now,
                    LastUsed = now,
                };
            }
            return choices;
        }
    }

    private static bool TryGetCachedLocked(string key, out IReadOnlyList<TorrentChoice> choices)
    {
        choices = Array.Empty<TorrentChoice>();
        if (!SearchCache.TryGetValue(key, out SearchCacheEntry? entry))
            return false;
        double ttlMs = Math.Clamp(SearchCacheTtl.TotalMilliseconds, 0d, int.MaxValue);
        long now = Environment.TickCount64;
        long age = now - entry.SavedAt;
        if (ttlMs > 0 && age >= 0 && age < ttlMs)
        {
            entry.LastUsed = now;
            choices = entry.Choices;
            return true;
        }
        SearchCache.Remove(key);
        return false;
    }

    private static void PruneExpiredLocked(long now, double ttlMs)
    {
        if (SearchCache.Count == 0)
            return;
        List<string>? expired = null;
        foreach (KeyValuePair<string, SearchCacheEntry> pair in SearchCache)
        {
            long age = now - pair.Value.SavedAt;
            if (ttlMs <= 0 || age < 0 || age >= ttlMs)
                (expired ??= new List<string>()).Add(pair.Key);
        }
        if (expired is not null)
        {
            foreach (string key in expired)
                SearchCache.Remove(key);
        }
    }

    private static void CompleteFlight(InFlightSearch flight)
    {
        lock (CacheGate)
        {
            if (!flight.Completed)
            {
                flight.Completed = true;
                try { flight.Cts.Dispose(); } catch { }
            }
            if (InFlightSearches.TryGetValue(flight.Key, out InFlightSearch? current) && ReferenceEquals(current, flight))
                InFlightSearches.Remove(flight.Key);
        }
    }

    private static bool ReleaseWaiter(InFlightSearch flight)
    {
        lock (CacheGate)
        {
            if (flight.Waiters > 0)
                flight.Waiters--;
            if (flight.Waiters == 0 && !flight.Completed)
            {
                try { flight.Cts.Cancel(); } catch { }
                return true;
            }
            return false;
        }
    }

    /// <summary>Открывает выбранную раздачу и поднимает локальный HTTP-мост для LibVLC.</summary>
    public static Task<TorrentSession> OpenAsync(Film film, int season, int episode, TorrentChoice choice, CancellationToken ct)
        => OpenCoreAsync(film, season, episode, choice, null, ct);

    internal static async Task<TorrentSession> OpenAsync(Film film, int season, int episode, TorrentChoice choice,
        Func<IReadOnlyList<TorrentVideoChoice>, CancellationToken, Task<int?>> chooseVideo, CancellationToken ct)
    {
        if (chooseVideo is null) throw new ArgumentNullException(nameof(chooseVideo));
        return await OpenCoreAsync(film, season, episode, choice, chooseVideo, ct).ConfigureAwait(false);
    }

    private static async Task<TorrentSession> OpenCoreAsync(Film film, int season, int episode, TorrentChoice choice,
        Func<IReadOnlyList<TorrentVideoChoice>, CancellationToken, Task<int?>>? chooseVideo, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (film is null) throw new ArgumentNullException(nameof(film));
        if (choice is null) throw new ArgumentNullException(nameof(choice));
        TorrentQuery query = TorrentQuery.Create(film, season, episode);
        if (!IsLocalId(choice.Id)) throw new IOException("Раздача недоступна");
        string selection = FindSelection(ContextKeyOf(film, query), choice.Id);
        bool allowFileChoice = chooseVideo is not null;
        byte[] request = query.BuildPlayRequest(Origin, choice.Id, selection, allowFileChoice);
        TorrentEngineProcess? engine = null;
        TorrentPlayback? playback = null;
        PlaybackBridge? bridge = null;
        try
        {
            engine = TorrentEngineProcess.Start();
            byte[] line = await engine.SendAndReceiveLineAsync(request, PlayTimeout, ct).ConfigureAwait(false);
            PlayReady ready;
            if (allowFileChoice)
            {
                PlayStart start = ParsePlayStart(line);
                if (start is PlayFileChoices files)
                {
                    ct.ThrowIfCancellationRequested();
                    int index = await ChooseVideoAsync(files.Files, chooseVideo!, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    byte[] pick = BuildFileIndexRequest(index);
                    byte[] selectedLine = await engine.SendAndReceiveLineAsync(pick, PlayTimeout, ct).ConfigureAwait(false);
                    ready = ParsePlay(selectedLine);
                }
                else
                {
                    ready = ((PlayLength)start).Ready;
                }
            }
            else
            {
                ready = ParsePlay(line);
            }
            ct.ThrowIfCancellationRequested();
            playback = new TorrentPlayback(engine, ready.Length);
            engine = null;
            bridge = new PlaybackBridge(new PlaybackBridge.Resource(playback.Length, playback.ReadAsync));
            ct.ThrowIfCancellationRequested();
            var session = new TorrentSession(playback, bridge, ready.FileExtension);
            playback = null;
            bridge = null;
            return session;
        }
        catch
        {
            if (engine is not null) await engine.DisposeAsync().ConfigureAwait(false);
            if (bridge is not null) await bridge.DisposeAsync().ConfigureAwait(false);
            if (playback is not null) await playback.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<int> ChooseVideoAsync(IReadOnlyList<TorrentVideoChoice> files,
        Func<IReadOnlyList<TorrentVideoChoice>, CancellationToken, Task<int?>> chooseVideo, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(VideoChoiceTimeout);
        Task<int?> pending = chooseVideo(files, wait.Token);
        if (pending is null) throw new IOException("Не удалось выбрать видео");
        int? selected;
        try
        {
            selected = await pending.WaitAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        if (selected is null) throw new OperationCanceledException("Выбор видео отменён");
        if (!files.Any(file => file.Index == selected.Value))
            throw new IOException("Выбранное видео недоступно. Выберите другое видео");
        return selected.Value;
    }

    private static byte[] BuildFileIndexRequest(int index)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("fileIndex", index);
            writer.WriteEndObject();
        }
        stream.WriteByte((byte)'\n');
        return stream.ToArray();
    }

    private static string ErrorMessage(string? code) => code switch
    {
        "network" => "Каталог недоступен. Проверьте адрес и подключение",
        "unavailable" => "Раздача недоступна. Повторите поиск",
        "metadata" => "Участники раздачи не ответили. Выберите другую раздачу",
        "episode" => "Не удалось однозначно выбрать видео в раздаче",
        "storage" => "Не удалось открыть кеш. Проверьте свободное место",
        _ => "Ошибка встроенного движка",
    };

    private static IOException InvalidReply() => new("Встроенный движок вернул неверный ответ");

    private static bool IsLocalId(string id) => id.Length == 49 && LocalIdPattern.IsMatch(id);

    private static bool IsLocalProvider(string provider)
    {
        switch (provider)
        {
            case "RuTracker":
            case "MegaPeer":
            case "AniLiberty":
            case "SENU":
            case "Кинозал":
            case "NNM-Club":
            case "The Pirate Bay":
            case "RuTracker.RU":
            case "RuTor":
                return true;
            default:
                return JacRedPattern.IsMatch(provider);
        }
    }

    private static string CleanText(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.String) return "";
        string text = value.GetString() ?? "";
        if (text.Length > 512 || text.Contains("://", StringComparison.Ordinal) ||
            text.Contains("magnet:", StringComparison.OrdinalIgnoreCase)) return "";
        return ControlPattern.Replace(text, " ").Trim();
    }

    private static int ReadInt(JsonElement item, string name, int fallback)
    {
        if (!item.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Number) return fallback;
        if (value.TryGetInt32(out int number)) return number;
        if (value.TryGetInt64(out long big)) return big > int.MaxValue ? int.MaxValue : big < int.MinValue ? int.MinValue : (int)big;
        if (value.TryGetDouble(out double real) && double.IsFinite(real))
            return real >= int.MaxValue ? int.MaxValue : real <= int.MinValue ? int.MinValue : (int)real;
        return fallback;
    }

    private static IReadOnlyList<string> ReadStudios(JsonElement item)
    {
        if (!item.TryGetProperty("studios", out JsonElement names) || names.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        var list = new List<string>();
        int scanned = 0;
        foreach (JsonElement element in names.EnumerateArray())
        {
            if (scanned++ >= 24) break;
            if (element.ValueKind != JsonValueKind.String) continue;
            string name = element.GetString() ?? "";
            if (!StudioPattern.IsMatch(name) || list.Contains(name, StringComparer.Ordinal)) continue;
            if (TorrentStudio.Key(name).Length == 0) continue;
            list.Add(name);
        }
        return list.Count == 0 ? Array.Empty<string>() : list;
    }

    private static bool HasSelection(JsonElement item)
    {
        if (!item.TryGetProperty("key", out JsonElement key) || key.ValueKind != JsonValueKind.String) return false;
        string? text = key.GetString();
        if (text is null || text.Length != 40 || !text.All(c => Uri.IsHexDigit(c))) return false;
        if (!item.TryGetProperty("span", out JsonElement span) || span.ValueKind != JsonValueKind.Array || span.GetArrayLength() != 4)
            return false;
        foreach (JsonElement number in span.EnumerateArray())
        {
            if (number.ValueKind != JsonValueKind.Number || !number.TryGetInt32(out _)) return false;
        }
        return true;
    }

    private static TorrentRow? ReadRow(JsonElement item, HashSet<string> seen)
    {
        string id = CleanText(item, "id");
        if (!IsLocalId(id) || seen.Contains(id)) return null;
        string title = CleanText(item, "title");
        string provider = CleanText(item, "provider");
        string audio = CleanText(item, "audio");
        string codec = CleanText(item, "codec");
        if (title.Length == 0 || !IsLocalProvider(provider) || !RussianAudioPattern.IsMatch(audio)) return null;
        seen.Add(id);
        IReadOnlyList<string> studios = ReadStudios(item);
        int height = ReadInt(item, "height", 0);
        if (height < 0) height = 0;
        int seeds = ReadInt(item, "seeds", -1);
        if (seeds < -1) seeds = -1;
        string selection = HasSelection(item) ? item.GetRawText() : "";
        return new TorrentRow(id, provider, audio, studios, codec, height, seeds, selection);
    }

    private static List<TorrentRow> ParseSearch(byte[] line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw InvalidReply();
            if (root.TryGetProperty("error", out JsonElement error))
            {
                string? code = error.ValueKind == JsonValueKind.String ? error.GetString() : null;
                throw new IOException(ErrorMessage(code));
            }
            if (!root.TryGetProperty("results", out JsonElement results) || results.ValueKind != JsonValueKind.Array)
                throw InvalidReply();
            var rows = new List<TorrentRow>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int scanned = 0;
            foreach (JsonElement item in results.EnumerateArray())
            {
                if (rows.Count >= MaxResults || ++scanned > MaxItemsScanned) break;
                if (item.ValueKind != JsonValueKind.Object) continue;
                TorrentRow? row = ReadRow(item, seen);
                if (row is not null) rows.Add(row);
            }
            return rows;
        }
        catch (JsonException ex)
        {
            throw new IOException("Встроенный движок вернул неверный ответ", ex);
        }
    }

    private sealed record PlayReady(long Length, string FileExtension);

    private static PlayReady ParsePlay(byte[] line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw InvalidReply();
            if (root.TryGetProperty("error", out JsonElement error))
            {
                string? code = error.ValueKind == JsonValueKind.String ? error.GetString() : null;
                throw new IOException(ErrorMessage(code));
            }
            return ParsePlayReady(root);
        }
        catch (JsonException ex)
        {
            throw new IOException("Встроенный движок вернул неверный ответ", ex);
        }
    }

    private abstract record PlayStart;
    private sealed record PlayLength(PlayReady Ready) : PlayStart;
    private sealed record PlayFileChoices(IReadOnlyList<TorrentVideoChoice> Files) : PlayStart;

    private static PlayStart ParsePlayStart(byte[] line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw InvalidReply();
            if (root.TryGetProperty("error", out JsonElement error))
            {
                string? code = error.ValueKind == JsonValueKind.String ? error.GetString() : null;
                if (code != "episode") throw new IOException(ErrorMessage(code));
                if (!root.TryGetProperty("files", out JsonElement files) || files.ValueKind == JsonValueKind.Null)
                    throw new IOException(NoVideoChoicesMessage);
                if (files.ValueKind != JsonValueKind.Array) throw InvalidReply();
                if (files.GetArrayLength() > MaxVideoChoices) throw InvalidReply();
                var choices = new List<TorrentVideoChoice>();
                var seen = new HashSet<int>();
                foreach (JsonElement item in files.EnumerateArray())
                {
                    TorrentVideoChoice? choice = ReadVideoChoice(item, seen);
                    if (choice is null) throw InvalidReply();
                    choices.Add(choice);
                }
                if (choices.Count == 0) throw new IOException(NoVideoChoicesMessage);
                return new PlayFileChoices(choices.AsReadOnly());
            }
            return new PlayLength(ParsePlayReady(root));
        }
        catch (JsonException ex)
        {
            throw new IOException("Встроенный движок вернул неверный ответ", ex);
        }
    }

    private static PlayReady ParsePlayReady(JsonElement root)
    {
        if (!root.TryGetProperty("length", out JsonElement length) || length.ValueKind != JsonValueKind.Number)
            throw InvalidReply();
        long value;
        if (length.TryGetInt64(out long integer)) value = integer;
        else if (length.TryGetDouble(out double real) && double.IsFinite(real) && real > 0 && real <= long.MaxValue) value = (long)real;
        else throw InvalidReply();
        if (value <= 0) throw InvalidReply();
        return new PlayReady(value, ReadFileExtension(root));
    }

    private static string ReadFileExtension(JsonElement root)
    {
        if (!root.TryGetProperty("extension", out JsonElement value) || value.ValueKind != JsonValueKind.String)
            return "";
        string? raw = value.GetString();
        if (string.IsNullOrEmpty(raw) || raw.Length > 16) return "";
        string extension = raw.ToLowerInvariant();
        return SafeVideoExtensions.Contains(extension) ? extension : "";
    }

    private static TorrentVideoChoice? ReadVideoChoice(JsonElement item, HashSet<int> seen)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        if (!item.TryGetProperty("index", out JsonElement indexValue) || indexValue.ValueKind != JsonValueKind.Number ||
            !indexValue.TryGetInt32(out int index) || index < 0 || !seen.Add(index)) return null;
        if (!item.TryGetProperty("name", out JsonElement nameValue) || nameValue.ValueKind != JsonValueKind.String) return null;
        string? name = nameValue.GetString();
        if (string.IsNullOrWhiteSpace(name) || ControlPattern.IsMatch(name) || !IsSafeVideoName(name)) return null;
        int runes = 0;
        foreach (Rune _ in name.EnumerateRunes())
        {
            if (++runes > MaxVideoNameLength) return null;
        }
        if (!item.TryGetProperty("size", out JsonElement sizeValue) || sizeValue.ValueKind != JsonValueKind.Number ||
            !sizeValue.TryGetInt64(out long size) || size <= 0) return null;
        return new TorrentVideoChoice(index, name, size);
    }

    private static bool IsSafeVideoName(string name)
    {
        string normalized = name.Replace('\\', '/');
        if (normalized.StartsWith('/')) return false;
        if (normalized.Length >= 2 && normalized[1] == ':' && char.IsAsciiLetter(normalized[0])) return false;
        bool hasName = false;
        foreach (string part in normalized.Split('/'))
        {
            if (part == "..") return false;
            if (part.Length > 0 && part != ".") hasName = true;
        }
        return hasName;
    }

    private static string FindSelection(string context, string id)
    {
        lock (CacheGate)
        {
            if (!SearchCache.TryGetValue(context, out SearchCacheEntry? entry))
                return "";
            double ttlMs = Math.Clamp(SearchCacheTtl.TotalMilliseconds, 0d, int.MaxValue);
            long now = Environment.TickCount64;
            long age = now - entry.SavedAt;
            if (ttlMs <= 0 || age < 0 || age >= ttlMs)
            {
                SearchCache.Remove(context);
                return "";
            }
            entry.LastUsed = now;
            return entry.Rows.TryGetValue(id, out string? json) ? json : "";
        }
    }

    private static List<TorrentStudioGroup> BuildGroups(IReadOnlyList<TorrentRow> rows)
    {
        var found = new Dictionary<string, TorrentStudioGroup>(StringComparer.Ordinal);
        var order = new List<TorrentStudioGroup>();
        foreach (TorrentRow row in rows)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string raw in row.Studios)
            {
                string id = TorrentStudio.Key(raw);
                if (id.Length == 0 || !seen.Add(id)) continue;
                if (!found.TryGetValue(id, out TorrentStudioGroup? group))
                {
                    group = new TorrentStudioGroup(TorrentStudio.Display(raw), id);
                    found.Add(id, group);
                    order.Add(group);
                }
                group.Releases.Add(row);
            }
        }
        // Группы с большим числом раздач идут первыми; при равенстве сохраняется порядок движка.
        return order.OrderByDescending(group => group.Releases.Count).ToList();
    }

    private static TorrentChoice BuildChoice(TorrentRow row, string studio)
    {
        string quality = row.Height > 0
            ? row.Height.ToString(CultureInfo.InvariantCulture) + "p"
            : "Видео";
        string voice = studio.Length > 0 ? studio : row.Audio;
        var details = new List<string>();
        if (row.Provider.Length > 0 &&
            (studio.Length == 0 || !string.Equals(row.Provider, studio, StringComparison.OrdinalIgnoreCase)))
            details.Add(row.Provider);
        if (row.Codec.Length > 0) details.Add(row.Codec);
        if (row.Seeds >= 0) details.Add("Раздают " + row.Seeds.ToString(CultureInfo.InvariantCulture));
        string label = details.Count > 0
            ? quality + " · " + voice + " · " + string.Join(" · ", details)
            : quality + " · " + voice;
        return new TorrentChoice(row.Id, label, studio, row.Height, row.Seeds);
    }

    private static IReadOnlyList<TorrentChoice> BuildChoices(List<TorrentRow> rows)
    {
        var choices = new List<TorrentChoice>();
        List<TorrentStudioGroup> groups = BuildGroups(rows);
        foreach (TorrentStudioGroup group in groups)
        {
            foreach (TorrentRow row in group.Releases)
                choices.Add(BuildChoice(row, group.Name));
        }
        // Раздачи без названной студии остаются доступными в общем списке русских дорожек.
        foreach (TorrentRow row in rows)
        {
            if (row.Studios.Count == 0) choices.Add(BuildChoice(row, ""));
        }
        return choices;
    }
}
