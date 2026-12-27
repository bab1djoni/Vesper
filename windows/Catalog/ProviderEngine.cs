using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vesper;

internal static class ProviderEngine
{
    internal static async Task<JsonDocument> CallAsync(JsonObject request, CancellationToken ct, int seconds,
        Func<JsonElement, Task>? preview = null)
    {
        string reply = await ExchangeAsync(request.ToJsonString(), ct, seconds, preview).ConfigureAwait(false);
        JsonDocument doc;
        try { doc = JsonDocument.Parse(reply); }
        catch (JsonException ex) { throw new IOException("Некорректный ответ видеосервиса", ex); }

        if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            if (!doc.RootElement.TryGetProperty("error", out var error)) return doc;
            if (error.ValueKind == JsonValueKind.String && error.ValueEquals("timeout"))
            {
                doc.Dispose();
                throw new IOException("Видеосервис не отвечает", new TimeoutException());
            }
            if (error.ValueKind == JsonValueKind.String && error.ValueEquals("legal"))
            {
                doc.Dispose();
                throw new HttpRequestException("Просмотр недоступен", null, HttpStatusCode.UnavailableForLegalReasons);
            }
        }
        doc.Dispose();
        throw new IOException("Не удалось получить видео");
    }

    internal static async Task<string> ExchangeAsync(string request, CancellationToken ct, int timeoutSeconds,
        Func<JsonElement, Task>? preview = null)
    {
        ct.ThrowIfCancellationRequested();
        var body = Encoding.UTF8.GetBytes(request);
        if (body.Length > 65536) throw new InvalidDataException();
        try
        {
            using var worker = EngineWorker.Rent();
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lifetime.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            var token = lifetime.Token;
            using var registration = token.Register(worker.Stop);
            await worker.SendAsync(body, token).ConfigureAwait(false);
            string reply = await ReadReplyAsync(worker.Child.StandardOutput, preview, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            worker.Complete = true;
            return reply;
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw new IOException("Видеосервис не отвечает", ex);
        }
    }

    // Only desktop video requests opt in. A worker is reusable after the final reply and end marker.
    internal static async Task<string> ReadReplyAsync(TextReader output, Func<JsonElement, Task>? preview,
        CancellationToken token)
    {
        const string end = "{\"end\":true}";
        while (true)
        {
            token.ThrowIfCancellationRequested();
            string reply = await output.ReadLineAsync(token).ConfigureAwait(false) ?? throw new IOException();
            if (reply.Length > 4 << 20 || reply == end) throw new IOException();
            if (preview != null)
            {
                using var packet = JsonDocument.Parse(reply);
                var root = packet.RootElement;
                if (root.TryGetProperty("preview", out var flag) && flag.ValueKind == JsonValueKind.True)
                {
                    if (root.TryGetProperty("error", out _)) throw new IOException();
                    token.ThrowIfCancellationRequested();
                    await preview(root).ConfigureAwait(false);
                    continue;
                }
            }
            if (await output.ReadLineAsync(token).ConfigureAwait(false) != end) throw new IOException();
            return reply;
        }
    }
}
