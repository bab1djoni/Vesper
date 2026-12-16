using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vesper;

/// <summary>
/// Finds one exact AnimeVost title ID through the public /search endpoint.
/// The endpoint matches a literal substring of the card title; HTTP 404 is returned
/// as a JSON error body, while network failures propagate to the caller.
/// </summary>
internal static class AnimeVostSearch
{
    private const int MaxBody = 512 * 1024;
    private const int MaxRows = 60;
    private const int MaxQuery = 200;
    private const int MaxSeason = 30;

    private static readonly HashSet<string> MovieTypes = new(StringComparer.Ordinal)
    {
        "полнометражный фильм", "короткометражный фильм"
    };
    private static readonly HashSet<string> SeriesTypes = new(StringComparer.Ordinal)
    {
        "тв", "ona", "ova", "тв-спэшл", "тв-спешл"
    };

    private static readonly Regex Space = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex Control = new(@"[\p{Cc}]+", RegexOptions.Compiled);
    private static readonly Regex Punct = new(@"[^\p{L}\p{Nd}]+", RegexOptions.Compiled);
    private static readonly Regex Edge = new(@"^[\s,;:–—\-]+|[\s,;:–—\-]+$", RegexOptions.Compiled);
    private static readonly Regex Suffix = new(@"\s*\[[^\[\]]*\]\s*$", RegexOptions.Compiled);
    private static readonly Regex Year = new(@"\A[0-9]{4}\z", RegexOptions.Compiled);
    private static readonly Regex Anons = new(@"(?:\[анонс\]|\(анонс\))",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Subtitle = new(
        @"субтитр|(?<![\p{L}])суб(?![\p{L}])|\bsubtitles?\b|\bsubbed\b|\bsub\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RuWord = new(
        @"(?<![\p{L}\p{Nd}])(первый|второй|третий|четв[её]ртый|пятый|шестой|седьмой|восьмой|девятый|десятый|одиннадцатый|двенадцатый)\s+сезон(?![\p{L}\p{Nd}])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RuNumber = new(
        @"(?<![\p{L}\p{Nd}])(?:сезон\s*([0-9]{1,2})|([0-9]{1,2})\s*(?:-?[йя])?\s*сезон)(?![\p{L}\p{Nd}])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex EnNumber = new(
        @"(?<![\p{L}\p{Nd}])(?:season\s*([0-9]{1,2})|([0-9]{1,2})\s*(?:st|nd|rd|th)?\s+season)(?![\p{L}\p{Nd}])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex YearParen = new(@"\(\s*(?:18|19|20)[0-9]{2}\s*\)", RegexOptions.Compiled);
    private static readonly Regex EmptyParen = new(@"\(\s*\)", RegexOptions.Compiled);
    private static readonly Regex TrailNumber = new(@"(?:^|\s)([0-9]{1,2})\s*$", RegexOptions.Compiled);
    private static readonly Regex TrailRoman = new(
        @"(?:^|\s)(xii|xi|ix|viii|vii|vi|iv|v|x|iii|ii)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Word = new(@"[\p{L}]+", RegexOptions.Compiled);

    private static readonly HashSet<int> ExcludedIds = new()
    {
        403, 438, 445, 457, 509, 511, 518, 519, 551, 598, 599, 600, 601, 602, 605, 620,
        725, 726, 809, 865, 1007, 3071
    };

    private sealed class Part
    {
        internal string Text { get; }
        internal string Base { get; }
        internal int Season { get; }

        internal Part(string text, string baseText, int season)
        {
            Text = text;
            Base = baseText;
            Season = season;
        }
    }

    private sealed class Row
    {
        internal int Id { get; }
        internal int Year { get; }
        internal int Season { get; }
        internal bool Movie { get; }
        internal Part Ru { get; }
        internal Part Orig { get; }

        internal Row(int id, int year, bool movie, int season, Part ru, Part orig)
        {
            Id = id;
            Year = year;
            Movie = movie;
            Season = season;
            Ru = ru;
            Orig = orig;
        }
    }

    private sealed class State
    {
        internal int Season;
    }

    internal static async Task<int> FindAsync(
        Film film,
        Func<string, string, CancellationToken, Task<string>> post,
        CancellationToken ct)
    {
        if (film == null || post == null || !film.Anime) return 0;
        if (film.Year < 1800 || film.Year > 2100) return 0;
        string name = Clean(Decode(film.Title));
        string original = Clean(Decode(AnimeText.OriginalOf(film)));
        if (name.Length == 0 && original.Length == 0) return 0;
        Part filmName = ParsePart(name);
        Part filmOriginal = ParsePart(original);
        if (filmName.Base.Length == 0 && filmOriginal.Base.Length == 0) return 0;

        int filmSeason = 1;
        int declared = film.Season;
        if (declared >= 1 && declared <= MaxSeason) filmSeason = Math.Max(filmSeason, declared);
        if (filmName.Season > 0) filmSeason = Math.Max(filmSeason, filmName.Season);
        if (filmOriginal.Season > 0) filmSeason = Math.Max(filmSeason, filmOriginal.Season);
        if (filmSeason > MaxSeason) return 0;

        foreach (string query in Queries(name, filmName.Text, original, filmOriginal.Text))
        {
            ct.ThrowIfCancellationRequested();
            string body = await post("/search", Form(query), ct).ConfigureAwait(false);
            if (body == null || body.Trim().Length == 0) continue;
            if (body.Length > MaxBody) return 0;

            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException("Ожидался объект");
            if (!AnimeText.TryGetProperty(root, "data", out JsonElement data) ||
                data.ValueKind != JsonValueKind.Array)
                continue;
            JsonElement? state = AnimeText.Object(root, "state");
            if (state.HasValue && AnimeText.Has(state.Value, "status") &&
                !string.Equals(AnimeText.Str(state, "status"), "ok", StringComparison.OrdinalIgnoreCase))
                continue;
            if (data.GetArrayLength() > MaxRows) return 0;

            HashSet<int> matched = new();
            int foundId = 0;
            foreach (JsonElement item in data.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (item.ValueKind != JsonValueKind.Object) continue;
                Row? row = RowOf(item);
                if (row == null || !Matches(film, filmName, filmOriginal, filmSeason, row)) continue;
                if (!matched.Add(row.Id)) continue;
                foundId = row.Id;
                if (matched.Count > 1) return 0;
            }
            // A valid search answer is authoritative; do not guess past it.
            return matched.Count == 1 ? foundId : 0;
        }
        return 0;
    }

    internal static string Form(string query)
    {
        return "name=" + AnimeText.JavaUrlEncode(query);
    }

    private static bool Matches(Film film, Part name, Part original, int season, Row row)
    {
        if (row.Movie == film.Series || film.Year != row.Year || season != row.Season) return false;
        return Same(name.Base, row.Ru.Base) || Same(name.Base, row.Orig.Base) ||
               Same(original.Base, row.Ru.Base) || Same(original.Base, row.Orig.Base);
    }

    private static bool Same(string? left, string? right)
    {
        return left != null && right != null && left.Length > 0 &&
               string.Equals(left, right, StringComparison.Ordinal);
    }

    private static List<string> Queries(string name, string nameBase, string original, string originalBase)
    {
        List<string> values = new();
        HashSet<string> unique = new(StringComparer.Ordinal);
        AddQuery(values, unique, name);
        AddQuery(values, unique, nameBase);
        AddQuery(values, unique, original);
        AddQuery(values, unique, originalBase);
        string token = Token(nameBase.Length == 0 ? name : nameBase);
        if (token.Length == 0) token = Token(originalBase.Length == 0 ? original : originalBase);
        AddQuery(values, unique, token);
        return values;
    }

    private static void AddQuery(List<string> values, HashSet<string> unique, string value)
    {
        string query = Clean(value);
        if (query.Length < 2 || query.Length > MaxQuery) return;
        string key = AnimeText.Fold(query);
        if (unique.Add(key)) values.Add(query);
    }

    private static string Token(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        MatchCollection matches = Word.Matches(text);
        string best = string.Empty;
        foreach (Match match in matches)
            if (match.Value.Length > best.Length) best = match.Value;
        return best.Length >= 4 ? best : string.Empty;
    }

    private static string Clean(string? value)
    {
        if (value == null) return string.Empty;
        string text = value.Replace('\u00a0', ' ');
        text = Control.Replace(text, " ");
        return Space.Replace(text, " ").Trim();
    }

    private static string Decode(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value.IndexOf('&') < 0) return value;
        return AnimeText.HtmlDecode(value);
    }

    private static bool HasSubtitle(string? text)
    {
        return !string.IsNullOrEmpty(text) && Subtitle.IsMatch(AnimeText.Fold(text));
    }

    private static int YearOf(string value)
    {
        string text = Clean(value);
        if (text.EndsWith("+", StringComparison.Ordinal)) text = text[..^1].Trim();
        if (!Year.IsMatch(text)) return 0;
        int parsed = Number(text);
        return parsed >= 1800 && parsed <= 2100 ? parsed : 0;
    }

    private static int Number(string? value)
    {
        if (string.IsNullOrEmpty(value)) return 0;
        return int.TryParse(value, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
    }

    private static string StripSuffixes(string title)
    {
        string text = title.Trim();
        for (int i = 0; i < 8; i++)
        {
            Match match = Suffix.Match(text);
            if (!match.Success) break;
            text = text[..match.Index].Trim();
        }
        return text;
    }

    private static Row? RowOf(JsonElement obj)
    {
        int id = AnimeText.Int(obj, "id", 0);
        if (id <= 0) return null;
        // API does not expose the category: cards from the "Русские субтитры" category on
        // https://animevost.org/rus-sub/ (all 3 pages, checked 2026-12-15), plus separately verified 3071 (Xian Ni).
        if (ExcludedIds.Contains(id)) return null;
        string title = Clean(Decode(AnimeText.Str(obj, "title")));
        if (title.Length == 0 || title.Length > 400) return null;
        if (Anons.IsMatch(AnimeText.Fold(title))) return null;
        string type = Clean(Decode(AnimeText.Str(obj, "type")));
        string genre = Clean(Decode(AnimeText.Str(obj, "genre")));
        if (type.Length == 0 || HasSubtitle(title) || HasSubtitle(type) || HasSubtitle(genre)) return null;
        string kind = AnimeText.Fold(type);
        bool movie = MovieTypes.Contains(kind);
        if (!movie && !SeriesTypes.Contains(kind)) return null;
        int cardYear = YearOf(AnimeText.Str(obj, "year"));
        if (cardYear == 0) return null;
        if (AnimeText.TryGetProperty(obj, "series", out JsonElement episodes))
        {
            if (episodes.ValueKind == JsonValueKind.Null) return null;
            if (episodes.ValueKind == JsonValueKind.String)
            {
                string value = (episodes.GetString() ?? string.Empty).Trim();
                if (value.Length == 0 || value == "{}" || value == "[]" ||
                    string.Equals(value, "null", StringComparison.OrdinalIgnoreCase))
                    return null;
            }
            else if (episodes.ValueKind == JsonValueKind.Object)
            {
                if (!episodes.EnumerateObject().Any()) return null;
            }
            else if (episodes.ValueKind == JsonValueKind.Array)
            {
                if (episodes.GetArrayLength() == 0) return null;
            }
        }
        string cleanTitle = StripSuffixes(title);
        if (cleanTitle.Length == 0) return null;
        int slash = cleanTitle.IndexOf(" / ", StringComparison.Ordinal);
        string russian;
        string original;
        if (slash >= 0)
        {
            russian = Clean(cleanTitle[..slash].Trim());
            original = Clean(cleanTitle[(slash + 3)..].Trim());
        }
        else
        {
            russian = cleanTitle;
            original = string.Empty;
        }
        if (russian.Length == 0) return null;
        Part ru = ParsePart(russian);
        Part orig = ParsePart(original);
        if (ru.Base.Length == 0 && orig.Base.Length == 0) return null;
        if (ru.Season > 0 && orig.Season > 0 && ru.Season != orig.Season) return null;
        int season = ru.Season > 0 ? ru.Season : orig.Season;
        if (season <= 0) season = 1;
        if (season > MaxSeason) return null;
        return new Row(id, cardYear, movie, season, ru, orig);
    }

    private static Part ParsePart(string? raw)
    {
        State state = new();
        string text = (raw ?? string.Empty).Trim();
        if (text.Length == 0) return new Part(string.Empty, string.Empty, 0);
        text = Strip(RuWord, text, state, true);
        text = Strip(RuNumber, text, state, false);
        text = Strip(EnNumber, text, state, false);
        text = YearParen.Replace(text, " ");
        text = EmptyParen.Replace(text, " ");
        text = Space.Replace(text, " ").Trim();
        for (int pass = 0; pass < 2; pass++)
        {
            Match numeric = TrailNumber.Match(text);
            if (numeric.Success)
            {
                int value = Number(numeric.Groups[1].Value);
                string before = text[..numeric.Index].Trim();
                if (value >= 2 && value <= MaxSeason && before.Length > 0 && !Excluded(before))
                {
                    state.Season = Math.Max(state.Season, value);
                    text = before;
                    continue;
                }
            }
            Match roman = TrailRoman.Match(text);
            if (roman.Success)
            {
                int value = RomanValue(roman.Groups[1].Value);
                string before = text[..roman.Index].Trim();
                if (value >= 2 && value <= MaxSeason && before.Length > 0 && !Excluded(before))
                {
                    state.Season = Math.Max(state.Season, value);
                    text = before;
                    continue;
                }
            }
            break;
        }
        text = YearParen.Replace(text, " ");
        text = EmptyParen.Replace(text, " ");
        text = Space.Replace(text, " ").Trim();
        text = Edge.Replace(text, string.Empty).Trim();
        text = Space.Replace(text, " ").Trim();
        string baseText = Punct.Replace(AnimeText.Fold(text), " ").Trim();
        return new Part(text, baseText, state.Season);
    }

    private static string Strip(Regex pattern, string text, State state, bool word)
    {
        return pattern.Replace(text, match =>
        {
            string rawValue;
            if (word)
            {
                rawValue = match.Groups[1].Value;
            }
            else
            {
                rawValue = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            }
            int value = word ? Ordinal(rawValue) : Number(rawValue);
            if (value >= 1 && value <= MaxSeason)
            {
                state.Season = Math.Max(state.Season, value);
                return " ";
            }
            return match.Value;
        });
    }

    private static int Ordinal(string word)
    {
        return AnimeText.Fold(word) switch
        {
            "первый" => 1,
            "второй" => 2,
            "третий" => 3,
            "четвертый" => 4,
            "пятый" => 5,
            "шестой" => 6,
            "седьмой" => 7,
            "восьмой" => 8,
            "девятый" => 9,
            "десятый" => 10,
            "одиннадцатый" => 11,
            "двенадцатый" => 12,
            _ => 0
        };
    }

    private static int RomanValue(string token)
    {
        return AnimeText.Fold(token) switch
        {
            "ii" => 2,
            "iii" => 3,
            "iv" => 4,
            "v" => 5,
            "vi" => 6,
            "vii" => 7,
            "viii" => 8,
            "ix" => 9,
            "x" => 10,
            "xi" => 11,
            "xii" => 12,
            _ => 0
        };
    }

    private static bool Excluded(string before)
    {
        string text = before.Trim();
        int cut = Math.Max(text.LastIndexOf(' '), Math.Max(text.LastIndexOf('('), text.LastIndexOf('-')));
        string tail = cut + 1 <= text.Length ? text[(cut + 1)..] : string.Empty;
        string word = AnimeText.Fold(Punct.Replace(tail, " ").Trim());
        return word switch
        {
            "часть" or "part" or "том" or "volume" or "глава" or "chapter" or
            "фильм" or "movie" or "ova" or "ова" or "спецвыпуск" or "спэшл" or
            "спешл" or "special" or "серия" or "episode" or "эп" or "season" or "сезон" => true,
            _ => false
        };
    }
}
