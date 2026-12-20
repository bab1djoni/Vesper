using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vesper;

internal static class ProviderEngine
{
    internal static async Task<JsonDocument> CallAsync(JsonObject request, CancellationToken ct, int seconds)
    {
        string reply = await ExchangeAsync(request.ToJsonString(), ct, seconds).ConfigureAwait(false);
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

    internal static async Task<string> ExchangeAsync(string request, CancellationToken ct, int timeoutSeconds)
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
            var output = worker.Child.StandardOutput;
            string reply = await output.ReadLineAsync(token).ConfigureAwait(false) ?? throw new IOException();
            if (reply.Length > 4 << 20 || await output.ReadLineAsync(token).ConfigureAwait(false) != "{\"end\":true}")
                throw new IOException();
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
}
