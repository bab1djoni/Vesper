using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vesper;

internal interface IStudioMirReader
{
    Task<string> GetAsync(string path, CancellationToken ct);
    Task<string> PostAsync(string form, CancellationToken ct);
}

/// <summary>
/// Resolves one public StudioMir episode from its own TSM HLS playlist.
/// No tokens, cookies, registration or third-party players are used.
/// </summary>
internal sealed class StudioMirProvider
{
    internal const string Site = "https://studiomir.club";
    internal const string Api = "https://api.studiomir.club/api/main";
    internal const string Cdn = "https://nero.studiomir.club";
    internal const string StudioName = "Студия МИР";
    internal const int MaxSearch = 512 * 1024;
    internal const int MaxPage = 1024 * 1024;
    internal const int MaxCards = 60;
    private const int MaxCandidates = 4;
    private const int MaxPlaylist = 500;
    private const int MaxPlayer = 256 * 1024;
    private const int MaxArray = 256 * 1024;
    private const int MaxFile = 8192;
    private const int MaxParts = 8;

    private static readonly Regex PageLink = new(
        @"\A/anime/([1-9][0-9]{0,7})-[a-z0-9-]{1,190}\z", RegexOptions.Compiled);
    private static readonly Regex YearValue = new(@"\A[0-9]{4}\z", RegexOptions.Compiled);
    private static readonly Regex EpisodeTitle = new(
        @"\AСерия\s+0*([1-9][0-9]{0,3})\z", RegexOptions.Compiled);
    private static readonly Regex QualityPart = new(
        @"\A\[([0-9]{3,4})p\]([^\s,]+)\z", RegexOptions.Compiled);
    private static readonly Regex HlsUrl = new(
        @"\Ahttps://nero\.studiomir\.club/animes/vids/encoded/([1-9][0-9]{0,7})/" +
        @"([1-9][0-9]{0,7})/hls/(720|1080|4k)/([0-9a-f]{32})_(720|1080|4k)\.m3u8\z",
        RegexOptions.Compiled);
    private static readonly Regex PlayerStart = new(@"\bnew\s+Playerjs\s*\(", RegexOptions.Compiled);
    private static readonly Regex TsmpId = new(
        @"(?:\bid|[""']id[""'])\s*:\s*[""']tsmp[""']", RegexOptions.Compiled);
    private static readonly Regex FileArrayPattern = new(
        @"(?:\bfile\b|[""']file[""'])\s*:\s*\[", RegexOptions.Compiled);
    private static readonly Regex BrSplit = new(
        @"<br\s*/?>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TagStrip = new(@"<[^>]*>", RegexOptions.Compiled);

    private static readonly Regex[] Seasons =
    {
        new(@"(?<![\p{L}\p{Nd}])сезон\s*([0-9]{1,2})(?![0-9])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"(?<![\p{L}\p{Nd}])([0-9]{1,2})\s*(?:-?й|-?ый|-?ой)?\s+сезон(?![\p{L}\p{Nd}])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"(?<![\p{L}\p{Nd}])season\s*([0-9]{1,2})(?![0-9])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"(?<![\p{L}\p{Nd}])([0-9]{1,2})\s*(?:st|nd|rd|th)?\s+season(?![\p{L}\p{Nd}])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"第\s*([0-9]{1,2})\s*期",
            RegexOptions.Compiled | RegexOptions.CultureInvariant)
    };

    internal sealed record Card(string Path, int AnimeId, string Title);

    internal sealed class Page
    {
        internal int AnimeId { get; }
        internal string Html { get; }

        internal Page(int animeId, string html)
        {
            AnimeId = animeId;
            Html = html;
        }
    }

    private readonly IStudioMirReader reader;
    private readonly AnimeCache cache = new();

    internal StudioMirProvider()
        : this(new LiveReader())
    {
    }

    internal StudioMirProvider(IStudioMirReader reader)
    {
        this.reader = reader ?? throw new ArgumentNullException(nameof(reader));
    }

    internal void Clear()
    {
        cache.Clear();
    }

    private sealed class LiveReader : IStudioMirReader
    {
        public async Task<string> GetAsync(string path, CancellationToken ct)
        {
            if (path == null || !PageLink.IsMatch(path)) throw new IOException("Некорректный адрес");
            try
            {
                AnimeHttpAnswer answer = await AnimeHttp.SendAsync(
                    HttpMethod.Get, Site + path, null, "text/html", MaxPage, ct).ConfigureAwait(false);
                if (answer.Status != 200) throw new IOException("HTTP " + answer.Status);
                return answer.Body;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (IOException bad)
            {
                throw new IOException("Студия не отвечает", bad);
            }
        }

        public async Task<string> PostAsync(string form, CancellationToken ct)
        {
            if (form == null || form.Length > 4096 || !form.StartsWith("aniSeName=", StringComparison.Ordinal))
                throw new IOException("Некорректный запрос");
            foreach (char c in form)
                if (c < 0x20 || c == 0x7f)
                    throw new IOException("Некорректный запрос");
            try
            {
                AnimeHttpAnswer answer = await AnimeHttp.SendAsync(
                    HttpMethod.Post, Api, form, "application/json", MaxSearch, ct).ConfigureAwait(false);
                if (answer.Status != 200) throw new IOException("HTTP " + answer.Status);
                return answer.Body;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (IOException bad)
            {
                throw new IOException("Студия не отвечает", bad);
            }
        }
    }

    /// <summary>Only direct TSM HLS files on StudioMir's own CDN are ever returned.</summary>
    internal static bool VideoAllowed(string? url)
    {
        return Height(url, 0) > 0;
    }

    internal static bool VideoAllowed(string? url, int animeId)
    {
        return animeId > 0 && Height(url, animeId) > 0;
    }

    private static int Height(string? url, int animeId)
    {
        if (url == null || url.Length > 256) return 0;
        Match match = HlsUrl.Match(url);
        if (!match.Success) return 0;
        if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture,
                out int id))
            return 0;
        if (id <= 0 || animeId > 0 && id != animeId) return 0;
        string quality = match.Groups[3].Value;
        if (!string.Equals(quality, match.Groups[5].Value, StringComparison.Ordinal)) return 0;
        return quality switch
        {
            "4k" => 2160,
            "1080" => 1080,
            "720" => 720,
            _ => 0
        };
    }

    internal static string Form(string? query)
    {
        return "aniSeName=" + AnimeText.EscapeQuery(query) + "&filters=&page=1&scrWdt=1920";
    }

    internal static IReadOnlyList<Card> Cards(string? body)
    {
        List<Card>? parsed = ParseCards(body);
        return parsed == null ? Array.Empty<Card>() : parsed;
    }

    internal static List<Card>? ParseCards(string? body)
    {
        if (body == null || body.Length > MaxSearch) return null;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!AnimeText.TryGetProperty(root, "content", out JsonElement contentElement) ||
                contentElement.ValueKind != JsonValueKind.String)
                return null;
            string html = contentElement.GetString() ?? string.Empty;
            if (html.Length > MaxSearch) return null;
            HtmlDocument htmlDocument = HtmlDocument.Parse(html);
            List<HtmlNode> links = htmlDocument.ByClass("a", "m-ani-ti")
                .Where(link => link.HasAttribute("href")).ToList();
            if (links.Count > MaxCards) return null;
            Dictionary<string, Card> unique = new(StringComparer.Ordinal);
            List<string> order = new();
            foreach (HtmlNode anchor in links)
            {
                string href = anchor.Attr("href").Trim();
                if (href.StartsWith(Site + "/", StringComparison.Ordinal))
                    href = href[Site.Length..];
                Match path = PageLink.Match(href);
                if (!path.Success) continue;
                HtmlNode? heading = anchor.FirstDescendant("h2");
                if (heading == null) continue;
                string title = AnimeText.Clean(heading.Text());
                if (title.Length == 0 || title.Length > 300) continue;
                if (!int.TryParse(path.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture,
                        out int id) || id <= 0)
                    continue;
                if (!unique.ContainsKey(href))
                {
                    unique[href] = new Card(href, id, title);
                    order.Add(href);
                }
            }
            List<Card> cards = new(order.Count);
            foreach (string href in order) cards.Add(unique[href]);
            return cards;
        }
    }

    private static List<Card>? Select(List<Card> all, string nameKey, string originalKey)
    {
        List<Card> exact = new();
        foreach (Card card in all)
        {
            string title = AnimeText.Normalized(card.Title);
            if (title.Length > 0 &&
                (string.Equals(title, nameKey, StringComparison.Ordinal) ||
                 string.Equals(title, originalKey, StringComparison.Ordinal)))
                exact.Add(card);
        }
        List<Card> chosen = exact.Count == 0 ? all : exact;
        return chosen.Count > MaxCandidates ? null : chosen;
    }

    internal static Page? ParsePage(Film film, int animeId, int expectedSeason, string? html)
    {
        if (film == null || html == null || html.Length > MaxPage) return null;
        HtmlDocument document = HtmlDocument.Parse(html);
        List<HtmlNode> names = document.ByClass("h2", "ani-full-name-ru").ToList();
        if (names.Count != 1) return null;
        string ru = AnimeText.Clean(names[0].Text());
        if (ru.Length == 0 || ru.Length > 300) return null;
        Dictionary<string, string>? info = Info(document);
        if (info == null) return null;
        if (!info.TryGetValue("год", out string? year) || year == null ||
            !YearValue.IsMatch(year) ||
            !int.TryParse(year, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedYear) ||
            parsedYear != film.Year)
            return null;
        if (info.TryGetValue("тип", out string? type) && type != null)
        {
            string kind = AnimeText.Fold(type);
            if (kind.Contains("фильм", StringComparison.Ordinal) ||
                kind.Contains("movie", StringComparison.Ordinal) ||
                kind.Contains("полнометраж", StringComparison.Ordinal) ||
                kind.Contains("субтитр", StringComparison.Ordinal) ||
                kind.Contains("subtitle", StringComparison.Ordinal) ||
                kind.Contains("сабы", StringComparison.Ordinal))
                return null;
        }
        foreach (KeyValuePair<string, string> row in info)
            if (SubtitlesOnly(row.Key, row.Value))
                return null;
        foreach (HtmlNode label in document.ByTag("strong"))
        {
            string key = AnimeText.Fold(AnimeText.Clean(label.Text()));
            if (key == "озвучка" || key == "озвучка:" || key == "перевод" || key == "перевод:")
            {
                HtmlNode? parent = label.Parent;
                HtmlNode? next = parent?.NextElementSibling();
                if (next != null && SubtitlesOnly(key, AnimeText.Clean(next.Text())))
                    return null;
            }
        }

        List<string> alternatives = Alternatives(document);
        string nameKey = AnimeText.Normalized(film.Title);
        string originalKey = AnimeText.Normalized(AnimeText.OriginalOf(film));
        bool sameTitle = nameKey.Length > 0 &&
                         string.Equals(nameKey, AnimeText.Normalized(ru), StringComparison.Ordinal);
        if (!sameTitle && originalKey.Length > 0)
        {
            foreach (string alternative in alternatives)
            {
                if (string.Equals(originalKey, AnimeText.Normalized(alternative), StringComparison.Ordinal))
                {
                    sameTitle = true;
                    break;
                }
            }
        }
        if (!sameTitle) return null;

        int pageSeason = SeasonOf(ru);
        foreach (string alternative in alternatives)
            pageSeason = Combine(pageSeason, SeasonOf(alternative));
        if (pageSeason < 0 || Math.Max(1, pageSeason) != expectedSeason) return null;
        return new Page(animeId, html);
    }

    private static Dictionary<string, string>? Info(HtmlDocument document)
    {
        Dictionary<string, string> map = new(StringComparer.Ordinal);
        foreach (HtmlNode span in document.ByClass("span", "ani-full-info-con"))
        {
            HtmlNode? bold = span.FirstDescendant("b");
            if (bold == null) continue;
            string rawLabel = AnimeText.Clean(bold.Text());
            string label = rawLabel;
            if (label.EndsWith(":", StringComparison.Ordinal))
                label = label[..^1].Trim();
            if (label.Length == 0) continue;
            string full = AnimeText.Clean(span.Text());
            string value = string.Empty;
            int colon = full.IndexOf(':');
            if (colon >= 0)
                value = AnimeText.Clean(full[(colon + 1)..]);
            else if (full.StartsWith(rawLabel, StringComparison.Ordinal))
                value = AnimeText.Clean(full[rawLabel.Length..]);
            else if (full.StartsWith(label, StringComparison.Ordinal))
                value = AnimeText.Clean(full[label.Length..]);
            string key = AnimeText.Fold(label);
            if (!map.TryGetValue(key, out string? old))
                map[key] = value;
            else if (!string.Equals(old, value, StringComparison.Ordinal))
                return null;
        }
        return map;
    }

    private static List<string> Alternatives(HtmlDocument document)
    {
        HtmlNode? alt = document.ByClass("span", "ani-full-name-alt").FirstOrDefault();
        List<string> lines = new();
        if (alt == null) return lines;
        string[] parts = BrSplit.Split(alt.InnerHtml());
        if (parts.Length > 4) return lines;
        foreach (string part in parts)
        {
            string plain = TagStrip.Replace(part, " ");
            string line = AnimeText.Clean(AnimeText.HtmlDecode(plain));
            if (line.Length > 0 && line.Length <= 300) lines.Add(line);
        }
        return lines;
    }

    private static bool SubtitlesOnly(string key, string value)
    {
        string k = AnimeText.Fold(key);
        string v = AnimeText.Fold(value);
        if (!(k.Contains("озвуч", StringComparison.Ordinal) ||
              k == "перевод" ||
              k.StartsWith("перевод ", StringComparison.Ordinal)))
            return false;
        return v.Contains("субтитр", StringComparison.Ordinal) ||
               v.Contains("сабы", StringComparison.Ordinal) ||
               v.Contains("сабов", StringComparison.Ordinal) ||
               v.Contains("оригинал", StringComparison.Ordinal) ||
               v.Contains("японск", StringComparison.Ordinal) ||
               v.Contains("без озвуч", StringComparison.Ordinal);
    }

    internal static int SeasonOf(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int found = 0;
        foreach (Regex pattern in Seasons)
        {
            int from = 0;
            while (from < text.Length)
            {
                Match match = pattern.Match(text, from);
                if (!match.Success) break;
                if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture,
                        out int value))
                    return -1;
                if (value < 1 || value > 99) return -1;
                if (found > 0 && found != value) return -1;
                found = value;
                int end = match.Index + match.Length;
                if (end <= from) break;
                from = end;
            }
        }
        return found;
    }

    private static int Combine(params int[] values)
    {
        int found = 0;
        foreach (int value in values)
        {
            if (value < 0) return -1;
            if (value > 0)
            {
                if (found > 0 && found != value) return -1;
                found = value;
            }
        }
        return found;
    }

    internal static IReadOnlyList<StreamOption> Options(int episode, string? html)
    {
        return Options(0, episode, html);
    }

    internal static IReadOnlyList<StreamOption> Options(int animeId, int episode, string? html)
    {
        if (animeId < 0 || episode < 1 || episode > 9999) return Array.Empty<StreamOption>();
        if (string.IsNullOrEmpty(html) || html.Length > MaxPage) return Array.Empty<StreamOption>();
        string? playerObject = TsmpObject(html);
        if (playerObject == null) return Array.Empty<StreamOption>();
        string? array = FileArray(playerObject);
        if (array == null || array.Length > MaxArray) return Array.Empty<StreamOption>();
        try
        {
            using JsonDocument document = JsonDocument.Parse(array);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return Array.Empty<StreamOption>();
            if (document.RootElement.GetArrayLength() > MaxPlaylist)
                return Array.Empty<StreamOption>();
            JsonElement? match = null;
            foreach (JsonElement row in document.RootElement.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) return Array.Empty<StreamOption>();
                if (!AnimeText.TryGetProperty(row, "title", out JsonElement title) ||
                    title.ValueKind != JsonValueKind.String)
                    continue;
                Match episodeMatch = EpisodeTitle.Match(AnimeText.Clean(title.GetString()));
                if (!episodeMatch.Success) continue;
                if (!int.TryParse(episodeMatch.Groups[1].Value, NumberStyles.None,
                        CultureInfo.InvariantCulture, out int number))
                    continue;
                if (number != episode) continue;
                if (match != null) return Array.Empty<StreamOption>();
                match = row;
            }
            if (match == null) return Array.Empty<StreamOption>();
            if (!AnimeText.TryGetProperty(match.Value, "file", out JsonElement file) ||
                file.ValueKind != JsonValueKind.String)
                return Array.Empty<StreamOption>();
            return Sources(file.GetString(), animeId);
        }
        catch (JsonException)
        {
            return Array.Empty<StreamOption>();
        }
    }

    private static string? TsmpObject(string html)
    {
        MatchCollection matches = PlayerStart.Matches(html);
        string? found = null;
        int count = 0;
        foreach (Match match in matches)
        {
            if (++count > 8) return null;
            int index = match.Index + match.Length;
            while (index < html.Length && char.IsWhiteSpace(html[index])) index++;
            if (index >= html.Length || html[index] != '{') return null;
            string? playerObject = Block(html, index, '{', '}', MaxPlayer);
            if (playerObject == null) return null;
            if (!TsmpId.IsMatch(playerObject)) continue;
            if (found != null) return null;
            found = playerObject;
        }
        return found;
    }

    private static string? FileArray(string playerObject)
    {
        MatchCollection matches = FileArrayPattern.Matches(playerObject);
        string? array = null;
        int count = 0;
        foreach (Match match in matches)
        {
            if (++count > 1) return null;
            int bracket = match.Index + match.Length - 1;
            array = Block(playerObject, bracket, '[', ']', MaxArray);
            if (array == null) return null;
        }
        return array;
    }

    private static string? Block(string text, int start, char open, char close, int limit)
    {
        if (text == null || start < 0 || start >= text.Length || text[start] != open) return null;
        int end = Math.Min(text.Length, start + limit);
        int depth = 0;
        char quote = '\0';
        bool escape = false;
        for (int i = start; i < end; i++)
        {
            char c = text[i];
            if (quote != '\0')
            {
                if (escape) escape = false;
                else if (c == '\\') escape = true;
                else if (c == quote) quote = '\0';
                continue;
            }
            if (c == '\'' || c == '"' || c == '`')
            {
                quote = c;
                continue;
            }
            if (c == open) depth++;
            else if (c == close)
            {
                depth--;
                if (depth == 0) return text.Substring(start, i - start + 1);
                if (depth < 0) return null;
            }
        }
        return null;
    }

    private static IReadOnlyList<StreamOption> Sources(string? field, int animeId)
    {
        if (field == null || field.Length > MaxFile) return Array.Empty<StreamOption>();
        string[] parts = field.Split(',');
        if (parts.Length > MaxParts) return Array.Empty<StreamOption>();
        List<StreamOption> list = new();
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string raw in parts)
        {
            string part = raw.Trim();
            if (part.Length == 0) continue;
            Match match = QualityPart.Match(part);
            if (!match.Success) continue;
            if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture,
                    out int label))
                continue;
            string url = match.Groups[2].Value;
            int height = Height(url, animeId);
            if (height == 0 || height != label || !seen.Add(url)) continue;
            list.Add(new StreamOption(height + "p", url, height, StudioName));
        }
        if (list.Count == 0) return Array.Empty<StreamOption>();
        list.Sort((a, b) =>
        {
            int quality = b.Height.CompareTo(a.Height);
            return quality != 0 ? quality : string.CompareOrdinal(a.Url, b.Url);
        });
        return list.ToArray();
    }

    internal async Task<IReadOnlyList<StreamOption>> ResolveAsync(Film film, int episode, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (film == null || !film.Anime || !film.Series) return Array.Empty<StreamOption>();
        if (episode < 1 || episode > 9999) return Array.Empty<StreamOption>();
        if (film.Year < 1900 || film.Year > 2100) return Array.Empty<StreamOption>();
        string name = AnimeText.Clean(film.Title);
        string original = AnimeText.Clean(AnimeText.OriginalOf(film));
        if (name.Length == 0 || name.Length > 180) return Array.Empty<StreamOption>();
        if (original.Length > 180) original = string.Empty;
        string nameKey = AnimeText.Normalized(name);
        string originalKey = AnimeText.Normalized(original);
        if (nameKey.Length == 0) return Array.Empty<StreamOption>();

        int declared = film.Season;
        if (declared < 0 || declared > 99) return Array.Empty<StreamOption>();
        int targetSeason = film.Season;
        if (targetSeason < 1 || targetSeason > 99) return Array.Empty<StreamOption>();
        int titleSeason = Combine(SeasonOf(name), SeasonOf(original));
        if (titleSeason < 0) return Array.Empty<StreamOption>();
        if (declared > 0)
        {
            if (targetSeason != declared &&
                !(declared <= 1 && titleSeason > 1 && targetSeason == titleSeason))
                return Array.Empty<StreamOption>();
        }
        else
        {
            int wanted = titleSeason > 0 ? titleSeason : 1;
            if (targetSeason != wanted) return Array.Empty<StreamOption>();
        }
        if (declared > 1 && titleSeason > 0 && declared != titleSeason)
            return Array.Empty<StreamOption>();
        int expectedSeason = titleSeason > 0 ? titleSeason : Math.Max(1, declared);

        string cacheKey = string.Join("\u001f",
            "tsm",
            nameKey,
            film.Year.ToString(CultureInfo.InvariantCulture),
            originalKey,
            declared.ToString(CultureInfo.InvariantCulture),
            titleSeason.ToString(CultureInfo.InvariantCulture),
            episode.ToString(CultureInfo.InvariantCulture));
        if (cache.TryGet(cacheKey, out IReadOnlyList<StreamOption> cached)) return cached;

        string[] queries = { name, original };
        HashSet<string> tried = new(StringComparer.Ordinal);
        foreach (string raw in queries)
        {
            ct.ThrowIfCancellationRequested();
            string query = AnimeText.Clean(raw);
            string key = AnimeText.Normalized(query);
            if (query.Length == 0 || key.Length == 0 || !tried.Add(key)) continue;
            string searchBody = await reader.PostAsync(Form(query), ct).ConfigureAwait(false);
            List<Card>? all = ParseCards(searchBody);
            if (all == null) return Array.Empty<StreamOption>();
            if (all.Count == 0) continue;
            List<Card>? candidates = Select(all, nameKey, originalKey);
            if (candidates == null) return Array.Empty<StreamOption>();
            Page? match = null;
            foreach (Card card in candidates)
            {
                ct.ThrowIfCancellationRequested();
                string pageHtml = await reader.GetAsync(card.Path, ct).ConfigureAwait(false);
                Page? page = ParsePage(film, card.AnimeId, expectedSeason, pageHtml);
                if (page == null) continue;
                if (match != null) return Array.Empty<StreamOption>();
                match = page;
            }
            if (match == null) continue;
            IReadOnlyList<StreamOption> found = Options(match.AnimeId, episode, match.Html);
            if (found.Count == 0) return Array.Empty<StreamOption>();
            cache.Set(cacheKey, found);
            return found;
        }
        return Array.Empty<StreamOption>();
    }
}
