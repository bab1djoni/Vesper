using System.Globalization;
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
        var added = 0;
        foreach (var film in items)
        {
            if (film is null || string.IsNullOrWhiteSpace(film.Id))
                continue;
            var id = film.Id.Trim();
            var idKey = "i:" + id;
            if (_keys.Contains(idKey))
                continue;
            var titleKey = TitleKey(film);
            if (titleKey.Length > 0 && _keys.Contains(titleKey))
                continue;
            _keys.Add(idKey);
            if (titleKey.Length > 0)
                _keys.Add(titleKey);
            _films.Add(film);
            added++;
        }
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
        var result = new List<Film>();
        if (source is null)
            return result;

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var film in source)
        {
            if (film is null || string.IsNullOrWhiteSpace(film.Id))
                continue;
            var idKey = "i:" + film.Id.Trim();
            if (keys.Contains(idKey))
                continue;
            var titleKey = TitleKey(film);
            if (titleKey.Length > 0 && keys.Contains(titleKey))
                continue;
            keys.Add(idKey);
            if (titleKey.Length > 0)
                keys.Add(titleKey);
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
            var key = string.IsNullOrWhiteSpace(film.Id) ? TitleKey(film) : film.Id.Trim();
            builder.Append(key).Append('|');
        }
        return builder.ToString();
    }

    private static string TitleKey(Film film)
    {
        var title = CatalogText.Normalized(film.Title);
        if (title.Length == 0)
            return string.Empty;
        var type = film.Series ? "s:" : "m:";
        return type + film.Year.ToString(CultureInfo.InvariantCulture) + ":" + title;
    }
}
