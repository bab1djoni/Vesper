using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Vesper;

internal sealed record CinemaPopupOption(string Text, string SubText, bool Active, bool Disabled);

internal sealed record CinemaPopupState(
    string Title,
    IReadOnlyList<CinemaPopupOption> Qualities,
    IReadOnlyList<CinemaPopupOption> Audios);

internal sealed record CinemaMediaEvent(string Url, int Status, string ContentType, long Sequence = 0);

internal sealed record CinemaSelectedMedia(string Url, bool IsManifest);

internal static class CinemaOptionDiscovery
{
    private const double HiddenWebOffset = -20000;
    private const int MaxFrames = 32;
    private const int MaxMediaEvents = 1024;
    private const string TimeoutMessage =
        "Плеер не передал варианты видео вовремя. Повторите попытку позже.";
    private const string BrowserLaunchErrorMessage =
        "Не удалось запустить встроенный браузер. Установите компонент Microsoft Edge WebView2 Runtime и повторите попытку.";

    private static readonly Regex QualityDigitsRx = new(
        @"(?<!\d)(\d{3,4})(?!\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] SegmentExtensions =
    {
        ".ts", ".m4s", ".aac", ".vtt", ".srt", ".key", ".jpg", ".jpeg", ".png", ".webp", ".gif"
    };

    private const string EnsurePopupScript = """
        (function(){
            var p=document.querySelector('.vjs-settings-popup');
            if(p&&p.isConnected)return 'open';
            var b=document.querySelector('.vjs-quality-button');
            if(!b)return 'missing';
            b.click();
            return 'clicked';
        })()
        """;

    private const string ReadPopupScript = """
        (function(){
            var p=document.querySelector('.vjs-settings-popup');
            if(!p||!p.isConnected)return JSON.stringify({good:false,title:'',quality:[],audio:[]});
            function clean(v,n){return String(v||'').replace(/\s+/g,' ').trim().slice(0,n);}
            function info(b,activeClass){
                var t=b.querySelector(':scope > .vjs-button-option-text');
                var s=b.querySelector(':scope > .vjs-button-option-text-stream');
                var cls=String(b.className||'');
                return {
                    text:clean(t?t.textContent:(b.textContent||''),240),
                    sub:clean(s?s.textContent:'',80),
                    active:cls.split(/\s+/).indexOf(activeClass)>=0,
                    disabled:!!b.disabled||b.getAttribute('aria-disabled')==='true'||/\bdisabled\b/i.test(cls)
                };
            }
            return JSON.stringify({
                good:true,
                title:clean((p.querySelector('.vjs-settings-title')||{}).textContent||'',120),
                quality:Array.from(p.querySelectorAll('.vjs-quality-option')).slice(0,32).map(function(b){return info(b,'vjs-quality-option-active');}),
                audio:Array.from(p.querySelectorAll('.vjs-audio-option')).slice(0,64).map(function(b){return info(b,'vjs-audio-option-active');})
            });
        })()
        """;

    private const string MarkPerfScript =
        "(function(){window.__vesperOptMark=performance.now();return 'ok';})()";

    private const string PauseVideosScript = """
        (function(){
            var vs=document.querySelectorAll('video');
            for(var i=0;i<vs.length;i++){
                try{vs[i].muted=true;vs[i].pause();}catch(e){}
            }
            return 'ok';
        })()
        """;

    private const string SnapshotScript = """
        (function(){
            var v=document.querySelector('video');
            var perf=[];
            try{
                performance.getEntriesByType('resource').forEach(function(e){
                    if(e.startTime>=(window.__vesperOptMark||0)&&/^https:\/\//i.test(e.name)&&perf.length<80)perf.push(e.name);
                });
            }catch(e){}
            var s=v?(v.currentSrc||v.src||''):'';
            if(v){try{v.muted=true;}catch(e){}}
            return JSON.stringify({
                src:s,
                ready:v?(v.readyState|0):0,
                duration:(v&&typeof v.duration==='number'&&isFinite(v.duration)&&v.duration>0)?Math.round(v.duration*1000):0,
                width:v?(v.videoWidth|0):0,
                height:v?(v.videoHeight|0):0,
                error:v&&v.error?(v.error.code|0):0,
                blob:/^blob:/i.test(s),
                eme:!!(v&&(v.mediaKeys||v.webkitKeys)),
                perf:perf
            });
        })()
        """;

    private const string FrameProbeScript = """
        (function(){
            function clean(v,n){return String(v||'').slice(0,n);}
            var videos=[];
            var vids=document.querySelectorAll('video');
            for(var i=0;i<vids.length&&videos.length<8;i++){
                var v=vids[i];
                if(v.closest&&v.closest('.vjs-ad-playing,.vast-ad-playing'))continue;
                var inPlayer=!!(v.closest&&v.closest('.video-js'))||v.classList.contains('vjs-tech')||v.id==='player_html5_api'||v.id==='player';
                if(!inPlayer&&vids.length>1)continue;
                var tags=[];
                var ss=v.querySelectorAll('source');
                for(var j=0;j<ss.length&&tags.length<16;j++){
                    tags.push({src:clean(ss[j].src||'',8192),type:clean(ss[j].type||'',80),label:clean(ss[j].label||'',80),res:clean(ss[j].res||'',40)});
                }
                var s=v.currentSrc||v.src||(tags[0]||{}).src||'';
                var d=(typeof v.duration==='number'&&isFinite(v.duration)&&v.duration>0)?Math.round(v.duration*1000):0;
                videos.push({
                    src:clean(s,8192),
                    currentSrc:clean(v.currentSrc||'',8192),
                    rawSrc:clean(v.src||'',8192),
                    sources:tags,
                    origin:location.origin,
                    ready:v.readyState|0,
                    duration:d,
                    width:v.videoWidth|0,
                    height:v.videoHeight|0,
                    error:v.error?(v.error.code|0):0,
                    blob:/^blob:/i.test(s),
                    eme:!!(v.mediaKeys||v.webkitKeys)
                });
            }
            var videojs=[];
            try{
                if(window.videojs&&typeof window.videojs.getPlayers==='function'){
                    var players=window.videojs.getPlayers()||{};
                    for(var id in players){
                        if(videojs.length>=8)break;
                        var p=players[id];
                        var list=[];
                        try{
                            if(p&&typeof p.currentSources==='function'){
                                var cs=p.currentSources()||[];
                                for(var k=0;k<cs.length&&list.length<16;k++){
                                    list.push({src:clean(cs[k].src||'',8192),type:clean(cs[k].type||'',80),label:clean(cs[k].label||'',80),res:clean(cs[k].res||'',40)});
                                }
                            }
                        }catch(e){}
                        videojs.push({id:clean(id,80),sources:list});
                    }
                }
            }catch(e){}
            return JSON.stringify({
                origin:location.origin,
                href:clean(location.href,2048),
                videos:videos,
                videojs:videojs,
                qualityButton:!!document.querySelector('.vjs-quality-button'),
                popupOpen:!!document.querySelector('.vjs-settings-popup')
            });
        })()
        """;

#if VESPER_QA
    internal static Action<CoreWebView2, CoreWebView2Environment>? QaCoreConfigured { get; set; }
    internal static Func<CoreWebView2WebResourceRequestedEventArgs, CoreWebView2Environment, bool>? QaInterceptRequest { get; set; }
#endif

    internal static async Task<IReadOnlyList<StreamOption>> DiscoverAsync(
        Window owner,
        CinemaPlayback.CinemaPreparation preparation,
        CancellationToken ct,
        long deadlineTick)
    {
        using DiscoverySession session = new(owner, preparation, ct, deadlineTick);
        return await session.RunAsync().ConfigureAwait(true);
    }

    internal static CinemaPopupState? ParsePopupJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 65536) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!GetBool(root, "good")) return null;
            string title = NormalizeText(GetString(root, "title"), 120);
            List<CinemaPopupOption> qualities = ParsePopupOptions(root, "quality", "vjs-quality-option-active", 32);
            List<CinemaPopupOption> audios = ParsePopupOptions(root, "audio", "vjs-audio-option-active", 64);
            return new CinemaPopupState(title, qualities, audios);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static int ParseQualityHeight(string? qualityText, string? qualitySub)
    {
        string combined = (qualityText ?? string.Empty) + " " + (qualitySub ?? string.Empty);
        Match match = QualityDigitsRx.Match(combined);
        if (!match.Success) return 0;
        if (!int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int height))
            return 0;
        return height is >= 144 and <= 4320 ? height : 0;
    }

    internal static int InferHeight(string? qualityText, string? qualitySub, int videoHeight)
    {
        int height = ParseQualityHeight(qualityText, qualitySub);
        if (height > 0) return height;
        return videoHeight is >= 144 and <= 4320 ? videoHeight : 0;
    }

    internal static string BuildLabel(int height, string? qualityText)
    {
        string text = NormalizeText(qualityText, 40);
        bool numeric = ParseQualityHeight(text, null) > 0;
        if (text.Length > 0 && !numeric) return text;
        if (height > 0) return height.ToString(CultureInfo.InvariantCulture) + "p";
        return text.Length > 0 ? text : "Онлайн";
    }

    internal static bool TryDirectMediaUrl(string? value, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(value)) return false;
        string trimmed = value.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 8192) return false;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? parsed)) return false;
        if (!CinemaPlayback.IsOrdinaryHttpsMedia(parsed)) return false;
        uri = parsed;
        return true;
    }

    internal static CinemaSelectedMedia? SelectSwitchedMediaUrl(
        string? beforeSrc,
        string? currentSrc,
        IReadOnlyList<CinemaMediaEvent> newEvents,
        IReadOnlyList<string> performanceUrls,
        bool allowUnchanged)
    {
        bool currentDirect = TryDirectMediaUrl(currentSrc, out _);
        if (currentDirect)
        {
            if (!string.Equals(currentSrc, beforeSrc, StringComparison.Ordinal))
                return new CinemaSelectedMedia(currentSrc!.Trim(), false);
            return allowUnchanged ? new CinemaSelectedMedia(currentSrc!.Trim(), false) : null;
        }

        if (newEvents is not null)
        {
            foreach (CinemaMediaEvent item in newEvents)
            {
                if (item.Status is not (200 or 206)) continue;
                if (!TryDirectMediaUrl(item.Url, out Uri? uri)) continue;
                if (IsSegmentLike(uri!, item.Url)) continue;
                if (IsManifestLike(uri!, item.ContentType))
                    return new CinemaSelectedMedia(item.Url.Trim(), true);
            }
        }

        if (performanceUrls is not null)
        {
            foreach (string raw in performanceUrls)
            {
                if (!TryDirectMediaUrl(raw, out Uri? uri)) continue;
                if (IsSegmentLike(uri!, raw)) continue;
                if (IsManifestLike(uri!, string.Empty))
                    return new CinemaSelectedMedia(raw.Trim(), true);
            }
        }

        if (newEvents is not null)
        {
            foreach (CinemaMediaEvent item in newEvents)
            {
                if (item.Status is not (200 or 206)) continue;
                if (!TryDirectMediaUrl(item.Url, out Uri? uri)) continue;
                if (IsSegmentLike(uri!, item.Url)) continue;
                if (IsDirectVideoLike(uri!, item.ContentType))
                    return new CinemaSelectedMedia(item.Url.Trim(), false);
            }
        }

        if (performanceUrls is not null)
        {
            foreach (string raw in performanceUrls)
            {
                if (!TryDirectMediaUrl(raw, out Uri? uri)) continue;
                if (IsSegmentLike(uri!, raw)) continue;
                if (IsDirectVideoLike(uri!, string.Empty))
                    return new CinemaSelectedMedia(raw.Trim(), false);
            }
        }

        return null;
    }

    internal static bool IsInterestingMediaResponse(string? url, int status, string? contentType)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        string type = (contentType ?? string.Empty).ToLowerInvariant();
        bool manifest = IsManifestLike(uri, type);
        bool video = IsDirectVideoLike(uri, type);
        bool segment = IsSegmentLike(uri, url);
        if (status is 200 or 206)
        {
            if (manifest) return true;
            if (video && !segment) return true;
            return false;
        }
        if (status is 301 or 302 or 303 or 307 or 308)
            return manifest;
        return false;
    }

    private static List<CinemaPopupOption> ParsePopupOptions(JsonElement root, string name, string activeClass, int max)
    {
        List<CinemaPopupOption> result = new();
        if (!root.TryGetProperty(name, out JsonElement array) || array.ValueKind != JsonValueKind.Array)
            return result;
        foreach (JsonElement item in array.EnumerateArray())
        {
            if (result.Count >= max) break;
            if (item.ValueKind != JsonValueKind.Object) continue;
            string text = NormalizeText(GetString(item, "text"), 240);
            string sub = NormalizeText(GetString(item, "sub"), 80);
            string cls = GetString(item, "cls");
            bool active = GetBool(item, "active") ||
                          cls.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                              .Contains(activeClass, StringComparer.Ordinal);
            bool disabled = GetBool(item, "disabled") ||
                            cls.Contains("disabled", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(GetString(item, "aria-disabled"), "true", StringComparison.OrdinalIgnoreCase);
            if (text.Length == 0 && sub.Length == 0) continue;
            result.Add(new CinemaPopupOption(text, sub, active, disabled));
        }
        return result;
    }

    private static bool IsManifestLike(Uri uri, string? contentType)
    {
        string path = uri.AbsolutePath.ToLowerInvariant();
        if (path.EndsWith(".m3u8", StringComparison.Ordinal) ||
            path.EndsWith(".mpd", StringComparison.Ordinal))
            return true;
        string type = (contentType ?? string.Empty).ToLowerInvariant();
        return type.Contains("mpegurl", StringComparison.Ordinal) ||
               type.Contains("dash+xml", StringComparison.Ordinal);
    }

    private static bool IsDirectVideoLike(Uri uri, string? contentType)
    {
        string path = uri.AbsolutePath.ToLowerInvariant();
        if (path.EndsWith(".mp4", StringComparison.Ordinal) ||
            path.EndsWith(".webm", StringComparison.Ordinal) ||
            path.EndsWith(".mkv", StringComparison.Ordinal) ||
            path.EndsWith(".mov", StringComparison.Ordinal))
            return true;
        string type = (contentType ?? string.Empty).ToLowerInvariant();
        return type.StartsWith("video/", StringComparison.Ordinal) &&
               !type.Contains("mpegurl", StringComparison.Ordinal);
    }

    private static bool IsSegmentLike(Uri uri, string rawUrl)
    {
        string path = uri.AbsolutePath.ToLowerInvariant();
        foreach (string ext in SegmentExtensions)
        {
            if (path.EndsWith(ext, StringComparison.Ordinal)) return true;
        }
        if (path.Contains("/seg-", StringComparison.Ordinal) ||
            path.Contains("/chunk-", StringComparison.Ordinal) ||
            path.Contains("/init-", StringComparison.Ordinal) ||
            path.Contains("/fragment", StringComparison.Ordinal))
            return true;
        string file = path[(path.LastIndexOf('/') + 1)..];
        return file.StartsWith("seg-", StringComparison.Ordinal) ||
               file.StartsWith("segment", StringComparison.Ordinal) ||
               file.StartsWith("chunk-", StringComparison.Ordinal) ||
               file.StartsWith("init.", StringComparison.Ordinal);
    }

    private static bool IsBlob(string? value) =>
        !string.IsNullOrEmpty(value) && value.StartsWith("blob:", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeText(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        StringBuilder builder = new(Math.Min(max, value.Length));
        bool pendingSpace = false;
        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }
            if (pendingSpace)
            {
                if (builder.Length >= max) break;
                builder.Append(' ');
                pendingSpace = false;
            }
            if (builder.Length >= max) break;
            builder.Append(c);
        }
        return builder.ToString();
    }

    private static string GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static int GetInt(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.TryGetInt32(out int result) ? result : 0;

    private static long GetLong(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.TryGetInt64(out long result) ? result : 0;

    private static bool GetBool(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;

    private static string UnquoteScript(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "null" || raw == "undefined") return string.Empty;
        if (raw.Length > 0 && raw[0] == '"')
        {
            try { return JsonSerializer.Deserialize<string>(raw) ?? string.Empty; }
            catch (JsonException) { return string.Empty; }
        }
        return raw;
    }

    private sealed record SourceTagInfo(string Src, string Type, string Label, string Res);

    private sealed record VideoInfo(
        string Src,
        string CurrentSrc,
        string RawSrc,
        IReadOnlyList<SourceTagInfo> Sources,
        string Origin,
        int Ready,
        long DurationMs,
        int Width,
        int Height,
        int Error,
        bool Blob,
        bool Eme);

    private sealed record FrameProbeInfo(
        string Origin,
        string Href,
        IReadOnlyList<VideoInfo> Videos,
        IReadOnlyList<SourceTagInfo> VideoJsSources,
        bool QualityButton,
        bool PopupOpen);

    private sealed record VideoSnapshot(
        string Src,
        int Ready,
        long DurationMs,
        int Width,
        int Height,
        int Error,
        bool Blob,
        bool Eme,
        IReadOnlyList<string> PerfUrls);

    private sealed class DiscoverySession : IDisposable
    {
        private readonly Window _owner;
        private readonly CinemaPlayback.CinemaPreparation _preparation;
        private readonly CancellationToken _ct;
        private readonly long _deadline;
        private readonly string _expectedPath;
        private readonly bool _wantEpisode;

        private Panel? _root;
        private Canvas? _stage;
        private WebView2? _web;
        private CoreWebView2? _core;
        private CoreWebView2Environment? _environment;
        private readonly List<CoreWebView2Frame> _frames = new();
        private readonly HashSet<uint> _deadFrames = new();
        private readonly List<CinemaMediaEvent> _mediaEvents = new();
        private long _mediaSequence;
        private CoreWebView2Frame? _playerFrame;
        private FrameProbeInfo? _initialProbe;
        private VideoInfo? _initialVideo;
        private string _iframeOrigin = string.Empty;
        private int _mainHttpStatus;
        private CoreWebView2WebErrorStatus? _navigationError;
        private bool _processFailed;
        private bool _legalBlocked;
        private bool _attached;
        private bool _cleaned;
        private bool _pausedInitial;

        public DiscoverySession(
            Window owner,
            CinemaPlayback.CinemaPreparation preparation,
            CancellationToken ct,
            long deadlineTick)
        {
            _owner = owner;
            _preparation = preparation;
            _ct = ct;
            _deadline = deadlineTick;
            _expectedPath = preparation.Path.TrimEnd('/');
            _wantEpisode = preparation.Season > 0;
        }

        public async Task<IReadOnlyList<StreamOption>> RunAsync()
        {
            try
            {
                _ct.ThrowIfCancellationRequested();
                Attach();
                await EnsureStageLoadedAsync().ConfigureAwait(true);
                await InitializeWebViewAsync().ConfigureAwait(true);
                _ct.ThrowIfCancellationRequested();
                if (_core is null) throw new InvalidOperationException(BrowserLaunchErrorMessage);

                _core.Navigate(_preparation.Address);
                await WaitForPageReadyAsync().ConfigureAwait(true);
                await WaitForPlayerContentAsync().ConfigureAwait(true);

                List<StreamOption> raw = new();
                await CollectInitialAsync(raw).ConfigureAwait(true);
                await EnumeratePopupAsync(raw).ConfigureAwait(true);
                return raw;
            }
            catch (TimeoutException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (WebView2RuntimeNotFoundException ex)
            {
                throw new InvalidOperationException(BrowserLaunchErrorMessage, ex);
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (_ct.IsCancellationRequested) throw new OperationCanceledException(_ct);
                throw new InvalidOperationException(
                    "Не удалось получить варианты качества и озвучки. Повторите попытку.", ex);
            }
            finally
            {
                Cleanup();
            }
        }

        private long RemainingMs() => _deadline - Environment.TickCount64;

        private void ThrowIfExpired()
        {
            if (RemainingMs() <= 0) throw new TimeoutException(TimeoutMessage);
        }

        private async Task DelayWithinBudgetAsync(int milliseconds)
        {
            _ct.ThrowIfCancellationRequested();
            long remaining = RemainingMs();
            if (remaining <= 0) throw new TimeoutException(TimeoutMessage);
            int delay = (int)Math.Min(Math.Max(1, milliseconds), remaining);
            await Task.Delay(delay, _ct).ConfigureAwait(true);
        }

        private async Task DelaySmallAsync(int milliseconds)
        {
            _ct.ThrowIfCancellationRequested();
            long remaining = RemainingMs();
            if (remaining <= 0) return;
            int delay = (int)Math.Min(Math.Max(1, milliseconds), remaining);
            await Task.Delay(delay, _ct).ConfigureAwait(true);
        }

        private void Attach()
        {
            if (_owner.Content is not Panel root)
                throw new InvalidOperationException("Корневой контейнер окна должен быть Grid.");
            _root = root;
            _stage = new Canvas
            {
                ClipToBounds = true,
                IsHitTestVisible = false,
                Focusable = false,
            };
            _web = new WebView2
            {
                Width = 1280,
                Height = 720,
                Focusable = false,
                IsHitTestVisible = false,
                Visibility = Visibility.Visible,
            };
            Canvas.SetLeft(_web, HiddenWebOffset);
            Canvas.SetTop(_web, 0);
            _stage.Children.Add(_web);
            if (root is Grid grid)
            {
                Grid.SetRow(_stage, 0);
                Grid.SetColumn(_stage, 0);
                if (grid.RowDefinitions.Count > 0)
                    Grid.SetRowSpan(_stage, grid.RowDefinitions.Count);
                if (grid.ColumnDefinitions.Count > 0)
                    Grid.SetColumnSpan(_stage, grid.ColumnDefinitions.Count);
            }
            root.Children.Add(_stage);
            _attached = true;
        }

        private async Task EnsureStageLoadedAsync()
        {
            if (_stage is null || _stage.IsLoaded) return;
            TaskCompletionSource loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
            RoutedEventHandler? handler = null;
            handler = (_, _) =>
            {
                if (_stage is not null && handler is not null)
                    _stage.Loaded -= handler;
                loaded.TrySetResult();
            };
            _stage.Loaded += handler;
            try
            {
                await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Loaded);
                if (!_stage.IsLoaded)
                {
                    long remaining = RemainingMs();
                    if (remaining <= 0) throw new TimeoutException(TimeoutMessage);
                    using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
                    cts.CancelAfter((int)Math.Min(remaining, 1500));
                    try
                    {
                        await loaded.Task.WaitAsync(cts.Token).ConfigureAwait(true);
                    }
                    catch (OperationCanceledException) when (!_ct.IsCancellationRequested)
                    {
                    }
                }
            }
            finally
            {
                if (handler is not null)
                {
                    try { _stage.Loaded -= handler; } catch { }
                }
            }
        }

        private async Task WaitWithBudgetAsync(Task task, string timeoutMessage)
        {
            long remaining = RemainingMs();
            if (remaining <= 0) throw new TimeoutException(timeoutMessage);
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            cts.CancelAfter((int)Math.Min(remaining, 15000));
            try
            {
                await task.WaitAsync(cts.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (!_ct.IsCancellationRequested)
            {
                throw new TimeoutException(timeoutMessage);
            }
        }

        private async Task InitializeWebViewAsync()
        {
            if (_web is null) throw new InvalidOperationException(BrowserLaunchErrorMessage);
            try
            {
                Task<CoreWebView2Environment> envTask = CinemaPlayerView
                    .GetDiscoveryEnvironmentAsync(TimeSpan.FromSeconds(8), _ct);
                await WaitWithBudgetAsync(envTask, "Не удалось запустить встроенный браузер вовремя. Повторите попытку.")
                    .ConfigureAwait(true);
                _environment = await envTask.ConfigureAwait(true);
                Task ensureTask = _web.EnsureCoreWebView2Async(_environment);
                await WaitWithBudgetAsync(ensureTask, "Не удалось запустить встроенный браузер вовремя. Повторите попытку.")
                    .ConfigureAwait(true);
                await ensureTask.ConfigureAwait(true);
            }
            catch (WebView2RuntimeNotFoundException ex)
            {
                throw new InvalidOperationException(BrowserLaunchErrorMessage, ex);
            }
            catch (TimeoutException)
            {
                throw;
            }
            _ct.ThrowIfCancellationRequested();
            _core = _web.CoreWebView2 ?? throw new InvalidOperationException(BrowserLaunchErrorMessage);
            ConfigureCore(_core);
        }

        private void ConfigureCore(CoreWebView2 core)
        {
            CoreWebView2Settings settings = core.Settings;
            settings.AreDevToolsEnabled = false;
            settings.AreDefaultContextMenusEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.AreDefaultScriptDialogsEnabled = false;
            settings.IsWebMessageEnabled = false;
            settings.AreHostObjectsAllowed = false;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            settings.IsGeneralAutofillEnabled = false;
            settings.IsPasswordAutosaveEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.IsPinchZoomEnabled = false;
            settings.IsSwipeNavigationEnabled = false;
            settings.IsBuiltInErrorPageEnabled = false;
            core.IsMuted = true;

            core.NewWindowRequested += (_, e) => { e.Handled = true; };
            core.LaunchingExternalUriScheme += (_, e) => { e.Cancel = true; };
            core.DownloadStarting += (_, e) => { e.Cancel = true; };
            core.PermissionRequested += (_, e) => { e.State = CoreWebView2PermissionState.Deny; };
            core.NavigationStarting += Core_NavigationStarting;
            core.NavigationCompleted += Core_NavigationCompleted;
            core.WebResourceResponseReceived += Core_WebResourceResponseReceived;
            core.WebResourceRequested += Core_WebResourceRequested;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.FrameCreated += Core_FrameCreated;
            core.ProcessFailed += (_, _) => { _processFailed = true; };
#if VESPER_QA
            if (_environment is not null)
                QaCoreConfigured?.Invoke(core, _environment);
#endif
        }

        private void Core_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (e.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return;
            if (IsMainAddress(e.Uri)) return;
            e.Cancel = true;
        }

        private void Core_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (e.IsSuccess) return;
            if (_mainHttpStatus >= 400) return;
            _navigationError = e.WebErrorStatus;
        }

        private void Core_WebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
#if VESPER_QA
            if (QaInterceptRequest is { } qaIntercept && _environment is not null && qaIntercept(e, _environment))
                return;
#endif
            string uri = e.Request.Uri ?? string.Empty;
            if (uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) ||
                uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
                return;
            if (_environment is null) return;
            e.Response = _environment.CreateWebResourceResponse(Stream.Null, 403, "Blocked", "text/plain");
        }

        private void Core_FrameCreated(object? sender, CoreWebView2FrameCreatedEventArgs e)
        {
            CoreWebView2Frame frame = e.Frame;
            if (_frames.Count < MaxFrames)
                _frames.Add(frame);
            frame.NavigationStarting += (_, args) =>
            {
                string uri = args.Uri ?? string.Empty;
                if (uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                    uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
                    return;
                args.Cancel = true;
            };
            frame.Destroyed += (_, _) =>
            {
                _deadFrames.Add(frame.FrameId);
            };
        }

        private void Core_WebResourceResponseReceived(
            object? sender,
            CoreWebView2WebResourceResponseReceivedEventArgs e)
        {
            int status = e.Response.StatusCode;
            string requestUri = e.Request.Uri ?? string.Empty;
            if (status == 451 && IsServiceHost(requestUri))
            {
                _legalBlocked = true;
                return;
            }
            if (IsMainAddress(requestUri))
            {
                _mainHttpStatus = status;
                return;
            }
            string contentType = string.Empty;
            try { contentType = e.Response.Headers.GetHeader("Content-Type") ?? string.Empty; }
            catch { }
            RecordMediaResponse(requestUri, status, contentType);
        }

        private void RecordMediaResponse(string url, int status, string contentType)
        {
            if (!IsInterestingMediaResponse(url, status, contentType)) return;
            _mediaSequence++;
            _mediaEvents.Add(new CinemaMediaEvent(url, status, contentType, _mediaSequence));
            if (_mediaEvents.Count > MaxMediaEvents)
                _mediaEvents.RemoveRange(0, 256);
        }

        private bool IsMainAddress(string? uri)
        {
            if (string.IsNullOrWhiteSpace(uri)) return false;
            string trimmed = uri.Trim();
            string address = _preparation.Address;
            return string.Equals(trimmed, address, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(trimmed, address + "/", StringComparison.OrdinalIgnoreCase);
        }

        private bool IsServiceHost(string? uri)
        {
            if (!Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed)) return false;
            string host = parsed.Host;
            if (string.Equals(host, CinemaPlayback.PlayerHost, StringComparison.OrdinalIgnoreCase)) return true;
            if (host.EndsWith(".zona.im", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(".mzona.net", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(".zonasearch.com", StringComparison.OrdinalIgnoreCase))
                return true;
            if (_iframeOrigin.Length > 0 &&
                Uri.TryCreate(_iframeOrigin, UriKind.Absolute, out Uri? originUri))
                return string.Equals(host, originUri.Host, StringComparison.OrdinalIgnoreCase);
            return false;
        }

        private void CheckRuntimeFailures()
        {
            if (_legalBlocked || _mainHttpStatus == 451)
                throw new InvalidOperationException(CinemaPlayback.LegalUnavailableMessage);
            if (_mainHttpStatus is 404 or 410)
                throw new InvalidOperationException("Фильм не найден на сайте.");
            if (_mainHttpStatus >= 400)
                throw new InvalidOperationException("Не удалось открыть страницу фильма. Возможно, она недоступна.");
            if (_navigationError is { } status)
                throw new CinemaPlayback.PageUnavailableException(status == CoreWebView2WebErrorStatus.Timeout
                    ? CinemaPlayback.PageTimeoutMessage : CinemaPlayback.PageConnectionMessage);
            if (_processFailed)
                throw new InvalidOperationException("Видеоплеер прервал работу. Повторите запуск фильма.");
        }

        private async Task<string> ExecuteOnCoreAsync(string script)
        {
            _ct.ThrowIfCancellationRequested();
            if (_core is null) return string.Empty;
            try
            {
                string raw = await _core.ExecuteScriptAsync(script).WaitAsync(_ct).ConfigureAwait(true);
                return UnquoteScript(raw);
            }
            catch (OperationCanceledException) when (_ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private async Task<string> ExecuteOnFrameAsync(CoreWebView2Frame? frame, string script)
        {
            _ct.ThrowIfCancellationRequested();
            if (frame is null) return string.Empty;
            try
            {
                string raw = await frame.ExecuteScriptAsync(script).WaitAsync(_ct).ConfigureAwait(true);
                return UnquoteScript(raw);
            }
            catch (OperationCanceledException) when (_ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private string BuildPageCheckScript()
        {
            string expected = JsonSerializer.Serialize(_expectedPath);
            string episode = _wantEpisode ? expected : "''";
            return """
                (function(){
                    if(document.readyState!=='complete')return JSON.stringify({ready:false});
                    var f=document.getElementById('z-iframe');
                    var h1=document.querySelector('h1');
                    var blocked451=!!(h1&&String(h1.textContent||'').trim()==='451');
                    function norm(p){return String(p||'').replace(/\/+$/,'');}
                    var path=norm(location.pathname);
                    var pathOk=path===__EXPECTED__;
                    var episodeOk=true;
                    if(__WANT_EPISODE__){
                        episodeOk=false;
                        var links=document.querySelectorAll('a[href]');
                        for(var i=0;i<links.length;i++){
                            try{
                                var p=norm(new URL(links[i].href,location.href).pathname);
                                if(p===__EPISODE__){episodeOk=true;break;}
                            }catch(e){}
                        }
                    }
                    var iframeSrc='';
                    if(f&&f.tagName==='IFRAME'&&/^https:\/\//i.test(f.src||''))iframeSrc=String(f.src);
                    return JSON.stringify({ready:true,blocked451:blocked451,pathOk:pathOk,episodeOk:episodeOk,iframeSrc:iframeSrc});
                })()
                """.Replace("__EXPECTED__", expected, StringComparison.Ordinal)
                .Replace("__WANT_EPISODE__", _wantEpisode ? "true" : "false", StringComparison.Ordinal)
                .Replace("__EPISODE__", episode, StringComparison.Ordinal);
        }

        private async Task WaitForPageReadyAsync()
        {
            string script = BuildPageCheckScript();
            while (true)
            {
                _ct.ThrowIfCancellationRequested();
                CheckRuntimeFailures();
                string json = await ExecuteOnCoreAsync(script).ConfigureAwait(true);
                if (json.Length > 0 && json.Length <= 16384)
                {
                    try
                    {
                        using JsonDocument doc = JsonDocument.Parse(json);
                        JsonElement root = doc.RootElement;
                        if (root.ValueKind == JsonValueKind.Object)
                        {
                            if (GetBool(root, "blocked451"))
                                throw new InvalidOperationException(CinemaPlayback.LegalUnavailableMessage);
                            if (GetBool(root, "ready"))
                            {
                                if (!GetBool(root, "pathOk") || !GetBool(root, "episodeOk"))
                                    throw new InvalidOperationException("Выбранные сезон и серия недоступны на сайте.");
                                string iframeSrc = GetString(root, "iframeSrc");
                                if (iframeSrc.Length > 0 &&
                                    Uri.TryCreate(iframeSrc, UriKind.Absolute, out Uri? iframeUri) &&
                                    string.Equals(iframeUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                                    string.IsNullOrEmpty(iframeUri.UserInfo))
                                {
                                    if (iframeUri.Host.Contains("kodik", StringComparison.OrdinalIgnoreCase))
                                        throw new InvalidOperationException(
                                            "Этот источник недоступен для выбора качества и озвучки.");
                                    _iframeOrigin = iframeUri.GetLeftPart(UriPartial.Authority);
                                    return;
                                }
                            }
                        }
                    }
                    catch (JsonException)
                    {
                    }
                }
                ThrowIfExpired();
                await DelayWithinBudgetAsync(200).ConfigureAwait(true);
            }
        }

        private async Task<FrameProbeInfo?> ProbeFrameAsync(CoreWebView2Frame frame)
        {
            string json = await ExecuteOnFrameAsync(frame, FrameProbeScript).ConfigureAwait(true);
            return ParseFrameProbe(json);
        }

        private static FrameProbeInfo? ParseFrameProbe(string? json)
        {
            if (string.IsNullOrWhiteSpace(json) || json.Length > 512 * 1024) return null;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;
                string origin = GetString(root, "origin");
                string href = GetString(root, "href");
                List<VideoInfo> videos = new();
                if (root.TryGetProperty("videos", out JsonElement vids) && vids.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in vids.EnumerateArray())
                    {
                        if (videos.Count >= 8) break;
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        List<SourceTagInfo> tags = ParseSourceTags(item, "sources");
                        videos.Add(new VideoInfo(
                            GetString(item, "src"),
                            GetString(item, "currentSrc"),
                            GetString(item, "rawSrc"),
                            tags,
                            GetString(item, "origin"),
                            Math.Clamp(GetInt(item, "ready"), 0, 5),
                            Math.Max(0, GetLong(item, "duration")),
                            Math.Max(0, GetInt(item, "width")),
                            Math.Max(0, GetInt(item, "height")),
                            Math.Max(0, GetInt(item, "error")),
                            GetBool(item, "blob"),
                            GetBool(item, "eme")));
                    }
                }
                List<SourceTagInfo> videojs = new();
                if (root.TryGetProperty("videojs", out JsonElement vjs) && vjs.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement player in vjs.EnumerateArray())
                    {
                        if (videojs.Count >= 32) break;
                        if (player.ValueKind != JsonValueKind.Object) continue;
                        videojs.AddRange(ParseSourceTags(player, "sources"));
                    }
                }
                return new FrameProbeInfo(
                    origin,
                    href,
                    videos,
                    videojs,
                    GetBool(root, "qualityButton"),
                    GetBool(root, "popupOpen"));
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static List<SourceTagInfo> ParseSourceTags(JsonElement root, string name)
        {
            List<SourceTagInfo> tags = new();
            if (!root.TryGetProperty(name, out JsonElement array) || array.ValueKind != JsonValueKind.Array)
                return tags;
            foreach (JsonElement item in array.EnumerateArray())
            {
                if (tags.Count >= 16) break;
                if (item.ValueKind != JsonValueKind.Object) continue;
                tags.Add(new SourceTagInfo(
                    GetString(item, "src"),
                    GetString(item, "type"),
                    GetString(item, "label"),
                    GetString(item, "res")));
            }
            return tags;
        }

        private async Task WaitForPlayerContentAsync()
        {
            while (true)
            {
                _ct.ThrowIfCancellationRequested();
                CheckRuntimeFailures();
                foreach (CoreWebView2Frame frame in _frames.ToList())
                {
                    if (_deadFrames.Contains(frame.FrameId)) continue;
                    FrameProbeInfo? probe = await ProbeFrameAsync(frame).ConfigureAwait(true);
                    if (probe is null || probe.Origin.Length == 0) continue;
                    if (!string.Equals(probe.Origin, _iframeOrigin, StringComparison.OrdinalIgnoreCase)) continue;
                    if (probe.Videos.Count == 0) continue;
                    foreach (VideoInfo video in probe.Videos)
                    {
                        if (video.Error > 0)
                        {
                            if (CinemaPlayback.IsLikelyContentDuration(video.DurationMs, _preparation.DurationMs))
                                throw new InvalidOperationException(MediaErrorMessage(video.Error));
                            continue;
                        }
                        if (video.Eme) continue;
                        if (video.Ready < 2 || video.Width <= 0 || video.Height <= 0) continue;
                        if (!CinemaPlayback.IsLikelyContentDuration(video.DurationMs, _preparation.DurationMs)) continue;
                        _playerFrame = frame;
                        _initialProbe = probe;
                        _initialVideo = video;
                        return;
                    }
                }
                ThrowIfExpired();
                await DelayWithinBudgetAsync(250).ConfigureAwait(true);
            }
        }

        private static string MediaErrorMessage(int code) => code switch
        {
            1 => "Загрузка видео прервана. Повторите попытку.",
            2 => "Загрузка видео прервалась. Повторите попытку позже.",
            3 => "Видео не удалось декодировать на этом компьютере.",
            4 => "Сайт не открыл это видео. Возможно, формат не поддерживается или ролик недоступен.",
            _ => "Не удалось воспроизвести видео. Повторите попытку.",
        };

        private async Task<CinemaPopupState?> OpenAndReadPopupAsync()
        {
            if (_playerFrame is null) return null;
            _ct.ThrowIfCancellationRequested();
            string open = await ExecuteOnFrameAsync(_playerFrame, EnsurePopupScript).ConfigureAwait(true);
            if (open == "missing") return null;
            if (open == "clicked")
            {
                long deadline = Math.Min(_deadline, Environment.TickCount64 + 1200);
                while (Environment.TickCount64 < deadline)
                {
                    await DelaySmallAsync(120).ConfigureAwait(true);
                    CinemaPopupState? state = await ReadPopupStateAsync().ConfigureAwait(true);
                    if (state is not null) return state;
                }
            }
            return await ReadPopupStateAsync().ConfigureAwait(true);
        }

        private async Task<CinemaPopupState?> ReadPopupStateAsync()
        {
            if (_playerFrame is null) return null;
            string json = await ExecuteOnFrameAsync(_playerFrame, ReadPopupScript).ConfigureAwait(true);
            return ParsePopupJson(json);
        }

        private async Task<VideoSnapshot?> ReadVideoSnapshotAsync()
        {
            if (_playerFrame is null) return null;
            string json = await ExecuteOnFrameAsync(_playerFrame, SnapshotScript).ConfigureAwait(true);
            if (json.Length == 0 || json.Length > 256 * 1024) return null;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;
                List<string> perf = new();
                if (root.TryGetProperty("perf", out JsonElement perfEl) && perfEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in perfEl.EnumerateArray())
                    {
                        if (perf.Count >= 80) break;
                        if (item.ValueKind != JsonValueKind.String) continue;
                        string? s = item.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) perf.Add(s);
                    }
                }
                return new VideoSnapshot(
                    GetString(root, "src"),
                    Math.Clamp(GetInt(root, "ready"), 0, 5),
                    Math.Max(0, GetLong(root, "duration")),
                    Math.Max(0, GetInt(root, "width")),
                    Math.Max(0, GetInt(root, "height")),
                    Math.Max(0, GetInt(root, "error")),
                    GetBool(root, "blob"),
                    GetBool(root, "eme"),
                    perf);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private async Task CollectInitialAsync(List<StreamOption> raw)
        {
            if (_initialVideo is { } video && _initialProbe is not null)
            {
                CinemaPopupState? popup = await OpenAndReadPopupAsync().ConfigureAwait(true);
                CinemaPopupOption? activeQuality = popup?.Qualities.FirstOrDefault(q => q.Active);
                string activeStudio = popup?.Audios.FirstOrDefault(a => a.Active)?.Text ?? string.Empty;
                activeStudio = NormalizeText(activeStudio, 120);

                if (TryDirectMediaUrl(video.Src, out _) && !video.Blob && !video.Eme)
                {
                    int height = activeQuality is not null
                        ? InferHeight(activeQuality.Text, activeQuality.SubText, video.Height)
                        : 0;
                    string label = BuildLabel(height, activeQuality?.Text);
                    AddRaw(raw, new StreamOption(label, video.Src.Trim(), height, activeStudio));
                }

                foreach (SourceTagInfo tag in video.Sources.Concat(_initialProbe.VideoJsSources))
                {
                    if (!TryDirectMediaUrl(tag.Src, out _)) continue;
                    int height = ParseQualityHeight(tag.Label, tag.Res);
                    if (height == 0 && tag.Label.Length == 0 && tag.Res.Length == 0)
                        height = activeQuality is not null
                            ? InferHeight(activeQuality.Text, activeQuality.SubText, video.Height)
                            : 0;
                    string label = BuildLabel(height, tag.Label.Length > 0 ? tag.Label : activeQuality?.Text);
                    AddRaw(raw, new StreamOption(label, tag.Src.Trim(), height, activeStudio));
                }

                if (!_pausedInitial)
                {
                    _pausedInitial = true;
                    await ExecuteOnFrameAsync(_playerFrame, PauseVideosScript).ConfigureAwait(true);
                }
            }
        }

        private async Task EnumeratePopupAsync(List<StreamOption> raw)
        {
            if (_playerFrame is null || raw.Count >= MaxRawCandidates) return;
            CinemaPopupState? initial = await OpenAndReadPopupAsync().ConfigureAwait(true);
            if (initial is null) return;

            if (initial.Qualities.Count == 0)
            {
                if (initial.Audios.Count == 0) return;
                CinemaPopupOption fallbackQuality = new(string.Empty, string.Empty, true, false);
                await EnumerateAudiosAsync(raw, -1, fallbackQuality, initial.Audios).ConfigureAwait(true);
                return;
            }

            for (int q = 0; q < initial.Qualities.Count; q++)
            {
                if (raw.Count >= MaxRawCandidates || RemainingMs() <= 0) break;
                CinemaPopupOption quality = initial.Qualities[q];
                if (quality.Disabled) continue;
                CinemaPopupState? selected = await SelectQualityAsync(q, quality).ConfigureAwait(true);
                if (selected is null) continue;
                if (selected.Audios.Count == 0) continue;
                await EnumerateAudiosAsync(raw, q, quality, selected.Audios).ConfigureAwait(true);
            }
        }

        private int MaxRawCandidates =>
            CinemaPlayback.MaxOptionCandidates > 0 ? CinemaPlayback.MaxOptionCandidates : 32;

        private static bool IsQualityActive(CinemaPopupState state, int index, CinemaPopupOption quality)
        {
            if (state.Qualities.Count > index && state.Qualities[index].Active)
                return true;
            for (int i = 0; i < state.Qualities.Count; i++)
            {
                if (state.Qualities[i].Active &&
                    string.Equals(state.Qualities[i].Text, quality.Text, StringComparison.Ordinal) &&
                    string.Equals(state.Qualities[i].SubText, quality.SubText, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private static int Occurrence(IReadOnlyList<CinemaPopupOption> options, int index)
        {
            if (index <= 0 || index >= options.Count) return 0;
            CinemaPopupOption target = options[index];
            int seen = 0;
            for (int i = 0; i < index; i++)
            {
                if (string.Equals(options[i].Text, target.Text, StringComparison.Ordinal) &&
                    string.Equals(options[i].SubText, target.SubText, StringComparison.Ordinal))
                    seen++;
            }
            return seen;
        }

        private static int FindOptionIndex(IReadOnlyList<CinemaPopupOption> options, CinemaPopupOption target, int occurrence)
        {
            int seen = 0;
            for (int i = 0; i < options.Count; i++)
            {
                if (!string.Equals(options[i].Text, target.Text, StringComparison.Ordinal) ||
                    !string.Equals(options[i].SubText, target.SubText, StringComparison.Ordinal))
                    continue;
                if (seen == occurrence) return i;
                seen++;
            }
            return -1;
        }

        private async Task<CinemaPopupState?> SelectQualityAsync(int index, CinemaPopupOption quality)
        {
            if (_playerFrame is null) return null;
            string open = await ExecuteOnFrameAsync(_playerFrame, EnsurePopupScript).ConfigureAwait(true);
            if (open == "missing") return null;
            if (open == "clicked")
                await DelaySmallAsync(160).ConfigureAwait(true);

            string script = "(function(){var p=document.querySelector('.vjs-settings-popup');if(!p||!p.isConnected)return 'no-popup';" +
                "var els=p.querySelectorAll('.vjs-quality-option');var el=els[" + index.ToString(CultureInfo.InvariantCulture) + "];" +
                "if(!el)return 'missing';if(el.disabled)return 'disabled';el.click();return 'clicked';})()";
            string click = await ExecuteOnFrameAsync(_playerFrame, script).ConfigureAwait(true);
            if (click is not ("clicked" or "already")) return null;

            long deadline = Math.Min(_deadline, Environment.TickCount64 + 1200);
            while (true)
            {
                await DelaySmallAsync(100).ConfigureAwait(true);
                CinemaPopupState? state = await OpenAndReadPopupAsync().ConfigureAwait(true);
                if (state is not null && IsQualityActive(state, index, quality))
                    return state;
                if (Environment.TickCount64 >= deadline) break;
                if (RemainingMs() <= 0) break;
            }
            CinemaPopupState? finalState = await OpenAndReadPopupAsync().ConfigureAwait(true);
            return finalState is not null && IsQualityActive(finalState, index, quality) ? finalState : null;
        }

        private async Task EnumerateAudiosAsync(
            List<StreamOption> raw,
            int qualityIndex,
            CinemaPopupOption quality,
            IReadOnlyList<CinemaPopupOption> audios)
        {
            for (int a = 0; a < audios.Count; a++)
            {
                _ct.ThrowIfCancellationRequested();
                if (raw.Count >= MaxRawCandidates || RemainingMs() <= 0) break;
                CinemaPopupOption audio = audios[a];
                if (audio.Disabled) continue;

                CinemaPopupState? state = await OpenAndReadPopupAsync().ConfigureAwait(true);
                if (state is null) break;
                if (qualityIndex >= 0 && !IsQualityActive(state, qualityIndex, quality))
                {
                    CinemaPopupState? reselected = await SelectQualityAsync(qualityIndex, quality).ConfigureAwait(true);
                    if (reselected is null) break;
                    state = reselected;
                }

                // Reopening the popup may reorder voices; match the clicked voice by its label.
                int currentIndex = FindOptionIndex(state.Audios, audio, Occurrence(audios, a));
                if (currentIndex < 0) continue;
                CinemaPopupOption current = state.Audios[currentIndex];
                if (current.Disabled) continue;

                StreamOption? option = await SwitchToAudioAsync(currentIndex, current.Active, quality, audio)
                    .ConfigureAwait(true);
                if (option is not null)
                    AddRaw(raw, option);
            }
        }

        private async Task<StreamOption?> SwitchToAudioAsync(
            int audioIndex,
            bool wasActive,
            CinemaPopupOption quality,
            CinemaPopupOption audio)
        {
            if (_playerFrame is null) return null;
            VideoSnapshot? before = await ReadVideoSnapshotAsync().ConfigureAwait(true);
            long mediaMark = _mediaSequence;
            await ExecuteOnFrameAsync(_playerFrame, MarkPerfScript).ConfigureAwait(true);

            string script = "(function(){var p=document.querySelector('.vjs-settings-popup');if(!p||!p.isConnected)return 'no-popup';" +
                "var els=p.querySelectorAll('.vjs-audio-option');var el=els[" + audioIndex.ToString(CultureInfo.InvariantCulture) + "];" +
                "if(!el)return 'missing';if(el.disabled)return 'disabled';el.click();return 'clicked';})()";
            string click = await ExecuteOnFrameAsync(_playerFrame, script).ConfigureAwait(true);
            if (click != "clicked") return null;

            long started = Environment.TickCount64;
            TimeSpan switchTimeout = CinemaPlayback.OptionSwitchTimeout > TimeSpan.Zero
                ? CinemaPlayback.OptionSwitchTimeout
                : TimeSpan.FromSeconds(4);
            long switchDeadline = Math.Min(_deadline, started + (long)switchTimeout.TotalMilliseconds);
            string? chosenUrl = null;
            VideoSnapshot? chosen = null;

            while (true)
            {
                _ct.ThrowIfCancellationRequested();
                if (_legalBlocked || _mainHttpStatus == 451)
                    throw new InvalidOperationException(CinemaPlayback.LegalUnavailableMessage);
                VideoSnapshot? snap = await ReadVideoSnapshotAsync().ConfigureAwait(true);
                if (snap is not null)
                {
                    long elapsed = Environment.TickCount64 - started;
                    bool beforeDirect = TryDirectMediaUrl(before?.Src, out _);
                    bool currentDirect = TryDirectMediaUrl(snap.Src, out _);
                    bool unchangedDirect = elapsed >= 700 && wasActive && beforeDirect && currentDirect &&
                                           string.Equals(snap.Src, before?.Src, StringComparison.Ordinal);
                    List<CinemaMediaEvent> fresh = new();
                    foreach (CinemaMediaEvent item in _mediaEvents)
                    {
                        if (item.Sequence > mediaMark) fresh.Add(item);
                    }
                    CinemaSelectedMedia? selected = SelectSwitchedMediaUrl(
                        before?.Src,
                        snap.Src,
                        fresh,
                        snap.PerfUrls,
                        unchangedDirect);
                    bool contentOk = snap.Error == 0 &&
                                     snap.Ready >= 2 &&
                                     snap.Width > 0 &&
                                     snap.Height > 0 &&
                                     CinemaPlayback.IsLikelyContentDuration(snap.DurationMs, _preparation.DurationMs);
                    bool srcChanged = !string.IsNullOrEmpty(snap.Src) &&
                                      !string.Equals(snap.Src, before?.Src, StringComparison.Ordinal);
                    bool blobSameLate = selected is { IsManifest: true } &&
                                        IsBlob(before?.Src) &&
                                        IsBlob(snap.Src) &&
                                        elapsed >= 500;
                    if (selected is not null && contentOk && (srcChanged || unchangedDirect || blobSameLate))
                    {
                        chosenUrl = selected.Url;
                        chosen = snap;
                        break;
                    }
                    if (snap.Error > 0 &&
                        CinemaPlayback.IsLikelyContentDuration(snap.DurationMs, _preparation.DurationMs))
                        break;
                    if (selected is null &&
                        elapsed >= 1200 &&
                        IsBlob(before?.Src) &&
                        IsBlob(snap.Src) &&
                        string.Equals(snap.Src, before?.Src, StringComparison.Ordinal))
                        break;
                    if (selected is null && srcChanged && IsBlob(snap.Src) && elapsed >= 1500)
                        break;
                }
                if (Environment.TickCount64 >= switchDeadline) break;
                await DelaySmallAsync(120).ConfigureAwait(true);
            }

            await ExecuteOnFrameAsync(_playerFrame, PauseVideosScript).ConfigureAwait(true);
            if (chosenUrl is null || chosen is null) return null;

            int height = ParseQualityHeight(quality.Text, quality.SubText);
            if (height <= 0)
                height = InferHeight(quality.Text, quality.SubText, chosen.Height);
            string label = BuildLabel(height, quality.Text);
            string studio = NormalizeText(audio.Text, 120);
            return new StreamOption(label, chosenUrl.Trim(), height, studio);
        }

        private static void AddRaw(List<StreamOption> raw, StreamOption option)
        {
            if (raw.Count >= 32) return;
            if (!TryDirectMediaUrl(option.Url, out _)) return;
            raw.Add(option);
        }

        private void Cleanup()
        {
            if (_cleaned) return;
            _cleaned = true;
            try
            {
                if (_core is not null)
                {
                    try { _core.IsMuted = true; } catch { }
                    try { _core.Stop(); } catch { }
                }
            }
            catch { }
            try { _stage?.Children.Clear(); } catch { }
            try
            {
                if (_attached && _root is not null && _stage is not null)
                    _root.Children.Remove(_stage);
            }
            catch { }
            try { _web?.Dispose(); } catch { }
            _core = null;
            _environment = null;
            _web = null;
            _stage = null;
            _root = null;
            _frames.Clear();
            _deadFrames.Clear();
            _playerFrame = null;
            _initialProbe = null;
            _initialVideo = null;
            _mediaEvents.Clear();
        }

        public void Dispose() => Cleanup();
    }
}
