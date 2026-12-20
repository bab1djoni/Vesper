using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Vesper;

namespace Vesper.Tests;

internal static class Check
{
    internal static void True(bool condition, string message)
    {
        if (!condition) throw new Exception("Ожидалось true: " + message);
    }

    internal static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception(message + ": ожидалось <" + expected + ">, получено <" + actual + ">");
    }

    internal static void Contains(string expectedPart, string actual, string message)
    {
        if (actual is null || !actual.Contains(expectedPart, StringComparison.Ordinal))
            throw new Exception(message + ": <" + actual + "> не содержит <" + expectedPart + ">");
    }

    internal static void NotContains(string forbidden, string actual, string message)
    {
        if (actual is not null && actual.Contains(forbidden, StringComparison.OrdinalIgnoreCase))
            throw new Exception(message + ": <" + actual + "> содержит запрещённое <" + forbidden + ">");
    }

    internal static void BytesEqual(byte[] expected, byte[] actual, string message)
    {
        if (expected.Length != actual.Length)
            throw new Exception(message + ": длина " + actual.Length + " вместо " + expected.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            if (expected[i] != actual[i])
                throw new Exception(message + ": различие в байте " + i);
        }
    }
}

internal static class Program
{
    private const string Mp4Url = "https://cdn.example.com/media/video.mp4";
    private const string TorrentIdA = "local_" + "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string TorrentIdB = "local_" + "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";

    private static readonly List<(string Name, Func<Task> Body)> Tests = new();
    private static Dispatcher dispatcher = null!;
    private static Window owner = null!;
    private static string tempRoot = "";

    private static Film SeriesFilm => new("film-series", "Тест: Серия / 1", "Test", 2024, true, true, "", "", "", 8.0, 12, 1);
    private static Film MovieFilm => new("film-movie", "Фильм", "Movie", 2023, false, false, "", "", "", 7.0);

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        dispatcher = Dispatcher.CurrentDispatcher;
        owner = new Window();
        tempRoot = Path.Combine(Path.GetTempPath(), "vesper-downloads-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        Environment.SetEnvironmentVariable("VESPER_DATA_DIR", Path.Combine(tempRoot, "profile"));
        Register();

        int failed = 0;
        foreach ((string name, Func<Task> body) in Tests)
        {
            Exception? error = null;
            var frame = new DispatcherFrame();
            dispatcher.InvokeAsync(async () =>
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                Stopwatch watch = Stopwatch.StartNew();
                try
                {
                    await body().WaitAsync(TimeSpan.FromSeconds(25)).ConfigureAwait(true);
                    Console.WriteLine("PASS " + name + " (" + watch.ElapsedMilliseconds + " ms)");
                }
                catch (Exception ex)
                {
                    error = ex;
                    Console.WriteLine("FAIL " + name + ": " + ex.GetType().Name + ": " + ex.Message);
                    Console.WriteLine(ex.StackTrace);
                }
                finally
                {
                    DownloadSpace.FreeOverride = null;
                    DownloadTransfer.HeaderTimeout = TimeSpan.FromSeconds(20);
                    DownloadTransfer.DirectReadIdleTimeout = TimeSpan.FromSeconds(30);
                    DownloadTransfer.TorrentReadIdleTimeout = TimeSpan.FromSeconds(45);
                    frame.Continue = false;
                }
            });
            Dispatcher.PushFrame(frame);
            if (error is not null) failed++;
        }

