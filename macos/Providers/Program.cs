using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace Vesper;

internal record Request(string Op, Film? Film, int Season, int Episode, string? Section, string? Query, int Page, CatalogFilter? Filter, bool Refresh, Source? Selected, bool Download, byte[]? Release);
internal record Source(string Provider,string Voice,int Height,string Url,string Key,string Note,string? Master);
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
                Send(new(Images:(await GalleryService.LoadAsync(film,ct,q.Release)).ToArray())); break;
            case "path":
                Send(new(Path:await GalleryService.ResolveZonaPathAsync(film,ct)));break;
            case "prepare":
                if (q.Selected is not { Provider:"anidub", Master:not null } row) throw new InvalidDataException();
                var selected = new StreamOption("AniDUB",row.Url,row.Height,row.Voice) { AniDubMaster=row.Master };
                var ready = await DirectStreams.Default.RefreshAsync(selected,ct,
                    q.Download ? "Vesper/1.8.6 Windows" : DownloadHttp.UserAgent);
                Send(new(Sources:[Map(ready,"anidub")]));
                break;
            case "sources":
                if (!film.Anime) {
                    var found = await DirectStreams.Default.ResolveAsync(VideoRequest.From(film,q.Season,q.Episode),ct);
                    Send(new(Sources:found.Select(s=>Map(s,s.Source?.Provider ?? "Видео")).ToArray()));
                } else {
                    string[] providers = ["aniliberty","animevost","tsm","animedia","sameband","anidub"];
                    var results = await Task.WhenAll(providers.Where(p=>film.Series||!AnimeService.SeriesOnly(p)).Select(async p=>{
                        try {
                            var episode = film.Series ? q.Episode : 0;
                            var items = p == "aniliberty" && q.Release != null
                                ? await new AniLibertyProvider((request,token) =>
                                    ProviderEngine.ExchangeAsync(request,token,14,q.Release)).ResolveAsync(film,episode,ct)
                                : await AnimeService.ResolveAsync(film,episode,p,ct);
                            Send(new(Sources:items.Select(s=>Map(s,p)).ToArray()));
                            return (found:items.Count>0, failed:false);
                        } catch(Exception) when (!ct.IsCancellationRequested) {
                            Send(new(Sources:[]));
                            return (found:false, failed:true);
                        }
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
        option.Height,option.Url,option.Source?.Key ?? provider,option.RuntimeWarning,option.AniDubMaster);
}

internal static class CinemaPlayback {
    internal const string LegalUnavailableMessage="Видео недоступно по требованию правообладателя.";
    internal const string PageTimeoutMessage="Превышено время ожидания.";
    internal const string PageConnectionMessage="Не удалось подключиться.";
    internal class PageUnavailableException(string message,Exception? cause=null):IOException(message,cause);
}
internal static class DownloadTransfer { internal const long MaxDownloadBytes=64L*1024*1024*1024; }
