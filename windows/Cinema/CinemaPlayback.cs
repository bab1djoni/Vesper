using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace Vesper;

internal static class CinemaPlayback
{
    private const string PlayerOrigin = "https://w1.zona.im";
    private const int PrepareCacheLimit = 24;
    private const int MaxPageBytes = 2 * 1024 * 1024;

    internal const string LegalUnavailableMessage =
        "Этот фильм недоступен для просмотра по требованию правообладателя или закона.";

    internal sealed class PageUnavailableException(string message, Exception? inner = null)
        : InvalidOperationException(message, inner);

    internal const string PageTimeoutMessage = "Сервер онлайн-просмотра не ответил вовремя. Повторите попытку позже.";
    internal const string PageConnectionMessage = "Не удалось связаться с сервером онлайн-просмотра. Повторите попытку позже.";

    private static readonly Regex ZonaIdPathRx = new(
        @"\A/(movies|tvseries)/[a-z0-9][a-z0-9-]{0,110}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex AllowedAddressRx = new(
        @"\A/movies/[a-z0-9][a-z0-9-]{0,110}\z|\A/tvseries/[a-z0-9][a-z0-9-]{0,110}/season-[1-9][0-9]{0,2}/episode-[1-9][0-9]{0,4}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex KpIdRx = new(
        "\"kp_id\":(\\d{1,12})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DurationMsRx = new(
        "\"duration_ms\":(\\d{1,12})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex IsTrailerFalseRx = new(
        "\"is_trailer\":false",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly ConcurrentDictionary<string, CinemaPreparation> PrepareCache = new(StringComparer.Ordinal);
    private static readonly object CacheGate = new();
    private static readonly HttpClient PageClient = CreateClient();
    private static readonly HttpClient MediaClient = CreateClient();
    private static int _prepareCacheHits;
    private static int _pageFetchCount;

    internal static bool StartMuted { get; set; }
    internal static TimeSpan ReadyTimeout { get; set; } = TimeSpan.FromSeconds(25);
    internal static TimeSpan SeekAccumulationDelay { get; set; } = TimeSpan.FromMilliseconds(350);
    internal static bool ForceBrowserSession { get; set; }
    internal static TimeSpan OptionsTimeout { get; set; } = TimeSpan.FromSeconds(30);
    internal static TimeSpan OptionSwitchTimeout { get; set; } = TimeSpan.FromSeconds(4);
    internal static int MaxOptionCandidates { get; set; } = 32;
    internal static int MaxResolvedOptions { get; set; } = 24;
    internal static Func<string, CancellationToken, Task<CinemaPageResponse>>? PageFetchOverride { get; set; }
    internal static Func<Uri, CancellationToken, Task<CinemaMediaStatus>>? MediaProbeOverride { get; set; }
    internal static Func<CinemaPreparation, CancellationToken, Task<IReadOnlyList<StreamOption>>>? OptionsDiscoveryOverride { get; set; }
    internal static CinemaPlayerView? ActiveView { get; private set; }
    internal static int PrepareCacheHits => Volatile.Read(ref _prepareCacheHits);
    internal static int PageFetchCount => Volatile.Read(ref _pageFetchCount);

    internal sealed record CinemaPageResponse(int Status, string Body);

    internal enum CinemaMediaStatus
    {
        Ok,
        SessionRequired,
        Unavailable,
        LegalBlocked
    }

    internal sealed record CinemaPreparation(
        string FilmKey,
        string Path,
        string Address,
        int Season,
        int Episode,
        string KpId,
        long DurationMs,
        string EpisodeTitle,
        long ExpiresAt);

    internal static async Task<bool> PrepareAsync(Film film, int season, int episode, CancellationToken ct)
    {
        if (film is null) throw new ArgumentNullException(nameof(film));
        ct.ThrowIfCancellationRequested();
        if (film.Anime) return false;
        if (!TryNormalizeSelection(film, season, episode, out int safeSeason, out int safeEpisode)) return false;
        try
        {
            await PrepareCoreAsync(film, safeSeason, safeEpisode, ct, retryConnection: false).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static Task<IReadOnlyList<StreamOption>> ResolveOptionsAsync(
        Window owner,
        Film film,
        int season,
        int episode,
        CancellationToken ct)
    {
        if (owner is null) throw new ArgumentNullException(nameof(owner));
        if (film is null) throw new ArgumentNullException(nameof(film));
        if (!owner.Dispatcher.CheckAccess())
        {
            return owner.Dispatcher.InvokeAsync(
                () => ResolveOptionsAsync(owner, film, season, episode, ct)).Task.Unwrap();
        }
        return ResolveOptionsOnUiThreadAsync(owner, film, season, episode, ct);
    }

    private static async Task<IReadOnlyList<StreamOption>> ResolveOptionsOnUiThreadAsync(
        Window owner,
        Film film,
        int season,
        int episode,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (film.Anime)
            throw new InvalidOperationException("Этот источник доступен только для фильмов и сериалов.");
        if (!TryNormalizeSelection(film, season, episode, out int safeSeason, out int safeEpisode))
            throw new InvalidOperationException("Выберите сезон и серию.");

#if !VESPER_QA
        if (PageFetchOverride is null)
            return await Task.Run(() => DirectStreams.Default.ResolveAsync(
                VideoRequest.From(film, safeSeason, safeEpisode), ct), ct).ConfigureAwait(false);
#endif
        CinemaPreparation preparation = await PrepareCoreAsync(film, safeSeason, safeEpisode, ct).ConfigureAwait(true);
        ct.ThrowIfCancellationRequested();

        TimeSpan total = OptionsTimeout > TimeSpan.Zero ? OptionsTimeout : TimeSpan.FromSeconds(30);
        long totalMs = (long)total.TotalMilliseconds;
        long deadline = Environment.TickCount64 + totalMs;
        long probeReserveMs = Math.Min(5000, Math.Max(500, totalMs / 5));
        long discoveryDeadline = deadline - probeReserveMs;

        IReadOnlyList<StreamOption> discovered;
        if (OptionsDiscoveryOverride is { } over)
        {
            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(total);
            try
            {
                Task<IReadOnlyList<StreamOption>> task = over(preparation, timeoutCts.Token);
                discovered = await task.WaitAsync(timeoutCts.Token).ConfigureAwait(true) ?? Array.Empty<StreamOption>();
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                discovered = Array.Empty<StreamOption>();
            }
        }
        else
        {
#if VESPER_QA
            discovered = await CinemaOptionDiscovery
                .DiscoverAsync(owner, preparation, ct, discoveryDeadline)
                .ConfigureAwait(true);
#else
            discovered = Array.Empty<StreamOption>();
#endif
        }

        ct.ThrowIfCancellationRequested();
        return await VerifyOptionsAsync(discovered, ct, deadline).ConfigureAwait(true);
    }

    private static async Task<IReadOnlyList<StreamOption>> VerifyOptionsAsync(
        IReadOnlyList<StreamOption>? discovered,
        CancellationToken ct,
        long deadline)
    {
        int maxCandidates = MaxOptionCandidates > 0 ? MaxOptionCandidates : 32;
        int maxResolved = MaxResolvedOptions > 0 ? MaxResolvedOptions : 24;
        List<StreamOption> merged = new();
        Dictionary<string, int> indexByUrl = new(StringComparer.Ordinal);

        if (discovered is not null)
        {
            foreach (StreamOption? item in discovered)
            {
                ct.ThrowIfCancellationRequested();
                if (item is null) continue;
                if (merged.Count >= maxCandidates) break;

                string url = (item.Url ?? string.Empty).Trim();
                if (url.Length == 0 || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
                    continue;
                if (!IsOrdinaryHttpsMedia(uri)) continue;

                int height = item.Height is > 0 and <= 4320 ? item.Height : 0;
                string label = string.IsNullOrWhiteSpace(item.Label)
                    ? (height > 0 ? height.ToString(CultureInfo.InvariantCulture) + "p" : "Онлайн")
                    : item.Label.Trim();
                if (label.Length > 60) label = label[..60];
                string studio = (item.Studio ?? string.Empty).Trim();
                if (studio.Length > 120) studio = studio[..120];

                string key = uri.AbsoluteUri;
                StreamOption cleaned = new(label, url, height, studio);
                if (indexByUrl.TryGetValue(key, out int existingIndex))
                {
                    StreamOption existing = merged[existingIndex];
                    if (cleaned.Height > existing.Height)
                        merged[existingIndex] = cleaned;
                    else if (cleaned.Height == existing.Height && existing.Studio.Length == 0 && cleaned.Studio.Length > 0)
                        merged[existingIndex] = existing with { Studio = cleaned.Studio };
                }
                else
                {
                    indexByUrl[key] = merged.Count;
                    merged.Add(cleaned);
                }
            }
        }

        List<StreamOption> verified = new();
        foreach (StreamOption candidate in merged.OrderByDescending(o => o.Height))
        {
            ct.ThrowIfCancellationRequested();
            if (verified.Count >= maxResolved) break;
            long remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) break;
            if (!Uri.TryCreate(candidate.Url, UriKind.Absolute, out Uri? mediaUri)) continue;

            using CancellationTokenSource probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter((int)Math.Min(remaining, 5000));
            CinemaMediaStatus status;
            try
            {
                status = await ProbeMediaAsync(mediaUri, probeCts.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                break;
            }
            ct.ThrowIfCancellationRequested();
            if (status == CinemaMediaStatus.LegalBlocked)
                throw new InvalidOperationException(LegalUnavailableMessage);
            if (status == CinemaMediaStatus.Ok)
                verified.Add(candidate);
        }
        return verified;
    }

    internal static bool IsLikelyContentDuration(long durationMs, long expectedMs)
    {
        if (durationMs < 60_000) return false;
        if (expectedMs <= 0) return true;
        long tolerance = Math.Max(120_000, expectedMs / 20);
        return Math.Abs(durationMs - expectedMs) <= tolerance;
    }

    internal static Task PlayAsync(
        Window owner,
        Film film,
        int season,
        int episode,
        long startMs,
        Action<long, long> progress,
        CancellationToken ct)
    {
        if (owner is null) throw new ArgumentNullException(nameof(owner));
        if (film is null) throw new ArgumentNullException(nameof(film));
        progress ??= (_, _) => { };

        if (!owner.Dispatcher.CheckAccess())
        {
            return owner.Dispatcher.InvokeAsync(
                () => PlayAsync(owner, film, season, episode, startMs, progress, ct)).Task.Unwrap();
        }

        return PlayOnUiThreadAsync(owner, film, season, episode, startMs, progress, ct);
    }

    private static async Task PlayOnUiThreadAsync(
        Window owner,
        Film film,
        int season,
        int episode,
        long startMs,
        Action<long, long> progress,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (film.Anime)
            throw new InvalidOperationException("Этот источник доступен только для фильмов и сериалов.");

        if (film.Series)
        {
            if (season < 1 || season > 999 || episode < 1 || episode > 99999)
                throw new InvalidOperationException("Выберите сезон и серию.");
        }
        else
        {
            season = 0;
            episode = 0;
        }

        long safeStartMs = Math.Max(0, startMs);
        var view = new CinemaPlayerView(
            owner,
            film,
            season,
            episode,
            safeStartMs,
            progress,
            ct,
            StartMuted,
            ReadyTimeout > TimeSpan.Zero ? ReadyTimeout : TimeSpan.FromSeconds(25),
            SeekAccumulationDelay > TimeSpan.Zero ? SeekAccumulationDelay : TimeSpan.FromMilliseconds(350),
#if VESPER_QA
            ForceBrowserSession);
#else
            forceBrowserSession: true);
#endif
        ActiveView = view;

        try
        {
            await PlaybackHost.ShowAsync(owner, view, view.Finished, ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();

            if (view.OtherSourcesRequested && owner is IPlaybackShell picker)
            {
                picker.ShowOtherSources();
                return;
            }

            switch (view.Outcome)
            {
                case CinemaPlaybackOutcome.Failed:
                    if (view.Failure is not null)
                        ExceptionDispatchInfo.Capture(view.Failure).Throw();
                    throw new InvalidOperationException("Не удалось воспроизвести видео. Повторите попытку.");

                case CinemaPlaybackOutcome.Cancelled:
                    throw new OperationCanceledException(ct);

                case CinemaPlaybackOutcome.UserClosed:
                case CinemaPlaybackOutcome.BrowserEnded:
                    return;

                case CinemaPlaybackOutcome.Native when view.NativeSource is { } source:
                {
                    Task nativeTask;
                    try
                    {
                        nativeTask = PlaybackHost.PlayAsync(
                            owner,
                            PlaybackTitle(film, season, episode),
                            source,
                            safeStartMs,
                            progress,
                            ct);
                        if (StartMuted)
                            _ = MuteNativeWhenReadyAsync(owner, ct);
                    }
                    finally
                    {
                        view.DisposeWebView();
                    }
                    await nativeTask.ConfigureAwait(true);
                    return;
                }
            }
        }
        finally
        {
            if (ReferenceEquals(ActiveView, view))
                ActiveView = null;
            view.Cleanup();
        }
    }

    internal static async Task<CinemaPreparation> PrepareCoreAsync(
        Film film,
        int season,
        int episode,
        CancellationToken ct,
        bool retryConnection = true)
    {
        ct.ThrowIfCancellationRequested();
        if (film.Anime)
            throw new InvalidOperationException("Этот источник доступен только для фильмов и сериалов.");
        if (!TryNormalizeSelection(film, season, episode, out int safeSeason, out int safeEpisode))
            throw new InvalidOperationException("Выберите сезон и серию.");

        string key = CacheKey(film, safeSeason, safeEpisode);
        long now = Environment.TickCount64;
        if (PrepareCache.TryGetValue(key, out CinemaPreparation? cached))
        {
            if (cached.ExpiresAt > now)
            {
                Interlocked.Increment(ref _prepareCacheHits);
                return cached;
            }
            PrepareCache.TryRemove(key, out _);
        }

        string path = await ResolvePathAsync(film, ct).ConfigureAwait(false);
        if (path.Length == 0)
            throw new InvalidOperationException("Не удалось подтвердить страницу фильма. Повторите попытку позже.");

        string address = BuildAddress(path, film.Series, safeSeason, safeEpisode);
        if (!IsAllowedAddress(address))
            throw new InvalidOperationException("Некорректный адрес страницы фильма.");

        string pagePath = new Uri(address, UriKind.Absolute).AbsolutePath.TrimEnd('/');
        CinemaPageResponse page = await FetchPageAsync(address, retryConnection, ct).ConfigureAwait(false);
        if (page.Status == 451)
            throw new InvalidOperationException(LegalUnavailableMessage);
        if (page.Status is 404 or 410)
            throw new InvalidOperationException("Фильм не найден на сайте.");
        if (page.Status != 200)
            throw new InvalidOperationException("Не удалось открыть страницу фильма. Возможно, она недоступна.");

        CinemaPreparation preparation = ParsePage(film, key, path, pagePath, address, safeSeason, safeEpisode, page.Body);
        ct.ThrowIfCancellationRequested();
        Remember(key, preparation);
        return preparation;
    }

    private static CinemaPreparation ParsePage(
        Film film,
        string key,
        string path,
        string pagePath,
        string address,
        int season,
        int episode,
        string html)
    {
        string decoded = html.Replace("\\\"", "\"", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(decoded) || !IsTrailerFalseRx.IsMatch(decoded))
            throw new InvalidOperationException("Страница фильма не содержит данные выбранного видео.");

        Match kp = KpIdRx.Match(decoded);
        if (!kp.Success)
            throw new InvalidOperationException("Страница фильма не содержит данные выбранного видео.");

        string[] pathParts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string slug = pathParts.Length >= 2 ? pathParts[1] : string.Empty;
        if (slug.Length == 0 || !decoded.Contains("\"slug\":\"" + slug + "\"", StringComparison.Ordinal))
            throw new InvalidOperationException("Страница фильма не соответствует выбранному тайтлу.");

        string episodeTitle = string.Empty;
        if (film.Series)
        {
            string seasonMarker = "\"currentSeasonSlug\":\"" + season.ToString(CultureInfo.InvariantCulture) + "\"";
            string episodeMarker = "\"currentEpisodeSlug\":\"" + episode.ToString(CultureInfo.InvariantCulture) + "\"";
            if (!decoded.Contains(seasonMarker, StringComparison.Ordinal) ||
                !decoded.Contains(episodeMarker, StringComparison.Ordinal))
                throw new InvalidOperationException("Выбранные сезон и серия недоступны на сайте.");

            string episodePattern = "\"slug\":\"" + episode.ToString(CultureInfo.InvariantCulture) +
                "\",\"title\":\"([^\"]{0,200})\"";
            Match titleMatch = Regex.Match(decoded, episodePattern, RegexOptions.CultureInvariant);
            if (titleMatch.Success)
                episodeTitle = CatalogText.HtmlDecode(titleMatch.Groups[1].Value).Trim();
        }

        long durationMs = 0;
        Match duration = DurationMsRx.Match(decoded);
        if (duration.Success &&
            long.TryParse(duration.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
            durationMs = parsed;

        return new CinemaPreparation(
            key,
            pagePath,
            address,
            season,
            episode,
            kp.Groups[1].Value,
            durationMs,
            episodeTitle,
            Environment.TickCount64 + (long)TimeSpan.FromMinutes(10).TotalMilliseconds);
    }

    private static void Remember(string key, CinemaPreparation preparation)
    {
        lock (CacheGate)
        {
            long now = Environment.TickCount64;
            foreach (KeyValuePair<string, CinemaPreparation> pair in PrepareCache)
            {
                if (pair.Value.ExpiresAt <= now)
                    PrepareCache.TryRemove(pair.Key, out _);
            }
            while (PrepareCache.Count >= PrepareCacheLimit && !PrepareCache.IsEmpty)
            {
                string? oldestKey = null;
                long oldestExpiry = long.MaxValue;
                foreach (KeyValuePair<string, CinemaPreparation> pair in PrepareCache)
                {
                    if (pair.Value.ExpiresAt < oldestExpiry)
                    {
                        oldestExpiry = pair.Value.ExpiresAt;
                        oldestKey = pair.Key;
                    }
                }
                if (oldestKey is null) break;
                PrepareCache.TryRemove(oldestKey, out _);
            }
            PrepareCache[key] = preparation;
        }
    }

    internal static void ResetPrepareCacheForTests()
    {
        PrepareCache.Clear();
        Interlocked.Exchange(ref _prepareCacheHits, 0);
        Interlocked.Exchange(ref _pageFetchCount, 0);
    }

    private static bool TryNormalizeSelection(Film film, int season, int episode, out int safeSeason, out int safeEpisode)
    {
        if (film.Series)
        {
            if (season < 1 || season > 999 || episode < 1 || episode > 99999)
            {
                safeSeason = 0;
                safeEpisode = 0;
                return false;
            }
            safeSeason = season;
            safeEpisode = episode;
            return true;
        }
        safeSeason = 0;
        safeEpisode = 0;
        return true;
    }

    private static string CacheKey(Film film, int season, int episode)
    {
        string id = (film.Id ?? string.Empty).Trim();
        if (id.Length == 0)
            id = CatalogText.Normalized(film.Title ?? string.Empty) + "|" +
                 film.Year.ToString(CultureInfo.InvariantCulture);
        return string.Join('\u001f',
            id,
            film.Series ? "series" : "movie",
            season.ToString(CultureInfo.InvariantCulture),
            episode.ToString(CultureInfo.InvariantCulture));
    }

    private static string BuildAddress(string path, bool series, int season, int episode)
    {
        string address = PlayerOrigin + path;
        if (series)
            address += "/season-" + season.ToString(CultureInfo.InvariantCulture) +
                       "/episode-" + episode.ToString(CultureInfo.InvariantCulture);
        return address;
    }

    private static async Task<CinemaPageResponse> FetchPageAsync(string address, bool retryConnection, CancellationToken ct)
    {
        async Task<CinemaPageResponse> AttemptAsync()
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            return await RequestPageAsync(address, timeout.Token).ConfigureAwait(false);
        }

        try
        {
            try
            {
                return await AttemptAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (retryConnection && !ct.IsCancellationRequested &&
                ex is OperationCanceledException or TimeoutException or HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError })
            {
                await Task.Delay(200, ct).ConfigureAwait(false);
                return await AttemptAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or TimeoutException or InvalidDataException)
        {
            ct.ThrowIfCancellationRequested();
            string message = ex switch
            {
                OperationCanceledException or TimeoutException or { InnerException: TimeoutException } => PageTimeoutMessage,
                HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } =>
                    "Не удалось определить адрес сервера онлайн-просмотра. Повторите попытку позже.",
                HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } =>
                    "Не удалось установить защищённое соединение с сервером онлайн-просмотра.",
                InvalidDataException => "Сервер онлайн-просмотра вернул некорректную страницу.",
                _ => PageConnectionMessage
            };
            throw new PageUnavailableException(message, ex);
        }
    }

    private static async Task<CinemaPageResponse> RequestPageAsync(string address, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _pageFetchCount);
        if (PageFetchOverride is { } over)
            return await over(address, ct).ConfigureAwait(false);

        using HttpRequestMessage request = new(HttpMethod.Get, address);
        request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");
        request.Headers.TryAddWithoutValidation("Accept-Language", "ru-RU,ru;q=0.9,en;q=0.8");
        using HttpResponseMessage response = await PageClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        if (status != 200)
            return new CinemaPageResponse(status, string.Empty);

        await using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using MemoryStream memory = new();
        byte[] buffer = new byte[16 * 1024];
        int total = 0;
        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > MaxPageBytes) throw new InvalidDataException("Ответ слишком большой");
            memory.Write(buffer, 0, read);
        }
        byte[] raw = memory.ToArray();
        string body = DecodeBody(raw);
        return new CinemaPageResponse(200, body);
    }

    private static string DecodeBody(byte[] raw)
    {
        if (raw.Length >= 2 && raw[0] == 0x1F && raw[1] == 0x8B)
        {
            using MemoryStream input = new(raw, writable: false);
            using GZipStream gzip = new(input, CompressionMode.Decompress);
            using MemoryStream output = new();
            byte[] buffer = new byte[16 * 1024];
            int total = 0;
            while (true)
            {
                int read = gzip.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                total += read;
                if (total > MaxPageBytes) throw new InvalidDataException("Ответ слишком большой");
                output.Write(buffer, 0, read);
            }
            return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length).TrimStart('\uFEFF');
        }
        return Encoding.UTF8.GetString(raw).TrimStart('\uFEFF');
    }

