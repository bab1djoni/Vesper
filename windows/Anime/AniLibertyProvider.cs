using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vesper;

/// <summary>Resolves a public, available AniLiberty film or episode on demand.</summary>
internal sealed class AniLibertyProvider
{
    private readonly Func<string, CancellationToken, Task<string>> exchange;
    private readonly SharedRequests<IReadOnlyList<StreamOption>> cache = new("anime", rows => rows.Count > 0);

    internal AniLibertyProvider() : this((request, ct) => ProviderEngine.ExchangeAsync(request, ct,
        PlaybackCore.Call(new { op = "provider.policy", provider = "aniliberty" }).GetProperty("seconds").GetInt32())) { }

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
        return await cache.ResolveAsync(request, ct, async token =>
        {
            string reply = await exchange(request, token).ConfigureAwait(false);
            return ParseStreams(reply);
        }, "aniliberty").ConfigureAwait(false);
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

    internal static bool VideoAllowed(string? url) =>
        PlaybackCore.Call(new { op = "provider.url", provider = "aniliberty", url }).GetProperty("allowed").GetBoolean();
}
