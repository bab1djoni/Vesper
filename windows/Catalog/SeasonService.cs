using System.Text.Json;

namespace Vesper;

/// <summary>
/// Real season and episode lists from public zona.plus series pages.
/// Zona ids bind directly; release-feed series bind only through a unique exact title/year match.
/// </summary>
internal static class SeasonService
{
    private const int MaxSeasons = 999;
    internal static Task<IReadOnlyList<int>> SeasonsAsync(Film film, CancellationToken ct) =>
        LoadGuideAsync(film, null, ct);

    internal static Task<IReadOnlyList<int>> EpisodesAsync(Film film, int season, CancellationToken ct) =>
        LoadGuideAsync(film, season, ct);

    private static async Task<IReadOnlyList<int>> LoadGuideAsync(Film film, int? season, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (season is < 1 or > MaxSeasons) return Array.Empty<int>();
        try
        {
            if (film == null || !film.Series || film.Anime) return Array.Empty<int>();
            string kind = season.HasValue ? "episodes" : "seasons";
            JsonElement result = await DesktopEngine.RunAsync(new { op = "guide", transport = "client", film, season }, ct)
                .ConfigureAwait(false);
            int[] numbers = result.GetProperty(kind).EnumerateArray()
                .Select(row => season.HasValue ? row.GetProperty("number").GetInt32() : row.GetInt32()).ToArray();
            return Array.AsReadOnly(numbers);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Array.Empty<int>();
        }
    }
}
