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
    internal static int AheadScreens => Rules.GetProperty("aheadScreens").GetInt32();
    internal static TimeSpan Duration(string key) => TimeSpan.FromSeconds(Rules.GetProperty(key).GetInt32());

    private static readonly HttpClient Client = CreateClient();
    private static readonly SemaphoreSlim ShikiGate = new(1, 1);
    private static readonly long ShikiScope = PlaybackCore.Call(new { op = "request.open" }).GetProperty("scope").GetInt64();
    private static readonly SemaphoreSlim Gate = new(GateLimit, GateLimit);
    private static readonly SharedRequests<byte[]> Pending = new("http");
    private static readonly SharedRequests<bool?> Images = new("image", result => result.HasValue);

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
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Vesper/2.5.3 Windows");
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
        return await Pending.ResolveAsync(key, ct, async token =>
        {
            bool shiki = url.StartsWith("https://shikimori.io/", StringComparison.Ordinal);
            if (shiki) await ShikiGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (shiki)
                {
                    var delay = PlaybackCore.Call(new { op = "request.get", scope = ShikiScope, key = "shiki" });
                    if (delay.TryGetProperty("remaining", out var ms))
                        await Task.Delay(ms.GetInt32(), token).ConfigureAwait(false);
                }
                return NetworkOverride is { } mock
                    ? Encoding.UTF8.GetBytes(await mock(url, kind, token).ConfigureAwait(false))
                    : await FetchNetworkAsync(url, kind, token).ConfigureAwait(false);
            }
            finally
            {
                if (shiki)
                {
                    try { PlaybackCore.Call(new { op = "request.put", scope = ShikiScope, key = "shiki", kind = "shiki" }); }
                    finally { ShikiGate.Release(); }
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
        return await Images.ResolveAsync(url, ct, token => ProbeAsync(url, token)).ConfigureAwait(false) ?? true;
    }

    // Unknown transport errors keep the artwork visible without caching a success.
    private static async Task<bool?> ProbeAsync(string url, CancellationToken ct)
    {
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
                return ok;
            }
            if (status is 400 or 403 or 404 or 410)
            {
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
                return false;
            }
            if (rangedStatus is 200 or 206)
            {
                string media = ranged.Content.Headers.ContentType?.MediaType ?? string.Empty;
                bool ok = media.Length == 0 || media.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
                if (!ok)
                {
                    return false;
                }
                return true;
            }
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (acquired) Gate.Release();
        }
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
            // The Rust document decoder enforces the size limit again after decompression.
            // Keep feeds and API payloads on their original encoding contract.
            request.Headers.TryAddWithoutValidation("Accept-Encoding",
                kind is CatalogFetchKind.Listing or CatalogFetchKind.Detail ? "gzip" : "identity");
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
