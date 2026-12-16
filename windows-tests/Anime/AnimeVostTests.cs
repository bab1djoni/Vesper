using System.Text.Json;

namespace Vesper.Tests;

internal static class AnimeVostTests
{
    private const string SeriesSearch = """
    {"state":{"status":"ok","rek":1,"page":0,"count":0},"data":[{
      "id":154,"title":"Тетрадь Смерти / Death Note [1-37 из 37]","description":"Тетрадь смерти - культовая сага.",
      "genre":"мистика, триллер, детектив","year":"2006","urlImagePreview":"https://static.openni.ru/uploads/posts/2013-08/1375459718_1.jpg",
      "screenImage":["/uploads/posts/2013-08/1375459663_2.jpg"],"isFavorite":0,"isLikes":0,"rating":50401,"votes":10506,
      "timer":0,"type":"ТВ","director":"Араки Тэцуро",
      "series":"{'1 серия':'2147383621','2 серия':'2147383622','37 серия':'2147383659'}"}]}
    """;

    private const string MovieSearch = """
    {"state":{"status":"ok","rek":1,"page":0,"count":0},"data":[{
      "id":2667,"title":"Ведьмак: Кошмар волка / The Witcher: Nightmare of the Wolf [1 из 1]",
      "description":"Ведьмак Геральт берётся за заказ.","genre":"приключения, фэнтези","year":"2021",
      "urlImagePreview":"https://static.openni.ru/uploads/posts/2021-08/1628500000_1.jpg","screenImage":[""],
      "isFavorite":0,"isLikes":0,"rating":8812,"votes":1894,"timer":0,"type":"полнометражный фильм",
      "director":"Хан Гван-иль","series":"{'Фильм':'2147419118'}"}]}
    """;

    private const string SeriesPlaylist = """
    [{"name":"1 серия","hd":"http://video.animetop.info/720/2147383621.mp4","std":"http://video.animetop.info/2147383621.mp4","preview":"http://media.animetop.info/img/2147383621.jpg"},
     {"name":"2 серия","hd":"http://video.animetop.info/720/2147383622.mp4","std":"http://video.animetop.info/2147383622.mp4","preview":"http://media.animetop.info/img/2147383622.jpg"},
     {"name":"37 серия","hd":"http://video.animetop.info/720/2147383659.mp4","std":"http://video.animetop.info/2147383659.mp4","preview":"http://media.animetop.info/img/2147383659.jpg"}]
    """;

    private const string MoviePlaylist = """
    [{"name":"Фильм","hd":"http://video.animetop.info/720/2147419118.mp4","std":"http://video.animetop.info/2147419118.mp4","preview":"http://media.animetop.info/img/2147419118.jpg"}]
    """;

    private const string NotFound = """{"error":"Ничего не найдено"}""";
    private const string Empty = """{"state":{"status":"ok"},"data":[]}""";

    internal static void Register(List<(string, Func<Task>)> tests)
    {
        tests.Add(("AnimeVost: exact search form and movie fallback", SearchBasicsAsync));
        tests.Add(("AnimeVost: season matching across title shapes", SearchSeasonsAsync));
        tests.Add(("AnimeVost: falls back to base and original queries", SearchFallbackAsync));
        tests.Add(("AnimeVost: rejects wrong year, type, season, subtitles and ambiguity", SearchRejectsAsync));
        tests.Add(("AnimeVost: excludes subtitle IDs and handles invalid input", SearchInvalidAsync));
        tests.Add(("AnimeVost: playlist options, films, HTTPS upgrade and dedup", PlaylistAsync));
        tests.Add(("AnimeVost: canonical MP4 allowlist", AllowlistAsync));
        tests.Add(("AnimeVost: malformed, oversized and long playlists", PlaylistLimitsAsync));
        tests.Add(("AnimeVost: provider flow, cache, clear and failures", FlowAsync));
    }

    private static string Row(int id, string title, string year, string type, string series)
    {
        return "{\"id\":" + id + ",\"title\":\"" + title + "\",\"description\":\"Краткое описание.\"," +
               "\"genre\":\"приключения, фэнтези\",\"year\":\"" + year + "\"," +
               "\"urlImagePreview\":\"https://static.openni.ru/uploads/posts/example.jpg\"," +
               "\"screenImage\":[\"\"],\"isFavorite\":0,\"isLikes\":0,\"rating\":100,\"votes\":10,\"timer\":0," +
               "\"type\":\"" + type + "\",\"director\":\"\",\"series\":\"" + series + "\"}";
    }

    private static string Ok(params string[] rows)
    {
        return "{\"state\":{\"status\":\"ok\",\"rek\":1,\"page\":0,\"count\":0},\"data\":[" + string.Join(",", rows) + "]}";
    }

