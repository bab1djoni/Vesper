using System.Text.Json;

namespace Vesper.Tests;

internal static class StudioMirTests
{
    private const string Card107 =
        "<div class='ani-bl'><span class='prev-ep-bl'>9 из ??</span><span class='prev-status-bl w'>В работе</span>" +
        "<a href='/anime/107-hotaru-no-yomeiri' class='m-ani-ti'><h2>Свадьба светлячков</h2></a><p>Романтика</p></div>";
    private const string Card102 =
        "<div class='ani-bl'><span class='prev-ep-bl'>13 из 13</span><span class='prev-status-bl e'>Завершено</span>" +
        "<a href='/anime/102-nijusseiki-denki-mokuroku-eureka-evrika' class='m-ani-ti'><h2>История электричества в двадцатом веке</h2></a><p>Драма</p></div>";

    private const string Page107 = """
        <!DOCTYPE html>
        <html lang="ru">
        <head><title>Творческая студия МИР - Свадьба светлячков</title></head>
        <body>
        <div class="content-ani-full">
          <div class="ani-full-info">
            <h2 class="ani-full-name-ru">Свадьба светлячков</h2>
            <span class="ani-full-name-alt">Firefly Wedding<br>ホタルの嫁入り</span>
            <span class="ani-full-info-con"><b>Год: </b>2026</span>
            <span class="ani-full-info-con"><b>Статус: </b>В работе</span>
            <span class="ani-full-info-con"><b>Серии: </b>9 из ?</span>
            <span class="ani-full-info-con"><b>Жанры: </b>Романтика</span>
            <span class="ani-full-info-con"><b>Студия: </b>David Production</span>
          </div>
          <div id="tsmp" class="ani-full-pl-var" style="display: block;"></div>
          <script>
            plInst = new Playerjs({
              id: "tsmp",
              file: [
                {"title":"Трейлер 1","file":"[720p]https://nero.studiomir.club/animes/vids/encoded/107/30001/hls/720/88db96c5fff0dc2e1ace900e1f84b582_720.m3u8,[1080p]https://nero.studiomir.club/animes/vids/encoded/107/30001/hls/1080/88db96c5fff0dc2e1ace900e1f84b582_1080.m3u8","poster":"https://nero.studiomir.club/animes/posters/107/30001/cover_6aab18a69a5b8.webp"},
                {"title":"Серия 1","file":"[720p]https://nero.studiomir.club/animes/vids/encoded/107/1/hls/720/5a5f39420a561bb06589089f62bc57ac_720.m3u8,[1080p]https://nero.studiomir.club/animes/vids/encoded/107/1/hls/1080/5a5f39420a561bb06589089f62bc57ac_1080.m3u8","poster":"https://nero.studiomir.club/animes/posters/107/1/cover_6aca4bc8cdbe5.webp"},
                {"title":"Серия 2","file":"[720p]https://nero.studiomir.club/animes/vids/encoded/107/2/hls/720/070cb4c10efb65ceff705ba370d3d0be_720.m3u8,[1080p]https://nero.studiomir.club/animes/vids/encoded/107/2/hls/1080/070cb4c10efb65ceff705ba370d3d0be_1080.m3u8","poster":"https://nero.studiomir.club/animes/posters/107/2/cover_6ad28f789bcde.webp"}
              ]
            });
          </script>
        </div>
        </body>
        </html>
        """;

    private const string Page102 = """
        <!DOCTYPE html>
        <html lang="ru">
        <body>
        <h2 class="ani-full-name-ru">История электричества в двадцатом веке</h2>
        <span class="ani-full-name-alt">Sparks of Tomorrow<br>二十世紀電氣目録-ユーレカ・エヴリカ-</span>
        <span class="ani-full-info-con"><b>Год: </b>2026</span>
        <span class="ani-full-info-con"><b>Серии: </b>13 из 13</span>
        <div id="tsmp"></div>
        <script>
        new Playerjs({id: "tsmp", file: [
          {"title":"Серия 1","file":"[720p]https://nero.studiomir.club/animes/vids/encoded/102/1/hls/720/4941d20942302d2cec04f96ccab6e698_720.m3u8,[1080p]https://nero.studiomir.club/animes/vids/encoded/102/1/hls/1080/4941d20942302d2cec04f96ccab6e698_1080.m3u8,[2160p]https://nero.studiomir.club/animes/vids/encoded/102/1/hls/4k/489e21d7bacb676ff1f290cbe4c3809a_4k.m3u8"}
        ]});
        </script>
        </body>
        </html>
        """;

