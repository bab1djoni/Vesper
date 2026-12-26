using System.Diagnostics;

namespace Vesper;

internal static class ArtworkDownload
{
    private static readonly long MaxImageBytes = PlaybackCore.Call(new { op = "poster.policy" }).GetProperty("maxBytes").GetInt64();

    internal static async Task<(byte[] Bytes, T Image)?> LoadAsync<T>(HttpClient client, string url,
        Func<byte[], CancellationToken, Task<T?>> decode, CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        var sources = PlaybackCore.Call(new { op = "poster.sources", url }).GetProperty("urls");
        bool mirrors = sources.GetArrayLength() > 1;
        foreach (var source in sources.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            string address = source.GetString()!;
            // ResponseHeadersRead ends HttpClient's timeout before the first byte of the body.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(mirrors ? 2200 : 25000);
            var timer = Stopwatch.StartNew();
            bool ok = false;
            try
            {
                var bytes = await DownloadAsync(client, address, timeout.Token).ConfigureAwait(false);
                timer.Stop();
                var image = await decode(bytes, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (image is null) continue;
                ok = true;
                return (bytes, image);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
            }
            finally
            {
                if (mirrors && !ct.IsCancellationRequested)
                    PlaybackCore.Call(new { op = "poster.report", url = address, elapsedMs = timer.ElapsedMilliseconds, ok });
            }
        }
        return null;
    }

    private static async Task<byte[]> DownloadAsync(HttpClient client, string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength is long length && length > MaxImageBytes)
            throw new InvalidDataException("Изображение слишком большое.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read <= 0)
                break;
            total += read;
            if (total > MaxImageBytes)
                throw new InvalidDataException("Изображение слишком большое.");
            buffer.Write(chunk, 0, read);
        }

        if (buffer.Length == 0)
            throw new InvalidDataException("Пустой ответ сервера.");
        return buffer.ToArray();
    }
}