    internal static bool IsOrdinaryHttpsMedia(Uri uri)
    {
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo) || uri.AbsoluteUri.Length > 8192) return false;
        string host = uri.Host;
        if (host.Length < 4 || host.Length > 253 || !host.Contains('.', StringComparison.Ordinal)) return false;
        if (host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return false;
        foreach (char c in host)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-')) return false;
        }
        string path = uri.AbsolutePath;
        return path.Length > 1;
    }

    internal static async Task<CinemaMediaStatus> ProbeMediaAsync(Uri mediaUri, CancellationToken ct)
    {
        if (MediaProbeOverride is { } over)
            return await over(mediaUri, ct).ConfigureAwait(false);

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            Uri current = mediaUri;
            for (int hop = 0; hop <= 3; hop++)
            {
                if (!IsOrdinaryHttpsMedia(current))
                    return CinemaMediaStatus.SessionRequired;
                using HttpRequestMessage request = new(HttpMethod.Get, current);
                request.Headers.Range = new RangeHeaderValue(0, 1023);
                request.Headers.TryAddWithoutValidation("Accept", "*/*");
                using HttpResponseMessage response = await MediaClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                int status = (int)response.StatusCode;
                if (status == 451) return CinemaMediaStatus.LegalBlocked;
                if (status is 301 or 302 or 303 or 307 or 308)
                {
                    Uri? next = null;
                    if (response.Headers.Location is { } location)
                    {
                        next = location.IsAbsoluteUri ? location : new Uri(current, location);
                    }
                    if (next is null || hop >= 3 || !IsOrdinaryHttpsMedia(next))
                        return CinemaMediaStatus.SessionRequired;
                    current = next;
                    continue;
                }
                if (status is 404 or 410) return CinemaMediaStatus.Unavailable;
                if (status is 401 or 403) return CinemaMediaStatus.SessionRequired;
                if (status is not (200 or 206)) return CinemaMediaStatus.SessionRequired;

                string mediaType = (response.Content.Headers.ContentType?.MediaType ?? string.Empty).ToLowerInvariant();
                if (mediaType.StartsWith("video/", StringComparison.Ordinal) ||
                    mediaType.Contains("mpegurl", StringComparison.Ordinal))
                    return CinemaMediaStatus.Ok;

                string path = current.AbsolutePath.ToLowerInvariant();
                bool knownExtension = path.EndsWith(".mp4", StringComparison.Ordinal) ||
                                      path.EndsWith(".m3u8", StringComparison.Ordinal);
                if (knownExtension && (mediaType.Length == 0 ||
                                       mediaType is "application/octet-stream" or "binary/octet-stream"))
                    return CinemaMediaStatus.Ok;
                if (path.EndsWith(".m3u8", StringComparison.Ordinal) &&
                    mediaType is "text/plain" or "text/html" or "application/xml" or "text/xml")
                {
                    await using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                    byte[] buffer = new byte[4096];
                    int total = 0;
                    while (total < buffer.Length)
                    {
                        int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), timeout.Token)
                            .ConfigureAwait(false);
                        if (read <= 0) break;
                        total += read;
                    }
                    string head = Encoding.UTF8.GetString(buffer, 0, total).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
                    if (head.StartsWith("#EXTM3U", StringComparison.Ordinal))
                        return CinemaMediaStatus.Ok;
                }
                return CinemaMediaStatus.SessionRequired;
            }
            return CinemaMediaStatus.SessionRequired;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return CinemaMediaStatus.SessionRequired;
        }
    }

    private static HttpClient CreateClient()
    {
        SocketsHttpHandler handler = new()
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 8
        };
        HttpClient client = new(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Vesper/1.8.6 Windows");
        return client;
    }

    private static async Task<string> ResolvePathAsync(Film film, CancellationToken ct)
    {
        string id = (film.Id ?? string.Empty).Trim();
        if (id.StartsWith("zona/", StringComparison.Ordinal))
        {
            string path = "/" + id.Substring("zona/".Length);
            if (!ZonaIdPathRx.IsMatch(path)) return string.Empty;
            bool isSeries = path.StartsWith("/tvseries/", StringComparison.Ordinal);
            return isSeries == film.Series ? path : string.Empty;
        }

        if (film.Year < 1900 || film.Year > 2100 || string.IsNullOrWhiteSpace(film.Title))
            return string.Empty;
        string normalized = CatalogText.Normalized(film.Title);
        if (normalized.Length == 0) return string.Empty;

        try
        {
            (List<ZonaCard> Cards, bool Ok) result = await ZonaCatalog
                .SearchAsync(film.Title, film.Year, ct)
                .ConfigureAwait(false);
            if (!result.Ok) return string.Empty;

            string found = string.Empty;
            foreach (ZonaCard card in result.Cards)
            {
                if (card.Series != film.Series || card.Year != film.Year) continue;
                if (!string.Equals(CatalogText.Normalized(card.Title), normalized, StringComparison.Ordinal)) continue;
                if (!ZonaIdPathRx.IsMatch(card.Path)) continue;
                bool isSeries = card.Path.StartsWith("/tvseries/", StringComparison.Ordinal);
                if (isSeries != film.Series) continue;
                if (found.Length > 0 && !string.Equals(found, card.Path, StringComparison.Ordinal))
                    return string.Empty;
                found = card.Path;
            }
            return found;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static bool IsAllowedAddress(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? uri)) return false;
        return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
               && string.Equals(uri.Host, "w1.zona.im", StringComparison.OrdinalIgnoreCase)
               && uri.IsDefaultPort
               && string.IsNullOrEmpty(uri.UserInfo)
               && string.IsNullOrEmpty(uri.Query)
               && string.IsNullOrEmpty(uri.Fragment)
               && AllowedAddressRx.IsMatch(uri.AbsolutePath);
    }

    private static async Task MuteNativeWhenReadyAsync(Window owner, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 200 && !ct.IsCancellationRequested; attempt++)
        {
            PlayerWindow? player = FindDescendant<PlayerWindow>(owner);
            if (player is not null && player.FindName("MuteButton") is Button muteButton)
            {
                try { muteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); } catch { }
                return;
            }
            try
            {
                await Task.Delay(30, ct).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is T match) return match;
            if (child is DependencyObject dependency)
            {
                T? nested = FindDescendant<T>(dependency);
                if (nested is not null) return nested;
            }
        }
        return null;
    }

    private static string PlaybackTitle(Film film, int season, int episode)
    {
        string title = string.IsNullOrWhiteSpace(film.Title) ? "Vesper" : film.Title.Trim();
        if (!film.Series) return title;
        return season > 1
            ? $"{title} — сезон {season}, серия {episode}"
            : $"{title} — серия {episode}";
    }
}

internal enum CinemaPlaybackOutcome
{
    Pending,
    Native,
    BrowserEnded,
    UserClosed,
    Failed,
    Cancelled
}
