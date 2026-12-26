using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Vesper.CinemaQA;

internal sealed record OfflineExpectedOption(string Label, int Height, string Studio, string Url);

internal sealed class OfflineOptionsFixture
{
    public const string MainOrigin = "https://w1.zona.im";
    public const string PlayerOrigin = "https://player.qa.example.test";
    public const string MediaOrigin = "https://cdn.qa.example.test";

    private const string AudioDub = "Дубляж QA";
    private const string AudioMulti = "Многоголосый QA";
    private const string AudioOriginal = "Оригинал QA";

    private readonly object _gate = new();
    private readonly string _playerPath;
    private readonly string _mainHtml;
    private readonly string _playerHtml;
    private readonly Dictionary<string, string> _manifestsByPath;
    private readonly HashSet<string> _expectedUrls;
    private int _mainPageRequests;
    private int _playerDocumentRequests;
    private int _manifestRequests;
    private int _blockedRequests;
    private int _externalRequests;
    private int _otherSyntheticRequests;

    public string CaseKey { get; }
    public string MainPath { get; }
    public string MainAddress => MainOrigin + MainPath;
    public string PageFixtureBody { get; }
    public long DurationMs { get; }
    public bool IsSeries { get; }
    public int Season { get; }
    public int Episode { get; }
    public bool IncludeEpisodeLink { get; }
    public bool DeferPreload { get; set; }
    public bool RequireStartButton { get; set; }
    public IReadOnlyList<OfflineExpectedOption> ExpectedOptions { get; }

    public int MainPageRequests { get { lock (_gate) return _mainPageRequests; } }
    public int PlayerDocumentRequests { get { lock (_gate) return _playerDocumentRequests; } }
    public int ManifestRequests { get { lock (_gate) return _manifestRequests; } }
    public int BlockedRequests { get { lock (_gate) return _blockedRequests; } }
    public int ExternalRequests { get { lock (_gate) return _externalRequests; } }
    public int OtherSyntheticRequests { get { lock (_gate) return _otherSyntheticRequests; } }

    public OfflineOptionsFixture(
        string caseKey,
        string mainPath,
        long durationMs,
        bool isSeries,
        int season,
        int episode,
        string pageFixtureBody,
        bool includeEpisodeLink = true,
        int switchDelayMs = 1000,
        int resumeDelayMs = 0)
    {
        CaseKey = caseKey;
        MainPath = mainPath.TrimEnd('/');
        DurationMs = durationMs;
        IsSeries = isSeries;
        Season = season;
        Episode = episode;
        PageFixtureBody = pageFixtureBody;
        IncludeEpisodeLink = includeEpisodeLink;

        _playerPath = "/embed/" + Uri.EscapeDataString(caseKey);
        _mainHtml = BuildMainPageHtml();
        _playerHtml = BuildPlayerHtml(switchDelayMs, resumeDelayMs);
        ExpectedOptions = BuildExpectedOptions(caseKey);
        _expectedUrls = new HashSet<string>(ExpectedOptions.Select(o => o.Url), StringComparer.Ordinal);
        _manifestsByPath = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (OfflineExpectedOption option in ExpectedOptions)
        {
            if (!option.Url.EndsWith(".m3u8", StringComparison.Ordinal)) continue;
            Uri uri = new(option.Url, UriKind.Absolute);
            _manifestsByPath[uri.AbsolutePath] = "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:10\n" +
                "#EXT-X-MEDIA-SEQUENCE:0\n#EXTINF:10.0,\nseg-1.ts\n#EXT-X-ENDLIST\n";
        }
    }

    public bool IsExpectedUrl(string url) => _expectedUrls.Contains(url);

    private string PlayerPath => _playerPath;
    private string PlayerSource => PlayerOrigin + _playerPath;

    private string BuildMainPageHtml()
    {
        var builder = new StringBuilder();
        builder.Append("<!doctype html><html><head><meta charset=\"utf-8\"><title>QA Offline</title></head><body>");
        builder.Append("<h1>QA Offline Page</h1>");
        if (IsSeries)
        {
            string link = IncludeEpisodeLink
                ? MainPath
                : MainPath.Replace("/episode-2", "/episode-3", StringComparison.Ordinal);
            if (string.Equals(link, MainPath, StringComparison.Ordinal) && !IncludeEpisodeLink)
                link = "/tvseries/qa-offline-series/season-2/episode-3";
            builder.Append("<a id=\"qa-episode-link\" href=\"")
                .Append(Uri.EscapeDataString(link).Replace("%2F", "/", StringComparison.Ordinal))
                .Append("\">Серия QA</a>");
        }
        builder.Append("<iframe id=\"z-iframe\" src=\"")
            .Append(PlayerSource)
            .Append("\" allowfullscreen></iframe>");
        builder.Append("</body></html>");
        return builder.ToString();
    }