    private static string Tv(int id, string title, string year) => Row(id, title, year, "ТВ", "{'1 серия':'1'}");
    private static string Film(int id, string title, string year) => Row(id, title, year, "полнометражный фильм", "{'Фильм':'1'}");

    private static Task SearchBasicsAsync()
    {
        List<string> calls = new();
        Film death = Check.AnimeSeries("Тетрадь смерти", "Death Note", 2006, shiki: 1535);
        Func<string, string, CancellationToken, Task<string>> post = (path, form, ct) =>
        {
            calls.Add(path + " " + form);
            if (path != "/search") throw new IOException("Лишний адрес");
            return Task.FromResult(SeriesSearch);
        };
        Check.Equal(154, AnimeVostSearch.FindAsync(death, post, CancellationToken.None).GetAwaiter().GetResult());
        Check.Equal(1, calls.Count);
        Check.Same("/search name=%D0%A2%D0%B5%D1%82%D1%80%D0%B0%D0%B4%D1%8C+%D1%81%D0%BC%D0%B5%D1%80%D1%82%D0%B8", calls[0]);
        Check.Same("name=%D0%A2%D0%B5%D1%82%D1%80%D0%B0%D0%B4%D1%8C+%D1%81%D0%BC%D0%B5%D1%80%D1%82%D0%B8", AnimeVostSearch.Form("Тетрадь смерти"));

        calls.Clear();
        Film movie = Check.AnimeMovie("Твоё имя", "Kimi no Na wa.", 2016, shiki: 32281);
        Func<string, string, CancellationToken, Task<string>> moviePost = (path, form, ct) =>
        {
            calls.Add(path + " " + form);
            return Task.FromResult(Ok(Film(1742, "Твоё имя / Kimi no Na wa. [1 из 1]", "2016")));
        };
        Check.Equal(1742, AnimeVostSearch.FindAsync(movie, moviePost, CancellationToken.None).GetAwaiter().GetResult());
        Check.Equal(1, calls.Count);
        Check.True(calls[0].Contains("name=%D0%A2%D0%B2%D0%BE%D1%91+%D0%B8%D0%BC%D1%8F", StringComparison.Ordinal), calls[0]);
        Film folded = movie with { Title = "Твое имя" };
        Check.Equal(1742, AnimeVostSearch.FindAsync(folded, moviePost, CancellationToken.None).GetAwaiter().GetResult());
        Check.Equal(2, calls.Count);
        Check.True(calls[1].Contains("name=%D0%A2%D0%B2%D0%BE%D0%B5+%D0%B8%D0%BC%D1%8F", StringComparison.Ordinal), calls[1]);
        return Task.CompletedTask;
    }

