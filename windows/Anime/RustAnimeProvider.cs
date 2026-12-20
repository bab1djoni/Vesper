using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vesper;

/// <summary>Converts engine streams to desktop options. Playback URLs stay in memory.</summary>
internal sealed class RustAnimeProvider(Func<JsonObject, CancellationToken, Task<JsonDocument>> exchange)
{
    private readonly SharedRequests<IReadOnlyList<StreamOption>> cache = new("anime", rows => rows.Count > 0);

    internal void Clear() => cache.Clear();

    internal async Task<IReadOnlyList<StreamOption>> ResolveAsync(
        Film film, int episode, string provider, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (film == null || !film.Anime || film.Year is < 1900 or > 2100) return [];
        var policy = PlaybackCore.Call(new { op = "provider.policy", provider, film.Series, film.Season });
        if (!policy.GetProperty("anime").GetBoolean() || !policy.GetProperty("allowed").GetBoolean()) return [];
        if (film.Series ? episode is < 1 or > 99999 || film.Season is < 1 or > 999 : episode != 0) return [];
        string title = AnimeText.Clean(film.Title);
        if (title.Length is 0 or > 180) return [];

        var request = new JsonObject
        {
            ["op"] = "provider",
            ["mode"] = "resolve",
            ["provider"] = provider,
            ["userAgent"] = VideoRequest.UserAgent,
            ["query"] = new JsonObject
            {
                ["filmId"] = film.Id,
                ["title"] = title,
                ["original"] = AnimeText.Clean(film.Original),
                ["year"] = film.Year,
                ["season"] = film.Series ? film.Season : 0,
                ["episode"] = episode,
                ["episodes"] = film.Episodes,
                ["shiki"] = film.Shiki,
                ["liberty"] = film.Liberty
            }
        };
        return await cache.ResolveAsync(request.ToJsonString(), ct, async token =>
        {
            using var reply = await exchange(request, token).ConfigureAwait(false);
            return ParseStreams(reply.RootElement, provider);
        }, provider).ConfigureAwait(false);
    }

    internal async Task<StreamOption?> PrepareAniDubAsync(StreamOption selected, string userAgent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (selected.AniDubMaster is not { } path ||
            selected.Height is < 1 or > 4320 || !Allowed("anidub", selected.Url, path)) return null;

        // The engine refreshes the master and verifies the selected playlist with the playback user agent.
        var request = new JsonObject
        {
            ["op"] = "provider", ["mode"] = "refresh", ["provider"] = "anidub",
            ["master"] = path, ["height"] = selected.Height, ["userAgent"] = userAgent
        };
        try
        {
            using var reply = await exchange(request, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var rows = ParseStreams(reply.RootElement, "anidub");
            return rows.Count == 1 && rows[0].Height == selected.Height && rows[0].AniDubMaster == path
                ? rows[0] : null;
        }
        catch (IOException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static IReadOnlyList<StreamOption> ParseStreams(JsonElement root, string provider)
    {
        if (AnimeText.Has(root, "error")) throw new IOException("Источник не отвечает");
        if (!AnimeText.TryGetProperty(root, "streams", out var rows) ||
            rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 64) return [];

        List<StreamOption> options = [];
        foreach (var row in rows.EnumerateArray())
        {
            if (AnimeText.Str(row, "provider") != provider ||
                !AnimeText.TryGetProperty(row, "height", out var value) ||
                value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int height) ||
                height is < 1 or > 4320) continue;
            string url = AnimeText.Str(row, "url");
            string master = AnimeText.Str(row, "master");
            string voice = AnimeText.Str(row, "voice");
            if (voice.Length is 0 or > 100 || !Allowed(provider, url, master) ||
                options.Any(o => o.Url == url)) continue;
            string label = provider switch
            {
                "animego" => "Плеер сайта · Авто",
                "sameband" => "SameBand",
                "animedia" => "AniMedia",
                "anidub" => "AniDUB",
                _ => height + "p"
            };
            options.Add(new(label, url, height, voice)
            {
                AnimeProvider = provider,
                AniDubMaster = provider == "anidub" ? master : null,
                ResolvedAt = Environment.TickCount64
            });
        }
        options.Sort((a, b) => b.Height.CompareTo(a.Height));
        return options.AsReadOnly();
    }

    private static bool Allowed(string provider, string url, string master) =>
        PlaybackCore.Call(new { op = "provider.url", provider, url, master }).GetProperty("allowed").GetBoolean();
}
