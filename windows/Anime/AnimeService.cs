namespace Vesper;

/// <summary>Resolves Russian-dubbed anime streams on demand.</summary>
public static class AnimeService
{
    private static readonly AniLibertyProvider AniLiberty = new();
    private static readonly RustAnimeProvider Providers = new(ProviderEngine.CallAsync);

    internal static bool SeriesOnly(string provider) => provider is "tsm" or "sameband" or "animedia";

    internal static Task<StreamOption?> PrepareAniDubAsync(StreamOption selected, string userAgent, CancellationToken ct)
        => Providers.PrepareAniDubAsync(selected, userAgent, ct);

    public static Task<IReadOnlyList<StreamOption>> ResolveAsync(
        Film film, int episode, string provider, CancellationToken ct)
    {
        string name = (provider ?? string.Empty).Trim().ToLowerInvariant();
        return name == "aniliberty"
            ? AniLiberty.ResolveAsync(film, episode, ct)
            : Providers.ResolveAsync(film, episode, name, ct);
    }

    internal static void ClearCaches()
    {
        AniLiberty.Clear();
        Providers.Clear();
    }
}