    private static Task SearchSeasonsAsync()
    {
        string magic = Ok(
            Tv(2497, "Магическая битва / Jujutsu Kaisen [1-24 из 24]", "2020"),
            Film(2879, "Магическая битва (фильм) / Gekijouban Jujutsu Kaisen 0 [1 из 1]", "2021"),
            Tv(3014, "Магическая битва (второй сезон) / Jujutsu Kaisen 2nd Season [1-23 из 23]", "2023"),
            Tv(3774, "Магическая битва (третий сезон) / Jujutsu Kaisen: Shimetsu Kaiyuu - Zenpen [1-12 из 12]", "2026"));
        Func<string, string, CancellationToken, Task<string>> any =
            (path, form, ct) => Task.FromResult(magic);
        Film second = Check.AnimeSeries("Магическая битва 2", "Jujutsu Kaisen 2nd Season", 2023, 2, 51009);
        Check.Equal(3014, AnimeVostSearch.FindAsync(second, any, CancellationToken.None).GetAwaiter().GetResult());
        Film liberty = Check.AnimeSeries("Магическая битва 2", "JUJUTSU KAISEN Season 2", 2023, 2, 51009, 9470);
        Check.Equal(3014, AnimeVostSearch.FindAsync(liberty, any, CancellationToken.None).GetAwaiter().GetResult());

        string frieren = Ok(
            Tv(3044, "Провожающая в последний путь Фрирен / Sousou no Frieren [1-28 из 28]", "2023"),
            Tv(3706, "Провожающая в последний путь Фрирен (второй сезон) / Sousou no Frieren 2nd Season [1-10 из 10]", "2026"));
        Film frieren2 = Check.AnimeSeries("Провожающая в последний путь Фрирен 2", "Sousou no Frieren 2nd Season", 2026, 2, 59978);
        Check.Equal(3706, AnimeVostSearch.FindAsync(frieren2, (p, f, c) => Task.FromResult(frieren), CancellationToken.None).GetAwaiter().GetResult());

        string date = Ok(
            Tv(74, "Рандеву с Жизнью / Date a Live [1-12 из 12]", "2013"),
            Tv(833, "Рандеву с жизнью (второй сезон) / Date a Live II [1-10 из 10]", "2014"),
            Tv(2215, "Рандеву с жизнью (третий сезон) / Date A Live 3rd Season [1-12 из 12]", "2019"),
            Tv(2800, "Рандеву с жизнью (четвёртый сезон) / Date A Live IV [1-12 из 12]", "2022"),
            Tv(3172, "Рандеву с жизнью (пятый сезон) / Date A Live V [1-12 из 12]", "2024"));
        Check.Equal(833, AnimeVostSearch.FindAsync(
            Check.AnimeSeries("Рандеву с жизнью 2", "Date A Live II", 2014, 1, 19163),
            (p, f, c) => Task.FromResult(date), CancellationToken.None).GetAwaiter().GetResult());
        Check.Equal(2800, AnimeVostSearch.FindAsync(
            Check.AnimeSeries("Рандеву с Жизнью 4", "Date A Live 4", 2022, 1, 9061, 9061),
            (p, f, c) => Task.FromResult(date), CancellationToken.None).GetAwaiter().GetResult());
        Check.Equal(3172, AnimeVostSearch.FindAsync(
            Check.AnimeSeries("Рандеву с жизнью 5", "Date A Live V", 2024, 1, 52196),
            (p, f, c) => Task.FromResult(date), CancellationToken.None).GetAwaiter().GetResult());

        string voyage = Ok(Tv(2491, "Путешествие к Бессмертию / FanRen Xiu Xian Chuan [1-200 из 220+] [ОВА 1-4 из 4]", "2020"));
        Check.Equal(2491, AnimeVostSearch.FindAsync(
            Check.AnimeSeries("Путешествие к бессмертию", "Fanren Xiu Xian Zhuan", 2020, 1, 41219),
            (p, f, c) => Task.FromResult(voyage), CancellationToken.None).GetAwaiter().GetResult());
        Check.Equal(2491, AnimeVostSearch.FindAsync(
            Check.AnimeSeries("Путешествие к бессмертию", "Fan ren xiu xian chuan", 2020, 1, 9308, 9308),
            (p, f, c) => Task.FromResult(voyage), CancellationToken.None).GetAwaiter().GetResult());

        string monogatari = Ok(Tv(3229, "Цикл историй: Межсезонье и сезон монстров / Monogatari Series: Off &amp; Monster Season [1-14 из 14]", "2024"));
        Check.Equal(3229, AnimeVostSearch.FindAsync(
            Check.AnimeSeries("Цикл историй: Межсезонье и сезон монстров", "Monogatari Series: Off & Monster Season", 2024),
            (p, f, c) => Task.FromResult(monogatari), CancellationToken.None).GetAwaiter().GetResult());
        return Task.CompletedTask;
    }

    private static Task SearchFallbackAsync()
    {
        string magic = Ok(
            Tv(2497, "Магическая битва / Jujutsu Kaisen [1-24 из 24]", "2020"),
            Tv(3014, "Магическая битва (второй сезон) / Jujutsu Kaisen 2nd Season [1-23 из 23]", "2023"));
        string exact = AnimeVostSearch.Form("Магическая битва 2");
        string baseForm = AnimeVostSearch.Form("Магическая битва");
        List<string> calls = new();
        Func<string, string, CancellationToken, Task<string>> post = (path, form, ct) =>
        {
            calls.Add(path + " " + form);
            if (form == exact) return Task.FromResult(NotFound);
            if (form == baseForm) return Task.FromResult(magic);
            return Task.FromResult(NotFound);
        };
        Film second = Check.AnimeSeries("Магическая битва 2", "Jujutsu Kaisen 2nd Season", 2023, 2, 51009);
        Check.Equal(3014, AnimeVostSearch.FindAsync(second, post, CancellationToken.None).GetAwaiter().GetResult());
        Check.Equal(2, calls.Count);
        Check.Same("/search " + exact, calls[0]);
        Check.Same("/search " + baseForm, calls[1]);

        calls.Clear();
        string movieRow = Ok(Film(2535, "Клинок, рассекающий демонов: Бесконечный поезд / Kimetsu no Yaiba Movie: Mugen Ressha-hen [1 из 1]", "2020"));
        string movieName = AnimeVostSearch.Form("Клинок, рассекающий демонов: Бесконечный поезд. Фильм");
        string movieOriginal = AnimeVostSearch.Form("Kimetsu no Yaiba Movie: Mugen Ressha-hen");
        Func<string, string, CancellationToken, Task<string>> moviePost = (path, form, ct) =>
        {
            calls.Add(path + " " + form);
            if (form == movieName) return Task.FromResult(NotFound);
            if (form == movieOriginal) return Task.FromResult(movieRow);
            return Task.FromResult(NotFound);
        };
        Film movie = Check.AnimeMovie("Клинок, рассекающий демонов: Бесконечный поезд. Фильм", "Kimetsu no Yaiba Movie: Mugen Ressha-hen", 2020, 40456);
        Check.Equal(2535, AnimeVostSearch.FindAsync(movie, moviePost, CancellationToken.None).GetAwaiter().GetResult());
        Check.Equal(2, calls.Count);
        Check.Same("/search " + movieName, calls[0]);
        Check.Same("/search " + movieOriginal, calls[1]);
        return Task.CompletedTask;
    }

