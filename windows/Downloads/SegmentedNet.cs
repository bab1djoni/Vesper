using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace Vesper;

internal static class SegmentedAddressPolicy
{
    internal static bool IsPublic(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return IsPublicV4(address.GetAddressBytes());
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv4MappedToIPv6) return IsPublicV4(address.MapToIPv4().GetAddressBytes());
            return IsPublicV6(address.GetAddressBytes());
        }
        return false;
    }

    private static bool IsPublicV4(byte[] b)
    {
        if (b.Length != 4) return false;
        int b0 = b[0], b1 = b[1], b2 = b[2];
        if (b0 == 0 || b0 == 10 || b0 == 127) return false;
        if (b0 == 100 && b1 >= 64 && b1 <= 127) return false;
        if (b0 == 169 && b1 == 254) return false;
        if (b0 == 172 && b1 >= 16 && b1 <= 31) return false;
        if (b0 == 192 && b1 == 168) return false;
        if (b0 == 192 && b1 == 0 && b2 == 0) return false;
        if (b0 == 192 && b1 == 0 && b2 == 2) return false;
        if (b0 == 192 && b1 == 88 && b2 == 99) return false;
        if (b0 == 198 && (b1 == 18 || b1 == 19)) return false;
        if (b0 == 198 && b1 == 51 && b2 == 100) return false;
        if (b0 == 203 && b1 == 0 && b2 == 113) return false;
        if (b0 >= 224) return false;
        return true;
    }

    private static bool IsPublicV6(byte[] b)
    {
        if (b.Length != 16) return false;
        bool first12Zero = true;
        for (int i = 0; i < 12; i++) if (b[i] != 0) { first12Zero = false; break; }
        if (first12Zero)
        {
            if (b[12] == 0 && b[13] == 0 && b[14] == 0 && b[15] == 0) return false; // ::
            if (b[12] == 0 && b[13] == 0 && b[14] == 0 && b[15] == 1) return false; // ::1
            return false; // IPv4-compatible ::/96
        }
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B) return false; // NAT64
        if (b[0] == 0x01 && b[1] == 0x00 && b[2] == 0 && b[3] == 0 && b[4] == 0 && b[5] == 0 && b[6] == 0 && b[7] == 0) return false;
        if ((b[0] & 0xFE) == 0xFC) return false; // ULA fc00::/7
        if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return false; // link-local fe80::/10
        if (b[0] == 0xFE && (b[1] & 0xC0) == 0xC0) return false; // site-local fec0::/10
        if (b[0] == 0xFF) return false; // multicast
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8) return false; // documentation
        if (b[0] == 0x20 && b[1] == 0x02) return false; // 6to4 may embed private v4
        return true;
    }
}

internal static class SegmentedUrl
{
    internal const int MaxUrlLength = 8192;

    internal static string NormalizedHost(Uri uri)
    {
        return uri.IdnHost.TrimEnd('.').ToLowerInvariant();
    }

