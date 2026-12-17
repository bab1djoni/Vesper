using System.Text.RegularExpressions;
using static Vesper.CatalogText;

namespace Vesper;

// The studio publishes its own film index, including titles that RUTUBE search misses.
internal sealed class MosfilmStreams(RutubeStreams rutube, HttpClient? client = null) : IVideoProvider
{
    private const string Site = "https://www.mosfilm.ru";
    private const RegexOptions Linear = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Card = new(@"<a href=""(/cinema/films/[a-zA-Z0-9_-]+/)"" class=""card-shiny films-search__item ", Linear);
    private static readonly Regex CardTitle = new(@"class=""card-shiny__title [^""]+"">(.+?)</div>", Linear);
    private static readonly Regex CardYear = new(@"class=""card-shiny__bottom [^""]+""><span>([0-9]{4})</span>", Linear);
    private static readonly Regex Title = new(@"<h1 class=""lead-movie__title [^""]+"">(.+?)</h1>", Linear);
    private static readonly Regex Year = new(@"Дата выхода:</span><span class=""lead-movie__item-value [^""]+"">([0-9]{4})</span>", Linear);
    private static readonly Regex Minutes = new(@"Длительность:</span><span class=""lead-movie__item-value [^""]+"">([0-9]{2,3}) мин", Linear);
    private static readonly Regex Embed = new(@"data-tab-src=""https://rutube\.ru/play/embed/([a-f0-9]{32})/""", Linear);
    public string Name => "Мосфильм";
    public TimeSpan Timeout => TimeSpan.FromSeconds(15);
    public bool Supports(VideoRequest request) => !request.Series && request.Year >= 1924
        && request.Title.Length is > 0 and <= 250 && request.Title.Any(c => c is >= 'А' and <= 'я' or 'ё' or 'Ё');

    public async Task<IReadOnlyList<VideoSource>> FindAsync(VideoRequest request, CancellationToken ct)
    {
        if (!Supports(request)) return [];
        var http = client ?? DirectFiles.Client;
        string search = await http.GetStringAsync(Site + "/search/?search=" + Uri.EscapeDataString(request.Title), ct)
            .ConfigureAwait(false);
        foreach (Match match in Card.Matches(search).Take(20))
        {
            int end = search.IndexOf("</a>", match.Index, StringComparison.Ordinal);
            if (end < 0 || end - match.Index > 8192) continue;
            string card = search[match.Index..end];
            if (!Matches(card, CardTitle, CardYear, request)) continue;
            string page = await http.GetStringAsync(Site + match.Groups[1].Value, ct).ConfigureAwait(false);
            if (!Matches(page, Title, Year, request)
                || !int.TryParse(Minutes.Match(page).Groups[1].Value, out int mins) || mins is < 40 or > 360) return [];
            // Trailers have separate modal windows on the same page.
            int start = page.IndexOf("id=\"modal-movie-1\"", StringComparison.Ordinal);
            if (start < 0) return [];
            int stop = page.IndexOf("class=\"modal-video-player__video\"", start, StringComparison.Ordinal);
            if (stop < 0 || stop - start > 8192) return [];
            var embed = Embed.Match(page[start..stop]);
            if (embed.Success) return [new(request, Name, embed.Groups[1].Value, "", mins * 60, Name)];
            return [];
        }
        return [];
    }

    private static bool Matches(string html, Regex title, Regex year, VideoRequest request) =>
        int.TryParse(year.Match(html).Groups[1].Value, out int date) && date == request.Year
        && Normalized(PlainText(title.Match(html).Groups[1].Value)) == Normalized(request.Title);

    public Task<IReadOnlyList<StreamOption>> ExtractAsync(VideoSource source, CancellationToken ct) =>
        rutube.ExtractAsync(source, ct);
}
