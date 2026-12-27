using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Vesper;

namespace Vesper.Tests;

internal static class Program
{
    private static readonly List<(string Name, Func<Task> Body)> Tests = new();
    private static string logPath = "";
    private static readonly string IdA = "local_" + new string('A', 43);
    private static readonly string IdB = "local_" + new string('B', 43);
    private static readonly string IdC = "local_" + new string('C', 43);
    private static readonly string IdD = "local_" + new string('D', 43);
    private static readonly string IdE = "local_" + new string('E', 43);
    private static readonly string IdF = "local_" + new string('F', 43);
    private static readonly string IdG = "local_" + new string('G', 43);
    private const long TotalLength = 1_000_003;

    private sealed record Reply(
        HttpStatusCode Status,
        string? ContentRange,
        string? AcceptRanges,
        string? ContentType,
        long? ContentLength,
        byte[] Body);

    public static async Task<int> Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        logPath = Path.Combine(Path.GetTempPath(), "vesper-torrent-tests-" + Guid.NewGuid().ToString("N") + ".log");
        File.WriteAllText(logPath, "");
        Environment.SetEnvironmentVariable("VESPER_FAKE_LOG", logPath);
        Register();
        int failed = 0;
        foreach ((string name, Func<Task> body) in Tests)
        {
            ClearLog();
            TorrentService.ClearCaches();
            TorrentService.SearchCacheTtl = TimeSpan.FromMinutes(2);
            TorrentService.SearchCacheCapacity = 32;
            Stopwatch watch = Stopwatch.StartNew();
            try
            {
                await body().WaitAsync(TimeSpan.FromSeconds(60));
                Console.WriteLine($"PASS {name} ({watch.ElapsedMilliseconds} ms)");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
            }
            finally
            {
                TorrentService.SearchTimeout = TimeSpan.FromSeconds(20);
                TorrentService.PlayTimeout = TimeSpan.FromSeconds(75);
                TorrentService.VideoChoiceTimeout = TimeSpan.FromSeconds(165);
                TorrentPlayback.ReadTimeout = TimeSpan.FromSeconds(30);
                TorrentService.SearchCacheTtl = TimeSpan.FromMinutes(2);
                TorrentService.SearchCacheCapacity = 32;
                TorrentService.ClearCaches();
            }
        }
        try { File.Delete(logPath); } catch (IOException) { }
        Console.WriteLine(failed == 0 ? $"ALL {Tests.Count} TESTS PASSED" : $"{failed} OF {Tests.Count} TESTS FAILED");
        return failed == 0 ? 0 : 1;
    }

    private static void Register()
    {
        Test("Studio_aliases_and_senU", StudioAliases);
        Test("Search_groups_studios_keeps_senU_and_quality", SearchGroupsStudios);
        Test("Choice_label_dedupes_provider_case_insensitive", ChoiceLabelDedupe);
        Test("Search_query_fields_movie_series_anime", SearchQueryFields);
        Test("Search_validation", SearchValidation);
        Test("Search_errors_and_bad_replies", SearchErrors);
        Test("Search_empty_and_selection_cache", SelectionCache);
        Test("Search_cache_hits_ttl_and_capacity", SearchCacheHitsTtlAndCapacity);
        Test("Search_errors_and_empty_not_cached", SearchErrorsAndEmptyNotCached);
        Test("Search_inflight_join_and_waiter_cancellation", SearchInFlightJoinAndCancellation);
        Test("Search_cache_context_isolation", SearchCacheContextIsolation);
        Test("Probe_requires_verified_piece_and_exact_selection", Probe);
        Test("Probe_limits_processes_and_cancels_queued_work", CancelProbe);
        Test("Play_errors_and_timeouts_and_cancellation", PlayErrorsAndCancellation);
        Test("Video_choice_normal_and_old_overload", VideoChoiceNormalAndOldOverload);
        Test("Video_choice_ambiguous_select_and_read", VideoChoiceAmbiguousSelectAndRead);
        Test("Video_choice_rejects_selection_and_cleans_up", VideoChoiceRejectsSelectionAndCleansUp);
        Test("Video_choice_cancellation_and_timeout", VideoChoiceCancellationAndTimeout);
        Test("Video_choice_malicious_and_empty_replies", VideoChoiceMaliciousAndEmptyReplies);
        Test("Video_extension_auto_select_and_stale_engine", VideoExtensionAutoAndStale);
        Test("Video_extension_user_selection_and_full_stream", VideoExtensionUserSelectionAndFullStream);
        Test("Video_extension_sanitizes_engine_value", VideoExtensionSanitization);
        Test("Video_choice_truncated_full_stream_fails", VideoChoiceTruncatedFullStreamFails);
        Test("Http_bridge_head_get_range_secret_cleanup", HttpBridgeBasics);
        Test("Http_bridge_chunked_seek_readfail_readtimeout", HttpBridgeStreaming);
        Test("Http_bridge_dispose_during_stream_and_isolation", HttpBridgeDisposeAndIsolation);
    }

    private static void Test(string name, Func<Task> body) => Tests.Add((name, body));

    // ---------- вспомогательные функции ----------

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("Проверка не пройдена: " + message);
    }

    private static void Equal<T>(T actual, T expected, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
            throw new Exception($"Проверка не пройдена: {message}. Ожидалось <{expected}>, получено <{actual}>");
    }

    private static async Task<TException> ThrowsAsync<TException>(Func<Task> action, string message) where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new Exception($"Ожидалось {typeof(TException).Name} ({message}), получено {ex.GetType().Name}: {ex.Message}");
        }
        throw new Exception($"Ожидалось исключение {typeof(TException).Name} ({message})");
    }

    private static Film FilmOf(string title, bool anime = false, bool series = false, int year = 2022,
        int shiki = 0, int liberty = 0, string original = "Original")
        => new("film-1", title, original, year, series, anime, "", "", "", 8.1, 0, 1, shiki, liberty);

    private static byte Content(long index) => (byte)((index * 31 + (index >> 8) * 7 + 11 + (index >> 16) * 3) & 0xFF);

    private static void AssertBytes(byte[] data, long start, string message)
    {
        for (int i = 0; i < data.Length; i++)
        {
            byte expected = Content(start + i);
            if (data[i] != expected)
                throw new Exception($"Проверка не пройдена: {message}. Байт {i} по смещению {start + i}: ожидалось {expected}, получено {data[i]}");
        }
    }

    private static void ClearLog()
    {
        for (int attempt = 0; attempt < 30; attempt++)
        {
            try
            {
                using var stream = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(20);
            }
        }
    }

    private static List<string> ReadLogLines()
    {
        for (int attempt = 0; attempt < 30; attempt++)
        {
            var lines = new List<string>();
            try
            {
                using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (reader.ReadLine() is string line) lines.Add(line);
                return lines;
            }
            catch (IOException)
            {
                Thread.Sleep(15);
            }
        }
        return new List<string>();
    }

    private static List<string> Requests() =>
        ReadLogLines().Where(line => line.StartsWith("REQ\t", StringComparison.Ordinal)).Select(line => line[4..]).ToList();

    private static List<string> Commands() =>
        ReadLogLines().Where(line => line.StartsWith("CMD\t", StringComparison.Ordinal)).Select(line => line[4..]).ToList();

    private static List<string> Picks() =>
        ReadLogLines().Where(line => line.StartsWith("PICK\t", StringComparison.Ordinal)).Select(line => line[5..]).ToList();

    private static List<(int Pid, string Cwd)> Starts()
    {
        var starts = new List<(int, string)>();
        foreach (string line in ReadLogLines())
        {
            if (!line.StartsWith("START\t", StringComparison.Ordinal)) continue;
            string? pidText = null;
            string? cwd = null;
            foreach (string part in line.Split('\t'))
            {
                if (part.StartsWith("pid=", StringComparison.Ordinal)) pidText = part[4..];
                else if (part.StartsWith("cwd=", StringComparison.Ordinal)) cwd = part[4..];
            }
            if (pidText is not null && cwd is not null && int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
                starts.Add((pid, cwd));
        }
        return starts;
    }

    private static bool IsProcessGone(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException) { return true; }
        catch (InvalidOperationException) { return true; }
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs, string message)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        if (!condition()) throw new Exception("Не дождались: " + message);
    }

    private static void AssertEnginesCleaned(string context)
    {
        foreach ((int pid, string cwd) in Starts())
        {
            Check(IsProcessGone(pid), $"{context}: процесс {pid} завершён");
            Check(!Directory.Exists(cwd), $"{context}: временный каталог {cwd} удалён");
        }
    }

    private static void AssertValidCommands()
    {
        foreach (string command in Commands())
        {
            string[] parts = command.Split(' ');
            Equal(parts.Length, 2, "команда движку должна быть 'offset length': " + command);
            Check(long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long offset) && offset >= 0,
                "offset >= 0: " + command);
            Check(int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int length) &&
                length > 0 && length <= 128 * 1024, "length 1..128KiB: " + command);
        }
    }

    private static void AssertSearchRequest(string line, string title, int season, int episode, bool anime,
        int shiki, int liberty, string original = "Original", int year = 2022)
    {
        using JsonDocument document = JsonDocument.Parse(line);
        JsonElement root = document.RootElement;
        Equal(root.GetProperty("op").GetString(), "search", "op запроса");
        Equal(root.GetProperty("origin").GetString(), "https://jac.red", "origin запроса");
        Equal(root.GetProperty("id").GetString(), "", "id search-запроса");
        JsonElement query = root.GetProperty("query");
        Equal(query.GetProperty("title").GetString(), title, "query.title");
        Equal(query.GetProperty("original").GetString(), original, "query.original");
        Equal(query.GetProperty("year").GetInt32(), year, "query.year");
        Equal(query.GetProperty("season").GetInt32(), season, "query.season");
        Equal(query.GetProperty("episode").GetInt32(), episode, "query.episode");
        Equal(query.GetProperty("chiq").GetBoolean(), false, "query.chiq");
        if (anime)
        {
            Equal(query.GetProperty("anime").GetBoolean(), true, "query.anime");
            Equal(query.GetProperty("shiki").GetInt32(), shiki, "query.shiki");
            Equal(query.GetProperty("liberty").GetInt32(), liberty, "query.liberty");
        }
        else
        {
            Check(!query.TryGetProperty("anime", out _), "у обычного фильма нет anime");
            Check(!query.TryGetProperty("shiki", out _), "у обычного фильма нет shiki");
            Check(!query.TryGetProperty("liberty", out _), "у обычного фильма нет liberty");
        }
    }

    private static HttpClient NewHttp() => new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(3),
        PooledConnectionIdleTimeout = TimeSpan.Zero,
    })
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    private static async Task<Reply> Fetch(HttpClient http, HttpMethod method, string url, string? range = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (range is not null) request.Headers.TryAddWithoutValidation("Range", range);
        using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        string? contentRange = response.Content.Headers.TryGetValues("Content-Range", out IEnumerable<string>? cr)
            ? cr.FirstOrDefault() : null;
        string? acceptRanges = response.Headers.TryGetValues("Accept-Ranges", out IEnumerable<string>? ar)
            ? ar.FirstOrDefault() : null;
        string? contentType = response.Content.Headers.ContentType?.MediaType;
        long? contentLength = response.Content.Headers.ContentLength;
        byte[] body = await response.Content.ReadAsByteArrayAsync();
        return new Reply(response.StatusCode, contentRange, acceptRanges, contentType, contentLength, body);
    }

    private static async Task<byte[]> StreamWholeAsync(HttpClient http, string url, long expectedLength)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Equal(response.StatusCode, HttpStatusCode.OK, "полный GET 200");
        Equal(response.Content.Headers.ContentLength, expectedLength, "полный GET Content-Length");
        await using Stream stream = await response.Content.ReadAsStreamAsync();
        using var body = new MemoryStream();
        byte[] buffer = new byte[32768];
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
            body.Write(buffer, 0, read);
        byte[] data = body.ToArray();
        Equal((long)data.Length, expectedLength, "полный GET размер тела");
        return data;
    }

    private static async Task<(bool Failed, int Received)> StreamExpectTruncatedAsync(HttpClient http, string url, long expectedLength)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Equal(response.StatusCode, HttpStatusCode.OK, "усечённый GET 200");
        Equal(response.Content.Headers.ContentLength, expectedLength, "усечённый GET заявленный Content-Length");
        int received = 0;
        try
        {
            await using Stream stream = await response.Content.ReadAsStreamAsync();
            byte[] buffer = new byte[16384];
            int read;
            while ((read = await stream.ReadAsync(buffer)) > 0)
                received += read;
            return (false, received);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            return (true, received);
        }
    }

    private static readonly (string Code, string Message)[] Errors =
    {
        ("network", "Каталог недоступен. Проверьте адрес и подключение"),
        ("unavailable", "Раздача недоступна. Повторите поиск"),
        ("noPeers", "За 12 секунд не нашли пиров. Попробуйте другую раздачу"),
        ("metadata", "Не удалось получить список файлов. Попробуйте другую раздачу"),
        ("episode", "Не удалось однозначно выбрать видео в раздаче"),
        ("storage", "Не удалось открыть кеш. Проверьте свободное место"),
        ("generic", "Ошибка встроенного движка"),
        ("weird", "Ошибка встроенного движка"),
    };

    // ---------- тесты ----------

    private static Task StudioAliases()
    {
        Equal(TorrentStudio.Display("TSM"), "Студия МИР", "TSM -> Студия МИР");
        Equal(TorrentStudio.Display("Творческая студия МИР"), "Студия МИР", "Творческая студия МИР -> Студия МИР");
        Equal(TorrentStudio.Display("Студия МИР · TSM"), "Студия МИР", "Студия МИР · TSM");
        Equal(TorrentStudio.Display("Onibaku Group"), "SENU", "Onibaku Group -> SENU");
        Equal(TorrentStudio.Display("СЕНУ"), "SENU", "СЕНУ -> SENU");
        Equal(TorrentStudio.Display("SENU"), "SENU", "SENU -> SENU");
        Equal(TorrentStudio.Display("SENU 2"), "SENU 2", "SENU 2 остаётся отдельной студией");
        Equal(TorrentStudio.Display("Мир"), "Мир", "«Мир» не равен «Студия МИР»");
        Check(TorrentStudio.Key("Мир") != TorrentStudio.Key("Студия МИР"), "ключи «Мир» и «Студия МИР» различаются");
        Equal(TorrentStudio.Key("TSM"), TorrentStudio.Key("Студия МИР"), "ключ TSM совпадает со Студией МИР");
        Equal(TorrentStudio.Display("Русский дубляж"), "", "служебная подпись дорожки отбрасывается");
        Equal(TorrentStudio.Display("audio"), "", "audio отбрасывается");
        Equal(TorrentStudio.Display("AniLiberty / AAC 2.0"), "AniLiberty", "кодек в хвосте отбрасывается");
        Equal(TorrentStudio.Display("(AniDub)"), "AniDub", "скобки и псевдоним");
        Equal(TorrentStudio.Display("AniLibria"), "AniLibria", "AniLibria");
        Equal(TorrentStudio.Display("AniFilm"), "AniFilm", "AniFilm");
        return Task.CompletedTask;
    }

    private static async Task SearchGroupsStudios()
    {
        ClearLog();
        Film film = FilmOf("__rows__", anime: true, shiki: 12, liberty: 34);
        IReadOnlyList<TorrentChoice> choices = await TorrentService.SearchAsync(film, 0, 0, CancellationToken.None);
        Equal(choices.Count, 9, "число вариантов с группировкой по студиям");
        AssertSearchRequest(Requests().Single(), "__rows__", 0, 0, true, 12, 34);
        AssertEnginesCleaned("после поиска");
        Equal(Starts().Count, 1, "поиск — один процесс движка");

        string[] expectedIds = { IdB, IdC, IdD, IdC, IdD, IdA, IdG, IdE, IdF };
        string[] expectedStudios = { "SENU", "SENU", "SENU", "Студия МИР", "Студия МИР", "AniLiberty", "Мир", "", "" };
        string[] expectedLabels =
        {
            "720p · SENU · HEVC",
            "2160p · SENU · JacRed · kinozal · H.264 · Раздают 15",
            "1080p · SENU · MegaPeer · HEVC · Раздают 3",
            "2160p · Студия МИР · JacRed · kinozal · H.264 · Раздают 15",
            "1080p · Студия МИР · MegaPeer · HEVC · Раздают 3",
            "1080p · AniLiberty · H.264 · Раздают 7",
            "1080p · Мир · The Pirate Bay · H.264",
            "Видео · Русский одноголосый · Кинозал · Раздают 0",
            "480p · Русская озвучка · NNM-Club · AV1 · Раздают 2",
        };
        int[] expectedHeights = { 720, 2160, 1080, 2160, 1080, 1080, 1080, 0, 480 };
        int[] expectedSeeds = { -1, 15, 3, 15, 3, 7, -1, 0, 2 };

        for (int i = 0; i < choices.Count; i++)
        {
            TorrentChoice choice = choices[i];
            Equal(choice.Id, expectedIds[i], $"id[{i}]");
            Equal(choice.Studio, expectedStudios[i], $"studio[{i}]");
            Equal(choice.Label, expectedLabels[i], $"label[{i}]");
            Equal(choice.Height, expectedHeights[i], $"height[{i}]");
            Equal(choice.Seeds, expectedSeeds[i], $"seeds[{i}]");
        }
        Check(choices.All(c => !c.Label.Contains("Фейк", StringComparison.Ordinal)), "отброшенные строки не попали в подписи");
        Check(choices.All(c => !c.Studio.Contains("Фейк", StringComparison.Ordinal)), "отброшенные студии не попали в группы");
        Check(!choices.Any(c => c.Studio == "Студия МИР" && c.Height == 0), "качество не перепутано");
    }

    private static Task ChoiceLabelDedupe()
    {
        MethodInfo build = typeof(TorrentService).GetMethod("BuildChoice", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new Exception("Не найден BuildChoice");
        TorrentChoice Build(string provider, string audio, string studio, string codec, int height, int seeds) =>
            (TorrentChoice)build.Invoke(null, new object[]
            {
                new TorrentRow(IdA, provider, audio, Array.Empty<string>(), codec, height, seeds, ""), studio
            })!;

        TorrentChoice exact = Build("SENU", "Русская озвучка", "SENU", "H.264", 1080, -1);
        Equal(exact.Id, IdA, "id выбора");
        Equal(exact.Label, "1080p · SENU · H.264", "точное совпадение провайдера и студии убирает повтор");
        Equal(exact.Studio, "SENU", "контракт choice.Studio сохранён");
        Equal(exact.Height, 1080, "height сохранён");
        Equal(exact.Seeds, -1, "seeds сохранены");

        TorrentChoice mixedCase = Build("senU", "Русская озвучка", "SENU", "H.264", 1080, -1);
        Equal(mixedCase.Label, "1080p · SENU · H.264", "совпадение без учёта регистра убирает повтор");
        Equal(mixedCase.Studio, "SENU", "студия при смешанном регистре не меняется");

        TorrentChoice cyrillicCase = Build("студия мир", "Русский дубляж", "Студия МИР", "HEVC", 1080, 4);
        Equal(cyrillicCase.Label, "1080p · Студия МИР · HEVC · Раздают 4", "кириллица без учёта регистра");
        Equal(cyrillicCase.Studio, "Студия МИР", "кириллическая студия сохранена");

        TorrentChoice noCodec = Build("SENU", "Русская озвучка", "SENU", "", 1080, 5);
        Equal(noCodec.Label, "1080p · SENU · Раздают 5", "без кодека нет лишнего разделителя");

        TorrentChoice onlyStudio = Build("SENU", "Русская озвучка", "SENU", "", 0, -1);
        Equal(onlyStudio.Label, "Видео · SENU", "без кодека и сидов нет хвостовых разделителей");

        TorrentChoice different = Build("MegaPeer", "Русская озвучка", "SENU", "HEVC", 1080, 3);
        Equal(different.Label, "1080p · SENU · MegaPeer · HEVC · Раздают 3", "другой провайдер остаётся");

        TorrentChoice prefix = Build("SENU", "Русская озвучка", "SENU 2", "H.264", 1080, -1);
        Equal(prefix.Label, "1080p · SENU 2 · SENU · H.264", "совпадение только по полному имени");

        TorrentChoice noStudio = Build("SENU", "Русский дубляж", "", "", 0, -1);
        Equal(noStudio.Label, "Видео · Русский дубляж · SENU", "без студии провайдер остаётся в деталях");
        Equal(noStudio.Studio, "", "пустая студия сохранена");

        TorrentChoice emptyProvider = Build("", "Русская озвучка", "SENU", "H.264", 720, 2);
        Equal(emptyProvider.Label, "720p · SENU · H.264 · Раздают 2", "пустой провайдер не оставляет разделитель");
        return Task.CompletedTask;
    }

    private static async Task SearchQueryFields()
    {
        ClearLog();
        Film movie = FilmOf("Обычный фильм", anime: false, series: false, shiki: 99, liberty: 77);
        IReadOnlyList<TorrentChoice> movieChoices = await TorrentService.SearchAsync(movie, 3, 4, CancellationToken.None);
        Equal(movieChoices.Count > 0, true, "фильм получает варианты");
        AssertSearchRequest(Requests()[^1], "Обычный фильм", 0, 0, false, 0, 0);

        Film series = FilmOf("Сериал", anime: false, series: true, shiki: 5, liberty: 6);
        await TorrentService.SearchAsync(series, 2, 5, CancellationToken.None);
        AssertSearchRequest(Requests()[^1], "Сериал", 2, 5, false, 0, 0);

        Film anime = FilmOf("Аниме", anime: true, series: true, shiki: 321, liberty: 654, original: "Anime Original");
        await TorrentService.SearchAsync(anime, 2, 5, CancellationToken.None);
        AssertSearchRequest(Requests()[^1], "Аниме", 2, 5, true, 321, 654, "Anime Original");

        Film animeMovie = FilmOf("Аниме-фильм", anime: true, series: false, shiki: -5, liberty: -2);
        await TorrentService.SearchAsync(animeMovie, 7, 8, CancellationToken.None);
        AssertSearchRequest(Requests()[^1], "Аниме-фильм", 0, 0, true, 0, 0);

        Film animeNoIds = FilmOf("Аниме без id", anime: true, series: false);
        await TorrentService.SearchAsync(animeNoIds, 0, 0, CancellationToken.None);
        AssertSearchRequest(Requests()[^1], "Аниме без id", 0, 0, true, 0, 0);
        AssertEnginesCleaned("после поисков");
    }

    private static async Task SearchValidation()
    {
        ClearLog();
        await ThrowsAsync<ArgumentNullException>(() => TorrentService.SearchAsync(null!, 0, 0, CancellationToken.None), "null film");
        await ThrowsAsync<ArgumentException>(() => TorrentService.SearchAsync(FilmOf("   "), 0, 0, CancellationToken.None), "пустое название");
        await ThrowsAsync<ArgumentException>(() => TorrentService.SearchAsync(FilmOf("---"), 0, 0, CancellationToken.None), "название без букв");
        await ThrowsAsync<ArgumentException>(() => TorrentService.SearchAsync(FilmOf("Фильм", year: 1800), 0, 0, CancellationToken.None), "год слишком мал");
        await ThrowsAsync<ArgumentException>(() => TorrentService.SearchAsync(FilmOf("Фильм", year: 2300), 0, 0, CancellationToken.None), "год слишком велик");
        Film series = FilmOf("Сериал", series: true);
        await ThrowsAsync<ArgumentException>(() => TorrentService.SearchAsync(series, 0, 0, CancellationToken.None), "сериал без сезона");
        await ThrowsAsync<ArgumentException>(() => TorrentService.SearchAsync(series, 0, 5, CancellationToken.None), "сериал без сезона, с серией");
        await ThrowsAsync<ArgumentException>(() => TorrentService.SearchAsync(series, 1000, 1, CancellationToken.None), "сезон > 999");
        await ThrowsAsync<ArgumentException>(() => TorrentService.SearchAsync(series, 1, 100000, CancellationToken.None), "серия > 99999");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => TorrentService.SearchAsync(FilmOf("Фильм"), 0, 0, cancelled.Token), "отменённый токен");
        Equal(Starts().Count, 0, "при ошибках валидации движок не запускается");
    }

    private static async Task SearchErrors()
    {
        foreach ((string code, string message) in Errors)
        {
            ClearLog();
            IOException ex = await ThrowsAsync<IOException>(
                () => TorrentService.SearchAsync(FilmOf("__error_" + code + "__"), 0, 0, CancellationToken.None),
                "ошибка поиска " + code);
            Equal(ex.Message, message, "текст ошибки поиска " + code);
            Equal(Starts().Count, 1, "движок запускался для " + code);
            AssertEnginesCleaned("после ошибки поиска " + code);
        }

        ClearLog();
        IOException crash = await ThrowsAsync<IOException>(
            () => TorrentService.SearchAsync(FilmOf("__crash__"), 0, 0, CancellationToken.None), "падение движка");
        Equal(crash.Message, "Связь со встроенным движком прервана", "текст падения движка");
        AssertEnginesCleaned("после падения движка");

        foreach (string title in new[] { "__badjson__", "__toolong__" })
        {
            ClearLog();
            IOException bad = await ThrowsAsync<IOException>(
                () => TorrentService.SearchAsync(FilmOf(title), 0, 0, CancellationToken.None), "неверный ответ " + title);
            Equal(bad.Message, "Встроенный движок вернул неверный ответ", "текст неверного ответа " + title);
            AssertEnginesCleaned("после неверного ответа " + title);
        }
    }

    private static async Task Probe()
    {
        var film = FilmOf("__probe__", series: true);
        var search = await TorrentService.SearchResultsAsync(film, 1, 2, CancellationToken.None);
        Equal(Requests().Count, 1, "поиск не запускает проверку");
        var ordered = new[] { IdB, IdB, IdA, IdG, IdC, IdD, IdE, IdF };
        var ids = search.ProbeCandidates(ordered);
        Check(ids.SequenceEqual(new[] { IdB, IdA, IdC, IdD, IdE, IdF }), "порядок фильтра без дублей и строк без ключа");
        var withExtra = search with { Rows = new Dictionary<string, string>(search.Rows) { [IdG] = "extra" } };
        Check(withExtra.ProbeCandidates(ids.Append(IdG)).SequenceEqual(ids), "не больше шести уникальных раздач");
        TorrentService.ClearCaches();
        foreach (var id in ids)
            Equal(await search.ProbeAsync(id, CancellationToken.None), id == IdA, "только verified=true");
        Check(!await search.ProbeAsync(IdG, CancellationToken.None), "нет проверяемого ключа");
        Equal(Requests().Count, 7, "шесть проверок после поиска");
        foreach (var (line, id) in Requests().Skip(1).Zip(ids))
        {
            using var d = JsonDocument.Parse(line);
            var request = d.RootElement;
            Equal(request.GetProperty("op").GetString(), "probe", "операция");
            Equal(request.GetProperty("id").GetString(), id, "раздача");
            Equal(request.GetProperty("selection").GetProperty("id").GetString(), id, "строка каталога");
            Equal(request.GetProperty("query").GetProperty("episode").GetInt32(), 2, "серия");
        }
        AssertEnginesCleaned("проверка раздач");
    }

    private static async Task CancelProbe()
    {
        var search = await TorrentService.SearchResultsAsync(FilmOf("__probe_hang__"), 0, 0, CancellationToken.None);
        ClearLog();
        using var cts = new CancellationTokenSource();
        var tasks = search.ProbeCandidates(search.Choices.Select(c => c.Id))
            .Select(id => search.ProbeAsync(id, cts.Token)).ToArray();
        try
        {
            await WaitUntil(() => Requests().Count >= 2, 5000, "две проверки запущены");
            Equal(Requests().Count, 2, "не более двух параллельных процессов");
        }
        finally
        {
            cts.Cancel();
            await ThrowsAsync<OperationCanceledException>(() => Task.WhenAll(tasks), "отмена проверки");
        }
        Equal(Requests().Count, 2, "отмена до старта остальных проверок");
        AssertEnginesCleaned("отмена проверки");
    }

    private static async Task SelectionCache()
    {
        ClearLog();
        Film film = FilmOf("__rows__", anime: true, shiki: 12, liberty: 34);
        IReadOnlyList<TorrentChoice> choices = await TorrentService.SearchAsync(film, 0, 0, CancellationToken.None);
        TorrentChoice choiceA = choices.First(c => c.Id == IdA && c.Studio == "AniLiberty");
        TorrentChoice choiceG = choices.First(c => c.Id == IdG);

        // 1. A имеет валидные key/span — selection передаётся.
        TorrentSession session = await TorrentService.OpenAsync(film, 0, 0, choiceA, CancellationToken.None);
        await session.DisposeAsync();
        string playLine = Requests().Last();
        using (JsonDocument document = JsonDocument.Parse(playLine))
        {
            JsonElement root = document.RootElement;
            Equal(root.GetProperty("op").GetString(), "play", "op play");
            Equal(root.GetProperty("origin").GetString(), "https://jac.red", "origin play");
            Equal(root.GetProperty("id").GetString(), IdA, "id play");
            JsonElement query = root.GetProperty("query");
            Equal(query.GetProperty("title").GetString(), "__rows__", "query.title play");
            Equal(query.GetProperty("anime").GetBoolean(), true, "query.anime play");
            Equal(query.GetProperty("shiki").GetInt32(), 12, "query.shiki play");
            Equal(query.GetProperty("liberty").GetInt32(), 34, "query.liberty play");
            JsonElement selection = root.GetProperty("selection");
            Equal(selection.GetProperty("id").GetString(), IdA, "selection.id");
            Equal(selection.GetProperty("key").GetString(), new string('a', 40), "selection.key");
            JsonElement span = selection.GetProperty("span");
            Equal(span.GetArrayLength(), 4, "selection.span length");
            Equal(span[0].GetInt32(), 1, "span[0]");
            Equal(span[3].GetInt32(), 12, "span[3]");
            Equal(selection.GetProperty("studios")[0].GetString(), "AniLiberty", "selection.studios");
        }

        // 2. G без валидного key — choice есть, selection не передаётся.
        session = await TorrentService.OpenAsync(film, 0, 0, choiceG, CancellationToken.None);
        await session.DisposeAsync();
        using (JsonDocument document = JsonDocument.Parse(Requests().Last()))
        {
            Equal(document.RootElement.GetProperty("id").GetString(), IdG, "id G");
            Check(!document.RootElement.TryGetProperty("selection", out _), "без key selection не передаётся");
        }

        // 3. Другой контекст не затирает selection первого; пустой поиск не кэшируется.
        int startsBeforeEmpty = Starts().Count;
        await TorrentService.SearchAsync(FilmOf("__empty__"), 0, 0, CancellationToken.None);
        IReadOnlyList<TorrentChoice> empty = await TorrentService.SearchAsync(FilmOf("__empty__"), 0, 0, CancellationToken.None);
        Equal(empty.Count, 0, "пустой поиск");
        Equal(Starts().Count, startsBeforeEmpty + 2, "пустой поиск не кэшируется");
        session = await TorrentService.OpenAsync(film, 0, 0, choiceA, CancellationToken.None);
        await session.DisposeAsync();
        using (JsonDocument document = JsonDocument.Parse(Requests().Last()))
        {
            JsonElement selection = document.RootElement.GetProperty("selection");
            Equal(selection.GetProperty("id").GetString(), IdA, "selection.id после другого контекста");
            Equal(document.RootElement.GetProperty("id").GetString(), IdA, "id A после другого контекста");
        }

        // Другой фильм с тем же названием хранит свой selection независимо.
        Film film2 = FilmOf("__rows__", anime: true, shiki: 12, liberty: 34) with { Id = "film-2" };
        IReadOnlyList<TorrentChoice> choices2 = await TorrentService.SearchAsync(film2, 0, 0, CancellationToken.None);
        TorrentChoice choiceA2 = choices2.First(c => c.Id == IdA && c.Studio == "AniLiberty");
        session = await TorrentService.OpenAsync(film2, 0, 0, choiceA2, CancellationToken.None);
        await session.DisposeAsync();
        using (JsonDocument document = JsonDocument.Parse(Requests().Last()))
        {
            Check(document.RootElement.TryGetProperty("selection", out _),
                "второй фильм получает свой selection");
        }

        // 4. Вручную собранный выбор открывается без selection.
        var manual = new TorrentChoice("local_" + new string('Z', 43), "1080p · Вручную", "", 1080, 1);
        session = await TorrentService.OpenAsync(film, 0, 0, manual, CancellationToken.None);
        await session.DisposeAsync();
        using (JsonDocument document = JsonDocument.Parse(Requests().Last()))
        {
            Equal(document.RootElement.GetProperty("id").GetString(), manual.Id, "id ручного выбора");
            Check(!document.RootElement.TryGetProperty("selection", out _), "ручной выбор без selection");
        }

        // 5. Ошибки аргументов OpenAsync.
        ClearLog();
        IOException invalid = await ThrowsAsync<IOException>(
            () => TorrentService.OpenAsync(film, 0, 0, new TorrentChoice("bad", "x", "", 0, 0), CancellationToken.None),
            "неверный id выбора");
        Equal(invalid.Message, "Раздача недоступна", "текст неверного id");
        Equal(Starts().Count, 0, "неверный id не запускает движок");
        await ThrowsAsync<ArgumentNullException>(() => TorrentService.OpenAsync(null!, 0, 0, manual, CancellationToken.None), "null film в OpenAsync");
        await ThrowsAsync<ArgumentNullException>(() => TorrentService.OpenAsync(film, 0, 0, null!, CancellationToken.None), "null choice");
        await ThrowsAsync<ArgumentException>(
            () => TorrentService.OpenAsync(FilmOf("Сериал", series: true), 0, 0, manual, CancellationToken.None), "неверный сезон в OpenAsync");
        AssertEnginesCleaned("после выбора");
    }

    private static async Task SearchCacheHitsTtlAndCapacity()
    {
        ClearLog();
        Film seriesFilm = FilmOf("__rows__", anime: true, series: true, shiki: 12, liberty: 34);
        IReadOnlyList<TorrentChoice> first = await TorrentService.SearchAsync(seriesFilm, 1, 1, CancellationToken.None);
        Equal(Starts().Count, 1, "первый поиск запускает движок");
        IReadOnlyList<TorrentChoice> second = await TorrentService.SearchAsync(seriesFilm, 1, 1, CancellationToken.None);
        Equal(Starts().Count, 1, "повторный поиск берёт результат из кэша");
        Equal(Requests().Count, 1, "повторный поиск не шлёт запрос движку");
        Equal(second.Count, first.Count, "размер кэшированной выдачи");
        Check(second.Select(item => item.Id).SequenceEqual(first.Select(item => item.Id)), "id из кэша совпадают");

        await TorrentService.SearchAsync(seriesFilm, 1, 2, CancellationToken.None);
        Equal(Starts().Count, 2, "другая серия идёт отдельным запросом");

        TorrentService.SearchCacheTtl = TimeSpan.FromMilliseconds(100);
        ClearLog();
        Film ttlFilm = FilmOf("__rows__") with { Id = "ttl-film" };
        await TorrentService.SearchAsync(ttlFilm, 0, 0, CancellationToken.None);
        await TorrentService.SearchAsync(ttlFilm, 0, 0, CancellationToken.None);
        Equal(Starts().Count, 1, "до истечения TTL результат из кэша");
        await Task.Delay(220);
        await TorrentService.SearchAsync(ttlFilm, 0, 0, CancellationToken.None);
        Equal(Starts().Count, 2, "после истечения TTL поиск повторяется");

        TorrentService.SearchCacheTtl = TimeSpan.FromMinutes(2);
        TorrentService.SearchCacheCapacity = 2;
        TorrentService.ClearCaches();
        ClearLog();
        for (int i = 0; i < 3; i++)
            await TorrentService.SearchAsync(FilmOf("__rows__") with { Id = "cap-" + i }, 0, 0, CancellationToken.None);
        Equal(Starts().Count, 3, "три контекста заполняют кэш");
        await TorrentService.SearchAsync(FilmOf("__rows__") with { Id = "cap-2" }, 0, 0, CancellationToken.None);
        Equal(Starts().Count, 3, "свежий контекст остаётся в кэше");
        await TorrentService.SearchAsync(FilmOf("__rows__") with { Id = "cap-0" }, 0, 0, CancellationToken.None);
        Equal(Starts().Count, 4, "самый старый контекст вытеснен из кэша");
        AssertEnginesCleaned("после проверки кэша");
    }

    private static async Task SearchErrorsAndEmptyNotCached()
    {
        ClearLog();
        for (int i = 0; i < 2; i++)
        {
            await ThrowsAsync<IOException>(
                () => TorrentService.SearchAsync(FilmOf("__error_network__"), 0, 0, CancellationToken.None),
                "повтор ошибки поиска " + i);
        }
        Equal(Starts().Count, 2, "ошибка не кэшируется");
        AssertEnginesCleaned("после повторной ошибки");

        ClearLog();
        for (int i = 0; i < 2; i++)
        {
            IReadOnlyList<TorrentChoice> empty = await TorrentService.SearchAsync(FilmOf("__empty__"), 0, 0, CancellationToken.None);
            Equal(empty.Count, 0, "пустой результат " + i);
        }
        Equal(Starts().Count, 2, "пустой результат не кэшируется");
        AssertEnginesCleaned("после повторного пустого поиска");
    }

    private static async Task SearchInFlightJoinAndCancellation()
    {
        ClearLog();
        Film slow = FilmOf("__slow__") with { Id = "join-film" };
        Task<IReadOnlyList<TorrentChoice>> first = TorrentService.SearchAsync(slow, 0, 0, CancellationToken.None);
        await Task.Delay(40);
        Task<IReadOnlyList<TorrentChoice>> second = TorrentService.SearchAsync(slow, 0, 0, CancellationToken.None);
        IReadOnlyList<TorrentChoice>[] joined = await Task.WhenAll(first, second);
        Equal(Starts().Count, 1, "два ожидающих делят один движок");
        Equal(Requests().Count, 1, "два ожидающих шлют один запрос");
        Equal(joined[0].Count, joined[1].Count, "оба ожидающих получают результат");
        AssertEnginesCleaned("после общего поиска");

        TorrentService.ClearCaches();
        ClearLog();
        Film waitFilm = FilmOf("__slow__") with { Id = "wait-film" };
        using var cts = new CancellationTokenSource();
        Task<IReadOnlyList<TorrentChoice>> canceled = TorrentService.SearchAsync(waitFilm, 0, 0, cts.Token);
        await Task.Delay(40);
        Task<IReadOnlyList<TorrentChoice>> alive = TorrentService.SearchAsync(waitFilm, 0, 0, CancellationToken.None);
        cts.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => canceled, "отмена первого ожидающего");
        IReadOnlyList<TorrentChoice> aliveResult = await alive;
        Check(aliveResult.Count > 0, "второй ожидающий получает результат");
        Equal(Starts().Count, 1, "отмена одного ожидающего не ломает другого");
        AssertEnginesCleaned("после отмены одного ожидающего");

        TorrentService.ClearCaches();
        ClearLog();
        using var allCts = new CancellationTokenSource();
        Task<IReadOnlyList<TorrentChoice>> hang = TorrentService.SearchAsync(FilmOf("__hang__"), 0, 0, allCts.Token);
        try { await WaitUntil(() => Requests().Count > 0, 5000, "движок получил запрос поиска"); }
        finally { allCts.Cancel(); }
        await ThrowsAsync<OperationCanceledException>(() => hang, "отмена единственного ожидающего");
        Equal(Starts().Count, 1, "зависший поиск запускался один раз");
        AssertEnginesCleaned("после отмены единственного ожидающего");
    }

    private static async Task SearchCacheContextIsolation()
    {
        ClearLog();
        Film seasonOne = FilmOf("__rows__", series: true) with { Id = "ctx-series" };
        Film seasonTwo = seasonOne with { Season = 2 };
        await TorrentService.SearchAsync(seasonOne, 1, 1, CancellationToken.None);
        await TorrentService.SearchAsync(seasonOne, 1, 1, CancellationToken.None);
        Equal(Starts().Count, 1, "одинаковый контекст переиспользует кэш");
        await TorrentService.SearchAsync(seasonTwo, 2, 1, CancellationToken.None);
        Equal(Starts().Count, 2, "другой сезон имеет свой контекст");
        await TorrentService.SearchAsync(FilmOf("__rows__", series: true) with { Id = "ctx-other" }, 1, 1, CancellationToken.None);
        Equal(Starts().Count, 3, "другой фильм имеет свой контекст");
        AssertEnginesCleaned("после изоляции контекстов");
    }

    private static async Task PlayErrorsAndCancellation()
    {
        var manual = new TorrentChoice(IdA, "x", "", 1080, 1);

        foreach ((string code, string message) in Errors)
        {
            ClearLog();
            IOException ex = await ThrowsAsync<IOException>(
                () => TorrentService.OpenAsync(FilmOf("__error_" + code + "__"), 0, 0, manual, CancellationToken.None),
                "ошибка play " + code);
            Equal(ex.Message, message, "текст ошибки play " + code);
            Equal(Starts().Count, 1, "процесс play запускался для " + code);
            AssertEnginesCleaned("после ошибки play " + code);
        }

        // Таймаут поиска.
        ClearLog();
        TorrentService.SearchTimeout = TimeSpan.FromMilliseconds(250);
        Stopwatch watch = Stopwatch.StartNew();
        IOException searchTimeout = await ThrowsAsync<IOException>(
            () => TorrentService.SearchAsync(FilmOf("__hang__"), 0, 0, CancellationToken.None), "таймаут поиска");
        Equal(searchTimeout.Message, "Встроенный движок не отвечает", "текст таймаута поиска");
        Check(watch.ElapsedMilliseconds < 4000, "таймаут поиска сработал быстро");
        Equal(Starts().Count, 1, "процесс зависшего поиска один");
        AssertEnginesCleaned("после таймаута поиска");
        TorrentService.SearchTimeout = TimeSpan.FromSeconds(20);

        // Отмена поиска.
        ClearLog();
        using var cts = new CancellationTokenSource(200);
        watch.Restart();
        OperationCanceledException searchCancel = await ThrowsAsync<OperationCanceledException>(
            () => TorrentService.SearchAsync(FilmOf("__hang__"), 0, 0, cts.Token), "отмена поиска");
        Check(cts.IsCancellationRequested, "токен отмены поиска взведён");
        Check(watch.ElapsedMilliseconds < 4000, "отмена поиска сработала быстро");
        Equal(Starts().Count, 1, "процесс отменённого поиска один");
        AssertEnginesCleaned("после отмены поиска");
        _ = searchCancel;

        // Отмена play-рукопожатия.
        ClearLog();
        using var cts2 = new CancellationTokenSource(200);
        watch.Restart();
        await ThrowsAsync<OperationCanceledException>(
            () => TorrentService.OpenAsync(FilmOf("__hang__"), 0, 0, manual, cts2.Token), "отмена открытия");
        Check(watch.ElapsedMilliseconds < 4000, "отмена открытия сработала быстро");
        Equal(Starts().Count, 1, "процесс отменённого открытия один");
        AssertEnginesCleaned("после отмены открытия");

        // Таймаут play-рукопожатия.
        ClearLog();
        TorrentService.PlayTimeout = TimeSpan.FromMilliseconds(250);
        watch.Restart();
        IOException playTimeout = await ThrowsAsync<IOException>(
            () => TorrentService.OpenAsync(FilmOf("__hang__"), 0, 0, manual, CancellationToken.None), "таймаут открытия");
        Equal(playTimeout.Message, "Встроенный движок не отвечает", "текст таймаута открытия");
        Check(watch.ElapsedMilliseconds < 4000, "таймаут открытия сработал быстро");
        AssertEnginesCleaned("после таймаута открытия");
        TorrentService.PlayTimeout = TimeSpan.FromSeconds(75);

        // Отменённый токен до запуска не создаёт процесс.
        ClearLog();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await ThrowsAsync<OperationCanceledException>(
            () => TorrentService.OpenAsync(FilmOf("__rows__"), 0, 0, manual, cancelled.Token), "заранее отменённый OpenAsync");
        Equal(Starts().Count, 0, "заранее отменённый вызов не запускает движок");
    }

    private static async Task VideoChoiceNormalAndOldOverload()
    {
        var manual = new TorrentChoice(IdA, "x", "", 1080, 1);

        ClearLog();
        int calls = 0;
        TorrentSession session = await TorrentService.OpenAsync(FilmOf("__rows__"), 0, 0, manual,
            (files, token) =>
            {
                calls++;
                return Task.FromResult<int?>(0);
            }, CancellationToken.None);
        try
        {
            using (JsonDocument document = JsonDocument.Parse(Requests().Single()))
                Equal(document.RootElement.GetProperty("allowFileChoice").GetBoolean(), true, "новый play просит allowFileChoice");
            using HttpClient http = NewHttp();
            Reply reply = await Fetch(http, HttpMethod.Get, session.Url, "bytes=0-99");
            Equal(reply.Status, HttpStatusCode.PartialContent, "обычный ответ 206");
            AssertBytes(reply.Body, 0, "обычный ответ читает байты");
        }
        finally
        {
            await session.DisposeAsync();
        }
        Equal(calls, 0, "обычный ответ не вызывает callback");
        Equal(Starts().Count, 1, "обычный новый play запускает один процесс");
        Equal(Picks().Count, 0, "обычный новый play не отправляет fileIndex");
        AssertEnginesCleaned("после обычного нового play");

        ClearLog();
        IOException old = await ThrowsAsync<IOException>(
            () => TorrentService.OpenAsync(FilmOf("__choose__"), 0, 0, manual, CancellationToken.None),
            "старый overload не просит выбор файла");
        Equal(old.Message, "Не удалось однозначно выбрать видео в раздаче", "старый текст ошибки episode");
        using (JsonDocument document = JsonDocument.Parse(Requests().Single()))
            Check(!document.RootElement.TryGetProperty("allowFileChoice", out _), "старый play не содержит allowFileChoice");
        Equal(Starts().Count, 1, "старый play запускает один процесс");
        Equal(Picks().Count, 0, "старый play не отправляет fileIndex");
        AssertEnginesCleaned("после старого play");
    }

    private static async Task VideoChoiceAmbiguousSelectAndRead()
    {
        var manual = new TorrentChoice(IdB, "x", "", 1080, 1);

        ClearLog();
        IReadOnlyList<TorrentVideoChoice>? seen = null;
        TorrentSession zero = await TorrentService.OpenAsync(FilmOf("__choose__"), 0, 0, manual,
            (files, token) =>
            {
                seen = files;
                return Task.FromResult<int?>(0);
            }, CancellationToken.None);
        try
        {
            Check(seen is not null, "callback получил кандидатов");
            Equal(seen!.Count, 2, "число кандидатов");
            Equal(seen[0].Index, 0, "нулевой индекс сохранён");
            Equal(seen[0].Name, "folder / zero.mkv", "имя первого файла");
            Equal(seen[0].Size, 1_000L, "размер первого файла");
            Equal(seen[1].Index, 7, "реальный индекс второго файла");
            Equal(seen[1].Name, "folder / seven.mkv", "имя второго файла");
            Equal(seen[1].Size, 250_007L, "размер второго файла");
            Equal(zero.Length, 1_000L, "длина сеанса нулевого файла");
            Equal(zero.FileExtension, ".mkv", "расширение нулевого файла");
            Equal(Picks().Single(), "{\"fileIndex\":0}", "выбран нулевой индекс");
            using HttpClient http = NewHttp();
            Reply reply = await Fetch(http, HttpMethod.Get, zero.Url);
            Equal(reply.Status, HttpStatusCode.OK, "нулевой индекс 200");
            Equal(reply.ContentLength, 1_000L, "длина выбранного нулевого файла");
            Equal(reply.Body.Length, 1_000, "тело нулевого файла");
            AssertBytes(reply.Body, 0, "байты нулевого файла");
        }
        finally
        {
            await zero.DisposeAsync();
        }
        Equal(Starts().Count, 1, "выбор нулевого индекса и чтение в одном процессе");
        AssertEnginesCleaned("после выбора нулевого индекса");

        ClearLog();
        TorrentSession seven = await TorrentService.OpenAsync(FilmOf("__choose__"), 0, 0, manual,
            (files, token) => Task.FromResult<int?>(7), CancellationToken.None);
        try
        {
            Equal(seven.Length, 250_007L, "длина сеанса файла 7");
            Equal(seven.FileExtension, ".mkv", "расширение файла 7");
            Equal(Picks().Single(), "{\"fileIndex\":7}", "выбран реальный индекс 7");
            using HttpClient http = NewHttp();
            Reply reply = await Fetch(http, HttpMethod.Get, seven.Url, "bytes=12345-13344");
            Equal(reply.Status, HttpStatusCode.PartialContent, "индекс 7 206");
            Equal(reply.ContentRange, "bytes 12345-13344/250007", "Content-Range выбранного файла");
            AssertBytes(reply.Body, 12345, "байты выбранного файла 7");
        }
        finally
        {
            await seven.DisposeAsync();
        }
        Equal(Starts().Count, 1, "выбор индекса 7 и чтение в одном процессе");
        AssertEnginesCleaned("после выбора ненулевого индекса");

        ClearLog();
        string unicodeName = string.Concat(Enumerable.Repeat("\U0001F600", 512));
        TorrentSession unicode = await TorrentService.OpenAsync(FilmOf("__choose_unicode__"), 0, 0, manual,
            (files, token) =>
            {
                Equal(files.Count, 1, "unicode кандидат один");
                Equal(files[0].Name, unicodeName, "512 Unicode символов в имени");
                return Task.FromResult<int?>(0);
            }, CancellationToken.None);
        try
        {
            Equal(Picks().Single(), "{\"fileIndex\":0}", "unicode выбор");
        }
        finally
        {
            await unicode.DisposeAsync();
        }
        AssertEnginesCleaned("после unicode выбора");
    }

    private static async Task<TException> ExpectChoiceOpenFailure<TException>(string title, TorrentChoice choice,
        Func<IReadOnlyList<TorrentVideoChoice>, CancellationToken, Task<int?>> choose, string context)
        where TException : Exception
    {
        ClearLog();
        TException ex = await ThrowsAsync<TException>(
            () => TorrentService.OpenAsync(FilmOf(title), 0, 0, choice, choose, CancellationToken.None), context);
        Equal(Starts().Count, 1, context + ": движок запускался");
        Equal(Picks().Count, 0, context + ": fileIndex не отправлялся");
        AssertEnginesCleaned(context);
        return ex;
    }

    private static async Task VideoChoiceRejectsSelectionAndCleansUp()
    {
        var manual = new TorrentChoice(IdA, "x", "", 1080, 1);

        ClearLog();
        await ThrowsAsync<ArgumentNullException>(
            () => TorrentService.OpenAsync(FilmOf("__choose__"), 0, 0, manual, null!, CancellationToken.None),
            "null callback");
        Equal(Starts().Count, 0, "null callback не запускает движок");

        int calls = 0;
        IOException wrong = await ExpectChoiceOpenFailure<IOException>("__choose__", manual, (files, token) =>
        {
            calls++;
            Equal(files.Count, 2, "кандидаты доступны callback");
            return Task.FromResult<int?>(1);
        }, "неверный индекс");
        Equal(calls, 1, "callback вызван один раз при неверном индексе");
        Check(wrong.Message.Contains("Выберите", StringComparison.Ordinal), "неверный индекс предлагает другое видео");

        await ExpectChoiceOpenFailure<OperationCanceledException>("__choose__", manual,
            (files, token) => Task.FromResult<int?>(null), "null выбор");

        InvalidOperationException boom = await ExpectChoiceOpenFailure<InvalidOperationException>("__choose__", manual,
            (files, token) => Task.FromException<int?>(new InvalidOperationException("ui error")), "ошибка callback");
        Equal(boom.Message, "ui error", "исключение callback не подменяется");

        ClearLog();
        IOException second = await ThrowsAsync<IOException>(
            () => TorrentService.OpenAsync(FilmOf("__choose_then_error__"), 0, 0, manual,
                (files, token) => Task.FromResult<int?>(0), CancellationToken.None),
            "ошибка второго ответа play");
        Equal(second.Message, "Не удалось получить список файлов. Попробуйте другую раздачу", "текст ошибки второго ответа");
        Equal(Starts().Count, 1, "второй ответ в том же процессе");
        Equal(Picks().Single(), "{\"fileIndex\":0}", "fileIndex отправлен до ошибки второго ответа");
        AssertEnginesCleaned("после ошибки второго ответа");
    }

    private static async Task VideoChoiceCancellationAndTimeout()
    {
        var manual = new TorrentChoice(IdA, "x", "", 1080, 1);

        ClearLog();
        using var cts = new CancellationTokenSource(200);
        Stopwatch watch = Stopwatch.StartNew();
        await ThrowsAsync<OperationCanceledException>(
            () => TorrentService.OpenAsync(FilmOf("__choose__"), 0, 0, manual,
                async (files, token) =>
                {
                    await Task.Delay(Timeout.Infinite, token);
                    return 0;
                }, cts.Token),
            "отмена во время выбора");
        Check(cts.IsCancellationRequested, "токен отмены выбора взведён");
        Check(watch.ElapsedMilliseconds < 4000, "отмена выбора сработала быстро");
        Equal(Starts().Count, 1, "отменённый выбор запускал один процесс");
        Equal(Picks().Count, 0, "отмена не отправляет fileIndex");
        AssertEnginesCleaned("после отмены выбора");

        ClearLog();
        TorrentService.VideoChoiceTimeout = TimeSpan.FromMilliseconds(250);
        watch.Restart();
        var never = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await ThrowsAsync<OperationCanceledException>(
            () => TorrentService.OpenAsync(FilmOf("__choose__"), 0, 0, manual, (files, token) => never.Task,
                CancellationToken.None),
            "таймаут callback");
        Check(watch.ElapsedMilliseconds < 4000, "таймаут callback сработал быстро");
        Equal(Starts().Count, 1, "таймаут callback запускал один процесс");
        Equal(Picks().Count, 0, "таймаут callback не отправляет fileIndex");
        AssertEnginesCleaned("после таймаута callback");
        TorrentService.VideoChoiceTimeout = TimeSpan.FromSeconds(165);

        ClearLog();
        TorrentService.VideoChoiceTimeout = TimeSpan.FromMilliseconds(200);
        bool linkedCanceled = false;
        watch.Restart();
        await ThrowsAsync<OperationCanceledException>(
            () => TorrentService.OpenAsync(FilmOf("__choose_unicode__"), 0, 0, manual,
                async (files, token) =>
                {
                    try
                    {
                        await Task.Delay(Timeout.Infinite, token);
                    }
                    catch (OperationCanceledException)
                    {
                        linkedCanceled = true;
                        throw;
                    }
                    return 0;
                }, CancellationToken.None),
            "callback видит отмену связанного токена");
        Check(linkedCanceled, "в callback передан связанный токен с таймаутом");
        Check(watch.ElapsedMilliseconds < 4000, "связанный токен сработал быстро");
        AssertEnginesCleaned("после связанного токена callback");
        TorrentService.VideoChoiceTimeout = TimeSpan.FromSeconds(165);

        ClearLog();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await ThrowsAsync<OperationCanceledException>(
            () => TorrentService.OpenAsync(FilmOf("__choose__"), 0, 0, manual,
                (files, token) => Task.FromResult<int?>(0), cancelled.Token),
            "заранее отменённый новый OpenAsync");
        Equal(Starts().Count, 0, "заранее отменённый новый OpenAsync не запускает движок");
    }

    private static async Task VideoChoiceMaliciousAndEmptyReplies()
    {
        var manual = new TorrentChoice(IdA, "x", "", 1080, 1);
        string[] malformed =
        {
            "__episode_bad_files__", "__episode_bad_item__", "__episode_bad_size__", "__episode_long_name__",
            "__episode_too_many__", "__episode_duplicate__", "__episode_bad_name__", "__episode_traversal_name__",
            "__badjson__",
        };
        foreach (string title in malformed)
        {
            ClearLog();
            int calls = 0;
            IOException ex = await ThrowsAsync<IOException>(
                () => TorrentService.OpenAsync(FilmOf(title), 0, 0, manual, (files, token) =>
                {
                    calls++;
                    return Task.FromResult<int?>(0);
                }, CancellationToken.None), "malicious reply " + title);
            Equal(ex.Message, "Встроенный движок вернул неверный ответ", "текст ошибки " + title);
            Equal(calls, 0, "callback не вызывается для " + title);
            Equal(Starts().Count, 1, "один процесс для " + title);
            Equal(Picks().Count, 0, "fileIndex не отправляется для " + title);
            AssertEnginesCleaned("после " + title);
        }

        foreach (string title in new[] { "__episode_only__", "__episode_empty__" })
        {
            ClearLog();
            int calls = 0;
            IOException ex = await ThrowsAsync<IOException>(
                () => TorrentService.OpenAsync(FilmOf(title), 0, 0, manual, (files, token) =>
                {
                    calls++;
                    return Task.FromResult<int?>(0);
                }, CancellationToken.None), "нет кандидатов " + title);
            Check(ex.Message.Contains("другую раздачу", StringComparison.Ordinal),
                "текст без кандидатов предлагает другую раздачу: " + ex.Message);
            Equal(calls, 0, "callback не вызывается без кандидатов " + title);
            Equal(Starts().Count, 1, "один процесс без кандидатов " + title);
            AssertEnginesCleaned("после " + title);
        }
    }

    private static async Task VideoExtensionAutoAndStale()
    {
        var manual = new TorrentChoice(IdA, "x", "", 1080, 1);

        ClearLog();
        int calls = 0;
        TorrentSession auto = await TorrentService.OpenAsync(FilmOf("__auto_ext__"), 0, 0, manual,
            (files, token) =>
            {
                calls++;
                return Task.FromResult<int?>(null);
            }, CancellationToken.None);
        try
        {
            Equal(calls, 0, "авто-выбор не вызывает callback");
            Equal(auto.Length, TotalLength, "длина авто-выбранного файла");
            Equal(auto.FileExtension, ".mp4", "расширение авто-выбранного файла");
            using HttpClient http = NewHttp();
            byte[] body = await StreamWholeAsync(http, auto.Url, auto.Length);
            AssertBytes(body, 0, "авто-выбранный файл целиком");
        }
        finally
        {
            await auto.DisposeAsync();
        }
        Equal(Starts().Count, 1, "авто-выбор запускает один процесс");
        AssertEnginesCleaned("после авто-выбора");

        foreach (string title in new[] { "__stale_auto__", "__stale_choose__" })
        {
            ClearLog();
            TorrentSession stale = await TorrentService.OpenAsync(FilmOf(title), 0, 0, manual,
                (files, token) => Task.FromResult<int?>(title == "__stale_choose__" ? 7 : 0), CancellationToken.None);
            try
            {
                long expectedLength = title == "__stale_choose__" ? 250_007L : TotalLength;
                Equal(stale.Length, expectedLength, "старый движок: длина " + title);
                Equal(stale.FileExtension, "", "старый движок: расширение пустое " + title);
                using HttpClient http = NewHttp();
                Reply reply = await Fetch(http, HttpMethod.Get, stale.Url, "bytes=100-199");
                Equal(reply.Status, HttpStatusCode.PartialContent, "старый движок 206 " + title);
                AssertBytes(reply.Body, 100, "старый движок данные " + title);
            }
            finally
            {
                await stale.DisposeAsync();
            }
            AssertEnginesCleaned("после старого движка " + title);
        }
        Equal(Picks().Single(), "{\"fileIndex\":7}", "старый движок после выбора: fileIndex");
    }

    private static async Task VideoExtensionUserSelectionAndFullStream()
    {
        var manual = new TorrentChoice(IdB, "x", "", 1080, 1);

        ClearLog();
        IReadOnlyList<TorrentVideoChoice>? seen = null;
        TorrentSession mp4 = await TorrentService.OpenAsync(FilmOf("__choose_ext__"), 0, 0, manual,
            (files, token) =>
            {
                seen = files;
                return Task.FromResult<int?>(7);
            }, CancellationToken.None);
        try
        {
            Check(seen is not null && seen.Count == 2, "получены два кандидата с разными расширениями");
            Equal(seen![1].Name, "folder / two.MP4", "имя файла с верхним регистром расширения");
            Equal(mp4.Length, 250_007L, "длина выбранного mp4");
            Equal(mp4.FileExtension, ".mp4", "расширение выбранного mp4 в нижнем регистре");
            using HttpClient http = NewHttp();
            byte[] body = await StreamWholeAsync(http, mp4.Url, mp4.Length);
            AssertBytes(body, 0, "выбранный mp4 целиком");
            Equal(Picks().Single(), "{\"fileIndex\":7}", "выбран индекс 7");
        }
        finally
        {
            await mp4.DisposeAsync();
        }
        AssertEnginesCleaned("после полного потока выбранного mp4");

        ClearLog();
        TorrentSession mkv = await TorrentService.OpenAsync(FilmOf("__choose_ext__"), 0, 0, manual,
            (files, token) => Task.FromResult<int?>(0), CancellationToken.None);
        try
        {
            Equal(mkv.Length, 1_000L, "длина выбранного mkv");
            Equal(mkv.FileExtension, ".mkv", "расширение выбранного mkv");
            using HttpClient http = NewHttp();
            byte[] body = await StreamWholeAsync(http, mkv.Url, mkv.Length);
            AssertBytes(body, 0, "выбранный mkv целиком");
        }
        finally
        {
            await mkv.DisposeAsync();
        }
        AssertEnginesCleaned("после полного потока выбранного mkv");
    }

    private static async Task VideoExtensionSanitization()
    {
        var manual = new TorrentChoice(IdA, "x", "", 1080, 1);
        (string Title, string Expected)[] cases =
        {
            ("__upper_extension__", ".mkv"),
            ("__bad_extension__", ""),
            ("__path_extension__", ""),
            ("__number_extension__", ""),
        };
        foreach ((string title, string expected) in cases)
        {
            ClearLog();
            TorrentSession session = await TorrentService.OpenAsync(FilmOf(title), 0, 0, manual,
                (files, token) => Task.FromResult<int?>(0), CancellationToken.None);
            try
            {
                Equal(session.FileExtension, expected, "санитизированное расширение " + title);
                Equal(session.Length, TotalLength, "длина " + title);
            }
            finally
            {
                await session.DisposeAsync();
            }
            AssertEnginesCleaned("после расширения " + title);
        }

        ClearLog();
        TorrentSession unicode = await TorrentService.OpenAsync(FilmOf("__choose_unicode__"), 0, 0, manual,
            (files, token) => Task.FromResult<int?>(0), CancellationToken.None);
        try
        {
            Equal(unicode.FileExtension, "", "неизвестное расширение пустое");
            Equal(unicode.Length, 1_000L, "длина файла без расширения");
        }
        finally
        {
            await unicode.DisposeAsync();
        }
        AssertEnginesCleaned("после неизвестного расширения");
    }

    private static async Task VideoChoiceTruncatedFullStreamFails()
    {
        var manual = new TorrentChoice(IdA, "x", "", 1080, 1);
        ClearLog();
        int calls = 0;
        TorrentSession session = await TorrentService.OpenAsync(FilmOf("__truncated__"), 0, 0, manual,
            (files, token) =>
            {
                calls++;
                return Task.FromResult<int?>(0);
            }, CancellationToken.None);
        try
        {
            Equal(calls, 0, "усечённая раздача не вызывает callback");
            Equal(session.Length, 50_000L, "заявленная длина усечённой раздачи");
            Equal(session.FileExtension, ".mkv", "расширение усечённой раздачи");
            using HttpClient http = NewHttp();
            (bool failed, int received) = await StreamExpectTruncatedAsync(http, session.Url, session.Length);
            Check(failed, "чтение усечённого потока должно завершиться ошибкой");
            Check(received > 0 && received < session.Length, "усечённый поток вернул только часть байт: " + received);
        }
        finally
        {
            await session.DisposeAsync();
        }
        AssertEnginesCleaned("после усечённого потока");
    }

    private static async Task HttpBridgeBasics()
    {
        ClearLog();
        Film film = FilmOf("__rows__", anime: true, shiki: 12, liberty: 34);
        IReadOnlyList<TorrentChoice> choices = await TorrentService.SearchAsync(film, 0, 0, CancellationToken.None);
        TorrentChoice choice = choices.First(c => c.Id == IdA && c.Studio == "AniLiberty");
        TorrentSession session = await TorrentService.OpenAsync(film, 0, 0, choice, CancellationToken.None);
        (int playPid, string playCwd) = Starts()[^1];
        Equal(session.Length, TotalLength, "длина старого сеанса");
        Equal(session.FileExtension, "", "старый play не отдаёт расширение");
        Check(Directory.Exists(playCwd), "рабочий каталог движка существует во время сеанса");
        Uri uri = new(session.Url);
        Equal(uri.Scheme, "http", "схема URL");
        Equal(uri.Host, "127.0.0.1", "адрес привязан к loopback");
        Check(uri.Port > 0 && uri.Port <= 65535, "случайный порт");
        Check(uri.AbsolutePath.Length == 65 && uri.AbsolutePath[0] == '/', "секретный путь / + 64 hex");
        Check(uri.AbsolutePath[1..].All(c => Uri.IsHexDigit(c)), "секретный путь только hex");
        Check(!session.Url.Contains("vesper-engine", StringComparison.OrdinalIgnoreCase), "в URL нет путей движка");

        try
        {
            using HttpClient http = NewHttp();

            // HEAD без Range.
            Reply head = await Fetch(http, HttpMethod.Head, session.Url);
            Equal(head.Status, HttpStatusCode.OK, "HEAD 200");
            Equal(head.ContentLength, TotalLength, "HEAD Content-Length");
            Equal(head.AcceptRanges, "bytes", "HEAD Accept-Ranges");
            Equal(head.ContentType, "application/octet-stream", "HEAD Content-Type");
            Equal(head.Body.Length, 0, "HEAD без тела");
            Equal(Commands().Count, 0, "HEAD не читает движок");

            // HEAD с Range.
            Reply headRange = await Fetch(http, HttpMethod.Head, session.Url, "bytes=100-199");
            Equal(headRange.Status, HttpStatusCode.PartialContent, "HEAD Range 206");
            Equal(headRange.ContentRange, "bytes 100-199/1000003", "HEAD Content-Range");
            Equal(headRange.ContentLength, 100L, "HEAD Range Content-Length");
            Equal(headRange.Body.Length, 0, "HEAD Range без тела");
            Equal(Commands().Count, 0, "HEAD Range не читает движок");

            // GET без Range целиком.
            Reply full = await Fetch(http, HttpMethod.Get, session.Url);
            Equal(full.Status, HttpStatusCode.OK, "GET 200");
            Equal(full.ContentLength, TotalLength, "GET Content-Length");
            Equal(full.AcceptRanges, "bytes", "GET Accept-Ranges");
            Equal(full.Body.Length, (int)TotalLength, "GET полное тело");
            AssertBytes(full.Body, 0, "полный поток");
            int readsAfterFull = Commands().Count;

            // Перемотки в произвольном порядке.
            (string Range, long Start, long End)[] ranges =
            {
                ("bytes=0-0", 0, 0),
                ("bytes=12345-13344", 12345, 13344),
                ("bytes=700000-700099", 700000, 700099),
                ("bytes=100-199", 100, 199),
                ("bytes=1000002-1000002", 1000002, 1000002),
                ("bytes=999000-2000000", 999000, 1000002),
                ("bytes=-10", 999993, 1000002),
                ("bytes=500000-", 500000, 1000002),
            };
            foreach ((string header, long start, long end) in ranges)
            {
                Reply reply = await Fetch(http, HttpMethod.Get, session.Url, header);
                Equal(reply.Status, HttpStatusCode.PartialContent, "206 для " + header);
                Equal(reply.ContentRange, $"bytes {start}-{end}/{TotalLength}", "Content-Range для " + header);
                Equal(reply.ContentLength, end - start + 1, "Content-Length для " + header);
                Equal(reply.Body.Length, (int)(end - start + 1), "размер тела для " + header);
                AssertBytes(reply.Body, start, "тело для " + header);
            }

            Equal(Commands().Count, readsAfterFull, "повторное чтение с диска без запросов к движку");

            // 416 для недопустимых/неудовлетворимых диапазонов.
            string[] badRanges =
            {
                "bytes=1000003-", "bytes=1000004-1000010", "bytes=1000002-1000000",
                "bytes=abc", "bytes=-0", "bytes=0-1,5-6", "items=0-10", "bytes=",
            };
            foreach (string header in badRanges)
            {
                Reply reply = await Fetch(http, HttpMethod.Get, session.Url, header);
                Equal(reply.Status, HttpStatusCode.RequestedRangeNotSatisfiable, "416 для " + header);
                Equal(reply.ContentRange, "bytes */1000003", "Content-Range 416 для " + header);
                Equal(reply.ContentLength, 0L, "Content-Length 416 для " + header);
                Equal(reply.Body.Length, 0, "тело 416 для " + header);
            }
            Reply headBad = await Fetch(http, HttpMethod.Head, session.Url, "bytes=1000003-");
            Equal(headBad.Status, HttpStatusCode.RequestedRangeNotSatisfiable, "HEAD 416");
            Equal(headBad.ContentRange, "bytes */1000003", "HEAD 416 Content-Range");

            // Чужой путь/метод не раскрывают поток.
            string path = uri.AbsolutePath;
            string flipped = "/" + (path[1] == '0' ? '1' : '0') + path[2..];
            string[] wrongUrls =
            {
                new Uri(uri, "/").AbsoluteUri,
                new Uri(uri, "/other").AbsoluteUri,
                new Uri(uri, flipped).AbsoluteUri,
                session.Url + "x",
                session.Url + "?a=1",
                new Uri(uri, "/" + path[1..^1]).AbsoluteUri,
            };
            foreach (string wrong in wrongUrls)
            {
                Reply reply = await Fetch(http, HttpMethod.Get, wrong);
                Equal(reply.Status, HttpStatusCode.NotFound, "404 для " + wrong);
                Equal(reply.ContentLength, 0L, "404 без тела " + wrong);
            }
            using (var post = new HttpRequestMessage(HttpMethod.Post, session.Url))
            using (HttpResponseMessage postResponse = await http.SendAsync(post))
            {
                Equal(postResponse.StatusCode, HttpStatusCode.MethodNotAllowed, "POST 405");
                Check(postResponse.Content.Headers.Allow.Contains("GET") && postResponse.Content.Headers.Allow.Contains("HEAD"),
                    "Allow: GET, HEAD, получено: " + string.Join(", ", postResponse.Content.Headers.Allow));
            }

            AssertValidCommands();
        }
        finally
        {
            await session.DisposeAsync();
        }

        // Повторное освобождение безопасно, мост и движок остановлены, каталог удалён.
        await session.DisposeAsync();
        await WaitUntil(() => IsProcessGone(playPid), 3000, "процесс play завершён после Dispose");
        Check(!Directory.Exists(playCwd), "рабочий каталог движка удалён после Dispose");
        using (HttpClient http = NewHttp())
        {
            await ThrowsAsync<HttpRequestException>(() => http.GetAsync(session.Url), "мост закрыт после Dispose");
        }
        AssertEnginesCleaned("после HTTP-теста");
    }

    private static async Task HttpBridgeStreaming()
    {
        var manual = new TorrentChoice(IdA, "x", "", 720, 1);

        // 1. Короткие кадры движка (4099 байт вместо запрошенных) собираются в корректный диапазон.
        ClearLog();
        TorrentSession chunked = await TorrentService.OpenAsync(FilmOf("__chunked__"), 0, 0, manual, CancellationToken.None);
        try
        {
            using HttpClient http = NewHttp();
            Reply reply = await Fetch(http, HttpMethod.Get, chunked.Url, "bytes=0-24999");
            Equal(reply.Status, HttpStatusCode.PartialContent, "chunked 206");
            Equal(reply.ContentRange, "bytes 0-24999/250007", "chunked Content-Range");
            Equal(reply.Body.Length, 25000, "chunked длина");
            AssertBytes(reply.Body, 0, "chunked данные");
            List<string> commands = Commands();
            Check(commands.Count >= 6, "несколько коротких кадров движка");
            AssertValidCommands();
            long expectedOffset = 0;
            foreach (string command in commands)
            {
                string[] parts = command.Split(' ');
                Equal(long.Parse(parts[0], CultureInfo.InvariantCulture), expectedOffset, "последовательное смещение команд");
                int want = int.Parse(parts[1], CultureInfo.InvariantCulture);
                expectedOffset += Math.Min(want, 4099);
            }
            Equal(expectedOffset, 25000, "все 25000 байт прочитаны короткими кадрами");
        }
        finally
        {
            await chunked.DisposeAsync();
        }
        AssertEnginesCleaned("после chunked");

        // 2. Перемотка при открытом старом потоке и параллельные запросы.
        ClearLog();
        TorrentSession session = await TorrentService.OpenAsync(FilmOf("__rows__"), 0, 0, manual, CancellationToken.None);
        (int pid, string cwd) = Starts()[^1];
        try
        {
            using HttpClient http = NewHttp();
            using (var firstRequest = new HttpRequestMessage(HttpMethod.Get, session.Url))
            {
                firstRequest.Headers.TryAddWithoutValidation("Range", "bytes=0-");
                using HttpResponseMessage first = await http.SendAsync(firstRequest, HttpCompletionOption.ResponseHeadersRead);
                Equal(first.StatusCode, HttpStatusCode.PartialContent, "первый поток 206");
                await using Stream firstStream = await first.Content.ReadAsStreamAsync();
                byte[] head = new byte[4096];
                await firstStream.ReadExactlyAsync(head);
                AssertBytes(head, 0, "начало первого потока");

                // Вторая перемотка, пока первый ответ ещё открыт и не дочитан.
                Reply seek = await Fetch(http, HttpMethod.Get, session.Url, "bytes=800000-800099");
                Equal(seek.Status, HttpStatusCode.PartialContent, "перемотка при открытом потоке");
                Equal(seek.ContentRange, "bytes 800000-800099/1000003", "Content-Range перемотки");
                AssertBytes(seek.Body, 800000, "данные перемотки");
            }

            Reply afterClose = await Fetch(http, HttpMethod.Get, session.Url, "bytes=100-199");
            Equal(afterClose.Status, HttpStatusCode.PartialContent, "206 после закрытия старого потока");
            AssertBytes(afterClose.Body, 100, "данные после закрытия");

            // Параллельные диапазоны сериализуются шлюзом движка и не портят друг друга.
            Task<Reply> left = Fetch(http, HttpMethod.Get, session.Url, "bytes=0-40000");
            Task<Reply> right = Fetch(http, HttpMethod.Get, session.Url, "bytes=600000-640000");
            await Task.WhenAll(left, right);
            Equal(left.Result.Status, HttpStatusCode.PartialContent, "параллельный левый 206");
            Equal(right.Result.Status, HttpStatusCode.PartialContent, "параллельный правый 206");
            Equal(left.Result.Body.Length, 40001, "параллельный левый размер");
            Equal(right.Result.Body.Length, 40001, "параллельный правый размер");
            AssertBytes(left.Result.Body, 0, "параллельные левые данные");
            AssertBytes(right.Result.Body, 600000, "параллельные правые данные");
            AssertValidCommands();
        }
        finally
        {
            await session.DisposeAsync();
        }
        await WaitUntil(() => IsProcessGone(pid), 3000, "процесс после перемоток завершён");
        Check(!Directory.Exists(cwd), "каталог после перемоток удалён");

        // 3. Ошибка чтения движка обрывает ответ, но сеанс остаётся жив для повтора.
        ClearLog();
        TorrentSession readFail = await TorrentService.OpenAsync(FilmOf("__readfail__"), 0, 0, manual, CancellationToken.None);
        try
        {
            using HttpClient http = NewHttp();
            using (var request = new HttpRequestMessage(HttpMethod.Get, readFail.Url))
            {
                request.Headers.TryAddWithoutValidation("Range", "bytes=0-999");
                using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                Equal(response.StatusCode, HttpStatusCode.PartialContent, "206 до ошибки чтения");
                Equal(response.Content.Headers.ContentLength, 1000L, "Content-Length до ошибки");
                int received = 0;
                try
                {
                    await using Stream stream = await response.Content.ReadAsStreamAsync();
                    byte[] buffer = new byte[256];
                    while (true)
                    {
                        int n = await stream.ReadAsync(buffer);
                        if (n == 0) break;
                        received += n;
                    }
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException) { }
                Check(received < 1000, "ответ оборван при ошибке раздачи, получено " + received);
            }
            Reply retry = await Fetch(http, HttpMethod.Get, readFail.Url, "bytes=0-9");
            Equal(retry.Status, HttpStatusCode.PartialContent, "повтор после ошибки чтения 206");
            AssertBytes(retry.Body, 0, "данные повтора");
        }
        finally
        {
            await readFail.DisposeAsync();
        }
        AssertEnginesCleaned("после readfail");

        // 4. Зависшее чтение движка ограничено временем и убивает процесс.
        ClearLog();
        TorrentPlayback.ReadTimeout = TimeSpan.FromMilliseconds(300);
        Stopwatch watch = Stopwatch.StartNew();
        TorrentSession hang = await TorrentService.OpenAsync(FilmOf("__readhang__"), 0, 0, manual, CancellationToken.None);
        (int hangPid, string hangCwd) = Starts()[^1];
        try
        {
            using HttpClient http = NewHttp();
            using var request = new HttpRequestMessage(HttpMethod.Get, hang.Url);
            request.Headers.TryAddWithoutValidation("Range", "bytes=0-99");
            using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            Equal(response.StatusCode, HttpStatusCode.PartialContent, "206 перед зависанием");
            int received = 0;
            try
            {
                await using Stream stream = await response.Content.ReadAsStreamAsync();
                byte[] buffer = new byte[100];
                int n;
                while ((n = await stream.ReadAsync(buffer)) > 0) received += n;
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException) { }
            Check(received < 100, "поток оборван таймаутом чтения");
            Check(watch.ElapsedMilliseconds < 4000, "таймаут чтения сработал быстро");
        }
        finally
        {
            await hang.DisposeAsync();
        }
        await WaitUntil(() => IsProcessGone(hangPid), 3000, "процесс убит после таймаута чтения");
        Check(!Directory.Exists(hangCwd), "каталог убитого процесса удалён");
        TorrentPlayback.ReadTimeout = TimeSpan.FromSeconds(30);
    }

    private static async Task HttpBridgeDisposeAndIsolation()
    {
        var manualA = new TorrentChoice(IdA, "x", "", 1080, 1);
        var manualB = new TorrentChoice(IdB, "y", "", 720, 1);

        // 1. Освобождение во время активной отдачи.
        ClearLog();
        TorrentSession active = await TorrentService.OpenAsync(FilmOf("__rows__"), 0, 0, manualA, CancellationToken.None);
        (int activePid, string activeCwd) = Starts()[^1];
        using (HttpClient http = NewHttp())
        using (var request = new HttpRequestMessage(HttpMethod.Get, active.Url))
        {
            request.Headers.TryAddWithoutValidation("Range", "bytes=0-");
            using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            Equal(response.StatusCode, HttpStatusCode.PartialContent, "активный поток 206");
            await using Stream stream = await response.Content.ReadAsStreamAsync();
            byte[] head = new byte[1024];
            await stream.ReadExactlyAsync(head);
            AssertBytes(head, 0, "начало активного потока");

            Stopwatch watch = Stopwatch.StartNew();
            await active.DisposeAsync();
            Check(watch.ElapsedMilliseconds < 3000, "Dispose при активном потоке быстрый");
            Check(IsProcessGone(activePid), "процесс остановлен при Dispose");
            Check(!Directory.Exists(activeCwd), "каталог удалён при Dispose");
            await active.DisposeAsync();

            byte[] buffer = new byte[1024];
            using var readCts = new CancellationTokenSource(1500);
            try
            {
                await stream.ReadAsync(buffer, readCts.Token);
            }
            catch (OperationCanceledException) when (readCts.IsCancellationRequested)
            {
                throw new Exception("Чтение зависло после Dispose");
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException) { }
        }
        using (HttpClient http = NewHttp())
        {
            await ThrowsAsync<HttpRequestException>(() => http.GetAsync(active.Url), "после Dispose порт закрыт");
        }

        // 2. Два независимых сеанса: разные порты и секреты, освобождение одного не ломает второй.
        ClearLog();
        TorrentSession first = await TorrentService.OpenAsync(FilmOf("__rows__"), 0, 0, manualA, CancellationToken.None);
        TorrentSession second = await TorrentService.OpenAsync(FilmOf("__chunked__"), 0, 0, manualB, CancellationToken.None);
        try
        {
            Uri firstUri = new(first.Url);
            Uri secondUri = new(second.Url);
            Check(first.Url != second.Url, "URL сеансов различаются");
            Check(firstUri.Port != secondUri.Port, "порты сеансов различаются");
            Check(firstUri.AbsolutePath != secondUri.AbsolutePath, "секретные пути различаются");
            List<(int Pid, string Cwd)> starts = Starts();
            Equal(starts.Count, 2, "два процесса движка");
            Check(starts[0].Cwd != starts[1].Cwd, "разные рабочие каталоги движков");
            Check(starts.All(s => Directory.Exists(s.Cwd)), "рабочие каталоги существуют при активных сеансах");

            using HttpClient http = NewHttp();
            Reply r1 = await Fetch(http, HttpMethod.Get, first.Url, "bytes=0-99");
            Equal(r1.Status, HttpStatusCode.PartialContent, "первый сеанс 206");
            AssertBytes(r1.Body, 0, "данные первого сеанса");
            Reply r2 = await Fetch(http, HttpMethod.Get, second.Url, "bytes=100-199");
            Equal(r2.Status, HttpStatusCode.PartialContent, "второй сеанс 206");
            AssertBytes(r2.Body, 100, "данные второго сеанса");

            await first.DisposeAsync();
            await ThrowsAsync<HttpRequestException>(() => http.GetAsync(first.Url), "первый сеанс закрыт");
            Reply r3 = await Fetch(http, HttpMethod.Get, second.Url, "bytes=1000-1099");
            Equal(r3.Status, HttpStatusCode.PartialContent, "второй сеанс работает после закрытия первого");
            AssertBytes(r3.Body, 1000, "данные второго сеанса после закрытия первого");
            Check(!Directory.Exists(starts[0].Cwd), "каталог первого сеанса удалён");
            Check(IsProcessGone(starts[0].Pid), "процесс первого сеанса завершён");
        }
        finally
        {
            await first.DisposeAsync();
            await second.DisposeAsync();
        }
        AssertEnginesCleaned("после двух сеансов");
    }
}
