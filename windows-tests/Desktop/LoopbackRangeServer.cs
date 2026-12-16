using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Vesper.DesktopSmoke;

/// <summary>Serves a synthetic media fixture over loopback HTTP with byte-range support.</summary>
internal sealed class LoopbackRangeServer : IDisposable
{
    private readonly byte[] _data;
    private readonly string _contentType;
    private readonly string _path;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptTask;
    private int _requestCount;
    private int _rangeRequestCount;

    public LoopbackRangeServer(byte[] data, string contentType, string fileName = "synthetic-tone.wav")
    {
        _data = data ?? throw new ArgumentNullException(nameof(data));
        _contentType = contentType ?? throw new ArgumentNullException(nameof(contentType));
        string key = Guid.NewGuid().ToString("N");
        _path = "/" + key + "/" + fileName;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Url = $"http://127.0.0.1:{port}{_path}";
        _acceptTask = Task.Run(AcceptLoopAsync);
    }

    public string Url { get; }
    public int RequestCount => Volatile.Read(ref _requestCount);
    public int RangeRequestCount => Volatile.Read(ref _rangeRequestCount);

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 10000;
                using NetworkStream stream = client.GetStream();
                string? headers = await ReadHeadersAsync(stream, _cts.Token).ConfigureAwait(false);
                if (string.IsNullOrEmpty(headers))
                    return;

                string[] lines = headers.Split("\r\n", StringSplitOptions.None);
                string[] request = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (request.Length < 3)
                    return;

                string method = request[0].ToUpperInvariant();
                string target = request[1];
                string requestPath = target.Split('?', 2)[0];
                bool head = method == "HEAD";
                if (method != "GET" && !head || !string.Equals(requestPath, _path, StringComparison.Ordinal))
                {
                    await WriteResponseAsync(stream, 404, "Not Found", "text/plain", Array.Empty<byte>(),
                        extraHeaders: null, includeBody: false).ConfigureAwait(false);
                    return;
                }

                var requestHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < lines.Length; i++)
                {
                    int colon = lines[i].IndexOf(':');
                    if (colon <= 0)
                        continue;
                    requestHeaders[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                }

                Interlocked.Increment(ref _requestCount);

                long total = _data.Length;
                long start = 0;
                long end = total - 1;
                bool rangeRequested = requestHeaders.TryGetValue("Range", out string? rangeHeader) &&
                                      !string.IsNullOrWhiteSpace(rangeHeader);
                int status = 200;
                if (rangeRequested)
                {
                    Interlocked.Increment(ref _rangeRequestCount);
                    if (total == 0 || !TryParseRange(rangeHeader!, total, out start, out end))
                    {
                        await WriteResponseAsync(stream, 416, "Range Not Satisfiable", "text/plain", Array.Empty<byte>(),
                            new[] { $"Content-Range: bytes */{total}" }, includeBody: false).ConfigureAwait(false);
                        return;
                    }
                    status = 206;
                }

                int length = (int)(end - start + 1);
                byte[] body = head ? Array.Empty<byte>() : _data.AsSpan((int)start, length).ToArray();
                var extra = new List<string> { "Accept-Ranges: bytes" };
                if (status == 206)
                    extra.Add($"Content-Range: bytes {start}-{end}/{total}");
                await WriteResponseAsync(stream, status, status == 206 ? "Partial Content" : "OK", _contentType, body,
                    extra, includeBody: !head, contentLengthOverride: length).ConfigureAwait(false);
            }
        }
        catch
        {
            // Client disconnects and server shutdown are normal during playback tests.
        }
    }

    private static async Task<string?> ReadHeadersAsync(NetworkStream stream, CancellationToken token)
    {
        var buffer = new byte[8192];
        int count = 0;
        while (count < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(count, buffer.Length - count), token).ConfigureAwait(false);
            if (read <= 0)
                return count > 0 ? Encoding.ASCII.GetString(buffer, 0, count) : null;
            count += read;
            if (count >= 4)
            {
                for (int i = 0; i <= count - 4; i++)
                {
                    if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                        return Encoding.ASCII.GetString(buffer, 0, i);
                }
            }
        }
        return Encoding.ASCII.GetString(buffer, 0, count);
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int status,
        string reason,
        string contentType,
        byte[] body,
        IEnumerable<string>? extraHeaders,
        bool includeBody,
        int? contentLengthOverride = null)
    {
        var builder = new StringBuilder();
        builder.Append($"HTTP/1.1 {status} {reason}\r\n");
        builder.Append($"Content-Type: {contentType}\r\n");
        builder.Append($"Content-Length: {contentLengthOverride ?? body.Length}\r\n");
        if (extraHeaders != null)
        {
            foreach (string header in extraHeaders)
                builder.Append(header).Append("\r\n");
        }
        builder.Append("Connection: close\r\n\r\n");
        byte[] headerBytes = Encoding.ASCII.GetBytes(builder.ToString());
        await stream.WriteAsync(headerBytes).ConfigureAwait(false);
        if (includeBody && body.Length > 0)
            await stream.WriteAsync(body).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    private static bool TryParseRange(string header, long total, out long start, out long end)
    {
        start = 0;
        end = total - 1;
        string value = header.Trim();
        if (!value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            return false;
        value = value["bytes=".Length..].Split(',', 2)[0].Trim();
        int dash = value.IndexOf('-');
        if (dash < 0)
            return false;
        string left = value[..dash].Trim();
        string right = value[(dash + 1)..].Trim();
        if (left.Length == 0)
        {
            if (!long.TryParse(right, out long suffix) || suffix <= 0)
                return false;
            start = Math.Max(0, total - suffix);
            end = total - 1;
            return true;
        }
        if (!long.TryParse(left, out start) || start < 0 || start >= total)
            return false;
        if (right.Length == 0)
        {
            end = total - 1;
            return true;
        }
        if (!long.TryParse(right, out end) || end < start)
            return false;
        end = Math.Min(end, total - 1);
        return true;
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { _acceptTask.Wait(2000); } catch { }
        _cts.Dispose();
    }
}
