using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace Vesper;

internal record Request(string Op, Film? Film, int Season, int Episode, string? Section, string? Query, int Page, CatalogFilter? Filter, string? Url, string? File, bool Refresh);
internal record Source(string Provider,string Voice,int Height,string Url,string Key,string Note);
internal record Reply(IReadOnlyList<Film>? Items = null,bool HasMore = false,string[]? Images = null,
    Source[]? Sources = null,string? Path = null, long? Bytes = null, bool Done = false, string? Error = null, bool Preview = false);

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
            using var stop = q.Op is "sources" or "catalog"
                ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal => {
                    signal.Cancel = true;
                    limit.Cancel();
                }) : null;
            var ct = limit.Token;
            limit.CancelAfter(TimeSpan.FromSeconds(q.Op == "save" ? 21600 : 38));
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
                    await Task.WhenAll(providers.Where(p=>film.Series||!AnimeService.SeriesOnly(p)).Select(async p=>{
                        try {
                            var items=await AnimeService.ResolveAsync(film,film.Series?q.Episode:0,p,ct);
                            var options=new List<Source>();
                            foreach(var s in items) {
                                var ready = await DirectStreams.Default.RefreshAsync(s,ct);
                                options.Add(Map(ready,p));
                            }
                            Send(new(Sources:options.ToArray()));
                        } catch(Exception) { Send(new(Sources:[])); }
                    }));
                }
                break;
            case "rewind":
                await using (var session = await RewindSession.TryOpenAsync(new PlayerSourceInfo(q.Url!),ct))
                {
                    if (session == null) { Send(new(Error:"Кэш недоступен")); break; }
                    Send(new(Path:session.Url));
                    await Task.Run(Console.ReadLine);
                }
                break;
            case "save":
                if(!DownloadSources.TryValidateOnlineUrl(q.Url,out var kind,out var uri,out _)||kind!=OnlineDownloadKind.Hls)throw new IOException();
                var path=Path.GetFullPath(q.File!);
                if(Path.GetDirectoryName(path)!=Environment.CurrentDirectory)throw new IOException();
                await SegmentedVideo.SaveAsync(uri,path,new Progress<long>(n=>Send(new(Bytes:n))),ct);
                Send(new(Done:true));break;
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
internal record PlayerSourceInfo(string Location);
internal static class DownloadTransfer { internal const long MaxDownloadBytes=64L*1024*1024*1024; }
internal static class SegmentedRemuxer {
    internal static async Task RemuxTsToMp4Async(string input, string output,CancellationToken ct){
        var directory = Path.GetDirectoryName(input);
        if (directory == null || Path.GetFileName(input) != "input.ts" || output != Path.Combine(directory,"output.mp4"))
            throw new IOException("Неизвестный путь загрузки");
        var config = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "vesper-remux"))
        {
            UseShellExecute = false, WorkingDirectory = directory
        };
        using var process=Process.Start(config) ?? throw new IOException();
        using var stop=ct.Register(()=>{
            try { if(!process.HasExited)process.Kill(); } catch(InvalidOperationException) {}
        });
        await process.WaitForExitAsync(ct);
        if(process.ExitCode!=0) throw new IOException();
    }
}
