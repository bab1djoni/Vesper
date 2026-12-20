using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Vesper;

/// <summary>Persistent cache of finished catalog pages and searches for offline use.</summary>
internal static class CatalogCache
{
    private const int Version = 3;
#if VESPER_MACOS
    private const int MaxResultFiles = 40;
    private const int KeepResultFiles = 25;
    private static System.Text.Json.Serialization.Metadata.JsonTypeInfo<ResultFile> JsonOptions => Wire.Default.ResultFile;
#else
    private const int MaxResultFiles = 160;
    private const int KeepResultFiles = 110;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

#endif
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    internal sealed class FilmDto
    {
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Original { get; set; } = string.Empty;
        public int Year { get; set; }
        public bool Series { get; set; }
        public bool Anime { get; set; }
        public string Poster { get; set; } = string.Empty;
        public string Backdrop { get; set; } = string.Empty;
        public string Overview { get; set; } = string.Empty;
        public double Rating { get; set; }
        public int Minutes { get; set; }
        public int Episodes { get; set; }
        public int Season { get; set; }
        public int Shiki { get; set; }
        public int Liberty { get; set; }
        public string[] Genres { get; set; } = Array.Empty<string>();
        public string[] Countries { get; set; } = Array.Empty<string>();
    }

    internal sealed class ResultFile
    {
        public int Version { get; set; }
        public string Section { get; set; } = string.Empty;
        public string Query { get; set; } = string.Empty;
        public long Saved { get; set; }
        public bool HasMore { get; set; }
        public List<FilmDto> Items { get; set; } = new();
    }

    internal static string PathFor(string section, string queryKey)
    {
        return Path.Combine(CatalogHttp.ResultsDir, CatalogHttp.Hash(section + "|" + queryKey) + ".json");
    }

    /// <summary>Loads a cached result no older than maxAge (stale entries are rejected).</summary>
    internal static bool TryLoad(string section, string queryKey, TimeSpan maxAge, out IReadOnlyList<Film> films)
    {
        return TryLoad(section, queryKey, maxAge, out films, out _);
    }

    internal static bool TryLoad(
        string section, string queryKey, TimeSpan maxAge, out IReadOnlyList<Film> films, out bool hasMore)
    {
        return TryLoad(section, queryKey, maxAge, out films, out hasMore, out _);
    }

    internal static bool TryLoad(string section, string queryKey, TimeSpan maxAge,
        out IReadOnlyList<Film> films, out bool hasMore, out long saved)
    {
        saved = 0;
        films = Array.Empty<Film>();
        hasMore = false;
        try
        {
            string path = PathFor(section, queryKey);
            if (!File.Exists(path)) return false;
            ResultFile? file = JsonSerializer.Deserialize<ResultFile>(File.ReadAllText(path, Encoding.UTF8), JsonOptions);
            if (file == null || file.Version != Version || file.Items == null) return false;
            if (!string.Equals(file.Section, section, StringComparison.Ordinal)) return false;
            if (!string.Equals(file.Query, queryKey, StringComparison.Ordinal)) return false;
            long age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - file.Saved;
            if (age < -60_000 || age > (long)maxAge.TotalMilliseconds) return false;
            List<Film> list = new(file.Items.Count);
            foreach (FilmDto item in file.Items)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Title)) continue;
                list.Add(new Film(
                    item.Id, item.Title, item.Original ?? string.Empty, item.Year, item.Series, item.Anime,
                    item.Poster ?? string.Empty, item.Backdrop ?? string.Empty, item.Overview ?? string.Empty,
                    item.Rating, item.Episodes, item.Season, item.Shiki, item.Liberty)
                {
                    Minutes = item.Minutes,
                    Genres = CleanLabels(item.Genres),
                    Countries = CleanLabels(item.Countries)
                });
            }
            if (list.Count == 0) return false;
            films = list.AsReadOnly();
            saved = file.Saved;
            hasMore = file.HasMore;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static void Save(string section, string queryKey, IReadOnlyList<Film> films)
    {
        Save(section, queryKey, films, false);
    }

    internal static void Save(string section, string queryKey, IReadOnlyList<Film> films, bool hasMore)
    {
        if (films == null || films.Count == 0) return;
        string? temp = null;
        try
        {
            Directory.CreateDirectory(CatalogHttp.ResultsDir);
            string path = PathFor(section, queryKey);
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            ResultFile file = new()
            {
                Version = Version,
                Section = section,
                Query = queryKey,
                Saved = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                HasMore = hasMore,
                Items = films.Select(film => new FilmDto
                {
                    Id = film.Id,
                    Title = film.Title,
                    Original = film.Original,
                    Year = film.Year,
                    Series = film.Series,
                    Anime = film.Anime,
                    Poster = film.Poster,
                    Backdrop = film.Backdrop,
                    Overview = film.Overview,
                    Rating = film.Rating,
                    Episodes = film.Episodes,
                    Season = film.Season,
                    Shiki = film.Shiki,
                    Liberty = film.Liberty,
                    Minutes = film.Minutes,
                    Genres = CleanLabels(film.Genres),
                    Countries = CleanLabels(film.Countries)
                }).ToList()
            };
            File.WriteAllText(temp, JsonSerializer.Serialize(file, JsonOptions), Utf8NoBom);
            File.Move(temp, path, true);
            temp = null;
            CatalogHttp.Prune(CatalogHttp.ResultsDir, MaxResultFiles, KeepResultFiles);
        }
        catch (Exception)
        {
            if (temp != null)
            {
                try { File.Delete(temp); } catch (Exception) { }
            }
        }
    }

    private static string[] CleanLabels(string[]? values)
    {
        if (values == null || values.Length == 0) return Array.Empty<string>();
        List<string> list = new(values.Length);
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string value in values)
        {
            string clean = CatalogText.Clean(value);
            if (clean.Length == 0 || clean.Length > 80 || !seen.Add(clean)) continue;
            list.Add(clean);
            if (list.Count >= 24) break;
        }
        return list.Count == 0 ? Array.Empty<string>() : list.ToArray();
    }
}
