using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vesper;

/// <summary>Resolves a public, available AniLiberty film or episode on demand.</summary>
internal sealed class AniLibertyProvider
{
    private static readonly Regex HostPattern = new(
        @"\A(?:[a-zA-Z0-9-]+\.)*(?:libria\.fun|aniliberty\.top|anilibria\.top)\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly Func<string, CancellationToken, Task<string>> exchange;
    private readonly AnimeCache cache = new();

    internal AniLibertyProvider() : this(RunEngineAsync) { }

    internal AniLibertyProvider(Func<string, CancellationToken, Task<string>> exchange)
    {
        this.exchange = exchange ?? throw new ArgumentNullException(nameof(exchange));
    }

    internal void Clear() => cache.Clear();

    internal async Task<IReadOnlyList<StreamOption>> ResolveAsync(Film film, int episode, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (film == null || !film.Anime) return [];
        if (film.Series ? episode is < 1 or > 99999 : episode != 0) return [];
        string title = AnimeText.Clean(film.Title);
        if (film.Liberty <= 0 && (film.Shiki <= 0 || title.Length is 0 or > 180)) return [];

        string request = new JsonObject
        {
            ["op"] = "aniliberty",
            ["query"] = new JsonObject
            {
                ["title"] = title,
                ["anime"] = true,
                ["year"] = film.Year,
                ["season"] = film.Series ? Math.Max(1, film.Season) : 0,
                ["episode"] = episode,
                ["shiki"] = film.Shiki,
                ["liberty"] = film.Liberty
            }
        }.ToJsonString();
        if (cache.TryGet(request, out var cached)) return cached;

        string reply = await exchange(request, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var options = ParseStreams(reply);
        cache.Set(request, options);
        return options;
    }

    private static IReadOnlyList<StreamOption> ParseStreams(string reply)
    {
        try
        {
            using var document = JsonDocument.Parse(reply);
            var root = document.RootElement;
            if (AnimeText.Has(root, "error")) throw new IOException("AniLiberty не отвечает");
            if (!AnimeText.TryGetProperty(root, "streams", out var rows) ||
                rows.ValueKind != JsonValueKind.Array) return [];

            List<StreamOption> options = new(3);
            foreach (var row in rows.EnumerateArray())
            {
                if (!AnimeText.TryGetProperty(row, "height", out var value) ||
                    value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int height) ||
                    height is not (1080 or 720 or 480)) continue;
                string url = AnimeText.Str(row, "url");
                if (!VideoAllowed(url) || options.Any(option => option.Height == height)) continue;
                options.Add(new StreamOption(height + "p", url, height, "AniLiberty"));
            }
            options.Sort((a, b) => b.Height.CompareTo(a.Height));
            return options.AsReadOnly();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static async Task<string> RunEngineAsync(string request, CancellationToken ct)
    {
        string name = OperatingSystem.IsWindows() ? "vesper-engine.exe" : "vesper-engine";
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, name))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8
        };
        using var engine = new Process { StartInfo = start };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(14));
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
            engine.StandardInput.Close();

            // One reply per process. Bound the read even if the engine never writes a newline.
            char[] buffer = new char[32 * 1024];
            int count = await engine.StandardOutput.ReadBlockAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (count == 0 || count == buffer.Length) throw new IOException();
            await engine.WaitForExitAsync(token).ConfigureAwait(false);
            if (engine.ExitCode != 0) throw new IOException();
            return new string(buffer, 0, count);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw new IOException("AniLiberty не отвечает", ex);
        }
        finally
        {
            Stop();
        }
    }

    /// <summary>HTTPS HLS on an AniLiberty-owned host; query strings are part of the live CDN URLs.</summary>
    internal static bool VideoAllowed(string? url)
    {
        if (string.IsNullOrEmpty(url) || url.Length > 4096) return false;
        if (!url.StartsWith("https://", StringComparison.Ordinal)) return false;
        foreach (char c in url)
            if (c <= 0x20 || c == 0x7f || c == '\\' || c == '#')
                return false;
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)) return false;
            if (!string.Equals(uri.Scheme, "https", StringComparison.Ordinal)) return false;
            int authorityEnd = url.IndexOfAny(new[] { '/', '?', '#' }, "https://".Length);
            string authority = authorityEnd < 0
                ? url.Substring("https://".Length)
                : url.Substring("https://".Length, authorityEnd - "https://".Length);
            if (authority.Length == 0 || authority.Contains('@') || authority.Contains(':')) return false;
            if (uri.UserInfo.Length != 0 || uri.Port != 443) return false;
            string host = uri.Host;
            if (string.IsNullOrEmpty(host) || !HostPattern.IsMatch(host)) return false;
            if (!string.Equals(authority, host, StringComparison.OrdinalIgnoreCase)) return false;
            int pathStart = "https://".Length + authority.Length;
            int pathEnd = url.IndexOfAny(new[] { '?', '#' }, pathStart);
            string rawPath = pathEnd < 0 ? url[pathStart..] : url[pathStart..pathEnd];
            if (rawPath.Length == 0) return false;
            string decodedPath = Uri.UnescapeDataString(rawPath);
            if (!decodedPath.EndsWith(".m3u8", StringComparison.Ordinal)) return false;
            if (decodedPath.Contains("..", StringComparison.Ordinal) ||
                decodedPath.Contains('\\') ||
                decodedPath.Contains('\0'))
                return false;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
