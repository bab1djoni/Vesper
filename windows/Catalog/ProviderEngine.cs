using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vesper;

// One JSON command, optionally followed by the AniLiberty document from the open card.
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
            if (error.ValueKind == JsonValueKind.String && error.ValueEquals("legal"))
            {
                doc.Dispose();
                throw new HttpRequestException("Просмотр недоступен", null, HttpStatusCode.UnavailableForLegalReasons);
            }
        }
        doc.Dispose();
        throw new IOException("Не удалось получить видео");
    }

    internal static async Task<string> ExchangeAsync(string request, CancellationToken ct, int timeoutSeconds, byte[]? release = null)
    {
        ct.ThrowIfCancellationRequested();
        if (release != null)
        {
            if (release.Length is 0 or > (4 << 20)) throw new InvalidDataException();
            var command = JsonNode.Parse(request)!.AsObject();
            command["releaseBytes"] = release.Length;
            request = command.ToJsonString();
        }
        if (Encoding.UTF8.GetByteCount(request) + Environment.NewLine.Length > 65536)
            throw new IOException("Слишком большой запрос к видеосервису");
        string name = OperatingSystem.IsWindows() ? "vesper-engine.exe" : "vesper-engine";
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, name))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        using var engine = new Process { StartInfo = start };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var token = limit.Token;

        void Stop()
        {
            try { if (!engine.HasExited) engine.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        }

        try
        {
            if (!engine.Start()) throw new IOException();
            using var stop = token.Register(Stop);
            engine.BeginErrorReadLine();
            await engine.StandardInput.WriteLineAsync(request.AsMemory(), token).ConfigureAwait(false);
            if (release != null)
            {
                await engine.StandardInput.FlushAsync(token).ConfigureAwait(false);
                await engine.StandardInput.BaseStream.WriteAsync(release, token).ConfigureAwait(false);
            }
            engine.StandardInput.Close();

            const int maxReply = 256 << 10;
            var bytes = new ArrayBufferWriter<byte>(4096);
            using var output = engine.StandardOutput;
            while (true)
            {
                var chunk = bytes.GetMemory(1);
                int count = await output.BaseStream.ReadAsync(
                    chunk[..Math.Min(chunk.Length, maxReply + 1 - bytes.WrittenCount)], token).ConfigureAwait(false);
                if (count == 0) break;
                bytes.Advance(count);
                if (bytes.WrittenCount > maxReply) throw new IOException();
            }
            await engine.WaitForExitAsync(token).ConfigureAwait(false);
            if (engine.ExitCode != 0 || bytes.WrittenCount == 0) throw new IOException();
            return Encoding.UTF8.GetString(bytes.WrittenSpan);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw new IOException("Видеосервис не отвечает", ex);
        }
        finally { Stop(); }
    }
}
