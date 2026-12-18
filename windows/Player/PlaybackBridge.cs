using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Vesper;

/// <summary>
/// Локальный HTTP-мост для LibVLC: только 127.0.0.1, случайный порт и секретный путь.
/// Поддерживает HEAD/GET и Range (200/206/416) для видеофайлов и фрагментов HLS.
/// </summary>
internal sealed class PlaybackBridge : IAsyncDisposable
{
    internal sealed record Resource(long Length, Func<long, Memory<byte>, CancellationToken, Task<int>> ReadAsync,
        string ContentType = "application/octet-stream");
    private const int Block = 128 * 1024;
    private const int MaxHeaderBytes = 16 * 1024;
    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(15);

    private readonly Func<string, CancellationToken, Task<Resource?>> open;
    private readonly TcpListener listener;
    private readonly byte[] secretPath;
    private readonly CancellationTokenSource stopping = new();
    private readonly ConcurrentDictionary<TcpClient, Task> clients = new();
    private readonly Task acceptLoop;
    private int disposed;

    public int Port { get; }
    public string Url { get; }

    public PlaybackBridge(Resource file) : this((path, _) =>
        Task.FromResult(path.Length == 0 ? file : null)) { }

    public PlaybackBridge(Func<string, CancellationToken, Task<Resource?>> open)
    {
        this.open = open;
        string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        secretPath = Encoding.UTF8.GetBytes("/" + secret);
        listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start(16);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            try { listener.Stop(); } catch (Exception) { }
            throw new IOException("Не удалось запустить локальный просмотр", ex);
        }
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Url = "http://127.0.0.1:" + Port.ToString(CultureInfo.InvariantCulture) + "/" + secret;
        acceptLoop = Task.Run(() => AcceptLoopAsync(stopping.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (InvalidOperationException) { break; }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }
            Task task = HandleClientAsync(client, ct);
            clients[client] = task;
            if (task.IsCompleted) clients.TryRemove(client, out _);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken sessionToken)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                await ServeAsync(client, sessionToken).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Обрыв соединения клиентом или остановка сеанса — штатная ситуация.
        }
        finally
        {
            clients.TryRemove(client, out _);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken sessionToken)
    {
        NetworkStream stream = client.GetStream();
        byte[]? headerBytes;
        using (var headerCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken))
        {
            headerCts.CancelAfter(HeaderTimeout);
            try
            {
                headerBytes = await ReadHeaderBlockAsync(stream, headerCts.Token).ConfigureAwait(false);
            }
            catch (InvalidDataException)
            {
                try
                {
                    await WriteResponseHeadersAsync(stream, "400 Bad Request",
                        new[] { ("Content-Length", "0"), ("Connection", "close") }, sessionToken).ConfigureAwait(false);
                }
                catch (Exception) { }
                return;
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
                return;
            }
        }
        if (headerBytes is null) return;

        string text = Encoding.Latin1.GetString(headerBytes).Replace("\r\n", "\n");
        string[] lines = text.Split('\n');
        if (lines.Length == 0 || lines[0].Length == 0)
        {
            await TryStatusAsync(stream, "400 Bad Request", sessionToken).ConfigureAwait(false);
            return;
        }
        string[] request = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (request.Length != 3 || !request[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
        {
            await TryStatusAsync(stream, "400 Bad Request", sessionToken).ConfigureAwait(false);
            return;
        }
        string method = request[0];
        string target = request[1];
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.Length == 0) break;
            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                await TryStatusAsync(stream, "400 Bad Request", sessionToken).ConfigureAwait(false);
                return;
            }
            string name = line[..colon].Trim();
            if (name.Length == 0 || name.Any(char.IsWhiteSpace))
            {
                await TryStatusAsync(stream, "400 Bad Request", sessionToken).ConfigureAwait(false);
                return;
            }
            string value = line[(colon + 1)..].Trim();
            if (headers.TryGetValue(name, out string? previous)) headers[name] = previous + ", " + value;
            else headers[name] = value;
        }

        byte[] targetBytes = Encoding.UTF8.GetBytes(target);
        bool secret = targetBytes.Length >= secretPath.Length &&
            CryptographicOperations.FixedTimeEquals(targetBytes.AsSpan(0, secretPath.Length), secretPath);
        if (!secret)
        {
            await TryStatusAsync(stream, "404 Not Found", sessionToken).ConfigureAwait(false);
            return;
        }
        if (method is not ("GET" or "HEAD"))
        {
            await TryStatusAsync(stream, "405 Method Not Allowed", sessionToken,
                ("Allow", "GET, HEAD")).ConfigureAwait(false);
            return;
        }

        var playback = await open(target[secretPath.Length..], sessionToken).ConfigureAwait(false);
        if (playback == null)
        {
            await TryStatusAsync(stream, "404 Not Found", sessionToken).ConfigureAwait(false);
            return;
        }
        headers.TryGetValue("Range", out string? rangeHeader);
        long length = playback.Length;
        RangeSelection range = ParseRange(rangeHeader, length);
        if (range.Kind == RangeKind.Unsatisfiable)
        {
            await WriteResponseHeadersAsync(stream, "416 Range Not Satisfiable", new[]
            {
                ("Content-Range", "bytes */" + length.ToString(CultureInfo.InvariantCulture)),
                ("Content-Length", "0"),
                ("Accept-Ranges", "bytes"),
                ("Connection", "close"),
            }, sessionToken).ConfigureAwait(false);
            return;
        }

        long start = range.Start;
        long end = range.End;
        long count = range.Kind == RangeKind.Full ? length : end - start + 1;
        string status = range.Kind == RangeKind.Partial ? "206 Partial Content" : "200 OK";
        var responseHeaders = new List<(string Name, string Value)>();
        if (range.Kind == RangeKind.Partial)
        {
            responseHeaders.Add(("Content-Range",
                "bytes " + start.ToString(CultureInfo.InvariantCulture) + "-" +
                end.ToString(CultureInfo.InvariantCulture) + "/" + length.ToString(CultureInfo.InvariantCulture)));
        }
        responseHeaders.Add(("Content-Type", playback.ContentType));
        responseHeaders.Add(("Content-Length", count.ToString(CultureInfo.InvariantCulture)));
        responseHeaders.Add(("Accept-Ranges", "bytes"));
        responseHeaders.Add(("Cache-Control", "no-store"));
        responseHeaders.Add(("Connection", "close"));
        await WriteResponseHeadersAsync(stream, status, responseHeaders, sessionToken).ConfigureAwait(false);
        if (method == "HEAD" || count == 0) return;

        byte[] buffer = ArrayPool<byte>.Shared.Rent(Block);
        try
        {
            long position = start;
            long remaining = count;
            while (remaining > 0)
            {
                sessionToken.ThrowIfCancellationRequested();
                int want = (int)Math.Min(Block, remaining);
                int read = await playback.ReadAsync(position, buffer.AsMemory(0, want), sessionToken).ConfigureAwait(false);
                if (read <= 0) throw new IOException("Поток прерван");
                await stream.WriteAsync(buffer.AsMemory(0, read), sessionToken).ConfigureAwait(false);
                position += read;
                remaining -= read;
            }
            await stream.FlushAsync(sessionToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task TryStatusAsync(NetworkStream stream, string status, CancellationToken ct,
        params (string Name, string Value)[] extra)
    {
        var headers = new List<(string Name, string Value)> { ("Content-Length", "0"), ("Connection", "close") };
        headers.AddRange(extra);
        try
        {
            await WriteResponseHeadersAsync(stream, status, headers, ct).ConfigureAwait(false);
        }
        catch (Exception) { }
    }

    private static async Task WriteResponseHeadersAsync(NetworkStream stream, string status,
        IEnumerable<(string Name, string Value)> headers, CancellationToken ct)
    {
        var builder = new StringBuilder();
        builder.Append("HTTP/1.1 ").Append(status).Append("\r\n");
        foreach ((string name, string value) in headers)
            builder.Append(name).Append(": ").Append(value).Append("\r\n");
        builder.Append("\r\n");
        byte[] bytes = Encoding.ASCII.GetBytes(builder.ToString());
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<byte[]?> ReadHeaderBlockAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] chunk = new byte[4096];
        using var collected = new MemoryStream();
        while (true)
        {
            int read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0) return null;
            int previous = (int)collected.Length;
            collected.Write(chunk, 0, read);
            if (collected.Length > MaxHeaderBytes) throw new InvalidDataException();
            byte[] data = collected.GetBuffer();
            int total = (int)collected.Length;
            int start = Math.Max(0, previous - 3);
            int end = FindHeaderEnd(data, start, total);
            if (end >= 0)
            {
                byte[] headers = new byte[end];
                Array.Copy(data, headers, end);
                return headers;
            }
        }
    }

    private static int FindHeaderEnd(byte[] data, int start, int length)
    {
        for (int i = start; i < length; i++)
        {
            if (data[i] != (byte)'\n') continue;
            if (i + 1 < length && data[i + 1] == (byte)'\n') return i + 1;
            if (i + 2 < length && data[i + 1] == (byte)'\r' && data[i + 2] == (byte)'\n') return i + 3;
        }
        return -1;
    }

    private enum RangeKind { Full, Partial, Unsatisfiable }

    private readonly record struct RangeSelection(RangeKind Kind, long Start, long End);

    private static RangeSelection ParseRange(string? header, long length)
    {
        if (string.IsNullOrWhiteSpace(header))
            return new RangeSelection(RangeKind.Full, 0, length - 1);
        string value = header.Trim();
        const string unit = "bytes=";
        if (!value.StartsWith(unit, StringComparison.OrdinalIgnoreCase))
            return new RangeSelection(RangeKind.Unsatisfiable, 0, 0);
        string spec = value[unit.Length..].Trim();
        if (spec.Length == 0 || spec.Contains(','))
            return new RangeSelection(RangeKind.Unsatisfiable, 0, 0);
        int dash = spec.IndexOf('-');
        if (dash < 0) return new RangeSelection(RangeKind.Unsatisfiable, 0, 0);
        string left = spec[..dash].Trim();
        string right = spec[(dash + 1)..].Trim();
        if (left.Length == 0)
        {
            if (length <= 0 || !TryParseDigits(right, out long suffix) || suffix <= 0)
                return new RangeSelection(RangeKind.Unsatisfiable, 0, 0);
            long start = suffix >= length ? 0 : length - suffix;
            return new RangeSelection(RangeKind.Partial, start, length - 1);
        }
        if (!TryParseDigits(left, out long first))
            return new RangeSelection(RangeKind.Unsatisfiable, 0, 0);
        long last;
        if (right.Length == 0) last = length - 1;
        else if (!TryParseDigits(right, out last))
            return new RangeSelection(RangeKind.Unsatisfiable, 0, 0);
        if (length <= 0 || first >= length || last < first)
            return new RangeSelection(RangeKind.Unsatisfiable, 0, 0);
        if (last >= length) last = length - 1;
        return new RangeSelection(RangeKind.Partial, first, last);
    }

    private static bool TryParseDigits(string text, out long value)
    {
        value = 0;
        if (text.Length == 0) return false;
        foreach (char c in text)
        {
            if (c < '0' || c > '9') return false;
        }
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stopping.Cancel();
        try { listener.Stop(); } catch (Exception) { }
        try { await acceptLoop.ConfigureAwait(false); } catch (Exception) { }
        foreach (TcpClient active in clients.Keys.ToArray())
        {
            try { active.Close(); } catch (Exception) { }
        }
        Task[] pending = clients.Values.Where(task => !task.IsCompleted).ToArray();
        if (pending.Length > 0)
        {
            try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch (Exception) { }
        }
    }
}