    internal static void ValidateSyntax(Uri? uri)
    {
        if (uri == null || !uri.IsAbsoluteUri) throw new IOException("HLS URL must be absolute");
        if (uri.OriginalString.Length == 0 || uri.OriginalString.Length > MaxUrlLength || uri.AbsoluteUri.Length > MaxUrlLength)
            throw new IOException("HLS URL is too long");
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
            throw new IOException("HLS requires HTTPS");
        if (uri.UserInfo.Length != 0) throw new IOException("HLS URL credentials are not allowed");
        if (uri.Port != 443) throw new IOException("HLS URL port is not allowed");
        if (uri.Fragment.Length != 0) throw new IOException("HLS URL fragments are not allowed");
        if (uri.Host.Length == 0) throw new IOException("HLS URL host is missing");
        foreach (char c in uri.OriginalString)
        {
            if (c < 0x20 || c == 0x7F || c == ' ' || c == '\\')
                throw new IOException("HLS URL contains unsupported characters");
        }

        if (uri.HostNameType == UriHostNameType.IPv4 || uri.HostNameType == UriHostNameType.IPv6)
        {
            string literal = uri.Host;
            if (literal.Length >= 2 && literal[0] == '[' && literal[^1] == ']') literal = literal[1..^1];
            if (literal.Length == 0 || literal.Contains('%')) throw new IOException("HLS URL host is invalid");
            if (!IPAddress.TryParse(literal, out IPAddress? ip)) throw new IOException("HLS URL host is invalid");
            if (!SegmentedAddressPolicy.IsPublic(ip)) throw new IOException("HLS destination is not public");
            return;
        }

        string host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0 || host.Length > 253) throw new IOException("HLS URL host is invalid");
        if (host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) ||
            host == "local" || host.EndsWith(".local", StringComparison.Ordinal) ||
            host.EndsWith(".internal", StringComparison.Ordinal) ||
            host == "home.arpa" || host.EndsWith(".home.arpa", StringComparison.Ordinal))
            throw new IOException("HLS destination is not public");
        foreach (string label in host.Split('.'))
        {
            if (label.Length == 0 || label.Length > 63) throw new IOException("HLS URL host is invalid");
            foreach (char ch in label)
            {
                if (!(char.IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '_'))
                    throw new IOException("HLS URL host is invalid");
            }
        }
    }

    internal static Uri ResolveReference(Uri baseUri, string reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) throw new IOException("HLS reference is empty");
        string raw = reference.Trim();
        if (raw.Length == 0 || raw.Length > MaxUrlLength) throw new IOException("HLS reference is invalid");
        foreach (char c in raw)
        {
            if (c < 0x20 || c == 0x7F || c == ' ' || c == '\\')
                throw new IOException("HLS reference contains unsupported characters");
        }
        if (!Uri.TryCreate(baseUri, raw, out Uri? resolved) || !resolved.IsAbsoluteUri)
            throw new IOException("HLS reference is invalid");
        ValidateSyntax(resolved);
        return resolved;
    }

    internal static Uri ResolveRedirect(Uri current, string location)
    {
        string raw = location.Trim();
        if (raw.Length == 0 || raw.Length > MaxUrlLength) throw new IOException("HLS redirect location is invalid");
        foreach (char c in raw)
        {
            if (c < 0x20 || c == 0x7F || c == ' ' || c == '\\')
                throw new IOException("HLS redirect location is invalid");
        }
        if (!Uri.TryCreate(current, raw, out Uri? next) || !next.IsAbsoluteUri)
            throw new IOException("HLS redirect location is invalid");
        ValidateSyntax(next);
        return next;
    }
}

internal sealed class SegmentedText
{
    internal Uri FinalUri { get; }
    internal string Text { get; }

    internal SegmentedText(Uri finalUri, string text)
    {
        FinalUri = finalUri;
        Text = text;
    }
}

internal sealed class SegmentedDownload : IDisposable
{
    private readonly HttpResponseMessage _response;
    private readonly Stream _stream;
    private readonly CancellationTokenSource _timeout;

    internal long? ContentLength { get; }
    internal Uri FinalUri { get; }
    internal Stream Stream => _stream;
    internal CancellationToken TimeoutToken => _timeout.Token;

    internal SegmentedDownload(HttpResponseMessage response, Stream stream, long? contentLength,
        CancellationTokenSource timeout, Uri finalUri)
    {
        _response = response;
        _stream = stream;
        ContentLength = contentLength;
        _timeout = timeout;
        FinalUri = finalUri;
    }

    public void Dispose()
    {
        try { _stream.Dispose(); } catch (Exception) { }
        try { _response.Dispose(); } catch (Exception) { }
        _timeout.Dispose();
    }
}

internal sealed class SegmentedHttpException(int status) : IOException("HLS request failed with HTTP " + status)
{
    internal int Status { get; } = status;
}

internal sealed class SegmentedTransport : IDisposable
{
    internal const string UserAgent = "Vesper/2.5.10 Windows";
    private const int PlaylistTimeoutSeconds = 12;
    private const int SegmentTimeoutSeconds = 120;
    private const int DnsTimeoutSeconds = 4;
    private const int MaxRedirects = 5;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly HttpClient? _client;
    private readonly Func<Uri, CancellationToken, Task<IPAddress[]>> _resolver;
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? _sender;
    private readonly HashSet<string> _validatedHosts = new(StringComparer.OrdinalIgnoreCase);