        try { Directory.Delete(tempRoot, recursive: true); } catch (Exception) { }
        Console.WriteLine(failed == 0 ? "ALL " + Tests.Count + " TESTS PASSED" : failed + " OF " + Tests.Count + " TESTS FAILED");
        return failed == 0 ? 0 : 1;
    }

    private static void Register()
    {
        Test("Online_downloads_valid_mp4_and_sanitizes_request", OnlineSuccess);
        Test("Commons_WebM_is_saved_in_original_format_and_checked", CommonsDownload);
        Test("Online_rejects_invalid_http_responses", OnlineResponseFailures);
        Test("Online_rejects_unsafe_urls_before_request", OnlineUrlFailures);
        Test("Torrent_downloads_loopback_full_get_and_disposes_session", TorrentSuccess);
        Test("Torrent_rejects_bad_session_and_bad_stream_responses", TorrentFailures);
        Test("Torrent_saves_all_supported_formats_with_original_extensions", TorrentAllFormats);
        Test("Torrent_partial_header_reads_are_buffered_per_format", TorrentPartialHeaders);
        Test("Torrent_rejects_invalid_and_truncated_new_formats", TorrentInvalidAndTruncatedFormats);
        Test("Insufficient_space_before_reading_large_file", () => RejectLowDisk(NewDir("low-space")));
        Test("Insufficient_space_before_remux", InsufficientSpace);
        Test("Torrent_large_video_length_is_not_capped", TorrentLargeLength);
        Test("Torrent_chooser_cancel_marks_canceled", TorrentChooserCancel);
        Test("Hls_saves_mp4_removes_part_and_validates_output", HlsSuccessAndFailures);
        Test("Hls_passes_requested_height_to_backend", HlsHeightForwarding);
        Test("Hls_progress_unknown_total_is_indeterminate", HlsProgress);
        Test("File_collisions_never_overwrite_existing_files", Collisions);
        Test("Duplicate_active_jobs_are_ignored_and_episode_is_captured", Duplicates);
        Test("Refresh_selected_publication_and_ignore_rotated_duplicate", RefreshSelection);
        Test("Cancel_and_stop_remove_partials_and_drain", CancelAndStop);
        Test("Timeouts_are_bounded", Timeouts);
        Test("Filenames_are_sanitized_and_stay_in_downloads_folder", Filenames);
        Test("Default_downloads_folder_under_user_profile", DefaultFolder);
        Test("Folder_change_only_affects_new_downloads", ChangeFolder);
        Test("Folder_errors_keep_previous_setting", FolderErrors);
    }

    private static async Task RefreshSelection()
    {
        var series = SeriesFilm with { Anime = false };
        var source = new VideoSource(VideoRequest.From(series, 1, 2), "ОК", "123", "Дубляж", 2500);
        var selected = new StreamOption("ОК", "https://cdn.example.com/old.mp4", 720, source.Voice) { Source = source };
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var http = new FakeHandler((_, _) => Task.FromResult(BytesResponse(Fixtures.Mp4(4096, 0x37))));
        var backend = new TestBackend
        {
            Refresh = async (option, ct) =>
            {
                await gate.Task.WaitAsync(ct);
                Check.Equal(source, option.Source!, "источник сохранён");
                return option with { Url = "https://cdn.example.com/fresh.mp4" };
            },
            PublicHandlerFactory = () => http
        };
        var manager = new DownloadManager(owner, backend, NewDir("source-refresh"));
        manager.StartOnline(series, 1, 3, selected);
        Check.Equal(0, manager.Items.Count, "ссылка от другой серии отклонена");
        manager.StartOnline(series, 1, 2, selected);
        manager.StartOnline(series, 1, 2, selected with { Url = selected.Url + "?v=2" });
        Check.Equal(1, manager.Items.Count, "смена временного адреса не создаёт дубликат");
        gate.SetResult(true);
        await WaitUntilAsync(() => !manager.Items[0].IsActive, "загрузка после обновления");
        Check.Equal(DownloadState.Completed, manager.Items[0].State, "загрузка завершена");
        Check.Equal("/fresh.mp4", http.Requests.Single().Uri.AbsolutePath, "использован обновлённый адрес");
        await manager.StopAsync();
    }

    private static async Task ChangeFolder()
    {
        string first = NewDir("Папка 1");
        string second = NewDir("Папка 2");
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] video = Fixtures.Mp4(4096, 0x37);
        using var server = new LoopbackHttpServer((stream, _, ct) => LoopbackHttpServer.WriteOkAsync(stream, video, ct));
        var backend = new TestBackend
        {
            OpenTorrentHandler = async (_, _, _, _, _, ct) =>
            {
                await release.Task.WaitAsync(ct);
                return new TorrentDownload(server.Url, video.Length, ".mp4", new SealedDisposable());
            },
            PublicHandlerFactory = () => new FakeHandler((_, _) => Task.FromResult(BytesResponse(video))),
            SaveSegmentedHandler = (_, path, _, ct) => File.WriteAllBytesAsync(path, video, ct)
        };
        var manager = new DownloadManager(owner, backend);
        Check.Equal(DownloadFiles.DefaultDirectory, manager.DownloadDirectory, "изначальная папка");
        await manager.ChangeDownloadDirectoryAsync(first);
        Check.Equal(0, Directory.GetFiles(first).Length, "нет проверочных файлов");
        manager.StartTorrent(MovieFilm, 0, 0, new TorrentChoice(TorrentIdA, "720p", "", 720, 1));
        await manager.ChangeDownloadDirectoryAsync(second);
        manager.StartOnline(MovieFilm, 0, 0, new StreamOption("720p", Mp4Url, 720, ""));
        manager.StartOnline(MovieFilm, 0, 0, new StreamOption("1080p", "https://cdn.example.com/movie.m3u8", 1080, ""));
        release.SetResult(true);
        await manager.WaitForIdleAsync();
        Check.Equal(3, manager.Items.Count, "три загрузки");
        for (int i = 0; i < manager.Items.Count; i++)
        {
            var item = manager.Items[i];
            Check.Equal(DownloadState.Completed, item.State, item.StatusText);
            Check.Equal(i == 0 ? first : second, Path.GetDirectoryName(item.FilePath), "папка при старте");
            Check.BytesEqual(video, File.ReadAllBytes(item.FilePath), "байты видео");
        }
        await manager.StopAsync();
        var next = new DownloadManager(owner, backend);
        Check.Equal(second, next.DownloadDirectory, "папка нового менеджера");
        await next.ChangeDownloadDirectoryAsync(null);
        Check.Equal(DownloadFiles.DefaultDirectory, next.DownloadDirectory, "сброс");
        Check.True(StateStore.DownloadDirectory is null, "сброс сохранён");
        Check.Equal(2, Directory.GetFiles(second).Length, "сброс не переносит файлы");
        await next.StopAsync();
    }

    private static async Task FolderErrors()
    {
        string good = NewDir("good");
        var manager = new DownloadManager(owner, new TestBackend());
        await manager.ChangeDownloadDirectoryAsync(good);
        string bad = Path.Combine(good, "file");
        File.WriteAllText(bad, "keep");
        foreach (string folder in new[] { bad, "relative", Path.Combine(good, "missing") })
        {
            try { await manager.ChangeDownloadDirectoryAsync(folder); throw new Exception("Принята неверная папка"); }
            catch (DownloadException) { }
            Check.Equal(good, manager.DownloadDirectory, "предыдущий путь сохранён");
        }
        Check.Equal("keep", File.ReadAllText(bad), "файл на месте");
        byte[] before = File.ReadAllBytes(StateStore.StateFile);
        using (File.Open(StateStore.StateFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try { await manager.ChangeDownloadDirectoryAsync(null); throw new Exception("Не обнаружен сбой записи"); }
            catch (DownloadException) { }
        }
        Check.BytesEqual(before, File.ReadAllBytes(StateStore.StateFile), "файл не изменился");
        Check.Equal(good, StateStore.DownloadDirectory, "откат при ошибке сохранения");
        Check.Equal(good, manager.DownloadDirectory, "сбой записи не меняет путь");
        await manager.StopAsync();
    }

    private static void Test(string name, Func<Task> body) => Tests.Add((name, body));

    private static string NewDir(string label)
    {
        string dir = Path.Combine(tempRoot, label + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string message, int timeoutMs = 5000)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException(message);
            await Task.Delay(15).ConfigureAwait(true);
        }
    }

    private static HttpResponseMessage BytesResponse(byte[] body, string? contentType = "video/mp4",
        HttpStatusCode status = HttpStatusCode.OK, Action<HttpResponseMessage>? tweak = null, bool setLength = true)
    {
        var content = new ByteArrayContent(body);
        if (setLength)
            content.Headers.ContentLength = body.Length;
        else
            content.Headers.ContentLength = null;
        if (contentType is not null)
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        var response = new HttpResponseMessage(status) { Content = content };
        tweak?.Invoke(response);
        return response;
    }

    private static HttpResponseMessage StreamResponse(Func<CancellationToken, Task<Stream>> factory, long? contentLength,
        string? contentType = "video/mp4")
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new FakeStreamContent(factory, contentLength, contentType),
        };
    }

    private static void AssertSafe(DownloadItem item, params string[] forbidden)
    {
        foreach (string text in new[] { item.Title, item.Subtitle, item.StatusText, item.ToolTipText })
        {
            Check.NotContains("://", text, "нет URL в тексте");
            foreach (string bad in forbidden)
                Check.NotContains(bad, text, "текст без секретов");
        }
    }

    private static void AssertNoPartFiles(string dir, string context)
    {
        Check.Equal(0, Directory.GetFiles(dir, "*.part").Length, context + ": не осталось .part");
        Check.Equal(0, Directory.GetFiles(dir, "*.ts").Length, context + ": не осталось .ts");
    }

    private static async Task<DownloadItem> RunOnline(Film film, int season, int episode, StreamOption option,
        TestBackend backend, string dir)
    {
        var manager = new DownloadManager(owner, backend, dir);
        manager.StartOnline(film, season, episode, option);
        await manager.WaitForIdleAsync().ConfigureAwait(true);
        Check.Equal(1, manager.Items.Count, "одна задача онлайн");
        return manager.Items[0];
    }

    private static async Task<DownloadItem> RunTorrent(Film film, int season, int episode, TorrentChoice choice,
        TestBackend backend, string dir)
    {
        var manager = new DownloadManager(owner, backend, dir);
        manager.StartTorrent(film, season, episode, choice);
        await manager.WaitForIdleAsync().ConfigureAwait(true);
        Check.Equal(1, manager.Items.Count, "одна задача торрента");
        return manager.Items[0];
    }

    private static TorrentChoice Choice(string id = TorrentIdA, int height = 1080, string studio = "Студия") =>
        new(id, "1080p · Тест", studio, height, 12);

    private static async Task OnlineSuccess()
    {
        string dir = NewDir("online-ok");
        byte[] expected = Fixtures.Mp4(200_000, 0x5A);
        FakeHandler? handler = null;
        var backend = new TestBackend
        {
            PublicHandlerFactory = () =>
            {
                handler = new FakeHandler((_, _) => Task.FromResult(BytesResponse(expected)));
                return handler;
            },
        };
        string url = "https://cdn.example.com/media/ep.mp4?token=secret123";
        var option = new StreamOption("720p", url, 720, "AniLiberty");
        var manager = new DownloadManager(owner, backend, dir);
        manager.StartOnline(SeriesFilm, 2, 5, option);
        await manager.WaitForIdleAsync().ConfigureAwait(true);

        Check.Equal(1, manager.Items.Count, "одна строка");
        DownloadItem item = manager.Items[0];
        Check.Equal(DownloadState.Completed, item.State, "завершено");
        Check.True(item.IsCompleted && !item.IsActive && !item.IsIndeterminate && item.CanReveal, "флаги завершения");
        Check.Equal(100d, item.ProgressPercent, "прогресс 100");
        Check.Contains("Готово · ", item.StatusText, "статус готово");
        AssertSafe(item, "secret123", "cdn.example.com", "token");
        AssertNoPartFiles(dir, "после успеха");

        Check.True(File.Exists(item.FilePath), "файл существует");
        string fullDir = Path.GetFullPath(dir) + Path.DirectorySeparatorChar;
        Check.True(Path.GetFullPath(item.FilePath).StartsWith(fullDir, StringComparison.OrdinalIgnoreCase), "файл внутри папки загрузок");
        string fileName = Path.GetFileName(item.FilePath);
        Check.Contains("S02E05", fileName, "сезон и серия в имени");
        Check.Contains("720p", fileName, "качество в имени");
        Check.Contains("AniLiberty", fileName, "студия в имени");
        Check.True(fileName.EndsWith(".mp4", StringComparison.Ordinal), "расширение mp4");
        Check.True(!fileName.Contains(':') && !fileName.Contains('/'), "имя очищено");
        Check.BytesEqual(expected, File.ReadAllBytes(item.FilePath), "байты совпадают");
        Check.Equal(1, Directory.GetFiles(dir).Length, "ровно один итоговый файл");

        Check.True(handler is not null, "обработчик создан");
        Check.Equal(1, handler!.Requests.Count, "один запрос");
        Check.Equal("GET", handler.Requests[0].Method, "GET");
        Check.Equal(new Uri(url), handler.Requests[0].Uri, "точный адрес");
        foreach (string header in handler.Requests[0].Headers.Keys)
        {
            Check.True(!header.Equals("Authorization", StringComparison.OrdinalIgnoreCase), "без Authorization");
            Check.True(!header.Equals("Cookie", StringComparison.OrdinalIgnoreCase), "без Cookie");
        }
        Check.Equal(1, handler.Disposed, "обработчик освобождён");
        Check.Equal(1, backend.PublicHandlerCalls, "один обработчик");
    }

    private static async Task CommonsDownload()
    {
        const string url = "https://upload.wikimedia.org/wikipedia/commons/a/ab/Movie.webm";
        foreach (var other in new[] { url.Replace(".org/", ".org.example.org/"), url.Replace("commons", "other"),
            url.Replace("https:", "http:"), url.Replace("upload.", "data.") })
            Check.True(!DownloadSources.TryValidateOnlineUrl(other, out _, out _, out _), "ограничение адреса WebM");
        var good = Fixtures.Mkv(32768, 0x20);
        foreach (var (data, type, valid) in new[] { (good, "video/webm", true),
            (Fixtures.Mp4(32768, 1), "video/webm", false), (good, "video/mp4", false) })
        {
            string dir = NewDir("commons");
            var backend = new TestBackend
            {
                PublicHandlerFactory = () => new FakeHandler((_, _) => Task.FromResult(BytesResponse(data, type)))
            };
            var manager = new DownloadManager(owner, backend, dir);
            manager.StartOnline(MovieFilm, 0, 0, new StreamOption("Wikimedia Commons", url, 480, ""));
            await manager.WaitForIdleAsync();
            var item = manager.Items.Single();
            Check.Equal(valid ? DownloadState.Completed : DownloadState.Failed, item.State, "проверка типа и заголовка");
            AssertNoPartFiles(dir, "WebM");
            if (valid)
            {
                Check.Equal(".webm", Path.GetExtension(item.FilePath), "расширение WebM");
                Check.BytesEqual(good, File.ReadAllBytes(item.FilePath), "точные байты WebM");
            }
            else Check.True(!Directory.EnumerateFiles(dir).Any(), "нет некорректного файла");
        }
    }

    private static async Task OnlineResponseFailures()
    {
        byte[] mp4 = Fixtures.Mp4(2000, 0x42);
        byte[] html = Encoding.UTF8.GetBytes("<!DOCTYPE html><html><body>blocked</body></html>");
        byte[] png = new byte[128];
        png[0] = 0x89; png[1] = 0x50; png[2] = 0x4E; png[3] = 0x47;
        byte[] badBox = (byte[])mp4.Clone();
        badBox[0] = 0; badBox[1] = 0; badBox[2] = 0x10; badBox[3] = 0;

        var cases = new List<(string Name, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Responder, string MessagePart)>
        {
            ("html-type", (_, _) => Task.FromResult(BytesResponse(html, "text/html")), "не видеофайл"),
            ("html-body", (_, _) => Task.FromResult(BytesResponse(html, "video/mp4")), "повреждён"),
            ("png-body", (_, _) => Task.FromResult(BytesResponse(png, "video/mp4")), "повреждён"),
            ("bad-ftyp-size", (_, _) => Task.FromResult(BytesResponse(badBox, "video/mp4")), "повреждён"),
            ("status-206", (_, _) => Task.FromResult(BytesResponse(Fixtures.Slice(mp4, 1000), "video/mp4", HttpStatusCode.PartialContent)), "часть файла"),
            ("content-range-200", (_, _) => Task.FromResult(BytesResponse(mp4, "video/mp4", tweak: r => r.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, mp4.Length - 1, mp4.Length))), "часть файла"),
            ("redirect-302", (_, _) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.Found) { Content = new ByteArrayContent(Array.Empty<byte>()) };
                response.Headers.Location = new Uri("https://cdn.example.com/other.mp4");
                return Task.FromResult(response);
            }, "перенаправил"),
            ("auth-401", (_, _) => Task.FromResult(BytesResponse(Array.Empty<byte>(), null, HttpStatusCode.Unauthorized)), "ограничен"),
            ("blocked-403", (_, _) => Task.FromResult(BytesResponse(Array.Empty<byte>(), null, HttpStatusCode.Forbidden)), "ограничен"),
            ("missing-404", (_, _) => Task.FromResult(BytesResponse(Array.Empty<byte>(), null, HttpStatusCode.NotFound)), "не найдено"),
            ("regional-451", (_, _) => Task.FromResult(BytesResponse(Array.Empty<byte>(), null, (HttpStatusCode)451)), "регионе"),
            ("limited-429", (_, _) => Task.FromResult(BytesResponse(Array.Empty<byte>(), null, (HttpStatusCode)429)), "ограничил"),
            ("server-500", (_, _) => Task.FromResult(BytesResponse(Array.Empty<byte>(), null, HttpStatusCode.InternalServerError)), "код 500"),
            ("no-length", (_, _) => Task.FromResult(BytesResponse(mp4, "video/mp4", setLength: false)), "размер"),
            ("gzip", (_, _) => Task.FromResult(BytesResponse(mp4, "video/mp4", tweak: r => r.Content.Headers.ContentEncoding.Add("gzip"))), "сжал"),
            ("drm-header", (_, _) => Task.FromResult(BytesResponse(mp4, "video/mp4", tweak: r => r.Headers.TryAddWithoutValidation("X-DRM", "widevine"))), "защищено"),
            ("hls-type", (_, _) => Task.FromResult(BytesResponse(mp4, "application/vnd.apple.mpegurl")), "не видеофайл"),
            ("empty-body", (_, _) => Task.FromResult(BytesResponse(Array.Empty<byte>(), "video/mp4")), "пустой или неполный"),
            ("too-large", (_, _) => Task.FromResult(BytesResponse(mp4, "video/mp4", tweak: r => r.Content.Headers.ContentLength = DownloadTransfer.MaxDownloadBytes + 1)), "слишком большой"),
            ("premature-eof", (_, _) => Task.FromResult(StreamResponse(_ => Task.FromResult<Stream>(new MemoryStream(Fixtures.Slice(mp4, 1000))), mp4.Length + 1000)), "неполный"),
            ("extra-bytes", (_, _) => Task.FromResult(StreamResponse(_ => Task.FromResult<Stream>(new MemoryStream(mp4)), mp4.Length - 100)), "лишние данные"),
        };

        int index = 0;
        foreach ((string name, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder, string messagePart) in cases)
        {
            string dir = NewDir("online-fail-" + index++);
            int handlerCalls = 0;
            var backend = new TestBackend
            {
                PublicHandlerFactory = () =>
                {
                    handlerCalls++;
                    return new FakeHandler(responder);
                },
            };
            DownloadItem item = await RunOnline(MovieFilm, 0, 0, new StreamOption("720p", Mp4Url, 720, "Тест"), backend, dir).ConfigureAwait(true);
            Check.Equal(DownloadState.Failed, item.State, name + " состояние");
            Check.Contains(messagePart, item.StatusText, name + " сообщение");
            Check.True(!item.IsActive && item.StatusText.StartsWith("Ошибка: ", StringComparison.Ordinal), name + " статус ошибки");
            AssertSafe(item, "secret", "cdn.example.com", "127.0.0.1", "localhost");
            Check.Equal(0, Directory.GetFiles(dir).Length, name + " не оставляет файлов");
            Check.Equal(0, Directory.GetDirectories(dir).Length, name + " не оставляет папок");
            Check.Equal(1, handlerCalls, name + " один запрос");
        }
    }

    private static async Task OnlineUrlFailures()
    {
        var cases = new List<(string Url, string MessagePart)>
        {
            ("", "не указана"),
            ("not a url", "Некорректная"),
            ("http://cdn.example.com/video.mp4", "HTTPS"),
            ("ftp://cdn.example.com/video.mp4", "HTTPS"),
            ("https://user:pass@cdn.example.com/video.mp4", "логином и паролем"),
            ("https://cdn.example.com:8443/video.mp4", "порт"),
            ("https://127.0.0.1/video.mp4", "Адрес сайта"),
            ("https://10.0.0.5/video.mp4", "Адрес сайта"),
            ("https://192.168.1.10/video.mp4", "Адрес сайта"),
            ("https://172.16.0.1/video.mp4", "Адрес сайта"),
            ("https://169.254.169.254/latest/video.mp4", "Адрес сайта"),
            ("https://100.64.0.1/video.mp4", "Адрес сайта"),
            ("https://[::1]/video.mp4", "Адрес сайта"),
            ("https://localhost/video.mp4", "Адрес сайта"),
            ("https://foo.local/video.mp4", "Адрес сайта"),
            ("https://intranet/video.mp4", "Адрес сайта"),
            ("https://cdn.example.com/widevine/video.mp4", "защищён"),
            ("https://cdn.example.com/drm/video.mp4", "защищён"),
            ("https://cdn.example.com/manifest.mpd", "защищён"),
            ("https://cdn.example.com/video.m3u", "защищён"),
            ("https://cdn.example.com/video.html", "только прямой MP4"),
            ("https://cdn.example.com/stream?next=master.m3u8", "только прямой MP4"),
            ("https://cdn.example.com/play?format=m3u8&token=x", "только прямой MP4"),
            ("https://cdn.example.com/hls.m3u8/extra?next=m3u8", "только прямой MP4"),
            ("https://cdn.example.com/video.mp4#frag", "Некорректная"),
            ("https://cdn.example.com/video.mp4\\evil", "Некорректная"),
        };
        int index = 0;
        foreach ((string url, string messagePart) in cases)
        {
            string dir = NewDir("online-url-" + index++);
            int handlerCalls = 0;
            var backend = new TestBackend
            {
                PublicHandlerFactory = () =>
                {
                    handlerCalls++;
                    return new FakeHandler((_, _) => Task.FromResult(BytesResponse(Fixtures.Mp4(64))));
                },
            };
            DownloadItem item = await RunOnline(MovieFilm, 0, 0, new StreamOption("720p", url, 720, "Тест"), backend, dir).ConfigureAwait(true);
            Check.Equal(DownloadState.Failed, item.State, "URL отклонён: " + url);
            Check.Contains(messagePart, item.StatusText, "сообщение для " + url);
            Check.Equal(0, handlerCalls, "запрос не отправлялся для " + url);
            Check.Equal(0, Directory.GetFiles(dir).Length, "нет файлов для " + url);
            AssertSafe(item, "user:pass", "cdn.example.com");
        }

        // Имя файла со словом drama не должно ложно считаться DRM.
        Check.True(DownloadSources.TryValidateOnlineUrl("https://cdn.example.com/drama/episode.mp4", out OnlineDownloadKind kind,
            out _, out string error), "drama.mp4 допустим: " + error);
        Check.Equal(OnlineDownloadKind.DirectMp4, kind, "прямой MP4");
        Check.True(DownloadSources.TryValidateOnlineUrl("https://cdn.example.com/hls/master.m3u8?token=abc",
            out OnlineDownloadKind hlsKind, out _, out _), "m3u8 допустим");
        Check.Equal(OnlineDownloadKind.Hls, hlsKind, "HLS");
        Check.True(DownloadSources.TryValidateOnlineUrl("https://cdn.example.com/hls/MASTER.M3U8?x=1",
            out OnlineDownloadKind upperHlsKind, out _, out string upperHlsError), "M3U8 в верхнем регистре допустим: " + upperHlsError);
        Check.Equal(OnlineDownloadKind.Hls, upperHlsKind, "HLS по пути .M3U8");
        Check.True(DownloadSources.TryValidateOnlineUrl("https://cdn.example.com/video.mp4?next=m3u8",
            out OnlineDownloadKind mp4QueryKind, out _, out string mp4QueryError), "MP4 с m3u8 в query остаётся MP4: " + mp4QueryError);
        Check.Equal(OnlineDownloadKind.DirectMp4, mp4QueryKind, "query не переопределяет .mp4");
        Check.True(!DownloadSources.TryValidateOnlineUrl("https://cdn.example.com/stream?next=m3u8",
            out _, out _, out string queryOnlyError), "m3u8 только в query отклонён");
        Check.Contains("только прямой MP4", queryOnlyError, "сообщение для m3u8 в query");
        Check.True(DownloadSources.IsPublicAddress(IPAddress.Parse("8.8.8.8")), "публичный IPv4");
        Check.True(!DownloadSources.IsPublicAddress(IPAddress.Parse("198.18.0.1")), "служебный IPv4");
        Check.True(!DownloadSources.IsPublicAddress(IPAddress.Parse("fe80::1")), "link-local IPv6");
        Check.True(!DownloadSources.IsPublicAddress(IPAddress.Parse("fd00::1")), "ULA IPv6");
        Check.True(!DownloadSources.IsPublicAddress(IPAddress.Parse("::ffff:192.168.0.1")), "IPv4-mapped private");
        Check.True(DownloadSources.IsPublicAddress(IPAddress.Parse("2606:4700:4700::1111")), "публичный IPv6");
    }

    private static async Task TorrentSuccess()
    {
        string dir = NewDir("torrent-ok");
        byte[] expected = Fixtures.Mp4(150_000, 0x37);
        using var server = new LoopbackHttpServer((stream, _, ct) => LoopbackHttpServer.WriteOkAsync(stream, expected, ct));
        var session = new SealedDisposable();
        var backend = new TestBackend();
        int? chosen = null;
        int chooseFileCount = 0;
        backend.ChooseHandler = (window, title, label, files, ct) =>
        {
            chooseFileCount = files.Count;
            return Task.FromResult<int?>(7);
        };
        backend.OpenTorrentHandler = async (film, season, episode, choice, choose, ct) =>
        {
            chosen = await choose(new[]
            {
                new VideoFileChoice(3, "intro.mkv", 1000),
                new VideoFileChoice(7, "episode.mp4", expected.Length),
            }, ct).ConfigureAwait(false);
            return new TorrentDownload(server.Url, expected.Length, ".mp4", session);
        };

        var manager = new DownloadManager(owner, backend, dir);
        var choice = new TorrentChoice(TorrentIdA, "1080p · Тест", "Студия", 1080, 12);
        manager.StartTorrent(SeriesFilm, 1, 2, choice);
        await manager.WaitForIdleAsync().ConfigureAwait(true);

        Check.Equal(1, manager.Items.Count, "одна строка");
        DownloadItem item = manager.Items[0];
        Check.Equal(7, chosen, "выбран индекс из диалога");
        Check.Equal(2, chooseFileCount, "диалогу переданы оба файла");
        Check.Equal(1, backend.ChooseCalls.Count, "диалог вызван один раз");
        Check.Equal("Тест: Серия / 1", backend.ChooseCalls[0].Title, "заголовок диалога");
        Check.Equal("Сезон 1 · серия 2", backend.ChooseCalls[0].EpisodeLabel, "серия в диалоге");
        Check.Contains("Торрент", item.Subtitle, "подпись торрента");
        Check.Contains("S01E02", Path.GetFileName(item.FilePath), "серия в имени файла");
        Check.Contains("1080p", Path.GetFileName(item.FilePath), "качество в имени файла");
        Check.Contains("Студия", Path.GetFileName(item.FilePath), "студия в имени файла");
        Check.True(item.FilePath.EndsWith(".mp4", StringComparison.Ordinal), "расширение из сессии");
        Check.Equal(DownloadState.Completed, item.State, "завершено");
        Check.True(session.Disposed, "сессия освобождена");
        Check.BytesEqual(expected, File.ReadAllBytes(item.FilePath), "байты торрента совпадают");
        AssertNoPartFiles(dir, "после торрента");
        Check.Equal(1, Directory.GetFiles(dir).Length, "один итоговый файл");
        AssertSafe(item, server.SecretPath.TrimStart('/'), "127.0.0.1", "localhost");

        Check.Equal(1, server.Requests.Count, "один запрос к мосту");
        var request = server.Requests[0];
        Check.Equal("GET", request.Method, "GET");
        Check.Equal(server.SecretPath, request.Target, "полный путь моста");
        Check.True(!request.Headers.ContainsKey("Range"), "без Range, полный GET");
        Check.True(!request.Headers.ContainsKey("Authorization"), "без Authorization");
        Check.True(!request.Headers.ContainsKey("Cookie"), "без Cookie");
        Check.Equal(1, backend.OpenCalls.Count, "OpenAsync вызван один раз");
        Check.Equal(1, backend.OpenCalls[0].Season, "сезон передан");
        Check.Equal(2, backend.OpenCalls[0].Episode, "серия передана");
        Check.Equal(TorrentIdA, backend.OpenCalls[0].Choice.Id, "выбор передан");
        Check.Equal(1, backend.LoopbackHandlerCalls, "loopback-обработчик");
        Check.Equal(0, backend.PublicHandlerCalls, "публичный обработчик не нужен");
    }

    private sealed class SealedDisposable : IAsyncDisposable
    {
        private int disposed;
        internal bool Disposed => Volatile.Read(ref disposed) == 1;
        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref disposed, 1);
            return ValueTask.CompletedTask;
        }
    }

    private static async Task TorrentFailures()
    {
        byte[] data = Fixtures.Mp4(3000, 0x21);
        var flags = new List<SealedDisposable>();

        // Проверки сессии до сетевого запроса.
        var sessionCases = new List<(string Name, Func<SealedDisposable, TorrentDownload> Build, string Part, bool ExpectRequest)>
        {
            ("empty-ext", f => new TorrentDownload("http://127.0.0.1:9/s", data.Length, "", f), "не поддерживается", false),
            ("exe-ext", f => new TorrentDownload("http://127.0.0.1:9/s", data.Length, ".exe", f), "не поддерживается", false),
            ("flv-ext", f => new TorrentDownload("http://127.0.0.1:9/s", data.Length, ".flv", f), "не поддерживается", false),
            ("m3u8-ext", f => new TorrentDownload("http://127.0.0.1:9/s", data.Length, ".m3u8", f), "не поддерживается", false),
            ("part-ext", f => new TorrentDownload("http://127.0.0.1:9/s", data.Length, ".part", f), "не поддерживается", false),
            ("no-dot-ext", f => new TorrentDownload("http://127.0.0.1:9/s", data.Length, "mp4", f), "не поддерживается", false),
            ("zero-len", f => new TorrentDownload("http://127.0.0.1:9/s", 0, ".mp4", f), "некорректен", false),
            ("neg-len", f => new TorrentDownload("http://127.0.0.1:9/s", -10, ".mp4", f), "некорректен", false),
            ("https-url", f => new TorrentDownload("https://127.0.0.1:9/s", data.Length, ".mp4", f), "недоступен", false),
            ("public-host", f => new TorrentDownload("http://example.com/secret", data.Length, ".mp4", f), "недоступен", false),
            ("localhost", f => new TorrentDownload("http://localhost:9/secret", data.Length, ".mp4", f), "недоступен", false),
            ("query", f => new TorrentDownload("http://127.0.0.1:9/secret?x=1", data.Length, ".mp4", f), "недоступен", false),
            ("root-path", f => new TorrentDownload("http://127.0.0.1:9/", data.Length, ".mp4", f), "недоступен", false),
        };
        int caseIndex = 0;
        foreach ((string name, Func<SealedDisposable, TorrentDownload> build, string part, bool expectRequest) in sessionCases)
        {
            string dir = NewDir("torrent-session-" + caseIndex++);
            var flag = new SealedDisposable();
            var backend = new TestBackend
            {
                OpenTorrentHandler = (_, _, _, _, _, _) => Task.FromResult(build(flag)),
                LoopbackHandlerFactory = () => new FakeHandler((_, _) => Task.FromResult(BytesResponse(data, "application/octet-stream"))),
            };
            DownloadItem item = await RunTorrent(SeriesFilm, 1, 1, Choice(), backend, dir).ConfigureAwait(true);
            Check.Equal(DownloadState.Failed, item.State, name + " ошибка");
            Check.Contains(part, item.StatusText, name + " сообщение");
            Check.True(!expectRequest && backend.LoopbackHandlerCalls == 0, name + " без сетевого запроса");
            Check.True(flag.Disposed, name + " сессия освобождена");
            Check.Equal(0, Directory.GetFiles(dir).Length, name + " без файлов");
            AssertSafe(item, "secret", "example.com", "127.0.0.1", "localhost");
        }

        // Проверки ответа loopback-моста.
        string mode = "";
        using var server = new LoopbackHttpServer(async (stream, _, ct) =>
        {
            switch (mode)
            {
                case "206":
                {
                    string head = "HTTP/1.1 206 Partial Content\r\nContent-Type: application/octet-stream\r\nContent-Length: " +
                                  data.Length.ToString(CultureInfo.InvariantCulture) + "\r\nContent-Range: bytes 0-" +
                                  (data.Length - 1).ToString(CultureInfo.InvariantCulture) + "/" +
                                  data.Length.ToString(CultureInfo.InvariantCulture) + "\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
                    await stream.WriteAsync(data, ct).ConfigureAwait(false);
                    break;
                }
                case "mismatch":
                    await LoopbackHttpServer.WriteAsync(stream, 200, "OK", data.Length - 10, "application/octet-stream", data, ct).ConfigureAwait(false);
                    break;
                case "nolength":
                {
                    string head = "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
                    await stream.WriteAsync(data, ct).ConfigureAwait(false);
                    break;
                }
                case "truncated":
                {
                    string head = "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: " +
                                  data.Length.ToString(CultureInfo.InvariantCulture) + "\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
                    await stream.WriteAsync(Fixtures.Slice(data, data.Length - 100), ct).ConfigureAwait(false);
                    break;
                }
                case "html":
                    await LoopbackHttpServer.WriteAsync(stream, 200, "OK", data.Length, "application/octet-stream",
                        Encoding.UTF8.GetBytes("<html>not video</html>"), ct).ConfigureAwait(false);
                    break;
                case "404":
                    await LoopbackHttpServer.WriteAsync(stream, 404, "Not Found", 0, "text/plain", Array.Empty<byte>(), ct).ConfigureAwait(false);
                    break;
                case "badtype":
                    await LoopbackHttpServer.WriteAsync(stream, 200, "OK", data.Length, "text/html", data, ct).ConfigureAwait(false);
                    break;
                case "gzip":
                {
                    string head = "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Encoding: gzip\r\nContent-Length: " +
                                  data.Length.ToString(CultureInfo.InvariantCulture) + "\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
                    await stream.WriteAsync(data, ct).ConfigureAwait(false);
                    break;
                }
            }
        });

        var responseCases = new (string Mode, string ExpectedPart, string ExpectedPartAlt)[]
        {
            ("206", "часть файла", ""),
            ("mismatch", "неполный файл", ""),
            ("nolength", "не сообщил размер", ""),
            ("truncated", "Соединение прервано", "неполный"),
            ("html", "повреждён", "не является"),
            ("404", "Не удалось получить видеопоток", ""),
            ("badtype", "не видео", ""),
            ("gzip", "сжатые данные", ""),
        };
        foreach ((string responseMode, string expectedPart, string alt) in responseCases)
        {
            string dir = NewDir("torrent-response-" + responseMode);
            mode = responseMode;
            int before = server.Requests.Count;
            var flag = new SealedDisposable();
            var backend = new TestBackend
            {
                OpenTorrentHandler = (_, _, _, _, _, _) => Task.FromResult(new TorrentDownload(server.Url, data.Length, ".mp4", flag)),
            };
            DownloadItem item = await RunTorrent(SeriesFilm, 1, 1, Choice(), backend, dir).ConfigureAwait(true);
            Check.Equal(DownloadState.Failed, item.State, responseMode + " ошибка");
            bool matched = item.StatusText.Contains(expectedPart, StringComparison.Ordinal) ||
                           (alt.Length > 0 && item.StatusText.Contains(alt, StringComparison.Ordinal));
            Check.True(matched, responseMode + " сообщение <" + item.StatusText + "> ожидалось <" + expectedPart + ">");
            Check.True(flag.Disposed, responseMode + " сессия освобождена");
            AssertNoPartFiles(dir, responseMode);
            Check.Equal(0, Directory.GetFiles(dir).Length, responseMode + " без итоговых файлов");
            Check.Equal(before + 1, server.Requests.Count, responseMode + " один запрос");
            AssertSafe(item, server.SecretPath.TrimStart('/'), "127.0.0.1", "localhost", server.Url);
        }
    }

    private static async Task TorrentAllFormats()
    {
        var cases = new (string Extension, byte[] Data, string SavedExtension)[]
        {
            (".mp4", Fixtures.Mp4(4096), ".mp4"),
            (".m4v", Fixtures.Mp4(4096, 0x12), ".m4v"),
            (".mov", Fixtures.Mp4(4096, 0x13), ".mov"),
            (".mkv", Fixtures.Mkv(4096), ".mkv"),
            (".webm", Fixtures.Mkv(4096, 0x14), ".webm"),
            (".avi", Fixtures.Avi(4096), ".avi"),
            (".ts", Fixtures.Ts(), ".ts"),
            (".m2ts", Fixtures.M2ts(), ".m2ts"),
            (".mpg", Fixtures.MpegPs(4096), ".mpg"),
            (".mpeg", Fixtures.MpegVideo(4096), ".mpeg"),
        };
        int index = 0;
        foreach ((string extension, byte[] data, string savedExtension) in cases)
        {
            string dir = NewDir("torrent-format-" + index++);
            var session = new SealedDisposable();
            var backend = new TestBackend
            {
                LoopbackHandlerFactory = () => new FakeHandler((_, _) =>
                    Task.FromResult(BytesResponse(data, "application/octet-stream"))),
                OpenTorrentHandler = (_, _, _, _, _, _) =>
                    Task.FromResult(new TorrentDownload("http://127.0.0.1:9/stream", data.Length, extension, session)),
            };
            DownloadItem item = await RunTorrent(SeriesFilm, 1, 1, Choice(), backend, dir).ConfigureAwait(true);
            Check.Equal(DownloadState.Completed, item.State, extension + " завершён: " + item.StatusText);
            Check.True(item.FilePath.EndsWith(savedExtension, StringComparison.Ordinal),
                extension + " сохранён с исходным расширением: " + item.FilePath);
            Check.BytesEqual(data, File.ReadAllBytes(item.FilePath), extension + " байты совпадают");
            Check.True(session.Disposed, extension + " сессия освобождена");
            Check.Equal(1, Directory.GetFiles(dir).Length, extension + " один итоговый файл");
            Check.Equal(0, Directory.GetFiles(dir, "*.part").Length, extension + " нет .part");
            AssertSafe(item, "127.0.0.1");
        }
        Check.True(DownloadSources.TryNormalizeTorrentExtension(".TS", out string normalizedTs), "верхний регистр TS");
        Check.Equal(".ts", normalizedTs, "TS нормализуется в .ts");
        Check.True(DownloadSources.TryNormalizeTorrentExtension(".M2TS", out string normalizedM2ts), "верхний регистр M2TS");
        Check.Equal(".m2ts", normalizedM2ts, "M2TS нормализуется в .m2ts");
    }

    private static async Task TorrentPartialHeaders()
    {
        var cases = new (string Extension, byte[] Data, int Chunk)[]
        {
            (".mp4", Fixtures.Mp4(5000), 5),
            (".mkv", Fixtures.Mkv(5000), 7),
            (".ts", Fixtures.Ts(), 13),
            (".m2ts", Fixtures.M2ts(), 17),
            (".mpg", Fixtures.MpegPs(5000), 2),
            (".mpeg", Fixtures.MpegVideo(5000), 3),
        };
        int index = 0;
        foreach ((string extension, byte[] data, int chunk) in cases)
        {
            string dir = NewDir("torrent-partial-" + index++);
            var session = new SealedDisposable();
            var backend = new TestBackend
            {
                LoopbackHandlerFactory = () => new FakeHandler((_, _) => Task.FromResult(
                    StreamResponse(_ => Task.FromResult<Stream>(new ChunkedStream(data, chunk)), data.Length,
                        "application/octet-stream"))),
                OpenTorrentHandler = (_, _, _, _, _, _) =>
                    Task.FromResult(new TorrentDownload("http://127.0.0.1:9/stream", data.Length, extension, session)),
            };
            DownloadItem item = await RunTorrent(SeriesFilm, 1, 1, Choice(), backend, dir).ConfigureAwait(true);
            Check.Equal(DownloadState.Completed, item.State, extension + " с частичным чтением завершён: " + item.StatusText);
            Check.True(item.FilePath.EndsWith(extension, StringComparison.Ordinal), extension + " расширение сохранено");
            Check.BytesEqual(data, File.ReadAllBytes(item.FilePath), extension + " байты при частичном чтении");
            Check.True(session.Disposed, extension + " сессия освобождена");
            Check.Equal(1, Directory.GetFiles(dir).Length, extension + " один файл");
            Check.Equal(0, Directory.GetFiles(dir, "*.part").Length, extension + " нет .part");
        }
    }

    private static async Task TorrentInvalidAndTruncatedFormats()
    {
        byte[] ts = Fixtures.Ts();
        byte[] m2ts = Fixtures.M2ts();
        byte[] zeros = new byte[188 * 4];
        byte[] html = Encoding.UTF8.GetBytes("<html>not a video</html>");
        byte[] badTsSync = (byte[])ts.Clone();
        badTsSync[188] = 0x00;
        byte[] badM2tsSync = (byte[])m2ts.Clone();
        badM2tsSync[192 + 4] = 0x00;

        Check.True(DownloadSources.HasVideoSignature(".ts", ts, ts.Length), "ts сигнатура принята");
        Check.True(DownloadSources.HasVideoSignature(".m2ts", m2ts, m2ts.Length), "m2ts сигнатура принята");
        Check.True(!DownloadSources.HasVideoSignature(".ts", zeros, zeros.Length), "ts нули отклонены");
        Check.True(!DownloadSources.HasVideoSignature(".ts", badTsSync, badTsSync.Length), "ts без синхронизации во втором пакете отклонён");
        Check.True(!DownloadSources.HasVideoSignature(".ts", Fixtures.Ts(1), Fixtures.Ts(1).Length), "один ts-пакет отклонён");
        Check.True(!DownloadSources.HasVideoSignature(".m2ts", m2ts, m2ts.Length - 1), "m2ts не кратен 192 отклонён");
        Check.True(!DownloadSources.HasVideoSignature(".m2ts", badM2tsSync, badM2tsSync.Length), "m2ts без синхронизации во втором пакете отклонён");
        Check.True(!DownloadSources.HasVideoSignature(".m2ts", Fixtures.M2ts(1), Fixtures.M2ts(1).Length), "один m2ts-пакет отклонён");
        Check.True(!DownloadSources.HasVideoSignature(".m2ts", ts, ts.Length), "ts-пакеты под видом m2ts отклонены");
        Check.True(!DownloadSources.HasVideoSignature(".ts", m2ts, m2ts.Length), "m2ts-пакеты под видом ts отклонены");
        byte[] mpegPs = Fixtures.MpegPs(64);
        byte[] mpegVideo = Fixtures.MpegVideo(64);
        Check.True(DownloadSources.HasVideoSignature(".mpg", mpegPs, mpegPs.Length), "MPEG PS сигнатура принята");
        Check.True(DownloadSources.HasVideoSignature(".mpeg", mpegVideo, mpegVideo.Length), "MPEG video сигнатура принята");
        Check.True(!DownloadSources.HasVideoSignature(".mpg", html, html.Length), "HTML под видом MPG отклонён");
        Check.True(!DownloadSources.HasVideoSignature(".mpg", new byte[] { 0, 0, 1, 0xBA, 0, 0, 0, 0 }, 8), "короткий MPG отклонён");
        Check.True(!DownloadSources.HasVideoSignature(".mpg", new byte[] { 0, 0, 1, 0xBB, 0, 0, 0, 0, 0, 0, 0, 0 }, 12),
            "чужой start code MPEG отклонён");
        Check.True(!DownloadSources.HasVideoSignature(".mp4", zeros, zeros.Length), "MP4 не принимает случайные байты");
        Check.True(!DownloadSources.HasVideoSignature(".mkv", html, html.Length), "MKV не принимает случайные байты");

        byte[] mpegPsLong = Fixtures.MpegPs(5000);
        byte[] truncatedTs = Fixtures.Slice(ts, 500);
        byte[] truncatedM2ts = Fixtures.Slice(m2ts, 400);
        byte[] truncatedMpeg = Fixtures.Slice(mpegPsLong, 64);
        var cases = new (string Name, string Extension, long Length, Func<HttpResponseMessage> Respond, string ExpectedPart)[]
        {
            ("ts-random", ".ts", zeros.Length,
                () => BytesResponse(zeros, "application/octet-stream"), "повреждён"),
            ("ts-bad-sync", ".ts", badTsSync.Length,
                () => BytesResponse(badTsSync, "application/octet-stream"), "повреждён"),
            ("ts-one-packet", ".ts", Fixtures.Ts(1).Length,
                () => BytesResponse(Fixtures.Ts(1), "application/octet-stream"), "повреждён"),
            ("m2ts-ts-data", ".m2ts", ts.Length,
                () => BytesResponse(ts, "application/octet-stream"), "повреждён"),
            ("m2ts-bad-sync", ".m2ts", badM2tsSync.Length,
                () => BytesResponse(badM2tsSync, "application/octet-stream"), "повреждён"),
            ("mpg-html", ".mpg", html.Length,
                () => BytesResponse(html, "application/octet-stream"), "повреждён"),
            ("mpeg-short", ".mpeg", 8,
                () => BytesResponse(new byte[] { 0, 0, 1, 0xBA, 0, 0, 0, 0 }, "application/octet-stream"), "повреждён"),
            ("ts-truncated-stream", ".ts", ts.Length,
                () => StreamResponse(_ => Task.FromResult<Stream>(new MemoryStream(truncatedTs)), ts.Length,
                    "application/octet-stream"), "неполный"),
            ("m2ts-truncated-stream", ".m2ts", m2ts.Length,
                () => StreamResponse(_ => Task.FromResult<Stream>(new MemoryStream(truncatedM2ts)), m2ts.Length,
                    "application/octet-stream"), "неполный"),
            ("mpg-truncated-stream", ".mpg", mpegPsLong.Length,
                () => StreamResponse(_ => Task.FromResult<Stream>(new MemoryStream(truncatedMpeg)), mpegPsLong.Length,
                    "application/octet-stream"), "неполный"),
        };
        int index = 0;
        foreach ((string name, string extension, long length, Func<HttpResponseMessage> respond, string expectedPart) in cases)
        {
            string dir = NewDir("torrent-bad-" + index++);
            var session = new SealedDisposable();
            var backend = new TestBackend
            {
                LoopbackHandlerFactory = () => new FakeHandler((_, _) => Task.FromResult(respond())),
                OpenTorrentHandler = (_, _, _, _, _, _) =>
                    Task.FromResult(new TorrentDownload("http://127.0.0.1:9/stream", length, extension, session)),
            };
            DownloadItem item = await RunTorrent(SeriesFilm, 1, 1, Choice(), backend, dir).ConfigureAwait(true);
            Check.Equal(DownloadState.Failed, item.State, name + " отклонён");
            Check.Contains(expectedPart, item.StatusText, name + " сообщение");
            Check.True(session.Disposed, name + " сессия освобождена");
            Check.Equal(0, Directory.GetFiles(dir).Length, name + " без файлов");
            Check.Equal(0, Directory.GetDirectories(dir).Length, name + " без папок");
            AssertSafe(item, "127.0.0.1", "localhost");
        }
    }

    private static async Task RejectLowDisk(string dir)
    {
        bool opened = false;
        int requests = 0;
        using var handler = new FakeHandler((_, _) =>
        {
            requests++;
            var content = new FakeStreamContent(_ =>
            {
                opened = true;
                return Task.FromResult<Stream>(new MemoryStream());
            }, 1L << 30, "video/mp4");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        DownloadSpace.FreeOverride = _ => 1024;
        try
        {
            foreach (bool torrent in new[] { false, true })
            {
                try
                {
                    if (torrent)
                        await DownloadTransfer.TorrentAsync("http://127.0.0.1:9/stream", 1L << 30, ".mp4", dir,
                            "Large", handler, (_, _) => { }, default);
                    else
                        await DownloadTransfer.DirectAsync(new Uri("https://media.example.org/fixture.mp4"), dir,
                            "Large", handler, (_, _) => { }, default);
                    throw new Exception("Пропущена нехватка места");
                }
                catch (DownloadException ex) when (ex.Message.Contains("Недостаточно места")) { }
                if (opened || requests != 1 || Directory.EnumerateFiles(dir).Any())
                    throw new Exception("При нехватке места загрузка дошла до чтения файла или оставила временный файл");
            }
        }
        finally { DownloadSpace.FreeOverride = null; }
    }

    private static Task InsufficientSpace()
    {
        DownloadSpace.FreeOverride = _ => 100;
        DownloadSpace.Require(tempRoot, 100);
        foreach (bool remux in new[] { false, true })
        {
            try
            {
                DownloadSpace.Require(tempRoot, remux ? 100 : 101, remux);
                throw new Exception("Пропущена нехватка места");
            }
            catch (InsufficientSpaceException) { }
        }
        return Task.CompletedTask;
    }

    private static async Task TorrentLargeLength()
    {
        DownloadSpace.FreeOverride = _ => long.MaxValue;
        string dir = NewDir("torrent-large");
        long largeLength = DownloadTransfer.MaxDownloadBytes + 4096;
        byte[] prefix = Fixtures.Mp4(1024, 0x5A);
        var session = new SealedDisposable();
        var backend = new TestBackend
        {
            LoopbackHandlerFactory = () => new FakeHandler((_, _) =>
            {
                var content = new FakeStreamContent(_ => Task.FromResult<Stream>(new GatedStream(prefix)), largeLength,
                    "application/octet-stream");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }),
            OpenTorrentHandler = (_, _, _, _, _, _) =>
                Task.FromResult(new TorrentDownload("http://127.0.0.1:9/stream", largeLength, ".mp4", session)),
        };
        var manager = new DownloadManager(owner, backend, dir);
        manager.StartTorrent(SeriesFilm, 1, 1, Choice());
        await WaitUntilAsync(() => manager.Items.Count == 1 && manager.Items[0].State == DownloadState.Downloading &&
            manager.Items[0].TotalBytes == largeLength, "большой размер раздачи принят").ConfigureAwait(true);
        DownloadItem item = manager.Items[0];
        Check.True(item.IsActive, "большая загрузка активна");
        Check.True(!item.StatusText.Contains("некорректен", StringComparison.Ordinal), "нет ошибки ограничения размера");
        manager.Cancel(item);
        await manager.WaitForIdleAsync().ConfigureAwait(true);
        Check.Equal(DownloadState.Canceled, item.State, "большая загрузка отменена");
        Check.True(session.Disposed, "сессия большой загрузки освобождена");
        Check.Equal(0, Directory.GetFiles(dir).Length, "после отмены большой загрузки нет файлов");
    }

    private static async Task TorrentChooserCancel()
    {
        string dir = NewDir("torrent-choose-cancel");
        var backend = new TestBackend
        {
            ChooseHandler = (_, _, _, _, _) => Task.FromResult<int?>(null),
            OpenTorrentHandler = async (_, _, _, _, choose, ct) =>
            {
                int? selected = await choose(new[] { new VideoFileChoice(1, "a.mp4", 100), new VideoFileChoice(2, "b.mp4", 200) }, ct).ConfigureAwait(false);
                if (selected is null) throw new OperationCanceledException("Выбор видео отменён");
                return new TorrentDownload("http://127.0.0.1:9/secret", 100, ".mp4");
            },
        };
        DownloadItem item = await RunTorrent(SeriesFilm, 1, 4, Choice(), backend, dir).ConfigureAwait(true);
        Check.Equal(DownloadState.Canceled, item.State, "отмена выбора — отменено");
        Check.Equal("Отменено", item.StatusText, "статус отмены");
        Check.True(!item.IsActive && !item.CanReveal, "флаги отмены");
        Check.Equal(0, Directory.GetFiles(dir).Length, "нет файлов");
        Check.Equal(1, backend.ChooseCalls.Count, "диалог вызывался");
        Check.Equal(1, backend.OpenCalls.Count, "OpenAsync вызван");
        Check.Equal(4, backend.OpenCalls[0].Episode, "серия 4 захвачена");
        Check.Equal("Сезон 1 · серия 4", backend.ChooseCalls[0].EpisodeLabel, "подпись серии в диалоге");

        // Отмена во время ожидания выбора.
        string dir2 = NewDir("torrent-choose-wait");
        var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend2 = new TestBackend
        {
            ChooseHandler = async (_, _, _, _, ct) =>
            {
                waiting.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return (int?)1;
            },
            OpenTorrentHandler = async (_, _, _, _, choose, ct) =>
            {
                int? selected = await choose(new[] { new VideoFileChoice(1, "a.mp4", 100) }, ct).ConfigureAwait(false);
                if (selected is null) throw new OperationCanceledException("Выбор видео отменён");
                return new TorrentDownload("http://127.0.0.1:9/secret", 100, ".mp4");
            },
        };
        var manager = new DownloadManager(owner, backend2, dir2);
        manager.StartTorrent(SeriesFilm, 1, 5, Choice());
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        DownloadItem pending = manager.Items[0];
        Check.Equal("Выбор видео в раздаче…", pending.StatusText, "ожидание выбора");
        manager.Cancel(pending);
        await manager.WaitForIdleAsync().ConfigureAwait(true);
        Check.Equal(DownloadState.Canceled, pending.State, "ожидание отменено");
        Check.Equal(0, Directory.GetFiles(dir2).Length, "нет файлов после отмены ожидания");
    }

    private static async Task HlsSuccessAndFailures()
    {
        string dir = NewDir("hls-ok");
        byte[] expected = Fixtures.Mp4(80_000, 0x66);
        var backend = new TestBackend();
        string? recordedTemp = null;
        Uri? recordedUri = null;
        bool tempWasNew = false;
        backend.SaveSegmentedHandler = async (uri, tempPath, bytes, ct) =>
        {
            recordedUri = uri;
            recordedTemp = tempPath;
            tempWasNew = !File.Exists(tempPath);
            Check.True(tempPath.StartsWith(dir, StringComparison.OrdinalIgnoreCase), "part в папке загрузок");
            Check.True(tempPath.EndsWith(".part", StringComparison.Ordinal), "part оканчивается на .part");
            Check.True(!tempPath.EndsWith(".ts", StringComparison.OrdinalIgnoreCase), "part не .ts");
            bytes.Report(1024);
            await Task.Yield();
            bytes.Report(expected.Length);
            await File.WriteAllBytesAsync(tempPath, expected, ct).ConfigureAwait(false);
        };
        string url = "https://cdn.example.com/hls/master.m3u8?token=secretHls";
        var manager = new DownloadManager(owner, backend, dir);
        manager.StartOnline(MovieFilm, 0, 0, new StreamOption("1080p", url, 1080, "AniLiberty"));
        await manager.WaitForIdleAsync().ConfigureAwait(true);
        DownloadItem item = manager.Items[0];
        Check.Equal(DownloadState.Completed, item.State, "HLS завершён");
        Check.True(tempWasNew, "tempPath не существовал до вызова");
        Check.True(recordedTemp is not null && !File.Exists(recordedTemp), "временный файл переименован");
        Check.Equal(new Uri(url), recordedUri, "HLS получил исходный Uri");
        Check.True(item.FilePath.EndsWith(".mp4", StringComparison.Ordinal), "итоговый файл .mp4");
        Check.Contains("1080p", Path.GetFileName(item.FilePath), "качество в имени HLS");
        Check.BytesEqual(expected, File.ReadAllBytes(item.FilePath), "байты HLS совпадают");
        Check.Equal(1, Directory.GetFiles(dir).Length, "один итоговый файл HLS");
        AssertNoPartFiles(dir, "после HLS");
        Check.Equal(0, backend.PublicHandlerCalls, "HLS не использует публичный HTTP");
        Check.Equal(1, backend.SegmentedCalls.Count, "SegmentedVideo вызван один раз");
        AssertSafe(item, "secretHls", "cdn.example.com", "token");

        // Мусор вместо MP4.
        string dir2 = NewDir("hls-garbage");
        var backend2 = new TestBackend
        {
            SaveSegmentedHandler = async (_, tempPath, _, ct) =>
            {
                await File.WriteAllBytesAsync(tempPath, Encoding.UTF8.GetBytes("<html>not mp4 at all</html>"), ct).ConfigureAwait(false);
            },
        };
        DownloadItem bad = await RunOnline(MovieFilm, 0, 0, new StreamOption("1080p", url, 1080, "AniLiberty"), backend2, dir2).ConfigureAwait(true);
        Check.Equal(DownloadState.Failed, bad.State, "мусор HLS отклонён");
        Check.Contains("повреждён или не является MP4", bad.StatusText, "сообщение о повреждении HLS");
        Check.Equal(0, Directory.GetFiles(dir2).Length, "частичный HLS удалён");
        AssertSafe(bad, "secretHls", "cdn.example.com");

        // Исключение с URL в тексте не должно утечь.
        string dir3 = NewDir("hls-throw");
        var backend3 = new TestBackend
        {
            SaveSegmentedHandler = async (_, tempPath, _, _) =>
            {
                await File.WriteAllBytesAsync(tempPath, Fixtures.Slice(expected, 512)).ConfigureAwait(false);
                throw new IOException("https://secret.example/segment.ts?token=abc");
            },
        };
        DownloadItem thrown = await RunOnline(MovieFilm, 0, 0, new StreamOption("1080p", url, 1080, "AniLiberty"), backend3, dir3).ConfigureAwait(true);
        Check.Equal(DownloadState.Failed, thrown.State, "ошибка HLS");
        Check.Contains("Не удалось загрузить HLS-видео", thrown.StatusText, "безопасное сообщение HLS");
        AssertSafe(thrown, "secret", "segment.ts", "secret.example");
        Check.Equal(0, Directory.GetFiles(dir3).Length, "частичный HLS после ошибки удалён");

        // Отмена во время HLS.
        string dir4 = NewDir("hls-cancel");
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? partialPath = null;
        var backend4 = new TestBackend
        {
            SaveSegmentedHandler = async (_, tempPath, bytes, ct) =>
            {
                partialPath = tempPath;
                bytes.Report(500);
                await File.WriteAllBytesAsync(tempPath, Fixtures.Slice(expected, 700), ct).ConfigureAwait(false);
                started.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            },
        };
        var manager4 = new DownloadManager(owner, backend4, dir4);
        manager4.StartOnline(MovieFilm, 0, 0, new StreamOption("1080p", url, 1080, "AniLiberty"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Check.True(partialPath is not null && File.Exists(partialPath), "частичный HLS создан");
        Check.Contains("Загрузка…", manager4.Items[0].StatusText, "идёт загрузка HLS");
        manager4.Cancel(manager4.Items[0]);
        await manager4.WaitForIdleAsync().ConfigureAwait(true);
        Check.Equal(DownloadState.Canceled, manager4.Items[0].State, "HLS отменён");
        Check.Equal(0, Directory.GetFiles(dir4).Length, "частичный HLS удалён после отмены");
    }

    private static async Task HlsHeightForwarding()
    {
        string dir = NewDir("hls-height");
        byte[] expected = Fixtures.Mp4(20_000, 0x33);
        var backend = new HeightBackend
        {
            SaveHandler = async (_, tempPath, bytes, height, ct) =>
            {
                Check.Equal(720, height, "высота пришла в обработчик backend");
                await File.WriteAllBytesAsync(tempPath, expected, ct).ConfigureAwait(false);
                bytes.Report(expected.Length);
            },
        };
        string url = "https://cdn.example.com/hls/master.m3u8?token=secretHeight";
        var manager = new DownloadManager(owner, backend, dir);
        manager.StartOnline(MovieFilm, 0, 0, new StreamOption("1080p label", url, 720, "Тест"));
        await manager.WaitForIdleAsync().ConfigureAwait(true);
        DownloadItem item = manager.Items[0];
        Check.Equal(DownloadState.Completed, item.State, "HLS с выбранной высотой завершён");
        Check.Equal(1, backend.SegmentedCalls, "backend получил один HLS-вызов");
        Check.Equal(720, backend.LastHeight, "StreamOption.Height передан в backend");
        Check.Equal(new Uri(url), backend.LastSource, "URL передан в backend");
        Check.BytesEqual(expected, File.ReadAllBytes(item.FilePath), "байты HLS совпадают");
        AssertNoPartFiles(dir, "после HLS с высотой");
        AssertSafe(item, "secretHeight", "cdn.example.com", "token");
    }

    private sealed class HeightBackend : DownloadBackend
    {
        internal Func<Uri, string, IProgress<long>, int, CancellationToken, Task>? SaveHandler { get; set; }
        internal int SegmentedCalls { get; private set; }
        internal int LastHeight { get; private set; }
        internal Uri? LastSource { get; private set; }
        internal override bool AutoShowWindow => false;

        internal override Task<TorrentDownload> OpenTorrentAsync(Film film, int season, int episode, TorrentChoice choice,
            Func<IReadOnlyList<VideoFileChoice>, CancellationToken, Task<int?>> chooseVideo, CancellationToken ct)
            => throw new DownloadException("Недоступно в тесте");

        internal override Task<int?> ChooseTorrentVideoAsync(Window owner, string title, string episodeLabel,
            IReadOnlyList<VideoFileChoice> files, CancellationToken ct)
            => Task.FromResult<int?>(null);

        internal override async Task SaveSegmentedAsync(Uri source, string tempPath, IProgress<long> bytes,
            CancellationToken ct, int preferredHeight, Action? finalizing)
        {
            SegmentedCalls++;
            LastHeight = preferredHeight;
            LastSource = source;
            if (SaveHandler is null) throw new DownloadException("Сохранение HLS-видео недоступно");
            await SaveHandler(source, tempPath, bytes, preferredHeight, ct);
            finalizing?.Invoke();
        }
    }

    private static async Task HlsProgress()
    {
        string dir = NewDir("hls-progress");
        byte[] expected = Fixtures.Mp4(5000, 0x19);
        var reported = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new TestBackend
        {
            SaveSegmentedHandler = async (_, tempPath, bytes, ct) =>
            {
                bytes.Report(2048);
                reported.TrySetResult(true);
                await release.Task.WaitAsync(ct).ConfigureAwait(false);
                await File.WriteAllBytesAsync(tempPath, expected, ct).ConfigureAwait(false);
            },
        };
        var manager = new DownloadManager(owner, backend, dir);
        manager.StartOnline(MovieFilm, 0, 0, new StreamOption("1080p", "https://cdn.example.com/hls/a.m3u8", 1080, "Тест"));
        await reported.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        DownloadItem item = manager.Items[0];
        Check.True(item.IsActive, "задача активна");
        Check.True(item.IsIndeterminate, "неизвестный размер — индикатор бегущий");
        Check.Contains("Загрузка…", item.StatusText, "статус загрузки HLS");
        Check.Contains("2 КБ", item.StatusText, "байты прогресса HLS");
        Check.Equal(0d, item.ProgressPercent, "процент неизвестен");
        release.SetResult(true);
        await manager.WaitForIdleAsync().ConfigureAwait(true);
        Check.Equal(DownloadState.Completed, item.State, "HLS завершён после ожидания");
        Check.True(!item.IsIndeterminate && item.ProgressPercent == 100d, "итоговый прогресс 100");
        Check.BytesEqual(expected, File.ReadAllBytes(item.FilePath), "байты совпадают");
    }

    private static async Task Collisions()
    {
        string dir = NewDir("collisions");
        byte[] original = Encoding.UTF8.GetBytes("СТАРОЕ СОДЕРЖИМОЕ");
        string baseName = DownloadFiles.BuildBaseName(MovieFilm, 0, 0, "720p", "");
        string existing1 = Path.Combine(dir, baseName + ".mp4");
        File.WriteAllBytes(existing1, original);
        byte[] first = Fixtures.Mp4(5000, 0x10);
        byte[] second = Fixtures.Mp4(5000, 0x20);
        int fill = 0;
        var backend = new TestBackend
        {
            PublicHandlerFactory = () => new FakeHandler((_, _) => Task.FromResult(BytesResponse(fill++ == 0 ? first : second))),
        };
        var manager = new DownloadManager(owner, backend, dir);
        var option = new StreamOption("720p", Mp4Url, 720, "");
        manager.StartOnline(MovieFilm, 0, 0, option);
        await manager.WaitForIdleAsync().ConfigureAwait(true);
        DownloadItem item1 = manager.Items[0];
        Check.Equal(DownloadState.Completed, item1.State, "первая загрузка завершена");
        Check.Equal(baseName + " (2).mp4", Path.GetFileName(item1.FilePath), "имя (2) при занятом имени");
        Check.BytesEqual(original, File.ReadAllBytes(existing1), "существующий файл не изменён");
        Check.BytesEqual(first, File.ReadAllBytes(item1.FilePath), "новый файл целый");

        // Повторная загрузка после завершения разрешена и даёт (3).
        manager.StartOnline(MovieFilm, 0, 0, option);
        await manager.WaitForIdleAsync().ConfigureAwait(true);
        Check.Equal(2, manager.Items.Count, "повторная загрузка добавлена");
        DownloadItem item2 = manager.Items[1];
        Check.Equal(DownloadState.Completed, item2.State, "вторая загрузка завершена");
        Check.Equal(baseName + " (3).mp4", Path.GetFileName(item2.FilePath), "имя (3)");
        Check.BytesEqual(second, File.ReadAllBytes(item2.FilePath), "второй файл целый");
        Check.BytesEqual(original, File.ReadAllBytes(existing1), "существующий файл всё ещё не изменён");

        // Две одновременные задачи с разными URL не перезаписывают друг друга.
        string dir2 = NewDir("collisions-concurrent");
        string occupied1 = Path.Combine(dir2, baseName + ".mp4");
        string occupied2 = Path.Combine(dir2, baseName + " (2).mp4");
        File.WriteAllBytes(occupied1, original);
        File.WriteAllBytes(occupied2, original);
        byte[] dataA = Fixtures.Mp4(4000, 0x11);
        byte[] dataB = Fixtures.Mp4(4000, 0x22);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int handlers = 0;
        var backend2 = new TestBackend
        {
            PublicHandlerFactory = () =>
            {
                Interlocked.Increment(ref handlers);
                return new FakeHandler(async (request, ct) =>
                {
                    await gate.Task.WaitAsync(ct).ConfigureAwait(false);
                    byte[] body = request.RequestUri!.AbsolutePath.EndsWith("/a.mp4", StringComparison.Ordinal) ? dataA : dataB;
                    return BytesResponse(body);
                });
            },
        };
        var manager2 = new DownloadManager(owner, backend2, dir2);
        manager2.StartOnline(MovieFilm, 0, 0, option with { Url = "https://cdn.example.com/a.mp4" });
        manager2.StartOnline(MovieFilm, 0, 0, option with { Url = "https://cdn.example.com/b.mp4" });
        await WaitUntilAsync(() => Volatile.Read(ref handlers) == 2, "оба обработчика созданы");
        gate.SetResult(true);
        await manager2.WaitForIdleAsync().ConfigureAwait(true);
        Check.Equal(2, manager2.Items.Count, "две одновременные загрузки");
        foreach (DownloadItem item in manager2.Items)
            Check.Equal(DownloadState.Completed, item.State, "одновременная загрузка завершена");
        var names = manager2.Items.Select(i => Path.GetFileName(i.FilePath)).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Check.Equal(baseName + " (3).mp4", names[0], "первое свободное имя (3)");
        Check.Equal(baseName + " (4).mp4", names[1], "второе свободное имя (4)");
        Check.BytesEqual(original, File.ReadAllBytes(occupied1), "занятый файл 1 не изменён");
        Check.BytesEqual(original, File.ReadAllBytes(occupied2), "занятый файл 2 не изменён");
        Check.Equal(4, Directory.GetFiles(dir2).Length, "четыре файла без перезаписи");
        AssertNoPartFiles(dir2, "после одновременных загрузок");
        var actualBodies = manager2.Items.Select(i => File.ReadAllBytes(i.FilePath)).ToArray();
        Check.True(actualBodies.Any(b => b.Length == dataA.Length && b[24] == dataA[24] && b[^1] == dataA[^1]), "данные A сохранены");
        Check.True(actualBodies.Any(b => b.Length == dataB.Length && b[24] == dataB[24] && b[^1] == dataB[^1]), "данные B сохранены");
    }

    private static async Task Duplicates()
    {
        string dir = NewDir("duplicates");
        byte[] mp4 = Fixtures.Mp4(1000, 0x44);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRequest = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int handlers = 0;
        int torrentOpens = 0;
        var backend = new TestBackend
        {
            PublicHandlerFactory = () =>
            {
                Interlocked.Increment(ref handlers);
                return new FakeHandler(async (_, ct) =>
                {
                    firstRequest.TrySetResult(true);
                    await gate.Task.WaitAsync(ct).ConfigureAwait(false);
                    return BytesResponse(mp4);
                });
            },
            OpenTorrentHandler = async (_, _, _, _, _, ct) =>
            {
                int call = Interlocked.Increment(ref torrentOpens);
                if (call == 1)
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                throw new DownloadException("Не удалось открыть раздачу");
            },
        };
        var manager = new DownloadManager(owner, backend, dir);
        var option = new StreamOption("720p", "https://cdn.example.com/media/ep.mp4", 720, "AniLiberty");
        manager.StartOnline(SeriesFilm, 1, 2, option);
        await firstRequest.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        manager.StartOnline(SeriesFilm, 1, 2, option with { Label = "720p" });
        Check.Equal(1, manager.Items.Count, "дубликат активной задачи игнорируется");
        Check.Equal(1, Volatile.Read(ref handlers), "обработчик не создавался повторно");

        manager.StartOnline(SeriesFilm, 1, 3, option);
        manager.StartOnline(SeriesFilm, 1, 2, option with { Url = "https://cdn.example.com/media/ep2.mp4" });
        manager.StartTorrent(SeriesFilm, 1, 2, new TorrentChoice(TorrentIdA, "1080p · Дубль", "Студия", 1080, 5));
        manager.StartTorrent(SeriesFilm, 1, 2, new TorrentChoice(TorrentIdA, "1080p · Дубль", "Студия", 1080, 5));
        await WaitUntilAsync(() => Volatile.Read(ref handlers) == 3, "три онлайн-обработчика");
        Check.Equal(4, manager.Items.Count, "дубликат торрента игнорируется");
        Check.Equal(1, backend.OpenCalls.Count, "OpenAsync торрента вызван один раз");
        // Торрент упадёт (нет OpenTorrentHandler) — это не мешает онлайн-задачам.

        manager.Cancel(manager.Items[3]);
        await WaitUntilAsync(() => !manager.Items[3].IsActive, "отменённый торрент завершился");
        Check.Equal(DownloadState.Canceled, manager.Items[3].State, "отменённый торрент не активен");
        manager.StartTorrent(SeriesFilm, 1, 2, new TorrentChoice(TorrentIdA, "1080p · Дубль", "Студия", 1080, 5));
        await WaitUntilAsync(() => manager.Items.Count == 5 && !manager.Items[4].IsActive, "повторный торрент завершился");
        Check.Equal(5, manager.Items.Count, "после отмены повторный торрент разрешён");
        Check.Equal(2, backend.OpenCalls.Count, "OpenAsync после отмены вызван снова");
        Check.Equal(2, backend.OpenCalls[0].Episode, "серия торрента захвачена");
        Check.Equal(DownloadState.Canceled, manager.Items[3].State, "повтор не изменил отменённую строку");
        Check.Equal(DownloadState.Failed, manager.Items[4].State, "повторный торрент без движка не удался");

        gate.SetResult(true);
        await manager.WaitForIdleAsync().ConfigureAwait(true);
        Check.Equal(DownloadState.Completed, manager.Items[0].State, "онлайн 1 завершён");
        Check.Equal(DownloadState.Completed, manager.Items[1].State, "онлайн 2 завершён");
        Check.Equal(DownloadState.Completed, manager.Items[2].State, "онлайн 3 завершён");
        Check.Contains("серия 2", manager.Items[0].Subtitle, "эпизод 2 в подписи");
        Check.Contains("серия 3", manager.Items[1].Subtitle, "эпизод 3 в подписи");
        Check.Contains("S01E02", Path.GetFileName(manager.Items[0].FilePath), "S01E02 в имени");
        Check.Contains("S01E03", Path.GetFileName(manager.Items[1].FilePath), "S01E03 в имени");
        Check.Contains("S01E02", Path.GetFileName(manager.Items[2].FilePath), "S01E02 в имени второго источника");
        Check.True(!string.Equals(Path.GetFileName(manager.Items[0].FilePath), Path.GetFileName(manager.Items[2].FilePath), StringComparison.OrdinalIgnoreCase),
            "два источника одного эпизода не перезаписывают друг друга");
        Check.Equal(3, Directory.GetFiles(dir, "*.mp4").Length, "три mp4");
        Check.Equal(0, Directory.GetFiles(dir, "*.mkv").Length, "mkv от отменённого торрента не появился");
        AssertNoPartFiles(dir, "после дубликатов");

        // Повтор после завершения разрешён.
        manager.StartOnline(SeriesFilm, 1, 2, option);
        await manager.WaitForIdleAsync().ConfigureAwait(true);
        Check.Equal(6, manager.Items.Count, "повтор после завершения добавлен");
        Check.Equal(DownloadState.Completed, manager.Items[5].State, "повтор завершён");
    }

    private static async Task CancelAndStop()
    {
        byte[] big = Fixtures.Mp4(200_000, 0x77);
        string dir = NewDir("cancel-online");
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeHandler? handler = null;
        var backend = new TestBackend
        {
            PublicHandlerFactory = () =>
            {
                handler = new FakeHandler((_, _) =>
                {
                    started.TrySetResult(true);
                    var content = new FakeStreamContent(_ => Task.FromResult<Stream>(new GatedStream(Fixtures.Slice(big, 2000))), big.Length, "video/mp4");
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
                });
                return handler;
            },
        };
        var manager = new DownloadManager(owner, backend, dir);
        manager.StartOnline(MovieFilm, 0, 0, new StreamOption("720p", Mp4Url, 720, "Тест"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        DownloadItem item = manager.Items[0];
        await WaitUntilAsync(() => item.State == DownloadState.Downloading && item.BytesReceived == 2000, "получен первый кусок");
        Check.True(item.IsActive, "задача активна до отмены");
        Check.Contains("Загрузка… ", item.StatusText, "статус во время загрузки");
        Check.True(item.ProgressPercent > 0 && item.ProgressPercent < 100, "прогресс между 0 и 100");
        AssertSafe(item, "cdn.example.com", "token");
        Check.Equal(1, Directory.GetFiles(dir, "*.part").Length, "частичный файл существует");
        Check.Equal(0, Directory.GetFiles(dir, "*.mp4").Length, "итогового файла ещё нет");

        manager.Cancel(item);
        await manager.WaitForIdleAsync().ConfigureAwait(true);
        Check.Equal(DownloadState.Canceled, item.State, "отменено");
        Check.Equal("Отменено", item.StatusText, "статус отмены");
        Check.True(!item.IsActive && !item.CanReveal, "флаги после отмены");
        Check.Equal(0, Directory.GetFiles(dir).Length, "частичный файл удалён после отмены");
        Check.True(handler is not null && handler.Disposed == 1, "обработчик освобождён после отмены");

        // StopAsync отменяет и дожидается все три типа задач.
        string dir2 = NewDir("stop-drain");
        var hlsStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var onlineHandler = new FakeHandler((_, _) =>
        {
            var content = new FakeStreamContent(_ => Task.FromResult<Stream>(new GatedStream(Fixtures.Slice(big, 2000))), big.Length, "video/mp4");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        var torrentHandler = new FakeHandler((_, _) =>
        {
            var content = new FakeStreamContent(_ => Task.FromResult<Stream>(new GatedStream(Fixtures.Slice(big, 2000))), big.Length, "video/mp4");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        var torrentSession = new SealedDisposable();
        var backend2 = new TestBackend
        {
            PublicHandlerFactory = () => onlineHandler,
            LoopbackHandlerFactory = () => torrentHandler,
            OpenTorrentHandler = (_, _, _, _, _, _) => Task.FromResult(new TorrentDownload("http://127.0.0.1:9/secret", big.Length, ".mp4", torrentSession)),
            SaveSegmentedHandler = async (_, tempPath, _, ct) =>
            {
                await File.WriteAllBytesAsync(tempPath, Fixtures.Slice(big, 900), ct).ConfigureAwait(false);
                hlsStarted.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            },
        };
        var manager2 = new DownloadManager(owner, backend2, dir2);
        manager2.StartOnline(MovieFilm, 0, 0, new StreamOption("720p", Mp4Url, 720, "Тест"));
        manager2.StartTorrent(SeriesFilm, 1, 1, Choice(TorrentIdB, 720, "Студия"));
        manager2.StartOnline(SeriesFilm, 2, 7, new StreamOption("1080p", "https://cdn.example.com/hls/stop.m3u8", 1080, "Тест"));
        await hlsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        await WaitUntilAsync(() => manager2.Items.Count == 3 && Directory.GetFiles(dir2, "*.part").Length == 3, "все три задачи создали .part");
        Check.True(manager2.Items.All(i => i.IsActive), "все три задачи активны");

        Task stop1 = manager2.StopAsync();
        Task stop2 = manager2.StopAsync();
        Check.True(ReferenceEquals(stop1, stop2), "StopAsync идемпотентен");
        await stop1.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        Check.True(stop1.IsCompletedSuccessfully, "StopAsync завершился успешно");
        Check.True(manager2.Items.All(i => i.State == DownloadState.Canceled), "все задачи отменены");
        Check.Equal(0, Directory.GetFiles(dir2).Length, "все .part удалены при остановке");
        Check.True(torrentSession.Disposed, "торрент-сессия освобождена при остановке");
        Check.Equal(1, onlineHandler.Disposed, "онлайн-обработчик освобождён");
        Check.Equal(1, torrentHandler.Disposed, "торрент-обработчик освобождён");
        Task stopAgain = manager2.StopAsync();
        Check.True(ReferenceEquals(stop1, stopAgain), "повторный StopAsync возвращает ту же задачу");
        await stopAgain.ConfigureAwait(true);

        manager2.StartOnline(MovieFilm, 0, 0, new StreamOption("720p", Mp4Url, 720, "Тест"));
        await Task.Delay(50).ConfigureAwait(true);
        Check.Equal(3, manager2.Items.Count, "после остановки новые задачи не добавляются");
        _ = release;
    }

    private static async Task Timeouts()
    {
        var savedHeader = DownloadTransfer.HeaderTimeout;
        var savedDirect = DownloadTransfer.DirectReadIdleTimeout;
        var savedTorrent = DownloadTransfer.TorrentReadIdleTimeout;
        DownloadTransfer.HeaderTimeout = TimeSpan.FromMilliseconds(300);
        DownloadTransfer.DirectReadIdleTimeout = TimeSpan.FromMilliseconds(250);
        DownloadTransfer.TorrentReadIdleTimeout = TimeSpan.FromMilliseconds(250);
        try
        {
            byte[] big = Fixtures.Mp4(50_000, 0x55);
            string dir = NewDir("timeout-header");
            var backend = new TestBackend
            {
                PublicHandlerFactory = () => new FakeHandler(async (_, ct) =>
                {
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                    return BytesResponse(Fixtures.Mp4(100));
                }),
            };
            Stopwatch watch = Stopwatch.StartNew();
            DownloadItem item = await RunOnline(MovieFilm, 0, 0, new StreamOption("720p", Mp4Url, 720, "Тест"), backend, dir).ConfigureAwait(true);
            Check.Equal(DownloadState.Failed, item.State, "таймаут заголовков");
            Check.Contains("Сервер не отвечает", item.StatusText, "сообщение таймаута заголовков");
            Check.True(watch.Elapsed < TimeSpan.FromSeconds(5), "таймаут ограничен");
            Check.Equal(0, Directory.GetFiles(dir).Length, "частичный файл удалён после таймаута заголовков");

            string dir2 = NewDir("timeout-idle");
            var backend2 = new TestBackend
            {
                PublicHandlerFactory = () => new FakeHandler((_, _) => Task.FromResult(
                    StreamResponse(_ => Task.FromResult<Stream>(new GatedStream(Fixtures.Slice(big, 64))), big.Length))),
            };
            watch.Restart();
            DownloadItem idle = await RunOnline(MovieFilm, 0, 0, new StreamOption("720p", Mp4Url, 720, "Тест"), backend2, dir2).ConfigureAwait(true);
            Check.Equal(DownloadState.Failed, idle.State, "таймаут чтения");
            Check.Contains("остановилась", idle.StatusText, "сообщение таймаута чтения");
            Check.True(watch.Elapsed < TimeSpan.FromSeconds(5), "таймаут чтения ограничен");
            Check.Equal(0, Directory.GetFiles(dir2).Length, "частичный файл удалён после таймаута чтения");

            string dir3 = NewDir("timeout-torrent");
            using var server = new LoopbackHttpServer(async (_, _, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            });
            var flag = new SealedDisposable();
            var backend3 = new TestBackend
            {
                OpenTorrentHandler = (_, _, _, _, _, _) => Task.FromResult(new TorrentDownload(server.Url, big.Length, ".mp4", flag)),
            };
            watch.Restart();
            DownloadItem torrent = await RunTorrent(SeriesFilm, 1, 1, Choice(), backend3, dir3).ConfigureAwait(true);
            Check.Equal(DownloadState.Failed, torrent.State, "таймаут заголовков торрента");
            Check.Contains("Поток раздачи не отвечает", torrent.StatusText, "сообщение таймаута торрента");
            Check.True(watch.Elapsed < TimeSpan.FromSeconds(5), "таймаут торрента ограничен");
            Check.True(flag.Disposed, "сессия освобождена после таймаута");
            Check.Equal(0, Directory.GetFiles(dir3).Length, "частичный файл удалён после таймаута торрента");
        }
        finally
        {
            DownloadTransfer.HeaderTimeout = savedHeader;
            DownloadTransfer.DirectReadIdleTimeout = savedDirect;
            DownloadTransfer.TorrentReadIdleTimeout = savedTorrent;
        }
    }

    private static async Task Filenames()
    {
        Check.Equal("Видео", DownloadFiles.SanitizeSegment(null), "null → Видео");
        Check.Equal("Видео", DownloadFiles.SanitizeSegment(""), "пусто → Видео");
        Check.Equal("Видео", DownloadFiles.SanitizeSegment("..."), "точки → Видео");
        Check.Equal("Видео", DownloadFiles.SanitizeSegment("../.."), "переходы → Видео");
        Check.Equal("_CON", DownloadFiles.SanitizeSegment("CON"), "зарезервированное CON");
        Check.Equal("_con.txt", DownloadFiles.SanitizeSegment("con.txt"), "зарезервированное con.txt");
        Check.Equal("_NUL", DownloadFiles.SanitizeSegment("NUL "), "зарезервированное NUL");
        Check.Equal("Привет мир", DownloadFiles.SanitizeSegment("  Привет\u202e\u0000   мир  "), "управляющие и bidi удалены");
        string invalid = DownloadFiles.SanitizeSegment("a<b>c:d\"e/f\\g|h?i*j");
        foreach (char c in "<>:\"/\\|?*") Check.True(!invalid.Contains(c), "недопустимый символ удалён: " + c);
        Check.True(invalid.Length > 0 && !invalid.Contains('/') && !invalid.Contains('\\'), "имя без разделителей");
        string longName = DownloadFiles.SanitizeSegment(new string('a', 300), 80);
        Check.Equal(80, longName.Length, "длина ограничена 80");
        string emoji = DownloadFiles.SanitizeSegment(string.Concat(Enumerable.Repeat("😀", 81)), 80);
        Check.True(emoji.Length <= 80 && !char.IsHighSurrogate(emoji[^1]), "суррогатная пара не разрезана");
        string baseName = DownloadFiles.BuildBaseName(
            SeriesFilm with { Title = "../../CON: <script> | \"x\"?" }, 1, 2, "720p", "../Зло/Студия");
        Check.True(baseName.Length <= DownloadFiles.MaxBaseNameLength, "длина базового имени ограничена");
        Check.Contains("S01E02", baseName, "S01E02 в базовом имени");
        Check.True(!baseName.Contains('/') && !baseName.Contains('\\') && !baseName.Contains(':') && !baseName.Contains('<') && !baseName.Contains('>')
                   && !baseName.Contains('"') && !baseName.Contains('|') && !baseName.Contains('?') && !baseName.Contains('*'), "базовое имя очищено");

        // Интеграция: опасное имя фильма не выводит файл из папки загрузок.
        string parent = NewDir("escape-parent");
        string dir = Path.Combine(parent, "dest");
        Directory.CreateDirectory(dir);
        var naughty = new Film("bad", "..\\..\\CON: <bad>|?*", "", 2024, false, false, "", "", "", 1.0);
        var backend = new TestBackend
        {
            PublicHandlerFactory = () => new FakeHandler((_, _) => Task.FromResult(BytesResponse(Fixtures.Mp4(1000)))),
        };
        DownloadItem item = await RunOnline(naughty, 0, 0, new StreamOption("720p", Mp4Url, 720, "../Зло/Студия"), backend, dir).ConfigureAwait(true);
        Check.Equal(DownloadState.Completed, item.State, "загрузка с опасным именем завершена");
        string fullDir = Path.GetFullPath(dir) + Path.DirectorySeparatorChar;
        Check.True(Path.GetFullPath(item.FilePath).StartsWith(fullDir, StringComparison.OrdinalIgnoreCase), "файл строго внутри папки загрузок");
        Check.Equal(Path.GetFullPath(dir), Path.GetFullPath(Path.GetDirectoryName(item.FilePath)!), "файл лежит в целевой папке");
        string name = Path.GetFileName(item.FilePath);
        foreach (char c in "<>:\"/\\|?*") Check.True(!name.Contains(c), "в итоговом имени нет " + c);
        Check.True(!name.StartsWith(".", StringComparison.Ordinal), "имя не начинается с точки");
        Check.Equal(0, Directory.GetFiles(parent).Length, "в родительской папке ничего не создано");
        Check.Equal(1, Directory.GetFiles(dir).Length, "в папке загрузок один файл");
        // Существующий файл не перезаписывается даже при опасных входных данных.
        File.WriteAllBytes(Path.Combine(dir, name), Encoding.UTF8.GetBytes("СТАРОЕ"));
        DownloadItem second = await RunOnline(naughty, 0, 0, new StreamOption("720p", Mp4Url, 720, "../Зло/Студия"), backend, dir).ConfigureAwait(true);
        Check.Equal(DownloadState.Completed, second.State, "вторая загрузка завершена");
        Check.True(!string.Equals(Path.GetFileName(second.FilePath), name, StringComparison.OrdinalIgnoreCase), "второй файл получил новое имя");
        Check.Equal("СТАРОЕ", Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(dir, name))), "старый файл не тронут");
        Check.Equal(2, Directory.GetFiles(dir).Length, "два файла в папке");
    }

    private static Task DefaultFolder()
    {
        string expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Vesper");
        Check.Equal(expected, DownloadManager.DefaultDownloadsDirectory, "папка по умолчанию");
        Check.True(expected.EndsWith(Path.Combine("Downloads", "Vesper"), StringComparison.OrdinalIgnoreCase), "Downloads/Vesper");
        return Task.CompletedTask;
    }
}
