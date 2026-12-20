using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace Vesper;

internal enum CatalogFetchKind
{
    Feed,
    Listing,
    Detail,
    Api
}

/// <summary>
/// HTTPS-only client for catalog sources. Bounds response size, concurrency and time;
/// keeps fresh responses in memory/disk and falls back to stale cached data when offline.
/// </summary>
internal static partial class CatalogHttp
{
    private const int GateLimit = 16;
    private const int MemoryLimit = 384;
    private static readonly TimeSpan StaleRawAge = TimeSpan.FromDays(7);

    private static readonly HttpClient Client = CreateClient();
    private static readonly SemaphoreSlim ShikiGate = new(1, 1);
    private static long _lastShikiTicks;
    private static readonly SemaphoreSlim Gate = new(GateLimit, GateLimit);
    private static readonly ConcurrentDictionary<string, RawEntry> Memory = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, ImageEntry> Images = new(StringComparer.Ordinal);
    private static readonly object PruneSync = new();
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private sealed record RawEntry(string Body, long Expires, long Saved);

    private sealed record ImageEntry(bool Ok, long Expires);

    internal sealed class RawDisk
    {
        public string Url { get; set; } = string.Empty;
        public long Saved { get; set; }
        public string Body { get; set; } = string.Empty;
    }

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

    internal static string RawDir => Path.Combine(CacheRoot, "raw");
    internal static string ResultsDir => Path.Combine(CacheRoot, "results");

    /// <summary>Test seam for the standalone catalog tests: simulates a network outage.</summary>
    internal static Func<string, CatalogFetchKind, CancellationToken, Task<string>>? NetworkOverride { get; set; }

    /// <summary>Test seam for artwork HEAD checks.</summary>
    internal static Func<string, CancellationToken, Task<bool>>? ImageCheckOverride { get; set; }