    private const string Path107 = "/anime/107-hotaru-no-yomeiri";
    private const string Path102 = "/anime/102-nijusseiki-denki-mokuroku-eureka-evrika";
    private const string Hls1072720 = "https://nero.studiomir.club/animes/vids/encoded/107/2/hls/720/070cb4c10efb65ceff705ba370d3d0be_720.m3u8";
    private const string Hls10721080 = "https://nero.studiomir.club/animes/vids/encoded/107/2/hls/1080/070cb4c10efb65ceff705ba370d3d0be_1080.m3u8";

    private sealed class Fake : IStudioMirReader
    {
        internal readonly List<string> Calls = new();
        internal readonly Dictionary<string, string> Pages = new(StringComparer.Ordinal);
        internal string? Search;

        internal Fake WithSearch(string? body)
        {
            Search = body;
            return this;
        }

        internal Fake WithPage(string path, string html)
        {
            Pages[path] = html;
            return this;
        }

        public Task<string> PostAsync(string form, CancellationToken ct)
        {
            Calls.Add("POST " + form);
            if (Search == null) throw new IOException("offline");
            return Task.FromResult(Search);
        }

        public Task<string> GetAsync(string path, CancellationToken ct)
        {
            Calls.Add("GET " + path);
            if (!Pages.TryGetValue(path, out string? html)) throw new IOException("missing page");
            return Task.FromResult(html);
        }
    }

