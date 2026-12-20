using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Vesper;

internal enum CatalogFetchKind
{
    Feed,
    Listing,
    Detail,
    Api
}

// Shared OS transport. The engine owns raw documents and completed pages.
internal static class CatalogHttp
{
    private const int GateLimit = 16;
    private static readonly JsonElement Rules = PlaybackCore.Call(new { op = "provider.catalog" });
    internal static TimeSpan Duration(string key) => TimeSpan.FromSeconds(Rules.GetProperty(key).GetInt32());

    private static readonly HttpClient Client = CreateClient();
    private static readonly SemaphoreSlim ShikiGate = new(1, 1);
    private static long _lastShikiTicks;
    private static readonly SemaphoreSlim Gate = new(GateLimit, GateLimit);
    private static readonly SharedRequests<byte[]> Pending = new();
    private static readonly ConcurrentDictionary<string, ImageEntry> Images = new(StringComparer.Ordinal);
    private sealed record ImageEntry(bool Ok, long Expires);

    internal static string CacheRoot
    {
        get
        {
            string? custom = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
            if (!string.IsNullOrWhiteSpace(custom)) return custom.Trim();
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(local)) local = Path.GetTempPath();
            return Path.Combine(local, "Vesper", "Catalog");
        }
    }

    /// <summary>Test seam for the standalone catalog tests: simulates a network outage.</summary>
    internal static Func<string, CatalogFetchKind, CancellationToken, Task<string>>? NetworkOverride { get; set; }

    /// <summary>Test seam for artwork HEAD checks.</summary>
    internal static Func<string, CancellationToken, Task<bool>>? ImageCheckOverride { get; set; }

    internal static void ClearMemory()
    {
        Images.Clear();
    }

    private static HttpClient CreateClient()
    {
        SocketsHttpHandler handler = new()
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = Duration("connect"),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 16
        };
        HttpClient client = new(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Vesper/1.8.6 Windows");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");
        return client;
    }

    private static int Limit(CatalogFetchKind kind, string field) =>
        Rules.GetProperty(kind.ToString()).GetProperty(field).GetInt32();

    internal static async Task<byte[]> GetAsync(string url, CatalogFetchKind kind, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsHttps(url)) throw new IOException("Некорректный адрес");
        string key = CacheRoot + "|" + kind + "|" + url;
        return await Pending.ResolveAsync(key, ct, async () =>
        {
            bool shiki = url.StartsWith("https://shikimori.io/", StringComparison.Ordinal);
            if (shiki) await ShikiGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (shiki)
                {
                    long wait = _lastShikiTicks + Rules.GetProperty("shikiDelayMs").GetInt32() - Environment.TickCount64;
                    if (wait > 0) await Task.Delay((int)wait, ct).ConfigureAwait(false);
                }
                return NetworkOverride is { } mock
                    ? Encoding.UTF8.GetBytes(await mock(url, kind, ct).ConfigureAwait(false))
                    : await FetchNetworkAsync(url, kind, ct).ConfigureAwait(false);
            }
            finally
            {
                if (shiki)
                {
                    _lastShikiTicks = Environment.TickCount64;
                    ShikiGate.Release();
                }
            }
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks that a wide frame/artwork URL really resolves (HEAD, then a ranged GET fallback).
    /// Definitive 404/410 answers are cached as broken; offline/timeout errors keep the URL.
    /// </summary>
    internal static async Task<bool> ImageOkAsync(string url, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(url) || url.Length > 400 || !IsHttps(url)) return false;
        if (ImageCheckOverride != null) return await ImageCheckOverride(url, ct).ConfigureAwait(false);
        long now = Environment.TickCount64;
        if (Images.TryGetValue(url, out ImageEntry? hit) && hit.Expires > now) return hit.Ok;
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Duration("image"));
        bool acquired = false;
        try
        {
            await Gate.WaitAsync(timeout.Token).ConfigureAwait(false);
            acquired = true;
            using HttpRequestMessage request = new(HttpMethod.Head, url);
            request.Headers.TryAddWithoutValidation("Accept", "image/*,*/*;q=0.8");
            using HttpResponseMessage response = await Client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status == 200)
            {
                string media = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
                long? length = response.Content.Headers.ContentLength;
                bool ok = (media.Length == 0 || media.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) &&
                          (length == null || length > 200);
                RememberImage(url, ok, ok ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(30));
                return ok;
            }
            if (status is 400 or 403 or 404 or 410)
            {
                RememberImage(url, false, TimeSpan.FromMinutes(30));
                return false;
            }
            // 405/501 or another status: confirm with a one-byte ranged GET.
            using HttpRequestMessage get = new(HttpMethod.Get, url);
            get.Headers.TryAddWithoutValidation("Accept", "image/*,*/*;q=0.8");
            get.Headers.Range = new RangeHeaderValue(0, 0);
            using HttpResponseMessage ranged = await Client
                .SendAsync(get, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            int rangedStatus = (int)ranged.StatusCode;
            if (rangedStatus is 404 or 410)
            {
                RememberImage(url, false, TimeSpan.FromMinutes(30));
                return false;
            }
            if (rangedStatus is 200 or 206)
            {
                string media = ranged.Content.Headers.ContentType?.MediaType ?? string.Empty;
                bool ok = media.Length == 0 || media.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
                if (!ok)
                {
                    RememberImage(url, false, TimeSpan.FromMinutes(30));
                    return false;
                }
                RememberImage(url, true, TimeSpan.FromHours(6));
                return true;
            }
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return true;
        }
        finally
        {
            if (acquired) Gate.Release();
        }
    }

    private static void RememberImage(string url, bool ok, TimeSpan ttl)
    {
        if (Images.Count > 1500)
        {
            long now = Environment.TickCount64;
            foreach (KeyValuePair<string, ImageEntry> pair in Images)
                if (pair.Value.Expires <= now) Images.TryRemove(pair.Key, out _);
            if (Images.Count > 1500) Images.Clear();
        }
        Images[url] = new ImageEntry(ok, Environment.TickCount64 + (long)ttl.TotalMilliseconds);
    }

    private static async Task<byte[]> FetchNetworkAsync(string url, CatalogFetchKind kind, CancellationToken ct)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Limit(kind, "seconds")));
        bool acquired = false;
        try
        {
            await Gate.WaitAsync(timeout.Token).ConfigureAwait(false);
            acquired = true;
            using HttpRequestMessage request = new(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Accept-Language", "ru-RU,ru;q=0.9,en;q=0.8");
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            using HttpResponseMessage response = await Client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if ((int)response.StatusCode != 200) throw new IOException("HTTP " + (int)response.StatusCode);
            int limit = Limit(kind, "bytes");
            await using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using MemoryStream memory = new();
            byte[] buffer = new byte[16 * 1024];
            int total = 0;
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), timeout.Token).ConfigureAwait(false);
                if (read <= 0) break;
                total += read;
                if (total > limit) throw new IOException("Ответ слишком большой");
                memory.Write(buffer, 0, read);
            }
            return memory.ToArray();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new IOException("Сервис не отвечает");
        }
        catch (HttpRequestException bad)
        {
            throw new IOException("Сервис не отвечает", bad);
        }
        finally
        {
            if (acquired) Gate.Release();
        }
    }

    private static bool IsHttps(string? url)
    {
        return !string.IsNullOrWhiteSpace(url) && url.Length <= 4096 &&
               url.StartsWith("https://", StringComparison.Ordinal) &&
               Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) &&
               uri.Scheme == Uri.UriSchemeHttps && !string.IsNullOrEmpty(uri.Host);
    }
}
