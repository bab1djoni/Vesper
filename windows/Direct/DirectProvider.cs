using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Vesper.CatalogText;

namespace Vesper;

// Provider IDs belong to the engine. Keep the existing desktop names in saved preferences.
internal sealed class DirectProvider : IVideoProvider
{
    internal static readonly DirectProvider Rutube = new("rutube", "RUTUBE", 18);
    internal static readonly DirectProvider Ok = new("ok", "ОК", 10);
    internal static readonly DirectProvider Mosfilm = new("mosfilm", "Мосфильм", 15);
    internal static readonly DirectProvider Archive = new("archive", "Internet Archive", 12);
    internal static readonly DirectProvider Commons = new("commons", "Wikimedia Commons", 10);

    private readonly string id;
    public string Name { get; }
    public TimeSpan Timeout { get; }

    private DirectProvider(string id, string name, int timeout)
    {
        this.id = id;
        Name = name;
        Timeout = TimeSpan.FromSeconds(timeout);
    }

    public bool Supports(VideoRequest request) => id switch
    {
        "mosfilm" => !request.Series && request.Year >= 1924
            && request.Title.Any(c => c is >= 'А' and <= 'я' or 'ё' or 'Ё'),
        "archive" or "commons" => !request.Series && request.Year > 0,
        _ => true
    };

    internal static JsonObject Request(string provider, VideoRequest query, VideoSource? source = null)
    {
        var request = new JsonObject
        {
            ["op"] = "provider", ["provider"] = provider, ["mode"] = source == null ? "find" : "extract",
            ["userAgent"] = DownloadHttp.UserAgent,
            ["query"] = new JsonObject
            {
                ["filmId"] = query.FilmId, ["title"] = query.Title, ["original"] = query.Original,
                ["year"] = query.Year, ["season"] = query.Season, ["episode"] = query.Episode,
                ["minutes"] = query.Minutes, ["poster"] = query.Poster
            }
        };
        if (source != null)
            request["source"] = new JsonObject
            {
                ["provider"] = provider, ["key"] = source.Key, ["voice"] = source.Voice,
                ["seconds"] = source.DurationSeconds, ["channel"] = source.Channel
            };
        return request;
    }

    public Task<IReadOnlyList<VideoSource>> FindAsync(VideoRequest request, CancellationToken ct) =>
        SearchAsync(this, request, ct);

    internal static Task<IReadOnlyList<VideoSource>> FindMobileAsync(VideoRequest request, CancellationToken ct) =>
        SearchAsync(null, request, ct);

    private static async Task<IReadOnlyList<VideoSource>> SearchAsync(DirectProvider? provider, VideoRequest query,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (provider == null ? query.Year <= 0 : !provider.Supports(query)) return [];
        using var reply = await ProviderEngine.CallAsync(Request(provider?.id ?? "mobile", query), ct).ConfigureAwait(false);
        return ReadSources(provider, query, reply.RootElement);
    }

    internal static VideoSource[] ReadSources(DirectProvider? provider, VideoRequest query, JsonElement reply)
    {
        if (!TryProp(reply, "sources", out var rows) || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 64)
            throw new InvalidDataException();
        var result = new List<VideoSource>();
        foreach (var row in rows.EnumerateArray())
        {
            string owner = Str(row, "provider"), key = Str(row, "key");
            // Mobile search only contributes publication IDs for the registered OK and RUTUBE extractors.
            var target = provider ?? (owner switch { "ok" => Ok, "rutube" => Rutube, _ => null });
            if (target == null || target.id != owner || key.Length is 0 or > 128 || key.Contains("://")) continue;
            result.Add(new(query, target.Name, key, Str(row, "voice"), Int(row, "seconds"), Str(row, "channel")));
        }
        return result.ToArray();
    }

    public async Task<IReadOnlyList<StreamOption>> ExtractAsync(VideoSource source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (source.Provider != Name || !Supports(source.Request)) return [];
        using var reply = await ProviderEngine.CallAsync(Request(id, source.Request, source), ct).ConfigureAwait(false);
        return ReadStreams(source, reply.RootElement);
    }

    internal StreamOption[] ReadStreams(VideoSource source, JsonElement reply)
    {
        if (!TryProp(reply, "streams", out var rows) || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 64)
            throw new InvalidDataException();
        string label = id switch
        {
            "rutube" or "mosfilm" => source.Channel.Length == 0 ? Rutube.Name : $"{Rutube.Name} · {source.Channel}",
            "commons" => $"{Name} · WebM",
            _ => $"{Name} · MP4"
        };
        var streams = new List<StreamOption>();
        foreach (var row in rows.EnumerateArray())
        {
            if (Str(row, "provider") != id || Str(row, "key") != source.Key) continue;
            string url = Str(row, "url"), voice = Str(row, "voice");
            if (source.Voice.Length > 0 && !source.Voice.Equals(voice, StringComparison.OrdinalIgnoreCase)) continue;
            int height = Int(row, "height");
            if (height is < 1 or > 4320 || !Allowed(url)) continue;
            streams.Add(new(label, url, height, voice) { StreamSeconds = Int(row, "seconds"), RuntimeRank = Int(row, "rank") });
        }
        return streams.ToArray();
    }

    private bool Allowed(string url)
    {
        if (!DownloadSources.TryValidateOnlineUrl(url, out var kind, out var uri, out _)) return false;
        string host = uri.IdnHost;
        return id switch
        {
            "ok" => DownloadSources.IsOkVideoFile(uri),
            "archive" => kind == OnlineDownloadKind.DirectMp4 && host.EndsWith(".archive.org", StringComparison.Ordinal),
            "commons" => kind == OnlineDownloadKind.DirectWebM,
            "rutube" or "mosfilm" => kind == OnlineDownloadKind.Hls && (host is "rutube.ru" or "rtbcdn.ru"
                || host.EndsWith(".rutube.ru", StringComparison.Ordinal) || host.EndsWith(".rtbcdn.ru", StringComparison.Ordinal)),
            _ => false
        };
    }
}
