namespace Vesper;

/// <summary>
/// Resolves Russian-dubbed anime streams on demand from AniLiberty, AnimeVost or StudioMir (TSM).
/// Playback URLs are never persisted.
/// </summary>
public static class AnimeService
{
    private static readonly IReadOnlyList<StreamOption> Empty = Array.Empty<StreamOption>();
    private static readonly AniLibertyProvider AniLiberty = new();
    private static readonly AnimeVostProvider AnimeVost = new();
    private static readonly StudioMirProvider StudioMir = new();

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
        else if (episode != 0)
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
                if (!film.Series) return Empty;
                return await StudioMir.ResolveAsync(film, episode, ct).ConfigureAwait(false);
            default:
                return Empty;
        }
    }

    internal static void ClearCaches()
    {
        AniLiberty.Clear();
        AnimeVost.Clear();
        StudioMir.Clear();
    }
}