    private string BuildPlayerHtml(int switchDelayMs, int resumeDelayMs)
    {
        var config = new
        {
            durationMs = DurationMs,
            caseKey = CaseKey,
            switchDelayMs = switchDelayMs,
            resumeDelayMs,
            mediaBase = MediaOrigin + "/" + CaseKey,
            manifestBase = PlayerOrigin + "/hls/" + CaseKey,
            blobBase = "blob:" + PlayerOrigin + "/" + CaseKey + "-",
            initialQualityId = "q720",
            initialAudioId = "A",
            qualities = new object[]
            {
                new
                {
                    id = "q1080",
                    text = "1080",
                    sub = "FullHD",
                    height = 1080,
                    baseAudioOrder = new[] { "M", "O", "A" }
                },
                new
                {
                    id = "q720",
                    text = "720",
                    sub = "HD",
                    height = 720,
                    baseAudioOrder = new[] { "A", "M", "O" }
                }
            },
            audios = new Dictionary<string, object>
            {
                ["A"] = new { id = "A", text = AudioDub, sub = "2 mp4", kind = "direct" },
                ["M"] = new { id = "M", text = AudioMulti, sub = "1 mp4", kind = "direct" },
                ["O"] = new { id = "O", text = AudioOriginal, sub = "1 HLS", kind = "hls" }
            }
        };
        string json = JsonSerializer.Serialize(config);
        return PlayerTemplate.Replace("__CONFIG__", json, StringComparison.Ordinal);
    }

    private static IReadOnlyList<OfflineExpectedOption> BuildExpectedOptions(string caseKey) =>
        new[]
        {
            new OfflineExpectedOption("1080p", 1080, AudioDub, DirectUrl(caseKey, 1080, "A")),
            new OfflineExpectedOption("1080p", 1080, AudioMulti, DirectUrl(caseKey, 1080, "M")),
            new OfflineExpectedOption("1080p", 1080, AudioOriginal, ManifestUrl(caseKey, 1080, "O")),
            new OfflineExpectedOption("720p", 720, AudioDub, DirectUrl(caseKey, 720, "A")),
            new OfflineExpectedOption("720p", 720, AudioMulti, DirectUrl(caseKey, 720, "M")),
            new OfflineExpectedOption("720p", 720, AudioOriginal, ManifestUrl(caseKey, 720, "O"))
        };

    private static string DirectUrl(string caseKey, int height, string audioId) =>
        MediaOrigin + "/" + caseKey + "/mp4/" + height.ToString(CultureInfo.InvariantCulture) + "/" + audioId + ".mp4";

    private static string ManifestUrl(string caseKey, int height, string audioId) =>
        PlayerOrigin + "/hls/" + caseKey + "/" + height.ToString(CultureInfo.InvariantCulture) + "/" + audioId + ".m3u8";

    public bool HandleRequest(CoreWebView2WebResourceRequestedEventArgs e, CoreWebView2Environment environment)
    {
        string uri = e.Request.Uri ?? string.Empty;
        if (IsLocalScheme(uri)) return false;

        if (!Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed) ||
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            lock (_gate) _blockedRequests++;
            e.Response = CreateResponse(environment, 403, "Blocked", "text/plain; charset=utf-8", string.Empty);
            return true;
        }

        string host = parsed.Host;
        string path = parsed.AbsolutePath;
        if (!IsSyntheticHost(host))
        {
            lock (_gate) _externalRequests++;
        }