    private static string SearchBody(params string[] cards)
    {
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["content"] = string.Concat(cards),
            ["pagination"] = ""
        });
    }

    private static Film Film(
        int shiki,
        string name,
        string original,
        int year,
        int season = 1,
        bool series = true)
    {
        return new Film("anime-" + shiki, name, original, year, series, true, "", "", "", 0, 0, season, shiki, 0);
    }

    private static Film Film107() => Film(63293, "Свадьба светлячков", "Hotaru no Yomeiri", 2026);
    private static Film Film102() => Film(62856, "История электричества в двадцатом веке", "Sparks of Tomorrow", 2026);

    private static Fake Live107() => new Fake().WithSearch(SearchBody(Card107)).WithPage(Path107, Page107);

    internal static void Register(List<(string, Func<Task>)> tests)
    {
        tests.Add(("StudioMir: resolves the exact episode, caches and clears", ResolvesEpisodeAsync));
        tests.Add(("StudioMir: trailers stay out, 4k HLS resolves and quality sorts", KeepsTrailersOutAsync));
        tests.Add(("StudioMir: strict title, year, season, type and Russian dub", StrictMatchingAsync));
        tests.Add(("StudioMir: falls back to original query and stops on a valid page", FallbackAsync));
        tests.Add(("StudioMir: direct HLS CDN allowlist", AllowlistAsync));
        tests.Add(("StudioMir: malformed, oversized, foreign and ambiguous inputs", RejectsMalformedAsync));
        tests.Add(("StudioMir: search cards HTML parsing", CardsAsync));
    }

    private static async Task ResolvesEpisodeAsync()
    {
        Fake fake = Live107();
        StudioMirProvider provider = new(fake);
        IReadOnlyList<StreamOption> found = await provider.ResolveAsync(Film107(), 2, CancellationToken.None);
        Check.Count(2, found);
        Check.Equal(1080, found[0].Height);
        Check.Same("1080p", found[0].Label);
        Check.Same(Hls10721080, found[0].Url);
        Check.Same("Студия МИР", found[0].Studio);
        Check.Equal(720, found[1].Height);
        Check.Same("720p", found[1].Label);
        Check.Same(Hls1072720, found[1].Url);
        foreach (StreamOption source in found)
        {
            Check.True(StudioMirProvider.VideoAllowed(source.Url));
            Check.True(source.Url.StartsWith("https://nero.studiomir.club/", StringComparison.Ordinal));
            Check.True(source.Url.EndsWith(".m3u8", StringComparison.Ordinal));
        }
        Check.Equal(2, fake.Calls.Count);
        Check.Same("POST " + StudioMirProvider.Form("Свадьба светлячков"), fake.Calls[0]);
        Check.True(fake.Calls[0].Contains("aniSeName=", StringComparison.Ordinal));
        Check.True(fake.Calls[0].EndsWith("&filters=&page=1&scrWdt=1920", StringComparison.Ordinal));
        Check.False(fake.Calls[0].Contains("UsrATkn", StringComparison.Ordinal));
        Check.Same("GET " + Path107, fake.Calls[1]);

        Check.Count(2, await provider.ResolveAsync(Film107(), 2, CancellationToken.None));
        Check.Equal(2, fake.Calls.Count);
        provider.Clear();
        Check.Count(2, await provider.ResolveAsync(Film107(), 2, CancellationToken.None));
        Check.Equal(4, fake.Calls.Count);
        Check.Same("aniSeName=Firefly%20Wedding&filters=&page=1&scrWdt=1920", StudioMirProvider.Form("Firefly Wedding"));
    }

    private static async Task KeepsTrailersOutAsync()
    {
        Fake fake = new Fake().WithSearch(SearchBody(Card102)).WithPage(Path102, Page102);
        IReadOnlyList<StreamOption> found = await new StudioMirProvider(fake).ResolveAsync(Film102(), 1, CancellationToken.None);
        Check.Count(3, found);
        Check.Equal(2160, found[0].Height);
        Check.Same("2160p", found[0].Label);
        Check.Same("https://nero.studiomir.club/animes/vids/encoded/102/1/hls/4k/489e21d7bacb676ff1f290cbe4c3809a_4k.m3u8", found[0].Url);
        Check.Equal(1080, found[1].Height);
        Check.Equal(720, found[2].Height);
        foreach (StreamOption source in found) Check.True(StudioMirProvider.VideoAllowed(source.Url));

        Fake live = Live107();
        StudioMirProvider provider = new(live);
        IReadOnlyList<StreamOption> episode1 = await provider.ResolveAsync(Film107(), 1, CancellationToken.None);
        Check.Count(2, episode1);
        foreach (StreamOption source in episode1)
        {
            Check.True(source.Url.Contains("/encoded/107/1/hls/", StringComparison.Ordinal));
            Check.False(source.Url.Contains("/30001/", StringComparison.Ordinal));
        }
        Check.Empty(await provider.ResolveAsync(Film107(), 9, CancellationToken.None));

        string onlyTrailer = Page107
            .Replace("\"title\":\"Серия 1\"", "\"title\":\"Трейлер 2\"", StringComparison.Ordinal)
            .Replace("\"title\":\"Серия 2\"", "\"title\":\"Трейлер 3\"", StringComparison.Ordinal);
        Fake trailers = new Fake().WithSearch(SearchBody(Card107)).WithPage(Path107, onlyTrailer);
        Check.Empty(await new StudioMirProvider(trailers).ResolveAsync(Film107(), 1, CancellationToken.None));
    }

    private static async Task StrictMatchingAsync()
    {
        Fake titleFake = Live107();
        Check.Empty(await new StudioMirProvider(titleFake).ResolveAsync(
            Film(63293, "Свадьба светлячков 2", "Firefly Wedding Season 2", 2026, 2), 2, CancellationToken.None));

        Fake yearFake = Live107();
        Check.Empty(await new StudioMirProvider(yearFake).ResolveAsync(
            Film(63293, "Свадьба светлячков", "Hotaru no Yomeiri", 2025, 1), 2, CancellationToken.None));
        Check.Equal(4, yearFake.Calls.Count);

        Fake seasonFake = Live107();
        Check.Empty(await new StudioMirProvider(seasonFake).ResolveAsync(
            Film(63293, "Свадьба светлячков", "Hotaru no Yomeiri", 2026, 2), 2, CancellationToken.None));

        Film second = Film(63293, "Свадьба светлячков", "Hotaru no Yomeiri Season 2", 2026, 2);
        Check.Empty(await new StudioMirProvider(Live107()).ResolveAsync(second, 2, CancellationToken.None));

        Fake originalFake = Live107();
        Film english = Film(63293, "Firefly Wedding", "Firefly Wedding", 2026);
        Check.Count(2, await new StudioMirProvider(originalFake).ResolveAsync(english, 2, CancellationToken.None));

        Fake movieFake = Live107();
        Film movie = Film(107, "Свадьба светлячков", "Hotaru no Yomeiri", 2026, 0, false);
        Check.Empty(await new StudioMirProvider(movieFake).ResolveAsync(movie, 1, CancellationToken.None));
        Check.Equal(0, movieFake.Calls.Count);

        string subtitles = Page107.Replace("<div id=\"tsmp\"",
            "<span class=\"ani-full-info-con\"><b>Озвучка: </b>Субтитры</span><div id=\"tsmp\"", StringComparison.Ordinal);
        Fake subFake = new Fake().WithSearch(SearchBody(Card107)).WithPage(Path107, subtitles);
        Check.Empty(await new StudioMirProvider(subFake).ResolveAsync(Film107(), 2, CancellationToken.None));

        string strongSubtitles = Page107.Replace("<div id=\"tsmp\"",
            "<div><strong>Озвучка:</strong></div><div>Субтитры</div><div id=\"tsmp\"", StringComparison.Ordinal);
        Fake strongFake = new Fake().WithSearch(SearchBody(Card107)).WithPage(Path107, strongSubtitles);
        Check.Empty(await new StudioMirProvider(strongFake).ResolveAsync(Film107(), 2, CancellationToken.None));

        string loginWall = "<html lang=\"ru\"><body><h1 class=\"ani-title\">Просматривать данную страницу могут только авторизованные пользователи.</h1></body></html>";
        Fake wallFake = new Fake().WithSearch(SearchBody(Card107)).WithPage(Path107, loginWall);
        Check.Empty(await new StudioMirProvider(wallFake).ResolveAsync(Film107(), 2, CancellationToken.None));

        string otherCard = "<div class='ani-bl'><a href='/anime/108-cyberpunk-edgerunners-2' class='m-ani-ti'><h2>Свадьба светлячков</h2></a></div>";
        Fake ambiguous = new Fake().WithSearch(SearchBody(Card107, otherCard))
            .WithPage(Path107, Page107).WithPage("/anime/108-cyberpunk-edgerunners-2", Page107);
        Check.Empty(await new StudioMirProvider(ambiguous).ResolveAsync(Film107(), 2, CancellationToken.None));

        string filmType = Page107.Replace("<div id=\"tsmp\"",
            "<span class=\"ani-full-info-con\"><b>Тип: </b>Полнометражный фильм</span><div id=\"tsmp\"", StringComparison.Ordinal);
        Fake typeFake = new Fake().WithSearch(SearchBody(Card107)).WithPage(Path107, filmType);
        Check.Empty(await new StudioMirProvider(typeFake).ResolveAsync(Film107(), 2, CancellationToken.None));

        string subtitleType = Page107.Replace("<div id=\"tsmp\"",
            "<span class=\"ani-full-info-con\"><b>Тип: </b>ТВ-субтитры</span><div id=\"tsmp\"", StringComparison.Ordinal);
        Fake subtitleTypeFake = new Fake().WithSearch(SearchBody(Card107)).WithPage(Path107, subtitleType);
        Check.Empty(await new StudioMirProvider(subtitleTypeFake).ResolveAsync(Film107(), 2, CancellationToken.None));

        string duplicateYear = Page107.Replace("<span class=\"ani-full-info-con\"><b>Статус: </b>В работе</span>",
            "<span class=\"ani-full-info-con\"><b>Год: </b>2025</span>", StringComparison.Ordinal);
        Fake duplicateFake = new Fake().WithSearch(SearchBody(Card107)).WithPage(Path107, duplicateYear);
        Check.Empty(await new StudioMirProvider(duplicateFake).ResolveAsync(Film107(), 2, CancellationToken.None));
    }

    private static async Task FallbackAsync()
    {
        List<string> calls = new();
        IStudioMirReader reader = new DelegateReader(
            form =>
            {
                calls.Add(form);
                return form == StudioMirProvider.Form("Неизвестное название") ? SearchBody() : SearchBody(Card107);
            },
            path =>
            {
                calls.Add(path);
                return Page107;
            });
        Film film = Film(63293, "Неизвестное название", "Firefly Wedding", 2026);
        IReadOnlyList<StreamOption> found = await new StudioMirProvider(reader).ResolveAsync(film, 2, CancellationToken.None);
        Check.Count(2, found);
        Check.Equal(3, calls.Count);
        Check.Same(StudioMirProvider.Form("Неизвестное название"), calls[0]);
        Check.Same(StudioMirProvider.Form("Firefly Wedding"), calls[1]);
        Check.Same(Path107, calls[2]);

        Fake fake = Live107();
        StudioMirProvider provider = new(fake);
        Film old = Film(63293, "Свадьба светлячков", "Another Original", 2026);
        Check.Empty(await provider.ResolveAsync(old, 9, CancellationToken.None));
        Check.Equal(2, fake.Calls.Count);
        Check.Empty(await provider.ResolveAsync(old, 9, CancellationToken.None));
        Check.Equal(4, fake.Calls.Count);
    }

    private sealed class DelegateReader : IStudioMirReader
    {
        private readonly Func<string, string> post;
        private readonly Func<string, string> get;

        internal DelegateReader(Func<string, string> post, Func<string, string> get)
        {
            this.post = post;
            this.get = get;
        }

        public Task<string> PostAsync(string form, CancellationToken ct) => Task.FromResult(post(form));
        public Task<string> GetAsync(string path, CancellationToken ct) => Task.FromResult(get(path));
    }

    private static Task AllowlistAsync()
    {
        const string hash = "070cb4c10efb65ceff705ba370d3d0be";
        const string prefix = "https://nero.studiomir.club/animes/vids/encoded/107/2/hls/";
        string h720 = Hls1072720;
        string h1080 = Hls10721080;
        string h4k = "https://nero.studiomir.club/animes/vids/encoded/102/1/hls/4k/489e21d7bacb676ff1f290cbe4c3809a_4k.m3u8";
        Check.True(StudioMirProvider.VideoAllowed(h720));
        Check.True(StudioMirProvider.VideoAllowed(h1080));
        Check.True(StudioMirProvider.VideoAllowed(h4k));
        Check.True(StudioMirProvider.VideoAllowed(h720, 107));
        Check.False(StudioMirProvider.VideoAllowed(h720, 108));
        Check.False(StudioMirProvider.VideoAllowed(h720, 0));
        foreach (string? bad in new[]
        {
            null, "", h720 + "\n", " " + h720, "http://nero.studiomir.club/animes/vids/encoded/107/2/hls/720/" + hash + "_720.m3u8",
            "https://outside.invalid/animes/vids/encoded/107/2/hls/720/" + hash + "_720.m3u8",
            "https://nero.studiomir.club.evil.invalid/animes/vids/encoded/107/2/hls/720/" + hash + "_720.m3u8",
            "https://nero.studiomir.club@evil.invalid/animes/vids/encoded/107/2/hls/720/" + hash + "_720.m3u8",
            "https://user@nero.studiomir.club/animes/vids/encoded/107/2/hls/720/" + hash + "_720.m3u8",
            "https://nero.studiomir.club:443/animes/vids/encoded/107/2/hls/720/" + hash + "_720.m3u8",
            "https://NERO.studiomir.club/animes/vids/encoded/107/2/hls/720/" + hash + "_720.m3u8",
            h720 + "?token=1", h720 + "#fragment", h720 + "/", h720.Replace(".m3u8", ".MP4"),
            prefix + "1080/" + hash + "_720.m3u8", prefix + "720/" + hash + "_1080.m3u8",
            prefix + "4k/" + hash + "_2160.m3u8", prefix + "2160/" + hash + "_2160.m3u8",
            prefix + "480/" + hash + "_480.m3u8", prefix + "720/" + hash.ToUpperInvariant() + "_720.m3u8",
            prefix + "720/" + hash[1..] + "_720.m3u8", prefix + "720/" + hash + "0_720.m3u8",
            prefix + "720/" + new string('g', 32) + "_720.m3u8",
            "https://nero.studiomir.club/animes/vids/encoded/0/2/hls/720/" + hash + "_720.m3u8",
            "https://nero.studiomir.club/animes/vids/encoded/107/0/hls/720/" + hash + "_720.m3u8",
            "https://nero.studiomir.club/animes/vids/encoded/107/2/hls/720/../" + hash + "_720.m3u8",
            "https://nero.studiomir.club/animes/vids/encoded/107/2/hls/720/%2e%2e/" + hash + "_720.m3u8",
            "https://nero.studiomir.club/animes/vids/encoded/107/2/hls/720/" + hash + "_720.m3u8 "
        })
        {
            Check.False(StudioMirProvider.VideoAllowed(bad), bad ?? "null");
        }

        string external = Page107.Replace(h1080, "https://outside.invalid/" + hash + "_1080.m3u8", StringComparison.Ordinal);
        IReadOnlyList<StreamOption> left = StudioMirProvider.Options(107, 2, external);
        Check.Count(1, left);
        Check.Equal(720, left[0].Height);
        string foreignCopy = Page107.Replace("/encoded/107/", "/encoded/108/", StringComparison.Ordinal);
        Check.Empty(StudioMirProvider.Options(107, 2, foreignCopy));
        Check.Count(2, StudioMirProvider.Options(108, 2, foreignCopy));
        string swapped = Page107.Replace("[1080p]" + h1080, "[720p]" + h1080, StringComparison.Ordinal);
        Check.Count(1, StudioMirProvider.Options(107, 2, swapped));
        string junk = Page107.Replace(Hls1072720, Hls1072720 + ",[1080p]https://outside.invalid/a.m3u8", StringComparison.Ordinal);
        Check.Count(2, StudioMirProvider.Options(107, 2, junk));
        return Task.CompletedTask;
    }

    private static async Task RejectsMalformedAsync()
    {
        Check.Empty(StudioMirProvider.Options(107, 2, null));
        Check.Empty(StudioMirProvider.Options(107, 2, ""));
        Check.Empty(StudioMirProvider.Options(107, 2, Page107 + new string(' ', StudioMirProvider.MaxPage)));
        Check.Empty(StudioMirProvider.Options(107, 2, Page107.Replace("new Playerjs", "new Something", StringComparison.Ordinal)));
        Check.Empty(StudioMirProvider.Options(107, 2, Page107.Replace("id: \"tsmp\"", "id: \"other\"", StringComparison.Ordinal)));
        Check.Empty(StudioMirProvider.Options(107, 2, Page107.Replace("file: [", "file: [not-json,", StringComparison.Ordinal)));
        Check.Empty(StudioMirProvider.Options(107, 2, Page107 + "<script>new Playerjs({id:\"tsmp\",file:[]});</script>"));
        Check.Empty(StudioMirProvider.Options(107, 2, Page107.Replace("\"title\":\"Серия 1\"", "\"title\":\"Серия 2\"", StringComparison.Ordinal)));
        foreach (string badTitle in new[] { "Серия 2 (спешл)", "Серия 2.1", "Трейлер 2", "Episode 2", "Серия 0", "Серия 10000", "Спешл 2" })
        {
            string mutated = Page107.Replace("\"title\":\"Серия 2\"", "\"title\":\"" + badTitle + "\"", StringComparison.Ordinal);
            Check.Empty(StudioMirProvider.Options(107, 2, mutated), badTitle);
        }
        Check.Count(2, StudioMirProvider.Options(107, 2, Page107.Replace("\"title\":\"Серия 2\"", "\"title\":\"Серия 02\"", StringComparison.Ordinal)));

        System.Text.StringBuilder many = new("[");
        for (int i = 0; i < 501; i++)
        {
            if (i > 0) many.Append(',');
            many.Append("{\"title\":\"Трейлер 1\",\"file\":\"x\"}");
        }
        many.Append(']');
        string flood = "<script>new Playerjs({id:\"tsmp\",file:" + many + "});</script>";
        Check.Empty(StudioMirProvider.Options(107, 2, flood));

        Fake badJson = new Fake().WithSearch("not json").WithPage(Path107, Page107);
        Check.Empty(await new StudioMirProvider(badJson).ResolveAsync(Film107(), 2, CancellationToken.None));
        Check.Equal(1, badJson.Calls.Count);

        Fake tooBig = new Fake().WithSearch(new string('x', StudioMirProvider.MaxSearch + 1)).WithPage(Path107, Page107);
        Check.Empty(await new StudioMirProvider(tooBig).ResolveAsync(Film107(), 2, CancellationToken.None));
        Check.Equal(1, tooBig.Calls.Count);

        Fake hugePage = new Fake().WithSearch(SearchBody(Card107)).WithPage(Path107, Page107 + new string(' ', StudioMirProvider.MaxPage));
        Check.Empty(await new StudioMirProvider(hugePage).ResolveAsync(Film107(), 2, CancellationToken.None));

        string externalCard = "<a href='https://outside.invalid/anime/107-hotaru-no-yomeiri' class='m-ani-ti'><h2>Свадьба светлячков</h2></a>";
        string traversalCard = "<a href='/anime/../107-hotaru-no-yomeiri' class='m-ani-ti'><h2>Свадьба светлячков</h2></a>";
        Fake external = new Fake().WithSearch(SearchBody(externalCard, traversalCard)).WithPage(Path107, Page107);
        Check.Empty(await new StudioMirProvider(external).ResolveAsync(Film107(), 2, CancellationToken.None));
        Check.Equal(2, external.Calls.Count);

        Fake untouched = Live107();
        StudioMirProvider provider = new(untouched);
        Check.Empty(await provider.ResolveAsync(null!, 2, CancellationToken.None));
        Film foreign = new("film-1", "Свадьба светлячков", "Hotaru no Yomeiri", 2026, true, false, "", "", "", 0, 0, 1, 63293, 0);
        Check.Empty(await provider.ResolveAsync(foreign, 2, CancellationToken.None));
        Check.Empty(await provider.ResolveAsync(Film(63293, "", "Hotaru no Yomeiri", 2026), 2, CancellationToken.None));
        Check.Empty(await provider.ResolveAsync(Film(63293, "Свадьба светлячков", "Hotaru no Yomeiri", 0), 2, CancellationToken.None));
        Check.Equal(0, untouched.Calls.Count);

        StudioMirProvider offline = new(new OfflineReader());
        await Check.ThrowsAsync<IOException>(() => offline.ResolveAsync(Film107(), 2, CancellationToken.None));
    }

    private sealed class OfflineReader : IStudioMirReader
    {
        public Task<string> PostAsync(string form, CancellationToken ct) => throw new IOException("offline");
        public Task<string> GetAsync(string path, CancellationToken ct) => Task.FromResult(Page107);
    }

    private static Task CardsAsync()
    {
        IReadOnlyList<StudioMirProvider.Card> cards = StudioMirProvider.Cards(SearchBody(Card107));
        Check.Count(1, cards);
        Check.Same(Path107, cards[0].Path);
        Check.Equal(107, cards[0].AnimeId);
        Check.Same("Свадьба светлячков", cards[0].Title);

        string prefixed = SearchBody(Card107.Replace("href='/anime/107-hotaru-no-yomeiri'", "href='https://studiomir.club/anime/107-hotaru-no-yomeiri'", StringComparison.Ordinal));
        Check.Count(1, StudioMirProvider.Cards(prefixed));
        Check.Empty(StudioMirProvider.Cards("not json"));
        Check.Empty(StudioMirProvider.Cards("{}"));
        Check.Empty(StudioMirProvider.Cards(SearchBody()));
        Check.Count(1, StudioMirProvider.Cards(SearchBody(Card107, Card107)), "duplicate href is collapsed");

        System.Text.StringBuilder manyCards = new();
        for (int i = 1; i <= StudioMirProvider.MaxCards + 1; i++)
            manyCards.Append("<a href='/anime/").Append(i).Append("-test-title' class='m-ani-ti'><h2>Тест ").Append(i).Append("</h2></a>");
        Check.Empty(StudioMirProvider.Cards(SearchBody(manyCards.ToString())));
        return Task.CompletedTask;
    }
}
