using System.Text;

namespace Vesper;

/// <summary>
/// Accumulates catalog pages, removes duplicates and stops runaway or cyclic continuations.
/// </summary>
internal sealed class CatalogPager
{
    private const int MaxPages = 2000;
    private const int MaxUnproductivePages = 16;

    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pageSignatures = new(StringComparer.Ordinal);
    private readonly List<Film> _films = new();
    private int _nextPage = 1;
    private int _unproductiveStreak;

    public IReadOnlyList<Film> Films => _films;
    public int NextPage => _nextPage;
    public bool HasMore { get; private set; } = true;
    public bool Finished { get; private set; }
    public bool IsLoading { get; set; }
    public string? ErrorMessage { get; private set; }
    public bool FilterFailed { get; set; }
    public bool HasError => FilterFailed || !string.IsNullOrEmpty(ErrorMessage);
    public bool CanRequest => !IsLoading && !Finished;
    public bool CanAutoLoad => CanRequest && !HasError;
    public int PagesLoaded { get; private set; }
    public int LastAddedCount { get; private set; }

    public void BeginLoad()
    {
        IsLoading = true;
        ErrorMessage = null;
        LastAddedCount = 0;
    }

    public void Fail(string message)
    {
        ErrorMessage = string.IsNullOrWhiteSpace(message) ? "Не удалось загрузить каталог." : message;
    }

    public int ApplyPage(CatalogPage? page)
    {
        PagesLoaded++;
        LastAddedCount = 0;
        if (page is null)
        {
            Finished = true;
            HasMore = false;
            return 0;
        }

        var items = page.Items ?? Array.Empty<Film>();
        var signature = BuildSignature(items);
        var batch = NewCards(items, _keys);
        _films.AddRange(batch);
        var added = batch.Count;
        LastAddedCount = added;

        var cycle = false;
        if (signature.Length > 0 && !_pageSignatures.Add(signature))
            cycle = true;

        if (added == 0)
            _unproductiveStreak++;
        else
            _unproductiveStreak = 0;

        var stalled = _unproductiveStreak >= MaxUnproductivePages;
        var capped = _nextPage >= MaxPages;
        if (cycle || stalled || capped || !page.HasMore)
        {
            Finished = true;
            HasMore = false;
        }
        else
        {
            HasMore = true;
            _nextPage++;
        }
        return added;
    }

    internal static List<Film> Dedupe(IEnumerable<Film>? source)
    {
        return source == null ? new() : NewCards(source, new(StringComparer.Ordinal));
    }

    private static List<Film> NewCards(IEnumerable<Film> source, HashSet<string> seen)
    {
        var films = source.Where(f => f != null && !string.IsNullOrWhiteSpace(f.Id)).ToList();
        if (films.Count == 0) return films;
        var reply = PlaybackCore.Call(new
        {
            op = "catalog.keys",
            rows = films.Select(f => new { f.Id, f.Title, f.Year, f.Series, f.Anime, f.Liberty, f.Shiki })
        });
        var result = new List<Film>();
        int i = 0;
        foreach (var row in reply.GetProperty("keys").EnumerateArray())
        {
            var film = films[i++];
            var keys = row.EnumerateArray().Select(k => k.GetString()!).ToArray();
            if (keys.Any(seen.Contains)) continue;
            seen.UnionWith(keys);
            result.Add(film);
        }
        return result;
    }

    private static string BuildSignature(IReadOnlyList<Film> items)
    {
        if (items.Count == 0)
            return string.Empty;

        var builder = new StringBuilder();
        foreach (var film in items)
        {
            if (film is null)
            {
                builder.Append("?|");
                continue;
            }
            var key = string.IsNullOrWhiteSpace(film.Id) ? film.Title : film.Id.Trim();
            builder.Append(key).Append('|');
        }
        return builder.ToString();
    }
}
