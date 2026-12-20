using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Resource = Vesper.PlaybackBridge.Resource;

namespace Vesper;

internal sealed class RewindSession : IAsyncDisposable
{
    private readonly RewindStore store = new();
    private readonly HttpClient http;
    private readonly Uri source;
    private readonly SemaphoreSlim reading = new(1, 1);
    private PlaybackBridge? bridge;
    private TorrentEngineProcess? engine;
    private Task<(long At, long End)>? poll;
    private long nextPoll;
    private (long At, long End) coverage;

    private static async Task<JsonElement> RequestAsync(TorrentEngineProcess worker, object command,
        CancellationToken ct)
    {
        byte[] frame = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(command) + "\n");
        var line = await worker.SendAndReceiveLineAsync(frame, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<JsonElement>(line);
    }

    // Only the UI timer reads this state. Keep at most one exchange in flight.
    internal long BufferedThrough(long position, long duration)
    {
        if (engine is not { } worker || duration <= 0) return position;
        if (poll is { IsCompletedSuccessfully: true }) coverage = poll.Result;
        if ((poll == null || poll.IsCompleted) && Environment.TickCount64 >= nextPoll && !ReadFailed)
        {
            nextPoll = Environment.TickCount64 + 750;
            poll = Task.Run(async () =>
            {
                try
                {
                    var reply = await RequestAsync(worker, new { position, duration }, CancellationToken.None);
                    if (reply.TryGetProperty("end", out var value) && value.TryGetInt64(out long end))
                        return (position, end);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException
                    or OperationCanceledException) { }
                ReadFailed = true;
                return (position, position);
            });
        }
        return position >= coverage.At && position <= coverage.End ? Math.Min(duration, coverage.End) : position;
    }
    private long length;
    private long lastStart = -1;
    private byte[]? lastBlock;
    private string? etag;
    internal bool ReadFailed { get; private set; }
    internal string Url { get; private set; } = "";

    private RewindSession(Uri uri, HttpMessageHandler handler)
    {
        source = uri;
        http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(DownloadHttp.UserAgent);
    }

