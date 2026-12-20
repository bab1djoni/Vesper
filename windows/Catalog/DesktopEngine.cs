using System.IO;
using System.Text.Json;

namespace Vesper;

// Rust owns both cache layers. Windows supplies HTTP and image probes.
internal static class DesktopEngine
{
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    internal static async Task<JsonElement> RunAsync(object command, CancellationToken ct,
        IProgress<IReadOnlyList<Film>>? preview = null)
    {
        ct.ThrowIfCancellationRequested();
        using var worker = EngineWorker.Rent(cache: Path.GetFullPath(CatalogHttp.CacheRoot));
        JsonElement? result = null;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromSeconds(40));
        var token = lifetime.Token;
        using var registration = token.Register(worker.Stop);
        using var writer = new SemaphoreSlim(1);
        var pending = new List<Task>();
        try
        {
            await worker.SendAsync(JsonSerializer.SerializeToUtf8Bytes(command, Options), token).ConfigureAwait(false);
            while (await worker.Child.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is string line)
            {
                token.ThrowIfCancellationRequested();
                using var doc = JsonDocument.Parse(line);
                var value = doc.RootElement;
                if (value.TryGetProperty("end", out var end) && end.GetBoolean())
                {
                    if (result == null) throw new IOException();
                    registration.Dispose();
                    worker.Complete = pending.All(task => task.IsCompletedSuccessfully);
                    return result.Value;
                }
                if (value.TryGetProperty("fetch", out var id))
                {
                    pending.Add(ReplyAsync(id.GetUInt32(), value.GetProperty("kind").GetString()!,
                        value.GetProperty("url").GetString()!));
                    continue;
                }
                if (value.TryGetProperty("preview", out var early) && early.GetBoolean())
                {
                    preview?.Report(value.GetProperty("items").Deserialize<Film[]>(Options)!);
                    continue;
                }
                if (value.TryGetProperty("error", out _)) throw new IOException();
                result = value.Clone();
            }
            throw new IOException();
        }
        finally
        {
            lifetime.Cancel();
            await Task.WhenAll(pending).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }

        async Task ReplyAsync(uint id, string kind, string url)
        {
            byte[] body = [];
            try
            {
                if (kind == "Image")
                    body = [(byte)(await CatalogHttp.ImageOkAsync(url, token).ConfigureAwait(false) ? '1' : '0')];
                else if (Enum.TryParse<CatalogFetchKind>(kind, out var fetch))
                {
                    byte[] result = await CatalogHttp.GetAsync(url, fetch, token).ConfigureAwait(false);
                    if (result.Length <= 4 << 20) body = result;
                }
            }
            catch (Exception) when (!token.IsCancellationRequested) { /* Empty reply signals a failed source. */ }
            catch (Exception) { return; }
            try
            {
                await writer.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    await worker.SendAsync(body, token, id).ConfigureAwait(false);
                }
                finally { writer.Release(); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (IOException) { lifetime.Cancel(); }
        }
    }
}