    internal static void ClearMemory()
    {
        Memory.Clear();
        Images.Clear();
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
            MaxConnectionsPerServer = 16
        };
        HttpClient client = new(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Vesper/1.8.6 Windows");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");
        return client;
    }

    private static TimeSpan Ttl(CatalogFetchKind kind) => kind switch
    {
        CatalogFetchKind.Feed => TimeSpan.FromMinutes(30),
        CatalogFetchKind.Listing => TimeSpan.FromMinutes(30),
        CatalogFetchKind.Detail => TimeSpan.FromHours(12),
        _ => TimeSpan.FromMinutes(10)
    };

    private static TimeSpan TimeoutFor(CatalogFetchKind kind) => kind switch
    {
        CatalogFetchKind.Feed => TimeSpan.FromSeconds(6),
        CatalogFetchKind.Listing => TimeSpan.FromSeconds(5),
        CatalogFetchKind.Detail => TimeSpan.FromSeconds(4),
        _ => TimeSpan.FromSeconds(5)
    };

    private static int MaxBytes(CatalogFetchKind kind) => kind switch
    {
        CatalogFetchKind.Feed => 4 * 1024 * 1024,
        CatalogFetchKind.Listing => 2 * 1024 * 1024,
        CatalogFetchKind.Detail => 1024 * 1024,
        _ => 4 * 1024 * 1024
    };

    // A parsed feed must not outlive the exact HTTP response it came from.
    internal static long FreshUntil(string url, string body) =>
        Memory.TryGetValue(url, out RawEntry? hit) && ReferenceEquals(hit.Body, body) ? hit.Expires : 0;

    internal static async Task<string> GetAsync(string url, CatalogFetchKind kind, CancellationToken ct,
        Func<CancellationToken, Task<string>>? load = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsHttps(url)) throw new IOException("Некорректный адрес");
        long now = Environment.TickCount64;
        if (!Refresh && Memory.TryGetValue(url, out RawEntry? hit) && hit.Expires > now) return hit.Body;

        long ttlMs = (long)Ttl(kind).TotalMilliseconds;
        long wall = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (TryReadDisk(url, out string diskBody, out long diskSaved))
        {
            long age = wall - diskSaved;
            if (!Refresh && age >= 0 && age <= ttlMs)
            {
                Memory[url] = new RawEntry(diskBody, now + (ttlMs - age), diskSaved);
                return diskBody;
            }
        }

        if (!url.StartsWith(ShikimoriCatalog.Shiki + "/", StringComparison.Ordinal))
            return await LoadAsync(url, kind, ttlMs, load, ct).ConfigureAwait(false);

        await ShikiGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!Refresh && Memory.TryGetValue(url, out hit) && hit.Expires > Environment.TickCount64) return hit.Body;
            long wait = _lastShikiTicks + 160 - Environment.TickCount64;
            if (wait > 0) await Task.Delay((int)wait, ct).ConfigureAwait(false);
            try
            {
                return await LoadAsync(url, kind, ttlMs, load, ct).ConfigureAwait(false);
            }
            finally
            {
                _lastShikiTicks = Environment.TickCount64;
            }
        }
        finally
        {
            ShikiGate.Release();
        }
    }

    private static async Task<string> LoadAsync(string url, CatalogFetchKind kind, long ttlMs,
        Func<CancellationToken, Task<string>>? load, CancellationToken ct)
    {
        try
        {
            string body;
            if (NetworkOverride != null) body = await NetworkOverride(url, kind, ct).ConfigureAwait(false);
            else if (load != null) body = await load(ct).ConfigureAwait(false);
            else body = await FetchNetworkAsync(url, kind, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body)) throw new IOException("Пустой ответ");
            long saved = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Memory[url] = new RawEntry(body, Environment.TickCount64 + ttlMs, saved);
            TrimMemory();
            WriteDisk(url, body, saved);
            return body;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long limit = (long)StaleRawAge.TotalMilliseconds;
            if (Memory.TryGetValue(url, out RawEntry? stale) && stale.Body.Length > 0 &&
                now - stale.Saved >= 0 && now - stale.Saved < limit)
            {
                CatalogCore.MarkStale();
                return stale.Body;
            }
            if (TryReadDisk(url, out string oldBody, out long oldSaved))
            {
                long age = now - oldSaved;
                if (age >= 0 && age < limit)
                {
                    CatalogCore.MarkStale();
                    return oldBody;
                }
            }
            throw new IOException("Сервис недоступен");
        }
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
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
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

    private static async Task<string> FetchNetworkAsync(string url, CatalogFetchKind kind, CancellationToken ct)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeoutFor(kind));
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
            int limit = MaxBytes(kind);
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
            return DecodeBody(memory.GetBuffer(), (int)memory.Length, limit);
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

    /// <summary>Decodes UTF-8 and transparently unpacks gzip when a server ignores Accept-Encoding: identity.</summary>
    private static string DecodeBody(byte[] raw, int length, int limit)
    {
        if (length >= 2 && raw[0] == 0x1F && raw[1] == 0x8B)
        {
            using MemoryStream input = new(raw, 0, length, writable: false);
            using System.IO.Compression.GZipStream gzip = new(input, System.IO.Compression.CompressionMode.Decompress);
            using MemoryStream output = new();
            byte[] buffer = new byte[16 * 1024];
            int total = 0;
            while (true)
            {
                int read = gzip.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                total += read;
                if (total > limit) throw new IOException("Ответ слишком большой");
                output.Write(buffer, 0, read);
            }
            return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length).TrimStart('\uFEFF');
        }
        return Encoding.UTF8.GetString(raw, 0, length).TrimStart('\uFEFF');
    }

    private static bool IsHttps(string? url)
    {
        return !string.IsNullOrWhiteSpace(url) && url.Length <= 4096 &&
               url.StartsWith("https://", StringComparison.Ordinal) &&
               Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) &&
               uri.Scheme == Uri.UriSchemeHttps && !string.IsNullOrEmpty(uri.Host);
    }

    private static void TrimMemory()
    {
        if (Memory.Count <= MemoryLimit) return;
        long now = Environment.TickCount64;
        foreach (KeyValuePair<string, RawEntry> pair in Memory)
            if (pair.Value.Expires <= now) Memory.TryRemove(pair.Key, out _);
        if (Memory.Count <= MemoryLimit) return;
        int remove = Memory.Count - (int)(MemoryLimit * 0.75);
        foreach (string key in Memory.Keys.Take(Math.Max(1, remove)).ToList())
            Memory.TryRemove(key, out _);
    }

    internal static string Hash(string value)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    static partial void AfterWrite();

    private static bool TryReadDisk(string url, out string body, out long saved)
    {
        body = string.Empty;
        saved = 0;
        try
        {
            string path = Path.Combine(RawDir, Hash(url) + ".json");
            if (!File.Exists(path)) return false;
            RawDisk? disk = ReadRaw(File.ReadAllText(path, Encoding.UTF8));
            if (disk == null || !string.Equals(disk.Url, url, StringComparison.Ordinal)) return false;
            if (string.IsNullOrEmpty(disk.Body)) return false;
            body = disk.Body;
            saved = disk.Saved;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void WriteDisk(string url, string body, long saved)
    {
        string? temp = null;
        try
        {
            Directory.CreateDirectory(RawDir);
            string path = Path.Combine(RawDir, Hash(url) + ".json");
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string json = WriteRaw(new RawDisk { Url = url, Saved = saved, Body = body });
            File.WriteAllText(temp, json, Utf8NoBom);
            File.Move(temp, path, true);
            temp = null;
            AfterWrite();
        }
        catch (Exception)
        {
            if (temp != null)
            {
                try { File.Delete(temp); } catch (Exception) { }
            }
        }
    }

    internal static void Prune(string directory, int maxFiles, int keepFiles)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            lock (PruneSync)
            {
                string[] files = Directory.GetFiles(directory, "*.json");
                if (files.Length <= maxFiles) return;
                foreach (string file in files.OrderBy(File.GetLastWriteTimeUtc).Take(files.Length - keepFiles))
                {
                    try { File.Delete(file); } catch (Exception) { }
                }
            }
        }
        catch (Exception)
        {
        }
    }
}