    private static Task SearchRejectsAsync()
    {
        string kny = Ok(
            Tv(2252, "Клинок, рассекающий демонов / Kimetsu no Yaiba [1-26 из 26]", "2019"),
            Film(2535, "Клинок, рассекающий демонов: Бесконечный поезд / Kimetsu no Yaiba Movie: Mugen Ressha-hen [1 из 1]", "2020"),
            Tv(2708, "Клинок, рассекающий демонов (второй сезон) / Kimetsu no Yaiba 2nd Season [1-18 из 18]", "2021"),
            Tv(3148, "Клинок, рассекающий демонов (четвёртый сезон) / Kimetsu no Yaiba: Hashira Geiko-hen [1-8 из 8]", "2024"));
        Func<string, string, CancellationToken, Task<string>> any = (p, f, c) => Task.FromResult(kny);
        Check.Equal(0, AnimeVostSearch.FindAsync(
            Check.AnimeSeries("Клинок, рассекающий демонов", "Kimetsu no Yaiba", 2020), any, CancellationToken.None).GetAwaiter().GetResult());
        Check.Equal(0, AnimeVostSearch.FindAsync(
            Check.AnimeMovie("Клинок, рассекающий демонов", "Kimetsu no Yaiba", 2019), any, CancellationToken.None).GetAwaiter().GetResult());
        Check.Equal(0, AnimeVostSearch.FindAsync(
            Check.AnimeSeries("Клинок, рассекающий демонов: Бесконечный поезд", "Kimetsu no Yaiba Movie: Mugen Ressha-hen", 2020), any, CancellationToken.None).GetAwaiter().GetResult());
        Check.Equal(0, AnimeVostSearch.FindAsync(
            Check.AnimeSeries("Клинок, рассекающий демонов: Квартал красных фонарей", "Kimetsu no Yaiba: Yuukaku-hen", 2021, 2), any, CancellationToken.None).GetAwaiter().GetResult());

        string frieren = Ok(
            Tv(3044, "Провожающая в последний путь Фрирен / Sousou no Frieren [1-28 из 28]", "2023"),
            Tv(3706, "Провожающая в последний путь Фрирен (второй сезон) / Sousou no Frieren 2nd Season [1-10 из 10]", "2026"));
        Check.Equal(0, AnimeVostSearch.FindAsync(
            Check.AnimeSeries("Провожающая в последний путь Фрирен", "Sousou no Frieren", 2026, 1, 52991),
            (p, f, c) => Task.FromResult(frieren), CancellationToken.None).GetAwaiter().GetResult());

        string ambiguous = Ok(
            Tv(3014, "Магическая битва (второй сезон) / Jujutsu Kaisen 2nd Season [1-23 из 23]", "2023"),
            Tv(3301, "Магическая битва (второй сезон) / Jujutsu Kaisen 2nd Season [1-23 из 23]", "2023"));
        Film magic2 = Check.AnimeSeries("Магическая битва 2", "Jujutsu Kaisen 2nd Season", 2023, 2, 51009);
        Check.Equal(0, AnimeVostSearch.FindAsync(magic2, (p, f, c) => Task.FromResult(ambiguous), CancellationToken.None).GetAwaiter().GetResult());
        string repeated = Ok(
            Tv(3014, "Магическая битва (второй сезон) / Jujutsu Kaisen 2nd Season [1-23 из 23]", "2023"),
            Tv(3014, "Магическая битва (второй сезон) / Jujutsu Kaisen 2nd Season [1-23 из 23]", "2023"));
        Check.Equal(3014, AnimeVostSearch.FindAsync(magic2, (p, f, c) => Task.FromResult(repeated), CancellationToken.None).GetAwaiter().GetResult());

        string subtitleType = Ok(Row(3014, "Магическая битва (второй сезон) / Jujutsu Kaisen 2nd Season [1-23 из 23]", "2023", "ТВ-субтитры", "{'1 серия':'1'}"));
        Check.Equal(0, AnimeVostSearch.FindAsync(magic2, (p, f, c) => Task.FromResult(subtitleType), CancellationToken.None).GetAwaiter().GetResult());
        string subtitleTitle = Ok(Row(3014, "Магическая битва (второй сезон) [субтитры] / Jujutsu Kaisen 2nd Season [1-23 из 23]", "2023", "ТВ", "{'1 серия':'1'}"));
        Check.Equal(0, AnimeVostSearch.FindAsync(magic2, (p, f, c) => Task.FromResult(subtitleTitle), CancellationToken.None).GetAwaiter().GetResult());
        string noEpisodes = Ok(Row(2353, "Дитя погоды / Tenki no Ko [1 из 1]", "2019", "полнометражный фильм", ""));
        Check.Equal(0, AnimeVostSearch.FindAsync(
            Check.AnimeMovie("Дитя погоды", "Tenki no Ko", 2019, 38826),
            (p, f, c) => Task.FromResult(noEpisodes), CancellationToken.None).GetAwaiter().GetResult());
        return Task.CompletedTask;
    }

