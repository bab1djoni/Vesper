namespace Vesper;

internal static class CatalogFilterNames
{
    private static readonly Dictionary<string, string> GenreAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Короткий метр"] = "Короткометражка",
        ["Короткометражка"] = "Короткометражка",
        ["Реалити"] = "Реальное ТВ",
        ["Реальное ТВ"] = "Реальное ТВ",
    };

    private static readonly Dictionary<string, string> CountryAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Южная Корея"] = "Корея Южная",
        ["Корея Южная"] = "Корея Южная",
    };

    private static readonly Dictionary<string, string> CountryLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Корея Южная"] = "Южная Корея",
    };

    internal static string NormalizeGenre(string? value) => Normalize(value, false);

    internal static string NormalizeCountry(string? value) => Normalize(value, true);

    internal static string Normalize(string? value, bool country)
    {
        string cleaned = Clean(value);
        if (cleaned.Length == 0) return string.Empty;
        Dictionary<string, string> aliases = country ? CountryAliases : GenreAliases;
        return aliases.TryGetValue(cleaned, out string? canonical) ? canonical : cleaned;
    }

    internal static string Label(string? value, bool country)
    {
        string normalized = Normalize(value, country);
        if (normalized.Length == 0) return string.Empty;
        if (!country) return normalized;
        return CountryLabels.TryGetValue(normalized, out string? label) ? label : normalized;
    }

    internal static bool SameGenre(string? left, string? right) => Same(left, right, false);

    internal static bool SameCountry(string? left, string? right) => Same(left, right, true);

    internal static bool Same(string? left, string? right, bool country)
    {
        string a = Normalize(left, country);
        string b = Normalize(right, country);
        return a.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool Contains(string[]? values, string target, bool country)
    {
        if (values is null) return false;
        foreach (string value in values)
            if (Same(value, target, country)) return true;
        return false;
    }

    internal static string[] Remove(string[]? values, string target, bool country)
    {
        if (values is null || values.Length == 0) return Array.Empty<string>();
        List<string> result = new(values.Length);
        foreach (string value in values)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (Same(value, target, country)) continue;
            result.Add(value);
        }
        return result.ToArray();
    }

    internal static int DistinctCount(string[]? values, bool country)
    {
        if (values is null || values.Length == 0) return 0;
        HashSet<string> keys = new(StringComparer.OrdinalIgnoreCase);
        foreach (string value in values)
        {
            string normalized = Normalize(value, country);
            if (normalized.Length > 0) keys.Add(normalized);
        }
        return keys.Count;
    }

    internal static string[] Usable(string[]? values)
    {
        if (values is null || values.Length == 0) return Array.Empty<string>();
        List<string> result = new(values.Length);
        foreach (string value in values)
            if (!string.IsNullOrWhiteSpace(value)) result.Add(value);
        return result.ToArray();
    }

    private static string Clean(string? value) => string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
}

internal sealed record CatalogFilter
{
    public int Start { get; init; }
    public int End { get; init; }
    public int Rating { get; init; }
    public int Sort { get; init; }
    public bool Fresh { get; init; }
    public string[] Include { get; init; } = Array.Empty<string>();
    public string[] Exclude { get; init; } = Array.Empty<string>();
    public string[] Yes { get; init; } = Array.Empty<string>();
    public string[] No { get; init; } = Array.Empty<string>();

    internal int Count
    {
        get
        {
            int count = CatalogFilterNames.DistinctCount(Include, false)
                + CatalogFilterNames.DistinctCount(Exclude, false)
                + CatalogFilterNames.DistinctCount(Yes, true)
                + CatalogFilterNames.DistinctCount(No, true);
            if (Start > 0 || End > 0) count++;
            if (Rating > 0) count++;
            if (Fresh) count++;
            return count;
        }
    }

    internal IReadOnlyList<Film> Apply(IEnumerable<Film> films, Func<string, bool> watched)
    {
        string[] include = CatalogFilterNames.Usable(Include);
        string[] exclude = CatalogFilterNames.Usable(Exclude);
        string[] yes = CatalogFilterNames.Usable(Yes);
        string[] no = CatalogFilterNames.Usable(No);

        List<Film> result = new();
        foreach (Film film in films)
        {
            if (Fresh && watched(film.Id)) continue;
            if (film.Rating < Rating) continue;
            if (Start > 0 && film.Year < Start) continue;
            if (End > 0 && (film.Year == 0 || film.Year > End)) continue;

            string[] genres = film.Genres ?? Array.Empty<string>();
            string[] countries = film.Countries ?? Array.Empty<string>();

            if (include.Length > 0 && !genres.Any(genre => include.Any(item => CatalogFilterNames.SameGenre(item, genre)))) continue;
            if (exclude.Length > 0 && genres.Any(genre => exclude.Any(item => CatalogFilterNames.SameGenre(item, genre)))) continue;
            if (yes.Length > 0 && !countries.Any(country => yes.Any(item => CatalogFilterNames.SameCountry(item, country)))) continue;
            if (no.Length > 0 && countries.Any(country => no.Any(item => CatalogFilterNames.SameCountry(item, country)))) continue;

            result.Add(film);
        }

        IEnumerable<Film> sorted = Sort switch
        {
            1 => result.OrderByDescending(film => film.Year),
            2 => result.OrderByDescending(film => film.Rating),
            3 => result.OrderBy(film => film.Title, StringComparer.OrdinalIgnoreCase),
            _ => result,
        };
        return sorted.ToList();
    }
}
