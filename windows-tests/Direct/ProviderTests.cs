using System.Text.Json;
using Vesper;

internal static class ProviderTests
{
    internal static void Run(Action<bool, string> check)
    {
        var film = new VideoRequest("qa", "Кино", "Test Film", 2021, 0, 0) { Minutes = 65 };
        var episode = film with { Season = 2, Episode = 3 };
        var find = DirectProvider.Request("ok", episode);
        check((string?)find["op"] == "provider" && (string?)find["mode"] == "find" && !find.ContainsKey("source")
            && (int?)find["query"]?["season"] == 2 && (int?)find["query"]?["episode"] == 3
            && (int?)find["query"]?["minutes"] == 65 && (string?)find["query"]?["original"] == "Test Film",
            "search sends the selected episode and runtime");
        using var search = JsonDocument.Parse("""
            {"sources":[{"provider":"ok","key":"123","voice":"Дубляж","seconds":3900},
                        {"provider":"rutube","key":"abc"},{"provider":"ok","key":"https://example.org/a"}]}
            """);
        var source = MobileSourcesTests.ReadSources(DirectProvider.Ok, film, search.RootElement).Single();
        check(source is { Provider: "ОК", Key: "123", Voice: "Дубляж", DurationSeconds: 3900 } && source.Request == film,
            "keep only publication keys from the requested provider");
        var extract = DirectProvider.Request("ok", film, source);
        check((string?)extract["mode"] == "extract" && (string?)extract["source"]?["provider"] == "ok"
            && (string?)extract["source"]?["key"] == "123" && (string?)extract["source"]?["voice"] == "Дубляж"
            && (int?)extract["source"]?["seconds"] == 3900, "refresh sends the selected publication");
        var hint = source with { DurationSeconds = 0, Voice = "" };
        using var resolved = JsonDocument.Parse("""
            {"streams":[{"provider":"ok","key":"123","height":720,"seconds":10800,"rank":2,"voice":"Дубляж",
                "url":"https://vd12.okcdn.ru/?id=123&expires=1999999999&sig=fixture"}]}
            """);
        var mobile = DirectProvider.Ok.ReadStreams(hint, resolved.RootElement).Single() with { Source = hint };
        check(mobile.RuntimeWarning == "180 мин вместо 65 мин" && mobile.Source.DurationSeconds == 0,
            "show extracted duration without changing the mobile hint used for refresh");
        foreach (var (provider, id, url, label) in new[]
        {
            (DirectProvider.Ok, "ok", "https://vd12.okcdn.ru/?id=123&expires=1999999999&sig=fixture", "ОК · MP4"),
            (DirectProvider.Rutube, "rutube", "https://a.rtbcdn.ru/stream.m3u8", "RUTUBE · Студия"),
            (DirectProvider.Mosfilm, "mosfilm", "https://bl.rutube.ru/stream.m3u8", "RUTUBE · Студия"),
            (DirectProvider.Archive, "archive", "https://dn800307.us.archive.org/0/items/test_film/test.mp4", "Internet Archive · MP4"),
            (DirectProvider.Commons, "commons", "https://upload.wikimedia.org/wikipedia/commons/1/12/test.webm", "Wikimedia Commons · WebM")
        })
        {
            var selected = source with { Provider = provider.Name, Channel = "Студия" };
            using var reply = JsonDocument.Parse($$"""
                {"streams":[
                    {"provider":"{{id}}","key":"123","height":462,"voice":"Дубляж","url":"{{url}}"},
                    {"provider":"{{id}}","key":"456","height":720,"voice":"Дубляж","url":"{{url}}"},
                    {"provider":"{{id}}","key":"123","height":720,"voice":"Оригинал","url":"{{url}}"},
                    {"provider":"{{id}}","key":"123","height":720,"voice":"Дубляж","url":"https://example.org/other.mp4"},
                    {"provider":"other","key":"123","height":720,"voice":"Дубляж","url":"{{url}}"}
                ]}
                """);
            var option = provider.ReadStreams(selected, reply.RootElement).Single();
            check(option is { Height: 462, Studio: "Дубляж" } && option.Url == url && option.Label == label,
                $"{provider.Name} preserves stream and rejects another publisher, key, voice or host");
            check(provider.Supports(film) && provider.Supports(episode) == (id is "ok" or "rutube"),
                $"{provider.Name} episode support");
        }
    }
}