    private static async Task SearchInvalidAsync()
    {
        Film death = Check.AnimeSeries("Тетрадь смерти", "Death Note", 2006, shiki: 1535);
        string deathRow = Ok(Tv(154, "Тетрадь Смерти / Death Note [1-37 из 37]", "2006"));
        Func<string, string, CancellationToken, Task<string>> any = (p, f, c) => Task.FromResult(deathRow);
        Check.Equal(154, await AnimeVostSearch.FindAsync(death, any, CancellationToken.None));
        foreach (int id in new[] { 3071, 598, 809 })
        {
            string card = Ok(Tv(id, "Тетрадь Смерти / Death Note [1-37 из 37]", "2006"));
            Check.Equal(0, await AnimeVostSearch.FindAsync(death, (p, f, c) => Task.FromResult(card), CancellationToken.None));
        }

        List<string> calls = new();
        Func<string, string, CancellationToken, Task<string>> counted = (p, f, c) =>
        {
            calls.Add(p + " " + f);
            return Task.FromResult(deathRow);
        };
        Check.Equal(0, await AnimeVostSearch.FindAsync(null!, counted, CancellationToken.None));
        Check.Equal(0, await AnimeVostSearch.FindAsync(death, null!, CancellationToken.None));
        Check.Equal(0, await AnimeVostSearch.FindAsync(new Film("film-1", "Тетрадь смерти", "Death Note", 2006, true, false, "", "", "", 0), counted, CancellationToken.None));
        Check.Equal(0, await AnimeVostSearch.FindAsync(Check.AnimeSeries("", "", 2006), counted, CancellationToken.None));
        Check.Equal(0, await AnimeVostSearch.FindAsync(Check.AnimeSeries("Тетрадь смерти", "Death Note", 0), counted, CancellationToken.None));
        Check.Equal(0, calls.Count);

        Func<string, string, CancellationToken, Task<string>> emptyPost = (p, f, c) =>
        {
            calls.Add(p + " " + f);
            return Task.FromResult(Empty);
        };
        calls.Clear();
        Check.Equal(0, await AnimeVostSearch.FindAsync(death, emptyPost, CancellationToken.None));
        Check.Equal(1, calls.Count);
        calls.Clear();
        Func<string, string, CancellationToken, Task<string>> notFoundPost = (p, f, c) =>
        {
            calls.Add(p + " " + f);
            return Task.FromResult(NotFound);
        };
        Check.Equal(0, await AnimeVostSearch.FindAsync(death, notFoundPost, CancellationToken.None));
        Check.Equal(3, calls.Count);
        calls.Clear();
        IOException offline = new("offline");
        IOException thrown = await Check.ThrowsAsync<IOException>(() => AnimeVostSearch.FindAsync(death, (p, f, c) =>
        {
            calls.Add(p + " " + f);
            throw offline;
        }, CancellationToken.None));
        Check.True(ReferenceEquals(offline, thrown));
        Check.Equal(1, calls.Count);
        await Check.ThrowsAsync<JsonException>(() => AnimeVostSearch.FindAsync(death, (p, f, c) => Task.FromResult("not json"), CancellationToken.None));
    }

