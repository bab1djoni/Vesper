using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Vesper.Tests;

/// <summary>Минимальный loopback HTTP-сервер для проверки полного GET и обрывов.</summary>
internal sealed class LoopbackHttpServer : IDisposable
{
    internal sealed record Request(string Method, string Target, Dictionary<string, string> Headers);

    private readonly TcpListener listener;
    private readonly CancellationTokenSource stopping = new();
    private readonly Func<Stream, Request, CancellationToken, Task> responder;
    private readonly Task acceptLoop;

    internal string Url { get; }
    internal List<Request> Requests { get; } = new();

    internal LoopbackHttpServer(Func<Stream, Request, CancellationToken, Task> responder)
    {
        this.responder = responder;
        string secretPath = "/" + Guid.NewGuid().ToString("N");
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(16);
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Url = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + secretPath;
        acceptLoop = Task.Run(AcceptLoopAsync);
    }

    internal string SecretPath => new Uri(Url).AbsolutePath;

    private async Task AcceptLoopAsync()
    {
        while (!stopping.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(stopping.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                break;
            }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                NetworkStream stream = client.GetStream();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                string? headerText = await ReadHeadersAsync(stream, timeout.Token).ConfigureAwait(false);
                if (headerText is null) return;
                string[] lines = headerText.Split('\n');
                if (lines.Length == 0) return;
                string[] first = lines[0].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (first.Length < 2) return;
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.Length == 0) break;
                    int colon = line.IndexOf(':');
                    if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                }
                var request = new Request(first[0], first[1], headers);
                lock (Requests) Requests.Add(request);
                await responder(stream, request, stopping.Token).ConfigureAwait(false);
                try { await stream.FlushAsync(stopping.Token).ConfigureAwait(false); } catch (Exception) { }
            }
        }
        catch (Exception)
        {
            // Клиент отменил загрузку или сервер остановлен.
        }
    }

    private static async Task<string?> ReadHeadersAsync(Stream stream, CancellationToken ct)
    {
        byte[] buffer = new byte[4096];
        using var collected = new MemoryStream();
        while (collected.Length < 64 * 1024)
        {
            int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0) return null;
            collected.Write(buffer, 0, read);
            byte[] data = collected.GetBuffer();
            int length = (int)collected.Length;
            for (int i = 0; i + 3 < length; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                    return Encoding.ASCII.GetString(data, 0, i);
            }
        }
        return null;
    }

    internal static async Task WriteAsync(Stream stream, int status, string reason, long contentLength, string contentType,
        ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        string head = "HTTP/1.1 " + status.ToString(CultureInfo.InvariantCulture) + " " + reason + "\r\n" +
                      "Content-Type: " + contentType + "\r\n" +
                      "Content-Length: " + contentLength.ToString(CultureInfo.InvariantCulture) + "\r\n" +
                      "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
        if (body.Length > 0) await stream.WriteAsync(body, ct).ConfigureAwait(false);
    }

    internal static Task WriteOkAsync(Stream stream, byte[] body, CancellationToken ct) =>
        WriteAsync(stream, 200, "OK", body.Length, "application/octet-stream", body, ct);

    public void Dispose()
    {
        stopping.Cancel();
        try { listener.Stop(); } catch (Exception) { }
        try { acceptLoop.Wait(1500); } catch (Exception) { }
    }
}
