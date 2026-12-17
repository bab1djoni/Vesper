using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Vesper;

internal sealed class ProviderTests : HttpMessageHandler
{
    private const string Id = "123456789012345678901234567890ab";
    private const string Search = """<a href="/cinema/films/film/" class="card-shiny films-search__item swiper-slide"><div class="card-shiny__title t-2_m"><b>Кино</b></div><div class="card-shiny__bottom t-5"><span>2021</span></div></a>""";
    private const string Studio = """
        <h1 class="lead-movie__title h-2">Кино</h1>
        Дата выхода:</span><span class="lead-movie__item-value t-3_m">2021</span>
        Длительность:</span><span class="lead-movie__item-value t-3_m">90 мин</span>
        data-tab-src="https://rutube.ru/play/embed/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/"
        id="modal-movie-1" data-tab-src="https://rutube.ru/play/embed/123456789012345678901234567890ab/"
        class="modal-video-player__video"
        """;
    private const string Meta = """
        {"identifier":"test_film","title":"Test Film (2021)","year":2021,"date":"2021-08-01",
        "mediatype":"movies","licenseurl":"https://creativecommons.org/publicdomain/mark/1.0/"}
        """;
    private const string Archive = $$$"""
        {"metadata":{{{Meta}}},"d1":"dn800307.us.archive.org","dir":"/0/items/test_film",
        "files":[{"name":"test film.mp4","height":"720","length":"5500","size":"123456"}]}
        """;
    private const string Commons = """
        {"query":{"pages":{"42":{"pageid":42,"ns":6,"title":"File:Test Film (2021).webm",
        "videoinfo":[{"duration":5460,"height":480,"url":"https://upload.wikimedia.org/wikipedia/commons/1/12/test.webm",
        "derivatives":[{"height":720,"type":"video/webm","bandwidth":10000,"src":"https://example.org/upload.webm"}]}]}}}}
        """;
    private string studio = Studio, archive = Archive, commons = Commons;
    private int mediaRequests;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        string path = req.RequestUri!.GetLeftPart(UriPartial.Path);
        var text = path switch
        {
            "https://www.mosfilm.ru/search/" => Search,
            "https://www.mosfilm.ru/cinema/films/film/" => studio,
            "https://archive.org/advancedsearch.php" => "{\"response\":{\"docs\":[" + Meta + "]}}",
            "https://archive.org/metadata/test_film" => archive,
            "https://commons.wikimedia.org/w/api.php" => commons,
            _ => null
        };
        if (text != null) return Task.FromResult(new HttpResponseMessage { Content = new StringContent(text) });
        if (path != "https://dn800307.us.archive.org/0/items/test_film/test%20film.mp4"
            || req.Headers.Range?.ToString() != "bytes=0-15") throw new Exception("Unexpected media request");
        mediaRequests++;
        var bytes = new byte[16];
        bytes[3] = 24;
        "ftypisom"u8.CopyTo(bytes.AsSpan(4));
        var body = new ByteArrayContent(bytes);
        body.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        body.Headers.ContentRange = new ContentRangeHeaderValue(0, 15, 123456);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = body });
    }

    internal static async Task RunAsync(Action<bool, string> check)
    {
        var fixtures = new ProviderTests();
        using var http = new HttpClient(fixtures);
        var request = new VideoRequest("qa", "Кино", "Test Film", 2021, 0, 0);
        var studio = new MosfilmStreams(new RutubeStreams(), http);
        var archive = new ArchiveStreams(http);
        var commons = new CommonsStreams(http);
        foreach (var provider in new IVideoProvider[] { studio, archive, commons })
        {
            check((await provider.FindAsync(request with { Year = 2020 }, default)).Count == 0
                && (await provider.FindAsync(request with { Season = 1, Episode = 1 }, default)).Count == 0,
                provider.Name + " rejects other years and episodes");
        }
        check((await studio.FindAsync(request, default)).Single() is { Key: Id, DurationSeconds: 5400 },
            "studio selects the feature, not the trailer");
        foreach (var bad in new[] { Studio.Replace("2021", "2020"), Studio.Replace("90 мин", "2 мин"),
            Studio.Replace("modal-movie-1", "modal-trailer"), Studio.Replace("rutube.ru/", "rutube.ru.example.org/") })
        {
            fixtures.studio = bad;
            check((await studio.FindAsync(request, default)).Count == 0, "studio rejects mismatched film or embed");
        }
        var item = (await archive.FindAsync(request, default)).Single();
        check((await archive.ExtractAsync(item, default)).Single().Height == 720, "archive MP4 checks file size and range");
        foreach (var bad in new[] { Archive.Replace("test_film", "other"), Archive.Replace("2021-08", "2020-08"),
            Archive.Replace("publicdomain", "other"), Archive.Replace("us.archive.org", "us.archive.org.example.org"),
            Archive.Replace("5500", "120"), Archive.Replace("test film.mp4", "../bad.mp4"),
            Archive.Replace("\"year\":", "\"access-restricted-item\":true,\"year\":") })
        {
            fixtures.archive = bad;
            check((await archive.ExtractAsync(item, default)).Count == 0, "archive rejects invalid item before media GET");
        }
        var page = (await commons.FindAsync(request, default)).Single();
        check((await commons.ExtractAsync(page, default)).Single().Height == 480, "Commons ignores third-party derivatives");
        foreach (var bad in new[] { Commons.Replace("Film (", "Film trailer ("), Commons.Replace("5460", "4567"),
            Commons.Replace("wikimedia.org", "wikimedia.org.example.org"), Commons.Replace("pageid\":42", "pageid\":52") })
        {
            fixtures.commons = bad;
            check((await commons.ExtractAsync(page, default)).Count == 0, "Commons rechecks page, duration and host");
        }
        check(fixtures.mediaRequests == 1, "only the verified Archive MP4 was probed before selection");
    }
}