    private static Task PlaylistAsync()
    {
        IReadOnlyList<StreamOption> found = AnimeVostProvider.Options(2, SeriesPlaylist);
        Check.Count(2, found);
        Check.Same("https://video.animetop.info/720/2147383622.mp4", found[0].Url);
        Check.Same("720p", found[0].Label);
        Check.Equal(720, found[0].Height);
        Check.Same("AnimeVost", found[0].Studio);
        Check.Same("https://video.animetop.info/2147383622.mp4", found[1].Url);
        Check.Same("480p", found[1].Label);
        Check.Equal(480, found[1].Height);
        foreach (StreamOption option in found)
        {
            Check.True(AnimeVostProvider.VideoAllowed(option.Url));
            Check.False(option.Url.StartsWith("http://", StringComparison.Ordinal));
        }
        Check.Count(2, AnimeVostProvider.Options(37, SeriesPlaylist));
        Check.Empty(AnimeVostProvider.Options(3, SeriesPlaylist));
        Check.Empty(AnimeVostProvider.Options(0, SeriesPlaylist));
        Check.Empty(AnimeVostProvider.Options(-2, SeriesPlaylist));

        string duplicate = """
        [{"name":"2 серия","hd":"http://video.animetop.info/720/2147383622.mp4","std":"http://video.animetop.info/2147383622.mp4"},
         {"name":"02 серия","hd":"http://video.animetop.info/720/2147383622.mp4","std":"http://video.animetop.info/2147383622.mp4"}]
        """;
        Check.Empty(AnimeVostProvider.Options(2, duplicate));
        foreach (string name in new[] { "2 серия (спешл)", "12 серия", "2 серия 1", "Фильм", "ОВА", "2 серия.", "серия 2", "" })
        {
            string body = "[{\"name\":\"" + name + "\",\"hd\":\"http://video.animetop.info/720/2147383622.mp4\"}]";
            Check.Empty(AnimeVostProvider.Options(2, body), name);
        }
        string spaced = """
        [{"name":" 2  серия ","hd":"http://video.animetop.info/720/2147383622.mp4","std":"http://video.animetop.info/2147383622.mp4"}]
        """;
        Check.Count(2, AnimeVostProvider.Options(2, spaced));

        Check.Count(2, AnimeVostProvider.Options(false, 0, MoviePlaylist));
        Check.Empty(AnimeVostProvider.Options(false, 0, MoviePlaylist.Replace("Фильм", "1 серия")));
        Check.Empty(AnimeVostProvider.Options(false, 0, MoviePlaylist.Replace("Фильм", "ОВА")));
        Check.Empty(AnimeVostProvider.Options(false, 0, SeriesPlaylist));
        Check.Empty(AnimeVostProvider.Options(true, 1, MoviePlaylist));
        Check.Empty(AnimeVostProvider.Options(false, 1, MoviePlaylist));
        string movieTwice = """
        [{"name":"Фильм","hd":"http://video.animetop.info/720/2147419118.mp4"},
         {"name":"фильм","hd":"http://video.animetop.info/720/2147419118.mp4"}]
        """;
        Check.Empty(AnimeVostProvider.Options(false, 0, movieTwice));
        string upper = """
        [{"name":"фильм","hd":"http://video.animetop.info/720/2147419118.mp4","std":"http://video.animetop.info/2147419118.mp4"}]
        """;
        Check.Count(2, AnimeVostProvider.Options(false, 0, upper));

        string hd = "http://video.animetop.info/720/2147383622.mp4";
        string sd = "http://video.animetop.info/2147383622.mp4";
        string onlySd = "[{\"name\":\"2 серия\",\"hd\":\"http://outside.invalid/720/2147383622.mp4\",\"std\":\"" + sd + "\"}]";
        IReadOnlyList<StreamOption> onlySdFound = AnimeVostProvider.Options(2, onlySd);
        Check.Count(1, onlySdFound);
        Check.Equal(480, onlySdFound[0].Height);
        string onlyHd = "[{\"name\":\"2 серия\",\"hd\":\"" + hd + "\",\"std\":\"http://video.animetop.info.evil.invalid/2147383622.mp4\"}]";
        Check.Count(1, AnimeVostProvider.Options(2, onlyHd));
        string dedup = "[{\"name\":\"2 серия\",\"hd\":\"" + hd + "\",\"std\":\"" + hd + "\"}]";
        IReadOnlyList<StreamOption> dedupFound = AnimeVostProvider.Options(2, dedup);
        Check.Count(1, dedupFound);
        Check.Equal(720, dedupFound[0].Height);
        foreach (string bad in new[]
        {
            "http://outside.invalid/720/2147383622.mp4", "https://outside.invalid/720/2147383622.mp4",
            "http://video.animetop.info@outside.invalid/720/2147383622.mp4",
            "http://outside.invalid@video.animetop.info/720/2147383622.mp4",
            "http://video.animetop.info:80/720/2147383622.mp4", "http://video.animetop.info/720/2147383622.mp4?x=1",
            "http://video.animetop.info/720/../2147383622.mp4", "http://video.animetop.info/720/2147383622.m3u8",
            "http://video.animetop.info/720/2147383622.MP4", "http://video.animetop.info/720//2147383622.mp4",
            "http://video.animetop.info/720/0.mp4", "ftp://video.animetop.info/720/2147383622.mp4",
            "//video.animetop.info/720/2147383622.mp4"
        })
        {
            string body = "[{\"name\":\"2 серия\",\"hd\":\"" + bad + "\",\"std\":\"" + bad + "\"}]";
            Check.Empty(AnimeVostProvider.Options(2, body), bad);
        }
        Check.Empty(AnimeVostProvider.Options(2, "[{\"name\":\"2 серия\",\"hd\":null,\"std\":null}]"));
        return Task.CompletedTask;
    }

