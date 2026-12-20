using System.Text.Json;

namespace Vesper;

internal sealed record CatalogPage(IReadOnlyList<Film> Items, bool HasMore)
{
    // Previously saved pages have no source status. Rust only stores complete pages.
    public bool AllOk { get; init; } = true;
    public bool Cacheable { get; init; } = true;
}

public static class CatalogService
{
    public static async Task<IReadOnlyList<Film>> LoadAsync(string section, string query, CancellationToken ct)
    {
        try
        {
            var page = await LoadPageAsync(section, query, 1, new CatalogFilter(), ct).ConfigureAwait(false);
            return page.Items;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return []; }
    }

    internal static async Task<CatalogPage> LoadPageAsync(
        string section, string query, int page, CatalogFilter filter, CancellationToken ct,
        IProgress<IReadOnlyList<Film>>? preview = null)
    {
        ct.ThrowIfCancellationRequested();
        string name = (section ?? "").Trim().ToLowerInvariant();
        if (name is not ("home" or "movies" or "series" or "anime" or "anime-movies" or "anime-series" or "search"))
            return new CatalogPage([], false);
        var result = await DesktopEngine.RunAsync(new
        {
            op = "catalog", transport = "client", section = name, query, page,
            filter = filter ?? new CatalogFilter(), latest = DateTime.Now.Year + 2,
            clientCards = CatalogHttp.NetworkOverride != null
        }, ct, preview).ConfigureAwait(false);
        var decoded = result.Deserialize<CatalogPage>(DesktopEngine.Options);
        return decoded?.Items != null ? decoded : throw new IOException("Каталог недоступен");
    }
}