    internal SegmentedTransport()
    {
        _resolver = SegmentedVideo.DnsOverride ?? DefaultResolveAsync;
        _sender = SegmentedVideo.HttpOverride;
        if (_sender == null)
        {
            SocketsHttpHandler handler = new()
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = TimeSpan.FromSeconds(8),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                MaxConnectionsPerServer = 4,
                UseProxy = false,
                ConnectCallback = ConnectAsync
            };
            _client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
            _client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        }
    }

    public void Dispose()
    {
        _client?.Dispose();
    }

    internal static Task<IPAddress[]> DefaultResolveAsync(Uri uri, CancellationToken ct)
    {
        return Dns.GetHostAddressesAsync(SegmentedUrl.NormalizedHost(uri), ct);
    }

    internal async Task ValidateDestinationAsync(Uri uri, CancellationToken ct)
    {
        SegmentedUrl.ValidateSyntax(uri);
        if (uri.HostNameType == UriHostNameType.IPv4 || uri.HostNameType == UriHostNameType.IPv6) return;

        string host = SegmentedUrl.NormalizedHost(uri);
        if (_validatedHosts.Contains(host)) return;

        IPAddress[] addresses;
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(DnsTimeoutSeconds));
        try
        {
            addresses = await _resolver(uri, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new IOException("HLS destination lookup timed out");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new IOException("HLS destination could not be resolved", ex);
        }
        if (addresses == null || addresses.Length == 0)
            throw new IOException("HLS destination could not be resolved");
        foreach (IPAddress address in addresses)
        {
            if (address == null || !SegmentedAddressPolicy.IsPublic(address))
                throw new IOException("HLS destination is not public");
        }
        _validatedHosts.Add(host);
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new IOException("HLS destination could not be resolved", ex);
        }
        if (addresses.Length == 0) throw new IOException("HLS destination could not be resolved");
        foreach (IPAddress address in addresses)
        {
            if (!SegmentedAddressPolicy.IsPublic(address))
                throw new IOException("HLS destination is not public");
        }
        Exception? lastError = null;
        foreach (IPAddress target in addresses)
        {
            Socket socket = new(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(target, context.DnsEndPoint.Port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException)
            {
                socket.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                socket.Dispose();
                lastError = ex;
            }
        }
        throw new IOException("HLS destination could not be reached", lastError);
    }

    private async Task<HttpResponseMessage> SendCoreAsync(HttpRequestMessage request, CancellationToken timeoutToken,
        CancellationToken userToken)
    {
        try
        {
            HttpResponseMessage response = _sender != null
                ? await _sender(request, timeoutToken).ConfigureAwait(false)
                : await _client!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutToken).ConfigureAwait(false);
            if (response == null) throw new IOException("HLS network request failed");
            return response;
        }
        catch (OperationCanceledException) when (userToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new IOException("HLS request timed out");
        }
        catch (IOException ex) when (ex.Message == "HLS network request failed")
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new IOException("HLS network request failed", ex);
        }
    }

    private static async Task<Stream> OpenStreamAsync(HttpResponseMessage response, CancellationToken timeoutToken,
        CancellationToken userToken)
    {
        try
        {
            Stream stream = await response.Content.ReadAsStreamAsync(timeoutToken).ConfigureAwait(false);
            if (stream == null) throw new IOException("HLS download failed");
            return stream;
        }
        catch (OperationCanceledException) when (userToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new IOException("HLS request timed out");
        }
        catch (IOException ex) when (ex.Message == "HLS download failed")
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new IOException("HLS download failed", ex);
        }
    }

    private static async ValueTask<int> ReadChunkAsync(Stream stream, Memory<byte> buffer, CancellationToken timeoutToken,
        CancellationToken userToken)
    {
        try
        {
            return await stream.ReadAsync(buffer, timeoutToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (userToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new IOException("HLS download timed out");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new IOException("HLS download failed", ex);
        }
    }

    private async Task<SegmentedDownload> OpenAsync(Uri uri, long maxBytes, int timeoutSeconds, CancellationToken ct)
    {
        Uri current = uri;
        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            ct.ThrowIfCancellationRequested();
            await ValidateDestinationAsync(current, ct).ConfigureAwait(false);
            CancellationTokenSource? timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            HttpResponseMessage? response = null;
            try
            {
                using HttpRequestMessage request = new(HttpMethod.Get, current);
                request.Headers.TryAddWithoutValidation("Accept", "*/*");
                request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                response = await SendCoreAsync(request, timeout.Token, ct).ConfigureAwait(false);
                int status = (int)response.StatusCode;
                if (status is 301 or 302 or 303 or 307 or 308)
                {
                    string? location = null;
                    if (response.Headers.TryGetValues("Location", out IEnumerable<string>? values))
                    {
                        using IEnumerator<string> e = values.GetEnumerator();
                        if (e.MoveNext()) location = e.Current;
                        if (e.MoveNext()) throw new IOException("HLS redirect location is invalid");
                    }
                    response.Dispose();
                    response = null;
                    if (string.IsNullOrWhiteSpace(location)) throw new IOException("HLS redirect is missing a location");
                    if (hop == MaxRedirects) throw new IOException("HLS redirect limit exceeded");
                    Uri next = SegmentedUrl.ResolveRedirect(current, location);
                    timeout.Dispose();
                    timeout = null;
                    current = next;
                    continue;
                }
                if (status != 200)
                {
                    throw new SegmentedHttpException(status);
                }
                long? length = response.Content.Headers.ContentLength;
                if (length.HasValue && (length.Value < 0 || length.Value > maxBytes))
                    throw new IOException("HLS response exceeds size limit");
                Stream stream = await OpenStreamAsync(response, timeout.Token, ct).ConfigureAwait(false);
                SegmentedDownload result = new(response, stream, length, timeout, current);
                response = null;
                timeout = null;
                return result;
            }
            catch
            {
                response?.Dispose();
                timeout?.Dispose();
                throw;
            }
        }
        throw new IOException("HLS redirect limit exceeded");
    }

    internal async Task<byte[]> GetBytesAsync(Uri uri, int maxBytes, int timeoutSeconds, CancellationToken ct,
        Action<int>? onBytes = null)
    {
        (byte[] bytes, _) = await GetBytesWithFinalUriAsync(uri, maxBytes, timeoutSeconds, ct, onBytes)
            .ConfigureAwait(false);
        return bytes;
    }

    private async Task<(byte[] Bytes, Uri FinalUri)> GetBytesWithFinalUriAsync(Uri uri, int maxBytes,
        int timeoutSeconds, CancellationToken ct, Action<int>? onBytes = null)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        using SegmentedDownload download = await OpenAsync(uri, maxBytes, timeoutSeconds, ct).ConfigureAwait(false);
        using MemoryStream memory = new();
        byte[] buffer = new byte[32 * 1024];
        long total = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read = await ReadChunkAsync(download.Stream, buffer, download.TimeoutToken, ct).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes) throw new IOException("HLS response exceeds size limit");
            memory.Write(buffer, 0, read);
            ct.ThrowIfCancellationRequested();
            onBytes?.Invoke(read);
        }
        if (download.ContentLength.HasValue && total != download.ContentLength.Value)
            throw new IOException("HLS response was truncated");
        return (memory.ToArray(), download.FinalUri);
    }

    internal async Task<SegmentedText> GetTextAsync(Uri uri, int maxBytes, CancellationToken ct)
    {
        (byte[] bytes, Uri finalUri) = await GetBytesWithFinalUriAsync(uri, maxBytes, PlaylistTimeoutSeconds, ct, null)
            .ConfigureAwait(false);
        if (bytes.Length == 0) throw new IOException("HLS playlist is empty");
        string text;
        try
        {
            text = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new IOException("HLS playlist is not valid UTF-8");
        }
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        return new SegmentedText(finalUri, text);
    }

    internal async Task DownloadAsync(Uri uri, long maxBytes, int timeoutSeconds, CancellationToken ct,
        Func<ReadOnlyMemory<byte>, ValueTask> onChunk, Action<int>? onBytes = null)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        using SegmentedDownload download = await OpenAsync(uri, maxBytes, timeoutSeconds, ct).ConfigureAwait(false);
        byte[] buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read = await ReadChunkAsync(download.Stream, buffer, download.TimeoutToken, ct).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes) throw new IOException("HLS response exceeds size limit");
            await onChunk(new ReadOnlyMemory<byte>(buffer, 0, read)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            onBytes?.Invoke(read);
        }
        if (download.ContentLength.HasValue && total != download.ContentLength.Value)
            throw new IOException("HLS response was truncated");
        if (total == 0) throw new IOException("HLS segment is empty");
    }
}
