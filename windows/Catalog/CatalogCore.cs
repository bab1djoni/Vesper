using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Vesper;

/// <summary>One offline process per page. No network settings, cache paths or player state on the wire.</summary>
internal static class CatalogCore
{
    private const int Limit = 16 << 20;
    private static readonly SemaphoreSlim Workers = new(4, 4);

    internal static JsonElement Call(string op, Action<Utf8JsonWriter> fields, CancellationToken ct = default)
        => CallAsync(op, fields, ct).GetAwaiter().GetResult();

    internal static async Task<JsonElement> CallAsync(string op, Action<Utf8JsonWriter> fields, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var request = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(request, new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            json.WriteString("op", op);
            fields(json);
            json.WriteEndObject();
        }
        var result = await ExchangeAsync((byte)'B', request.WrittenMemory, Limit, ct).ConfigureAwait(false);
        using var document = JsonDocument.Parse(result);
        return document.RootElement.Clone();
    }

    private static readonly AsyncLocal<Session?> Current = new();

    internal static void MarkStale()
    {
        if (Current.Value is { } session) session.Stale = true;
    }

    internal static bool UsedStale => Current.Value?.Stale == true;

    internal static IDisposable BeginPage()
    {
        var session = new Session(Current.Value);
        Current.Value = session;
        return session;
    }

    internal static async Task<ReadOnlyMemory<byte>> ExchangeAsync(
        byte op, ReadOnlyMemory<byte> data, int limit, CancellationToken ct)
    {
        if (data.Length > limit) throw new InvalidDataException("Слишком большой запрос каталога");
        using var single = Current.Value == null ? new Session(null) : null;
        var session = Current.Value ?? single!;
        var reply = await session.SendAsync(op, data, limit, ct).ConfigureAwait(false);
        if (reply.IsEmpty) throw new InvalidDataException("Движок отклонил запрос каталога");
        return reply;
    }

    private sealed class Session(Session? parent) : IDisposable
    {
        private readonly SemaphoreSlim gate = new(1, 1);
        private readonly object sync = new();
        private Process? engine;
        internal volatile bool Stale;
        private bool disposed;

        private async Task<Process> OpenAsync(CancellationToken ct)
        {
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (engine is { HasExited: false }) return engine;
                Close();
            }
            await Workers.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                lock (sync)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    string name = OperatingSystem.IsWindows() ? "vesper-engine.exe" : "vesper-engine";
                    return engine = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, name), "catalog-v1")
                    {
                        UseShellExecute = false, CreateNoWindow = true,
                        RedirectStandardInput = true, RedirectStandardOutput = true,
                    }) ?? throw new IOException("Не удалось запустить движок");
                }
            }
            catch
            {
                Workers.Release();
                throw;
            }
        }

        private static void Stop(Process child)
        {
            try { if (!child.HasExited) child.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        }

        internal async Task<ReadOnlyMemory<byte>> SendAsync(
            byte op, ReadOnlyMemory<byte> data, int limit, CancellationToken ct)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                Process child = await OpenAsync(ct).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(6));
                var token = timeout.Token;
                byte[] reply;
                using (token.Register(() => Stop(child)))
                {
                    var input = child.StandardInput.BaseStream;
                    var output = child.StandardOutput.BaseStream;
                    var header = new byte[5];
                    header[0] = op;
                    BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), data.Length);
                    await input.WriteAsync(header, token).ConfigureAwait(false);
                    await input.WriteAsync(data, token).ConfigureAwait(false);
                    await input.FlushAsync(token).ConfigureAwait(false);
                    await output.ReadExactlyAsync(header.AsMemory(0, 4), token).ConfigureAwait(false);
                    int length = BinaryPrimitives.ReadInt32BigEndian(header);
                    if (length < 0 || length > limit) throw new InvalidDataException("Неверная длина ответа каталога");
                    reply = new byte[length];
                    await output.ReadExactlyAsync(reply, token).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                return reply;
            }
            catch
            {
                lock (sync) Close();
                ct.ThrowIfCancellationRequested();
                throw;
            }
            finally { gate.Release(); }
        }

        private void Close()
        {
            if (engine == null) return;
            try
            {
                engine.StandardInput.Close();
                engine.StandardOutput.Close();
                if (!engine.WaitForExit(150)) Stop(engine);
            }
            catch (IOException) { Stop(engine); }
            finally
            {
                engine.Dispose();
                engine = null;
                Workers.Release();
            }
        }

        public void Dispose()
        {
            if (Current.Value == this) Current.Value = parent;
            lock (sync)
            {
                disposed = true;
                Close();
            }
        }
    }

    internal static void WriteFilter(Utf8JsonWriter w, CatalogFilter f)
    {
        w.WriteStartObject("filter");
        w.WriteNumber("start", f.Start);
        w.WriteNumber("end", f.End);
        w.WriteNumber("rating", f.Rating);
        w.WriteNumber("sort", f.Sort);
        w.WriteBoolean("fresh", f.Fresh);
        Strings(w, "include", f.Include);
        Strings(w, "exclude", f.Exclude);
        Strings(w, "yes", f.Yes);
        Strings(w, "no", f.No);
        w.WriteEndObject();
    }

    private static void Strings(Utf8JsonWriter w, string field, string[]? values)
    {
        if (values is not { Length: > 0 }) return;
        w.WriteStartArray(field);
        foreach (var value in values)
            if (!string.IsNullOrWhiteSpace(value)) w.WriteStringValue(value);
        w.WriteEndArray();
    }

    internal static void WriteItems(Utf8JsonWriter w, IEnumerable<Film> films, Func<string,bool>? watched = null)
    {
        w.WriteStartArray("items");
        foreach (var film in films)
        {
            w.WriteStartObject();
            w.WriteString("id", film.Id);
            w.WriteString("title", film.Title);
            w.WriteString("original", film.Original);
            w.WriteNumber("year", film.Year);
            w.WriteBoolean("series", film.Series);
            w.WriteBoolean("anime", film.Anime);
            w.WriteNumber("shiki", film.Shiki);
            w.WriteNumber("liberty", film.Liberty);
            w.WriteBoolean("poster", !string.IsNullOrWhiteSpace(film.Poster));
            w.WriteBoolean("backdrop", !string.IsNullOrWhiteSpace(film.Backdrop));
            w.WriteNumber("rating", film.Rating);
            Strings(w, "genres", film.Genres);
            Strings(w, "countries", film.Countries);
            if (watched != null) w.WriteBoolean("watched", watched(film.Id));
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    internal static List<T> Select<T>(JsonElement reply, IReadOnlyList<T> rows)
    {
        var selected = new List<T>();
        var seen = new HashSet<int>();
        foreach (var field in reply.GetProperty("indices").EnumerateArray())
        {
            int index = field.GetInt32();
            if ((uint)index >= (uint)rows.Count || !seen.Add(index)) throw new InvalidDataException();
            selected.Add(rows[index]);
        }
        return selected;
    }

    internal static async Task<List<Film>> FilterAsync(
        IReadOnlyList<Film> films, CatalogFilter filter, Func<string,bool>? watched, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (films.Count == 0 || (filter.Count == 0 && filter.Sort == 0)) return films.ToList();
        var reply = await CallAsync("filter", w =>
        {
            WriteFilter(w, filter);
            WriteItems(w, films, filter.Fresh ? watched : null);
        }, ct).ConfigureAwait(false);
        return Select(reply, films);
    }
}