        if (string.Equals(host, "w1.zona.im", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrEmpty(parsed.Query) &&
            string.Equals(path.TrimEnd('/'), MainPath, StringComparison.OrdinalIgnoreCase))
        {
            lock (_gate) _mainPageRequests++;
            e.Response = CreateResponse(environment, 200, "OK", "text/html; charset=utf-8", _mainHtml);
            return true;
        }

        if (string.Equals(host, PlayerOriginHost, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(path, PlayerPath, StringComparison.Ordinal))
        {
            lock (_gate) _playerDocumentRequests++;
            string html = _playerHtml
                .Replace("__PRELOAD__", DeferPreload ? "none" : "auto", StringComparison.Ordinal)
                .Replace("__START_BUTTON__", RequireStartButton ? "true" : "false", StringComparison.Ordinal);
            e.Response = CreateResponse(environment, 200, "OK", "text/html; charset=utf-8", html);
            return true;
        }

        if (string.Equals(host, PlayerOriginHost, StringComparison.OrdinalIgnoreCase) &&
            _manifestsByPath.TryGetValue(path, out string? manifest))
        {
            lock (_gate) _manifestRequests++;
            e.Response = CreateResponse(environment, 200, "OK", "application/vnd.apple.mpegurl", manifest);
            return true;
        }

        lock (_gate) _otherSyntheticRequests++;
        e.Response = CreateResponse(environment, 404, "Not Found", "text/plain; charset=utf-8", string.Empty);
        return true;
    }

    public static bool BlockAllRequests(CoreWebView2WebResourceRequestedEventArgs e, CoreWebView2Environment environment)
    {
        string uri = e.Request.Uri ?? string.Empty;
        if (IsLocalScheme(uri)) return false;
        e.Response = CreateResponse(environment, 403, "Blocked", "text/plain; charset=utf-8", string.Empty);
        return true;
    }

    private static bool IsLocalScheme(string uri) =>
        uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
        uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) ||
        uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase);

    private static string PlayerOriginHost => new Uri(PlayerOrigin, UriKind.Absolute).Host;
    private static string MediaOriginHost => new Uri(MediaOrigin, UriKind.Absolute).Host;

    private static bool IsSyntheticHost(string host) =>
        string.Equals(host, "w1.zona.im", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(host, PlayerOriginHost, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(host, MediaOriginHost, StringComparison.OrdinalIgnoreCase);

    private static CoreWebView2WebResourceResponse CreateResponse(
        CoreWebView2Environment environment,
        int status,
        string reason,
        string contentType,
        string body)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        var stream = new MemoryStream(bytes, writable: false);
        string headers = "Content-Type: " + contentType + "\r\n" +
                         "Access-Control-Allow-Origin: *\r\n" +
                         "Cache-Control: no-store\r\n";
        return environment.CreateWebResourceResponse(stream, status, reason, headers);
    }

    private const string PlayerTemplate = """
        <!doctype html><html><head><meta charset="utf-8"><title>QA Player</title></head><body>
        <div class="video-js vjs-paused">
          <video id="player_html5_api" class="vjs-tech" playsinline muted preload="__PRELOAD__"></video>
          <button type="button" class="vjs-quality-button" aria-label="Качество и озвучка">Качество и озвучка</button>
        </div>
        <script>
        (function(){
          var CFG = __CONFIG__;
          var QUALITIES = CFG.qualities;
          var AUDIOS = CFG.audios;
          var Q_BY_ID = {};
          QUALITIES.forEach(function(q){ Q_BY_ID[q.id] = q; });
          var video = document.getElementById('player_html5_api');
          var requireStartButton = __START_BUTTON__;
          var state = {
            startClicks: 0,
            playing: false,
            qualityId: CFG.initialQualityId,
            audioId: CFG.initialAudioId,
            audioOrder: Q_BY_ID[CFG.initialQualityId].baseAudioOrder.slice(),
            currentSrc: '',
            width: Q_BY_ID[CFG.initialQualityId].height,
            height: Q_BY_ID[CFG.initialQualityId].height,
            kind: 'direct',
            popupOpen: false,
            pendingTimer: null,
            switchCount: 0
          };
          window.__qaState = state;

          Object.defineProperty(video, 'currentSrc', { configurable: true, get: function(){ return state.currentSrc; } });
          Object.defineProperty(video, 'src', {
            configurable: true,
            get: function(){ return state.currentSrc; },
            set: function(v){ state.currentSrc = String(v || ''); }
          });
          Object.defineProperty(video, 'readyState', { configurable: true, get: function(){ return !state.currentSrc || video.preload==='none' ? 0 : 4; } });
          Object.defineProperty(video, 'duration', { configurable: true, get: function(){ return state.currentSrc ? CFG.durationMs / 1000 : NaN; } });
          Object.defineProperty(video, 'videoWidth', { configurable: true, get: function(){ return state.currentSrc ? state.width : 0; } });
          Object.defineProperty(video, 'videoHeight', { configurable: true, get: function(){ return state.currentSrc ? state.height : 0; } });
          Object.defineProperty(video, 'error', { configurable: true, get: function(){ return null; } });
          Object.defineProperty(video, 'paused', { configurable: true, get: function(){ return requireStartButton ? !state.playing : video.preload==='none'; } });
          Object.defineProperty(video, 'ended', { configurable: true, get: function(){ return false; } });
          Object.defineProperty(video, 'seeking', { configurable: true, get: function(){ return !!state.seeking; } });
          Object.defineProperty(video, 'mediaKeys', { configurable: true, get: function(){ return null; } });
          video.play = function(){
            if(requireStartButton && state.currentSrc && !state.playing){
              state.playing = true;
              setTimeout(function(){ video.currentTime = 1; }, 350);
            }
            if(CFG.resumeDelayMs && video.currentTime>0 && !state.resumed){
              state.resumed = true;
              state.seeking = true;
              setTimeout(function(){ state.seeking = false; }, CFG.resumeDelayMs);
            }
            return Promise.resolve();
          };
          video.pause = function(){ return undefined; };

          function targetFor(qId, aId) {
            var q = Q_BY_ID[qId];
            var a = AUDIOS[aId];
            if (a.kind === 'hls') {
              return {
                kind: 'hls',
                src: CFG.blobBase + q.text + '-' + a.id,
                manifest: CFG.manifestBase + '/' + q.height + '/' + a.id + '.m3u8'
              };
            }
            return {
              kind: 'direct',
              src: CFG.mediaBase + '/mp4/' + q.height + '/' + a.id + '.mp4'
            };
          }

          function applyTarget(target) {
            state.kind = target.kind;
            state.currentSrc = target.src;
            var q = Q_BY_ID[state.qualityId];
            state.width = q.height;
            state.height = q.height;
            state.switchCount++;
            if (target.kind === 'hls') {
              try {
                fetch(target.manifest, { cache: 'no-store' })
                  .then(function(r){ return r.text(); })
                  .catch(function(){});
              } catch (e) {}
            }
          }

          function applyCurrentNow() {
            applyTarget(targetFor(state.qualityId, state.audioId));
          }

          function rotateLeft(list) {
            if (list.length < 2) return list.slice();
            return list.slice(1).concat(list.slice(0, 1));
          }

          function closePopup() {
            state.popupOpen = false;
            renderPopup();
          }

          function selectQuality(qId) {
            if (state.pendingTimer) { clearTimeout(state.pendingTimer); state.pendingTimer = null; }
            state.qualityId = qId;
            state.audioOrder = Q_BY_ID[qId].baseAudioOrder.slice();
            applyCurrentNow();
            closePopup();
          }

          function selectAudio(aId) {
            var wasActive = state.audioId === aId;
            state.audioOrder = rotateLeft(state.audioOrder);
            closePopup();
            if (wasActive) {
              if (state.pendingTimer) { clearTimeout(state.pendingTimer); state.pendingTimer = null; }
              return;
            }
            state.audioId = aId;
            if (state.pendingTimer) clearTimeout(state.pendingTimer);
            var qId = state.qualityId;
            var target = targetFor(qId, aId);
            state.pendingTimer = setTimeout(function(){
              state.pendingTimer = null;
              if (state.qualityId !== qId || state.audioId !== aId) return;
              applyTarget(target);
            }, CFG.switchDelayMs);
          }

          function makeButton(className, text, sub) {
            var b = document.createElement('button');
            b.type = 'button';
            b.className = className;
            var t = document.createElement('span');
            t.className = 'vjs-button-option-text';
            t.textContent = text;
            var s = document.createElement('span');
            s.className = 'vjs-button-option-text-stream';
            s.textContent = sub || '';
            b.appendChild(t);
            b.appendChild(s);
            return b;
          }

          function renderPopup() {
            var old = document.querySelector('.vjs-settings-popup');
            if (old) old.remove();
            if (!state.popupOpen) return;
            var popup = document.createElement('div');
            popup.className = 'vjs-settings-popup vjs-settings-popup-visible';
            var title = document.createElement('p');
            title.className = 'vjs-settings-title';
            title.textContent = 'Качество и озвучка';
            popup.appendChild(title);
            var qblock = document.createElement('div');
            qblock.className = 'vjs-quality-block';
            QUALITIES.forEach(function(q){
              var active = state.qualityId === q.id;
              var b = makeButton('vjs-quality-option' + (active ? ' vjs-quality-option-active' : ''), q.text, q.sub);
              b.addEventListener('click', function(){ selectQuality(q.id); });
              qblock.appendChild(b);
            });
            popup.appendChild(qblock);
            var ablock = document.createElement('div');
            ablock.className = 'vjs-audio-block';
            state.audioOrder.forEach(function(aid){
              var a = AUDIOS[aid];
              var active = state.audioId === aid;
              var b = makeButton('vjs-audio-option' + (active ? ' vjs-audio-option-active' : ''), a.text, a.sub);
              b.addEventListener('click', function(){ selectAudio(aid); });
              ablock.appendChild(b);
            });
            popup.appendChild(ablock);
            document.body.appendChild(popup);
          }

          document.querySelector('.vjs-quality-button').addEventListener('click', function(){
            state.popupOpen = !state.popupOpen;
            renderPopup();
          });

          if(requireStartButton){
            var start = makeButton('custom-big-play-button', 'Смотреть');
            start.addEventListener('click', function(){
              state.startClicks++;
              state.startedEmpty = !video.currentSrc && video.readyState===0 && video.paused;
              start.hidden = true;
              applyCurrentNow();
            });
            video.parentNode.appendChild(start);
          } else {
            applyCurrentNow();
          }
        })();
        </script>
        </body></html>
        """;
}