    private static Task AllowlistAsync()
    {
        Check.True(AnimeVostProvider.VideoAllowed("https://video.animetop.info/720/2147383622.mp4"));
        Check.True(AnimeVostProvider.VideoAllowed("https://video.animetop.info/2147383622.mp4"));
        foreach (string? bad in new[]
        {
            null, "", "http://video.animetop.info/720/2147383622.mp4", "http://video.animetop.info/2147383622.mp4",
            "https://video.animetop.info/720/2147383622.mp4?token=1", "https://video.animetop.info/720/2147383622.mp4#fragment",
            "https://video.animetop.info:443/720/2147383622.mp4", "https://video.animetop.info:8443/720/2147383622.mp4",
            "https://evil.invalid/720/2147383622.mp4", "https://video.animetop.info.evil.invalid/720/2147383622.mp4",
            "https://sub.video.animetop.info/720/2147383622.mp4", "https://video.animetop.info@evil.invalid/720/2147383622.mp4",
            "https://user@video.animetop.info/720/2147383622.mp4", "https://5.9.24.202/720/2147383622.mp4",
            "https://video.animetop.info./720/2147383622.mp4", "https://VIDEO.ANIMETOP.INFO/720/2147383622.mp4",
            "https://video.animetop.info/720/../2147383622.mp4", "https://video.animetop.info/720/%2e%2e/2147383622.mp4",
            "https://video.animetop.info/720//2147383622.mp4", "https://video.animetop.info/480/2147383622.mp4",
            "https://video.animetop.info/720/2147383622.m3u8", "https://video.animetop.info/720/abc.mp4",
            "https://video.animetop.info/720/0.mp4", "https://video.animetop.info/720/1234567890123.mp4",
            "https://video.animetop.info/720/2147383622.mp4/", "https://video.animetop.info/720/2147383622.MP4",
            "https://video.animetop.info/720/2147383622.mp4 ", "https://video.animetop.info/720/2147383622.mp4\n",
            " https://video.animetop.info/720/2147383622.mp4", "https://video.animetop.info\\@evil.invalid/720/2147383622.mp4",
            "file:///video.animetop.info/720/2147383622.mp4", "https://video.animetop.info/720/2147383622.mp4?"
        })
        {
            Check.False(AnimeVostProvider.VideoAllowed(bad), bad ?? "null");
        }
        Check.False(AnimeVostProvider.VideoAllowed("https://video.animetop.info/720/" + new string('1', 300) + ".mp4"));
        return Task.CompletedTask;
    }

    private static Task PlaylistLimitsAsync()
    {
        foreach (string bad in new[]
        {
            "", "not json", "{", "null", "[]", "{}", "{\"status\":\"fail\",\"error\":\"Тайтл с таким id не найден\"}",
            "[null,1,\"x\",[]]", "[{\"name\":2,\"hd\":\"http://video.animetop.info/720/2147383622.mp4\"}]",
            "[{\"hd\":\"http://video.animetop.info/720/2147383622.mp4\"}]",
            "[{\"name\":\"2 серия\",\"hd\":{\"url\":\"http://video.animetop.info/720/2147383622.mp4\"}}]"
        })
        {
            Check.Empty(AnimeVostProvider.Options(2, bad), bad);
        }
        System.Text.StringBuilder many = new("[");
        for (int i = 0; i < 2501; i++)
        {
            if (i > 0) many.Append(',');
            many.Append("{\"name\":\"2 серия\",\"hd\":\"http://video.animetop.info/720/2147383622.mp4\"}");
        }
        many.Append(']');
        Check.Empty(AnimeVostProvider.Options(2, many.ToString()));
        Check.Empty(AnimeVostProvider.Options(2, new string('x', 512 * 1024 + 1)));

        static string LongPlaylist(int count)
        {
            System.Text.StringBuilder builder = new("[");
            for (int episode = 1; episode <= count; episode++)
            {
                if (episode > 1) builder.Append(',');
                builder.Append("{\"name\":\"").Append(episode)
                    .Append(" серия\",\"hd\":\"http://video.animetop.info/720/2147383622.mp4\",\"std\":\"http://video.animetop.info/2147383622.mp4\"}");
            }
            builder.Append(']');
            return builder.ToString();
        }
        string onePiece = LongPlaylist(1177);
        Check.Count(2, AnimeVostProvider.Options(1177, onePiece));
        Check.Count(2, AnimeVostProvider.Options(1, onePiece));
        Check.Count(2, AnimeVostProvider.Options(2500, LongPlaylist(2500)));
        return Task.CompletedTask;
    }

