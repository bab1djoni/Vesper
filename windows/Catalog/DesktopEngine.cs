using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Vesper;

// One engine per page. Rust selects sources and assembles cards. The Windows
// transport retains its in-flight request sharing, disk cache and image probes.
internal static class DesktopEngine
{
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    internal static async Task<JsonElement> RunAsync(object command, CancellationToken ct,
        IProgress<IReadOnlyList<Film>>? preview = null)
    {
        ct.ThrowIfCancellationRequested();
        string name = OperatingSystem.IsWindows() ? "vesper-engine.exe" : "vesper-engine";
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, name), "desktop-v1")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false)
        };
        if (CatalogHttp.NetworkOverride == null)
            start.Environment["VESPER_CATALOG_CACHE"] = Path.GetFullPath(CatalogHttp.CacheRoot);
        else start.Environment.Remove("VESPER_CATALOG_CACHE");
        using var engine = Process.Start(start) ?? throw new IOException();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromSeconds(40));
        var token = lifetime.Token;
        using var registration = token.Register(() =>
        {
            try { if (!engine.HasExited) engine.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        var input = engine.StandardInput.BaseStream;
        using var writer = new SemaphoreSlim(1);
        var pending = new List<Task>();
        try
        {
            await input.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(command, Options), token).ConfigureAwait(false);
            await input.WriteAsync(new byte[] { 10 }, token).ConfigureAwait(false);
            await input.FlushAsync(token).ConfigureAwait(false);
            while (await engine.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is string line)
            {
                token.ThrowIfCancellationRequested();
                using var doc = JsonDocument.Parse(line);
                var value = doc.RootElement;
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
                return value.Clone();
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
                    string result = await CatalogHttp.GetAsync(url, fetch, token).ConfigureAwait(false);
                    if (Encoding.UTF8.GetByteCount(result) <= 4 << 20) body = Encoding.UTF8.GetBytes(result);
                }
            }
            catch (Exception) when (!token.IsCancellationRequested) { /* Empty reply signals a failed source. */ }
            catch (Exception) { return; }
            try
            {
                await writer.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    byte[] header = new byte[8];
                    BinaryPrimitives.WriteUInt32BigEndian(header, id);
                    BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), body.Length);
                    await input.WriteAsync(header, token).ConfigureAwait(false);
                    await input.WriteAsync(body, token).ConfigureAwait(false);
                    await input.FlushAsync(token).ConfigureAwait(false);
                }
                finally { writer.Release(); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (IOException) { lifetime.Cancel(); }
        }
    }
}
