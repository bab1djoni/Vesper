using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Vesper;

internal sealed record AnimeHttpAnswer(int Status, string Body);

/// <summary>Shared HTTPS client: no redirects, no cookies, bounded bodies, connect/read timeouts and cancellation.</summary>
internal static class AnimeHttp
{
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(4);
    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(11);
    private const int ErrorBodyLimit = 4096;

    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        SocketsHttpHandler handler = new()
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = ConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        HttpClient client = new(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "VesperTV/1.8 Windows");
        return client;
    }

    internal static async Task<AnimeHttpAnswer> SendAsync(
        HttpMethod method,
        string url,
        string? form,
        string accept,
        int maxBytes,
        CancellationToken ct,
        string? userAgent = null)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("https://", StringComparison.Ordinal))
            throw new IOException("Некорректный адрес");
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TotalTimeout);
        try
        {
            using HttpRequestMessage request = new(method, url);
            if (userAgent != null) request.Headers.UserAgent.ParseAdd(userAgent);
            request.Headers.TryAddWithoutValidation("Accept", accept);
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            if (method == HttpMethod.Post)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(form ?? string.Empty);
                ByteArrayContent content = new(bytes);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded")
                {
                    CharSet = "UTF-8"
                };
                request.Content = content;
            }

            using HttpResponseMessage response = await Client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status == 200)
            {
                await using Stream stream = await response.Content
                    .ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                string body = await ReadLimitedAsync(stream, maxBytes, timeout.Token).ConfigureAwait(false);
                return new AnimeHttpAnswer(status, body);
            }
            string error = string.Empty;
            try
            {
                await using Stream stream = await response.Content
                    .ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                error = await ReadLimitedAsync(stream, ErrorBodyLimit, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                error = string.Empty;
            }
            return new AnimeHttpAnswer(status, error);
        }
        catch (OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw new IOException("Сервис не отвечает");
        }
        catch (HttpRequestException bad)
        {
            throw new IOException("Сервис не отвечает", bad);
        }
        catch (IOException)
        {
            throw;
        }
        catch (Exception bad)
        {
            throw new IOException("Сервис не отвечает", bad);
        }
    }

    private static async Task<string> ReadLimitedAsync(Stream stream, int limit, CancellationToken ct)
    {
        using MemoryStream memory = new();
        byte[] buffer = new byte[8192];
        int total = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > limit) throw new IOException("Ответ слишком большой");
            memory.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
    }
}
