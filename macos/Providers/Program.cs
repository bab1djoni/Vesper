using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace Vesper;

internal record Request(string Op, Film? Film, int Season, int Episode, string? Section, string? Query, int Page, CatalogFilter? Filter, bool Refresh);
internal record Source(string Provider,string Voice,int Height,string Url,string Key,string Note);
internal record Reply(IReadOnlyList<Film>? Items = null,bool HasMore = false,string[]? Images = null,
    Source[]? Sources = null,string? Path = null, string? Error = null, bool Preview = false);

[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase,PropertyNameCaseInsensitive=true, DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Request)),JsonSerializable(typeof(Reply)),JsonSerializable(typeof(CatalogHttp.RawDisk)),JsonSerializable(typeof(CatalogCache.ResultFile))]
internal partial class Wire: JsonSerializerContext {}

internal static class Program {
    static void Send(Reply reply) => Console.WriteLine(JsonSerializer.Serialize(reply,Wire.Default.Reply));

    // Emit the first shelf synchronously so it cannot overtake the final result.
    sealed class PreviewShelf : IProgress<IReadOnlyList<Film>> {
        public void Report(IReadOnlyList<Film> films) => Send(new(Items:films,Preview:true));
    }
    static async Task Main() {
        using var limit = new CancellationTokenSource();
        try {
            var q = JsonSerializer.Deserialize(Console.ReadLine() ?? "", Wire.Default.Request)!;
            using var stop = PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal => {
                signal.Cancel = true;
                limit.Cancel();
            });
            var ct = limit.Token;
            limit.CancelAfter(TimeSpan.FromSeconds(38));
            var film = q.Film!;
            CatalogHttp.Refresh = q.Refresh;
            switch(q.Op) {
            case "catalog":
                var page = await CatalogService.LoadPageAsync(q.Section!,q.Query ?? "",q.Page,q.Filter ?? new(),ct,new PreviewShelf());
                Send(new(Items:page.Items,HasMore:page.HasMore)); break;
            case "gallery":
                Send(new(Images:(await GalleryService.LoadAsync(film,ct)).ToArray())); break;
            case "path":
                Send(new(Path:await GalleryService.ResolveZonaPathAsync(film,ct)));break;
            case "sources":
                if (!film.Anime) {
                    var found = await DirectStreams.Default.ResolveAsync(VideoRequest.From(film,q.Season,q.Episode),ct);
                    Send(new(Sources:found.Select(s=>Map(s,s.Source?.Provider ?? "Видео")).ToArray()));
                } else {
                    string[] providers = ["aniliberty","animevost","tsm","animedia","sameband","anidub"];
                    var results = await Task.WhenAll(providers.Where(p=>film.Series||!AnimeService.SeriesOnly(p)).Select(async p=>{
                        var options = new List<Source>();
                        bool failed = false;
                        try {
                            var items=await AnimeService.ResolveAsync(film,film.Series?q.Episode:0,p,ct);
                            foreach(var s in items) {
                                try {
                                    var ready = await DirectStreams.Default.RefreshAsync(s,ct);
                                    options.Add(Map(ready,p));
                                } catch(CinemaPlayback.PageUnavailableException) { failed = true; }
                            }
                        } catch(Exception) when (!ct.IsCancellationRequested) { failed = true; }
                        finally { Send(new(Sources:options.ToArray())); }
                        return (found:options.Count > 0, failed);
                    }));
                    if (!results.Any(r=>r.found) && results.Any(r=>r.failed))
                        Send(new(Error:"Источник недоступен"));
                }
                break;
            }
        } catch(Exception) { Send(new(Error:"Источник недоступен")); }
        finally { CatalogHttp.TrimCache(); }
    }
    static Source Map(StreamOption option,string provider) => new(provider,
        string.IsNullOrWhiteSpace(option.Studio)?option.Source?.Voice ?? "":option.Studio,
        option.Height,option.Url,option.Source?.Key ?? provider,option.RuntimeWarning);
}

internal static class CinemaPlayback {
    internal const string LegalUnavailableMessage="Видео недоступно по требованию правообладателя.";
    internal const string PageTimeoutMessage="Превышено время ожидания.";
    internal const string PageConnectionMessage="Не удалось подключиться.";
    internal class PageUnavailableException(string message,Exception? cause=null):IOException(message,cause);
}
internal static class DownloadTransfer { internal const long MaxDownloadBytes=64L*1024*1024*1024; }