    internal static async Task<RewindSession?> TryOpenAsync(PlayerSourceInfo info, CancellationToken ct,
        HttpMessageHandler? handler = null)
    {
        if (!DownloadSources.TryValidateOnlineUrl(info.Location, out var kind, out var uri, out _))
            return null;
        var session = new RewindSession(uri, handler ?? DownloadHttp.CreatePublicHandler());
        try
        {
            if (session.store.Available)
            {
                if (handler == null && File.Exists(TorrentEngineProcess.EnginePath))
                {
                    session.engine = TorrentEngineProcess.Start();
                    var reply = await RequestAsync(session.engine,
                        new { op = "rewind", origin = uri.AbsoluteUri, budget = session.store.Capacity }, ct)
                        .ConfigureAwait(false);
                    if (!reply.TryGetProperty("url", out var value) ||
                        !Uri.TryCreate(value.GetString(), UriKind.Absolute, out var local) ||
                        local.Scheme != "http" || local.Host != "127.0.0.1" || local.IsDefaultPort)
                        throw new IOException("Недоступен локальный буфер");
                    session.Url = local.AbsoluteUri;
                    return session;
                }
                using var start = CancellationTokenSource.CreateLinkedTokenSource(ct);
                start.CancelAfter(TimeSpan.FromSeconds(5));
                if (kind == OnlineDownloadKind.Hls)
                    await session.OpenPlaylistAsync(start.Token).ConfigureAwait(false);
                else
                {
                    await session.GetBlockAsync(0, Block(0, 0).End, start.Token).ConfigureAwait(false);
                    session.bridge = new PlaybackBridge(new Resource(session.length, session.ReadAsync,
                        kind == OnlineDownloadKind.DirectWebM ? "video/webm" : "video/mp4"));
                    session.Url = session.bridge.Url;
                }
                return session;
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException
            or InvalidOperationException or ArgumentException or FormatException or JsonException or System.ComponentModel.Win32Exception) { }
        await session.DisposeAsync().ConfigureAwait(false);
        return null;
    }

    private async Task<HttpResponseMessage> FetchAsync(Uri uri, RangeHeaderValue? range, CancellationToken ct)
    {
        for (int i = 0; i <= 5 && Valid(uri); i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Range = range;
            if (etag != null) request.Headers.TryAddWithoutValidation("If-Match", etag);
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)
                    || response.Headers.Location is not Uri location) break;
                uri = new Uri(uri, location);
            }
        }
        throw new IOException("Видео недоступно");
    }

    private static bool Valid(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort && !uri.IsLoopback
        && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    private static (long Start, long End) Block(long offset, long length)
    {
        var range = PlaybackCore.Call(new { op = "downloads.block", offset, length });
        return (range.GetProperty("start").GetInt64(), range.GetProperty("end").GetInt64());
    }

    private async Task<byte[]> GetBlockAsync(long start, long end, CancellationToken ct)
    {
        if (lastStart == start) return lastBlock!;
        var bytes = store.Read(start);
        if (bytes == null)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            using var response = await FetchAsync(source, new RangeHeaderValue(start, end), timeout.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentEncoding.Count > 0)
                throw new IOException("Неверный диапазон видео");
            var tag = response.Headers.ETag;
            var reply = PlaybackCore.Call(new
            {
                op = "downloads.range", start, end, length, expected = etag, etag = tag?.ToString(),
                range = response.Content.Headers.ContentRange?.ToString()
            });
            var value = reply.GetProperty("total");
            if (value.ValueKind != System.Text.Json.JsonValueKind.Number || !value.TryGetInt64(out long total))
                throw new IOException("Изменился файл или диапазон видео");
            if (length == 0 && tag is { IsWeak: false }) etag = tag.Tag;
            length = total;
            bytes = new byte[checked((int)(Math.Min(end, total - 1) - start + 1))];
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await stream.ReadExactlyAsync(bytes, timeout.Token).ConfigureAwait(false);
            store.Write(start, bytes);
        }
        lastBlock = bytes;
        lastStart = start;
        return bytes;
    }

    private async Task<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken ct)
    {
        var (start, end) = Block(offset, length);
        await reading.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var data = await GetBlockAsync(start, end, ct).ConfigureAwait(false);
            return Copy(data, offset - start, destination);
        }
        catch when (!ct.IsCancellationRequested)
        {
            ReadFailed = true;
            throw;
        }
        finally { reading.Release(); }
    }

    private static int Copy(byte[] data, long offset, Memory<byte> destination)
    {
        int count = Math.Min(destination.Length, data.Length - (int)offset);
        data.AsMemory((int)offset, count).CopyTo(destination);
        return count;
    }

    private static Resource InMemory(byte[] bytes, string type) =>
        new(bytes.Length, (offset, target, _) => Task.FromResult(Copy(bytes, offset, target)), type);

    private async Task OpenPlaylistAsync(CancellationToken ct)
    {
        using var response = await FetchAsync(source, null, ct).ConfigureAwait(false);
        var origin = response.RequestMessage?.RequestUri ?? source;
        var text = Encoding.UTF8.GetString(await ReadLimitedAsync(response, 2 << 20, ct).ConfigureAwait(false));
        var plan = PlaybackCore.Call(new { op = "downloads.rewind", text });
        if (!plan.TryGetProperty("segments", out var references))
            throw new IOException("Плейлист требует штатного плеера");
        var segments = new Dictionary<string, (int Key, Uri Uri, SemaphoreSlim Gate)>();
        foreach (var reference in references.EnumerateArray())
        {
            var uri = new Uri(origin, reference.GetString()!);
            if (!Valid(uri)) throw new IOException("Неподдерживаемый фрагмент");
            int i = segments.Count;
            segments.Add("/" + i + ".ts", (i, uri, new SemaphoreSlim(1, 1)));
        }
        var manifest = InMemory(Encoding.UTF8.GetBytes(plan.GetProperty("manifest").GetString()!), "application/vnd.apple.mpegurl");
        bridge = new PlaybackBridge(async (path, token) =>
        {
            if (path == "/video.m3u8") return manifest;
            if (!segments.TryGetValue(path, out var part)) return null;
            await part.Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var bytes = store.Read(part.Key);
                if (bytes == null)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(25));
                    using var segment = await FetchAsync(part.Uri, null, timeout.Token).ConfigureAwait(false);
                    bytes = await ReadLimitedAsync(segment, 24 << 20, timeout.Token).ConfigureAwait(false);
                    store.Write(part.Key, bytes);
                }
                return InMemory(bytes, "video/mp2t");
            }
            catch when (!token.IsCancellationRequested)
            {
                ReadFailed = true;
                throw;
            }
            finally { part.Gate.Release(); }
        });
        Url = bridge.Url + "/video.m3u8";
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, int limit, CancellationToken ct)
    {
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > limit)
            throw new IOException("Неподдерживаемый размер фрагмента");
        using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var output = new MemoryStream();
        byte[] buffer = new byte[65536];
        int n;
        while ((n = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (output.Length + n > limit) throw new IOException("Слишком большой фрагмент");
            output.Write(buffer, 0, n);
        }
        return output.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        var worker = Interlocked.Exchange(ref engine, null);
        if (worker != null) await worker.DisposeAsync().ConfigureAwait(false);
        if (bridge != null) await bridge.DisposeAsync().ConfigureAwait(false);
        http.Dispose();
        store.Dispose();
        lastBlock = null;
    }
}