    private static async Task FlowAsync()
    {
        Film series = Check.AnimeSeries("Тетрадь смерти", "Death Note", 2006, 1, 1535);
        List<string> calls = new();
        AnimeVostProvider provider = new((path, form, ct) =>
        {
            calls.Add(path + " " + form);
            if (path == "/search") return Task.FromResult(SeriesSearch);
            if (path == "/playlist") return Task.FromResult(SeriesPlaylist);
            throw new IOException("Лишний адрес");
        });
        IReadOnlyList<StreamOption> found = await provider.ResolveAsync(series, 2, CancellationToken.None);
        Check.Count(2, found);
        Check.Equal(2, calls.Count);
        Check.True(calls[0].StartsWith("/search name=", StringComparison.Ordinal), calls[0]);
        Check.False(calls[0].Contains("Тетрадь", StringComparison.Ordinal));
        Check.Same("/playlist id=154", calls[1]);
        Check.Count(2, await provider.ResolveAsync(series, 2, CancellationToken.None));
        Check.Equal(2, calls.Count);
        provider.Clear();
        Check.Count(2, await provider.ResolveAsync(series, 2, CancellationToken.None));
        Check.Equal(4, calls.Count);

        Film movie = Check.AnimeMovie("Ведьмак: Кошмар волка", "The Witcher: Nightmare of the Wolf", 2021, 2667);
        List<string> movieCalls = new();
        AnimeVostProvider movieProvider = new((path, form, ct) =>
        {
            movieCalls.Add(path + " " + form);
            return Task.FromResult(path == "/search" ? MovieSearch : MoviePlaylist);
        });
        IReadOnlyList<StreamOption> movieFound = await movieProvider.ResolveAsync(movie, 0, CancellationToken.None);
        Check.Count(2, movieFound);
        Check.Same("https://video.animetop.info/720/2147419118.mp4", movieFound[0].Url);
        Check.Same("/playlist id=2667", movieCalls[1]);
        Check.Empty(await movieProvider.ResolveAsync(series, 0, CancellationToken.None));

        List<string> missingCalls = new();
        AnimeVostProvider missing = new((path, form, ct) =>
        {
            missingCalls.Add(path + " " + form);
            return Task.FromResult(Empty);
        });
        Check.Empty(await missing.ResolveAsync(series, 2, CancellationToken.None));
        Check.Equal(1, missingCalls.Count);
        Check.True(missingCalls[0].StartsWith("/search ", StringComparison.Ordinal));

        AnimeVostProvider failedPlaylist = new((path, form, ct) =>
        {
            if (path == "/search") return Task.FromResult(SeriesSearch);
            return Task.FromResult("{\"status\":\"fail\",\"error\":\"Тайтл с таким id не найден\"}");
        });
        Check.Empty(await failedPlaylist.ResolveAsync(series, 2, CancellationToken.None));
        Check.Empty(await failedPlaylist.ResolveAsync(series, 2, CancellationToken.None));

        int callsInvalid = 0;
        AnimeVostProvider untouched = new((path, form, ct) =>
        {
            callsInvalid++;
            return Task.FromResult(SeriesSearch);
        });
        Check.Empty(await untouched.ResolveAsync(new Film("film-1", "Тетрадь смерти", "Death Note", 2006, true, false, "", "", "", 0), 2, CancellationToken.None));
        Check.Empty(await untouched.ResolveAsync(Check.AnimeSeries("", "Death Note", 2006), 2, CancellationToken.None));
        Check.Empty(await untouched.ResolveAsync(Check.AnimeSeries("Тетрадь смерти", "Death Note", 0), 2, CancellationToken.None));
        Check.Empty(await untouched.ResolveAsync(series, 0, CancellationToken.None));
        Check.Empty(await untouched.ResolveAsync(series, 100000, CancellationToken.None));
        Check.Empty(await untouched.ResolveAsync(Check.AnimeMovie("Тетрадь смерти", "Death Note", 2006), 1, CancellationToken.None));
        Check.Equal(0, callsInvalid);

        AnimeVostProvider offline = new((path, form, ct) => throw new IOException("offline"));
        await Check.ThrowsAsync<IOException>(() => offline.ResolveAsync(series, 2, CancellationToken.None));
        AnimeVostProvider malformed = new((path, form, ct) => Task.FromResult("not json"));
        Check.Empty(await malformed.ResolveAsync(series, 2, CancellationToken.None));
        AnimeVostProvider malformedPlaylist = new((path, form, ct) => Task.FromResult(path == "/search" ? SeriesSearch : "{"));
        Check.Empty(await malformedPlaylist.ResolveAsync(series, 2, CancellationToken.None));
    }
}
