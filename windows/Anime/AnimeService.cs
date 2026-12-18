namespace Vesper;

/// <summary>
/// Resolves Russian-dubbed anime streams on demand.
/// Playback URLs are never persisted.
/// </summary>
public static class AnimeService
{
    private static readonly IReadOnlyList<StreamOption> Empty = Array.Empty<StreamOption>();
    private static readonly AniLibertyProvider AniLiberty = new();
    private static readonly AnimeVostProvider AnimeVost = new();
    private static readonly StudioMirProvider StudioMir = new();
    private static readonly SameBandProvider SameBand = new();
    private static readonly AniMediaProvider AniMedia = new();
    private static readonly AniDubProvider AniDub = new();

    internal static bool SeriesOnly(string provider) => provider is "tsm" or "sameband" or "animedia";

    internal static Task<StreamOption?> PrepareAniDubAsync(StreamOption selected, string userAgent, CancellationToken ct)
        => AniDub.PrepareAsync(selected, userAgent, ct);

    public static async Task<IReadOnlyList<StreamOption>> ResolveAsync(
        Film film,
        int episode,
        string provider,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (film == null || !film.Anime) return Empty;
        string name = (provider ?? string.Empty).Trim().ToLowerInvariant();
        if (name.Length == 0) return Empty;
        if (film.Series)
        {
            if (episode < 1 || episode > 99999) return Empty;
        }
        else if (episode != 0 || SeriesOnly(name))
        {
            return Empty;
        }

        switch (name)
        {
            case "aniliberty":
                return await AniLiberty.ResolveAsync(film, episode, ct).ConfigureAwait(false);
            case "animevost":
                return await AnimeVost.ResolveAsync(film, episode, ct).ConfigureAwait(false);
            case "tsm":
                return await StudioMir.ResolveAsync(film, episode, ct).ConfigureAwait(false);
            case "sameband":
                return await SameBand.ResolveAsync(film, episode, ct).ConfigureAwait(false);
            case "animedia":
                return await AniMedia.ResolveAsync(film, episode, ct).ConfigureAwait(false);
            case "anidub":
                return await AniDub.ResolveAsync(film, episode, ct).ConfigureAwait(false);
            default:
                return Empty;
        }
    }

    internal static void ClearCaches()
    {
        AniLiberty.Clear();
        AnimeVost.Clear();
        StudioMir.Clear();
        SameBand.Clear();
        AniMedia.Clear();
        AniDub.Clear();
    }
}
