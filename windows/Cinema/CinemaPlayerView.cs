using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Vesper;

internal sealed class CinemaPlayerView : Grid, IDisposable
{
    private const double HiddenWebOffset = -20000;

    private const string FitScript = """
        (function(){
            var f=document.getElementById('z-iframe');
            if(!f||f.tagName!=='IFRAME'||!/^https:\/\//i.test(f.src||''))return JSON.stringify({ok:false});
            document.documentElement.style.overflow='hidden';
            document.documentElement.style.background='#000';
            if(document.body){document.body.style.overflow='hidden';document.body.style.background='#000';}
            f.style.cssText='position:fixed!important;inset:0!important;left:0!important;top:0!important;width:100vw!important;height:100vh!important;max-width:none!important;max-height:none!important;margin:0!important;border:0!important;z-index:2147483640!important;background:#000!important;';
            var origin='';
            try{origin=new URL(f.src).origin;}catch(e){}
            return JSON.stringify({ok:true,origin:origin});
        })()
        """;

    private const string SelectionScript = """
        (function(){
            var f=document.getElementById('z-iframe');
            if(!f||f.tagName!=='IFRAME')return JSON.stringify({ready:false});
            if(document.readyState!=='complete')return JSON.stringify({ready:false});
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
            return JSON.stringify({ready:true,blocked451:blocked451,pathOk:pathOk,episodeOk:episodeOk});
        })()
        """;

    private const string ProbeVideosScript = """
        (function(){
            var out=[];
            var videos=document.querySelectorAll('video');
            for(var i=0;i<videos.length;i++){
                var v=videos[i];
                if(v.closest&&v.closest('.vjs-ad-playing,.vast-ad-playing'))continue;
                var inPlayer=!!(v.closest&&v.closest('.video-js'))||v.classList.contains('vjs-tech')||v.id==='player_html5_api';
                if(!inPlayer)continue;
                var s=v.currentSrc||v.src||(v.querySelector('source[src]')||{}).src||'';
                if(location.origin===__ORIGIN__ && v.readyState===0 && v.paused &&
                   !v.error && !v.mediaKeys && !v.webkitKeys){
                    if(s && v.preload==='none')v.preload='auto';
                    // Some embeds attach the source only on the initial play button.
                    // This probe runs after episode verification, while WebView2 is muted.
                    if(!s && !v.dataset.vesperStart && !v.closest('.vjs-error,.vjs-has-started')){
                        var root=v.closest('.video-js');
                        var play=root?.querySelector('.custom-big-play-button') ||
                            (videos.length===1 && document.querySelector('.custom-big-play-button'));
                        if(play && !play.disabled && play.getClientRects().length &&
                           getComputedStyle(play).visibility==='visible' && !play.closest('.vjs-ad-playing,.vast-ad-playing,.vjs-error')){
                            v.dataset.vesperStart='1';
                            play.click();
                            continue;
                        }
                    }
                }
                var d=(typeof v.duration==='number'&&isFinite(v.duration)&&v.duration>0)?Math.round(v.duration*1000):0;
                out.push({
                    src:s,
                    origin:location.origin,
                    ready:v.readyState|0,
                    duration:d,
                    width:v.videoWidth|0,
                    height:v.videoHeight|0,
                    paused:!!v.paused,
                    error:v.error?(v.error.code|0):0,
                    blob:/^blob:/i.test(s),
                    eme:!!(v.mediaKeys||v.webkitKeys)
                });
            }
            return JSON.stringify(out);
        })()
        """;

    private const string BrowserControllerTemplate = """
        (function(){
            var N=__NONCE__;
            if(window.__vesper&&window.__vesper.ready)return 'already';
            function post(action){
                try{if(window.chrome&&window.chrome.webview)window.chrome.webview.postMessage({vesper:N,action:action});}catch(e){}
            }
            var videos=document.querySelectorAll('video');
            var video=null,best=-1;
            for(var i=0;i<videos.length;i++){
                var v=videos[i];
                if(v.closest&&v.closest('.vjs-ad-playing,.vast-ad-playing'))continue;
                var inPlayer=!!(v.closest&&v.closest('.video-js'))||v.classList.contains('vjs-tech')||v.id==='player_html5_api';
                if(!inPlayer)continue;
                var s=v.currentSrc||v.src||'';
                if(!s)continue;
                var d=(typeof v.duration==='number'&&isFinite(v.duration))?v.duration:0;
                if(video===null||d>best){video=v;best=d;}
            }
            if(!video)return 'novideo';
            var style=document.getElementById('vesper-style');
            if(!style){
                style=document.createElement('style');
                style.id='vesper-style';
                style.textContent='html,body{background:#000!important;overflow:hidden!important;margin:0!important;padding:0!important;} body *{visibility:hidden!important;pointer-events:none!important;} html > *:not(body):not(#vesper-ui):not(#vesper-style){visibility:hidden!important;pointer-events:none!important;} body::before,body::after{display:none!important;} video{visibility:visible!important;pointer-events:auto!important;position:fixed!important;left:0!important;top:0!important;width:100vw!important;height:100vh!important;max-width:none!important;max-height:none!important;object-fit:contain!important;background:#000!important;z-index:2!important;margin:0!important;padding:0!important;} video::-webkit-media-controls{display:none!important;}';
                (document.head||document.documentElement).appendChild(style);
            }
            for(var n=video;n&&n!==document.documentElement;n=n.parentElement){
                n.style.setProperty('visibility','visible','important');
                n.style.setProperty('opacity','1','important');
                n.style.setProperty('transform','none','important');
                n.style.setProperty('filter','none','important');
                n.style.setProperty('clip-path','none','important');
                n.style.setProperty('contain','none','important');
                n.style.setProperty('pointer-events','none','important');
                n.style.setProperty('background','#000','important');
                if(n!==video){
                    n.style.setProperty('overflow','visible','important');
                    n.style.setProperty('z-index','auto','important');
                    if(n!==document.body)n.style.setProperty('position','static','important');
                }
            }
            video.style.setProperty('visibility','visible','important');
            video.style.setProperty('pointer-events','auto','important');
            video.style.setProperty('position','fixed','important');
            video.style.setProperty('left','0','important');
            video.style.setProperty('top','0','important');
            video.style.setProperty('width','100vw','important');
            video.style.setProperty('height','100vh','important');
            video.style.setProperty('z-index','2','important');
            video.removeAttribute('controls');
            video.controls=false;
            document.documentElement.style.setProperty('background','#000','important');
            document.documentElement.style.setProperty('overflow','hidden','important');
            if(document.body){
                document.body.style.setProperty('background','#000','important');
                document.body.style.setProperty('overflow','hidden','important');
            }

            __CONTROLS__
            __OPTIONS_MENU__

            var controlsVisible=true,errorText='',hideTimer=null,seekTimer=null,seekArmed=false,seekTarget=0,clickTimer=null;
            function setVisible(v){
                controlsVisible=v;
                ui.style.opacity=v?'1':'0';
                ui.setAttribute('aria-hidden',String(!v));
                document.documentElement.style.cursor=v?'default':'none';
            }
            function fmt(ms){
                if(!isFinite(ms)||ms<0)ms=0;
                var s=Math.floor(ms/1000),h=Math.floor(s/3600),m=Math.floor((s%3600)/60),sec=s%60;
                return (h>0?h+':'+String(m).padStart(2,'0'):String(m))+':'+String(sec).padStart(2,'0');
            }
            function scheduleHide(){
                if(hideTimer){clearTimeout(hideTimer);hideTimer=null;}
                if(scrubbing||!choices.hidden||errorText||video.readyState<3||video.seeking||video.paused)return;
                hideTimer=setTimeout(function(){
                    hideTimer=null;
                    if(!errorText&&video.readyState>=3&&!video.seeking&&!video.paused)setVisible(false);
                },2500);
            }
            function show(){setVisible(true);scheduleHide();}
            function loadingShow(){
                if(errorText)return;
                if(hideTimer){clearTimeout(hideTimer);hideTimer=null;}
                status.textContent='Загрузка…';
                status.style.display='block';
                setVisible(true);
            }
            function setError(text){
                errorText=text||'';
                if(hideTimer){clearTimeout(hideTimer);hideTimer=null;}
                if(errorText){status.textContent=errorText;status.style.display='block';}
                else{status.style.display='none';}
                setVisible(true);
            }
            function toggle(){
                stopHandoff();
                try{
                    if(video.paused){var p=video.play();if(p&&p.catch)p.catch(function(){});}
                    else{video.pause();}
                }catch(e){}
                updatePlay();
                show();
            }
            function nudge(deltaMs){
                stopHandoff();
                if(scrubbing)return;
                var d=isFinite(video.duration)?video.duration:0;
                if(d<=0)return;
                if(!seekArmed){seekArmed=true;seekTarget=Math.max(0,Math.min(d-0.5,video.currentTime||0));}
                seekTarget=Math.max(0,Math.min(d-0.5,seekTarget+deltaMs/1000));
                updateTime();
                if(seekTimer)clearTimeout(seekTimer);
                seekTimer=setTimeout(function(){
                    seekTimer=null;seekArmed=false;
                    try{video.currentTime=seekTarget;}catch(e){}
                    show();
                },__SEEK_DELAY__);
                show();
            }
            function stateObj(){
                checkHandoff();
                var dur=(typeof video.duration==='number'&&isFinite(video.duration)&&video.duration>0)?Math.round(video.duration*1000):0;
                var pos=(typeof video.currentTime==='number'&&isFinite(video.currentTime)&&video.currentTime>0)?Math.round(video.currentTime*1000):0;
                return {
                    found:true,
                    ready:video.readyState|0,
                    duration:dur,
                    position:pos,
                    changing:!!handoff||!!restoreTimer,
                    voice:trackChoice.audio,
                    quality:trackChoice.quality,
                    paused:!!video.paused,
                    ended:!!video.ended,
                    seeking:!!video.seeking,
                    width:video.videoWidth|0,
                    height:video.videoHeight|0,
                    error:video.error?(video.error.code|0):0,
                    waiting:video.readyState<3||!!video.seeking,
                    hasError:!!errorText
                };
            }
            function start(ms){
                restoreTracks(ms);
                updatePlay();updateTime();setVisible(true);
                if(ms>0&&isFinite(video.duration)&&ms/1000<video.duration-0.5){
                    try{video.currentTime=ms/1000;}catch(e){}
                }
                try{var p=video.play();if(p&&p.catch)p.catch(function(){});}catch(e){}
                scheduleHide();
            }

            video.addEventListener('waiting',loadingShow);
            video.addEventListener('stalled',loadingShow);
            video.addEventListener('seeking',loadingShow);
            video.addEventListener('loadstart',loadingShow);
            video.addEventListener('canplay',function(){if(!errorText){status.style.display='none';show();}});
            video.addEventListener('playing',function(){if(!errorText){status.style.display='none';}updatePlay();show();});
            video.addEventListener('play',function(){updatePlay();show();});
            video.addEventListener('pause',function(){updatePlay();setVisible(true);});
            video.addEventListener('seeked',function(){updateTime();if(!errorText){status.style.display='none';show();}});
            video.addEventListener('timeupdate',updateTime);
            video.addEventListener('ended',function(){updatePlay();setVisible(true);});
            video.addEventListener('error',function(){setVisible(true);});
            function onPointerMove(){if(!errorText&&video.readyState<3)setVisible(true);else show();}
            document.addEventListener('mousemove',onPointerMove,true);
            document.addEventListener('pointermove',onPointerMove,true);
            close.addEventListener('click',function(e){e.preventDefault();e.stopPropagation();post('close');});
            fullscreen.addEventListener('click',function(e){e.preventDefault();e.stopPropagation();post('toggle-fullscreen');});
            play.addEventListener('click',function(e){e.preventDefault();e.stopPropagation();toggle();});
            back.addEventListener('click',function(e){e.preventDefault();e.stopPropagation();nudge(-10000);});
            fwd.addEventListener('click',function(e){e.preventDefault();e.stopPropagation();nudge(10000);});
            video.addEventListener('click',function(){
                show();
                if(clickTimer){clearTimeout(clickTimer);clickTimer=null;}
                clickTimer=setTimeout(function(){clickTimer=null;toggle();},220);
            });
            video.addEventListener('dblclick',function(e){
                if(clickTimer){clearTimeout(clickTimer);clickTimer=null;}
                e.preventDefault();e.stopPropagation();
                post('toggle-fullscreen');
            });
            window.addEventListener('keydown',function(e){
                var k=e.key;
                if(optionsKey(e)){e.preventDefault();e.stopImmediatePropagation();return;}
                if((k===' '||k==='Enter') && ui.contains(e.target) && e.target.tagName==='BUTTON'){
                    e.stopImmediatePropagation();return;
                }
                if(k==='Escape'){e.preventDefault();e.stopImmediatePropagation();post('escape');return;}
                if(k==='f'||k==='F'||k==='F11'){e.preventDefault();e.stopImmediatePropagation();post('toggle-fullscreen');return;}
                if(e.altKey&&k==='F4'){e.preventDefault();e.stopImmediatePropagation();post('close');return;}
                if(e.ctrlKey||e.metaKey||e.altKey)return;
                if(k==='m'||k==='M'||k==='ь'||k==='Ь'){e.preventDefault();e.stopImmediatePropagation();mute.click();return;}
                if(k==='ArrowUp'||k==='ArrowDown'){e.preventDefault();e.stopImmediatePropagation();adjustVolume(k==='ArrowUp'?5:-5);return;}
                if(e.target===volume && (k==='ArrowLeft'||k==='ArrowRight')){e.stopImmediatePropagation();return;}
                if(k===' '||k==='Spacebar'){e.preventDefault();e.stopImmediatePropagation();toggle();return;}
                if(k==='ArrowLeft'){e.preventDefault();e.stopImmediatePropagation();nudge(-10000);return;}
                if(k==='ArrowRight'){e.preventDefault();e.stopImmediatePropagation();nudge(10000);return;}
            },true);
            setInterval(updateTime,500);
            updatePlay();updateTime();
            if(video.readyState<3)loadingShow();
            window.__vesper={
                ready:true,
                closeOptions:closeOptions,
                setFullscreen:setFullscreen,
                adjustVolume:adjustVolume,
                toggleMute:()=>mute.click(),
                state:function(){return JSON.stringify(stateObj());},
                start:start,
                toggle:toggle,
                nudge:nudge,
                show:show,
                setError:setError,
                controlsVisible:function(){return controlsVisible;},
                closeVisible:function(){
                    if(!controlsVisible)return false;
                    var cs=getComputedStyle(close),r=close.getBoundingClientRect();
                    return cs.display!=='none'&&cs.visibility!=='hidden'&&parseFloat(cs.opacity||'1')>0.5&&r.width>0&&r.height>0;
                }
            };
            return 'ok';
        })()
        """;

    private const string TopControllerTemplate = """
        (function(){
            var N=__NONCE__;
            if(window.__vesperTop)return 'already';
            function post(action){
                try{if(window.chrome&&window.chrome.webview)window.chrome.webview.postMessage({vesper:N,action:action});}catch(e){}
            }
            var style=document.getElementById('vesper-top-style');
            if(!style){
                style=document.createElement('style');
                style.id='vesper-top-style';
                style.textContent='html,body{background:#000!important;overflow:hidden!important;margin:0!important;padding:0!important;} body *{visibility:hidden!important;pointer-events:none!important;} html > *:not(body):not(#vesper-top-style):not(#vesper-top-close){visibility:hidden!important;pointer-events:none!important;} #z-iframe{visibility:visible!important;pointer-events:auto!important;position:fixed!important;inset:0!important;width:100vw!important;height:100vh!important;z-index:2147483640!important;}';
                (document.head||document.documentElement).appendChild(style);
            }
            var f=document.getElementById('z-iframe');
            if(f){
                for(var n=f;n&&n!==document.documentElement;n=n.parentElement){
                    n.style.setProperty('visibility','visible','important');
                    n.style.setProperty('opacity','1','important');
                    n.style.setProperty('transform','none','important');
                    n.style.setProperty('pointer-events','none','important');
                    n.style.setProperty('background','#000','important');
                }
                f.style.setProperty('visibility','visible','important');
                f.style.setProperty('pointer-events','auto','important');
            }
            window.addEventListener('keydown',function(e){
                var k=e.key;
                if(k==='Escape'){e.preventDefault();e.stopImmediatePropagation();post('escape');}
                else if(k==='f'||k==='F'||k==='F11'){e.preventDefault();e.stopImmediatePropagation();post('toggle-fullscreen');}
                else if(e.altKey&&k==='F4'){e.preventDefault();e.stopImmediatePropagation();post('close');}
            },true);
            var btn=document.createElement('button');
            btn.id='vesper-top-close';
            btn.type='button';
            btn.textContent='←';
            btn.title='Вернуться к описанию';
            btn.setAttribute('aria-label','Вернуться к описанию');
            btn.style.cssText='all:initial!important;position:fixed!important;top:20px!important;left:22px!important;z-index:2147483647!important;box-sizing:border-box!important;width:44px!important;height:44px!important;border-radius:22px!important;border:1px solid rgba(255,255,255,.28)!important;background:__THEME_INK__e6!important;color:__THEME_PAPER__!important;font:600 18px/1 "Segoe UI",Arial,sans-serif!important;display:none!important;align-items:center!important;justify-content:center!important;cursor:pointer!important;pointer-events:auto!important;visibility:visible!important;';
            btn.addEventListener('click',function(e){e.preventDefault();e.stopPropagation();post('close');});
            document.documentElement.appendChild(btn);
            window.__vesperTop={
                showClose:function(){btn.style.display='inline-flex';},
                hideClose:function(){btn.style.display='none';}
            };
            return 'ok';
        })()
        """;

    private static readonly object EnvironmentGate = new();
    private static readonly Dictionary<string, Task<CoreWebView2Environment>> EnvironmentCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Window _owner;
    private readonly Film _film;
    private readonly int _season;
    private readonly int _episode;
    private readonly long _startMs;
    private readonly Action<long, long> _progress;
    private readonly CancellationToken _ct;
    private readonly bool _muted;
    private readonly TimeSpan _readyTimeout;
    private readonly TimeSpan _seekDelay;
    private readonly bool _forceBrowser;
    private readonly string _nonce = Guid.NewGuid().ToString("N");
    private readonly CancellationTokenSource _viewCts;
    private readonly CancellationTokenRegistration _ctRegistration;
    private readonly TaskCompletionSource _finished = new();

    private readonly DispatcherTimer _pollTimer;
    private readonly Stopwatch _opening = new();
    private readonly List<CoreWebView2Frame> _frames = new();
    private readonly HashSet<uint> _deadFrames = new();
    private readonly Canvas _webStage;
    private readonly WebView2 _web;
    private readonly Grid _loadingPanel;
    private readonly TextBlock _titleText;
    private readonly TextBlock _statusText;
    private readonly ProgressBar _progressBar;
    private readonly Button _exitButton;
    private readonly Button _otherSources;
    internal bool OtherSourcesRequested { get; private set; }

    private CoreWebView2? _core;
    private CoreWebView2Environment? _environment;
    private CoreWebView2Frame? _videoFrame;
    private CinemaPlayback.CinemaPreparation? _preparation;
    private CinemaPlaybackOutcome _outcome = CinemaPlaybackOutcome.Pending;
    private Exception? _failure;
    private Exception? _browserFailure;
    private StreamOption? _nativeSource;
    private bool _loaded;
    private bool _done;
    private bool _polling;
    private bool _resolving;
    private bool _fitted;
    private bool _selectionChecked;
    private bool _browserMode;
    private bool _ready;
    private bool _userPaused;
    private bool _resumeSeenNear;
    private bool _ownerHooked;
    private bool _webDisposed;
    private bool _cleaned;
    private int _mainHttpStatus;
    private int _videoWidth;
    private int _videoHeight;
    private long _positionMs;
    private long _durationMs;
    private long _resumeTargetMs;
    private long _resumeStartedAt;
    private long _lastProgressReportAt;
    private string _expectedPath = string.Empty;
    private string _iframeOrigin = string.Empty;
    private string _blockedNavigation = string.Empty;

    internal CinemaPlaybackOutcome Outcome => _outcome;
    internal Exception? Failure => _failure;
    internal StreamOption? NativeSource => _nativeSource;
    internal Task Finished => _finished.Task;
    internal bool VideoReady => _ready;
    internal bool IsPlaying => _browserMode && _ready && !_userPaused && !_done;
    internal int VideoWidth => _videoWidth;
    internal int VideoHeight => _videoHeight;
    internal long PositionMs => _positionMs;
    internal long DurationMs => _durationMs;
    internal bool SelectionVerified => _selectionChecked;
    internal bool BrowserMode => _browserMode;
    internal bool LoadingVisible => _loadingPanel.Visibility == Visibility.Visible;
    internal bool BrowserMuted => _core?.IsMuted == true;
    internal string BlockedNavigation => _blockedNavigation;
    internal CoreWebView2? Core => _core;
    internal CoreWebView2Frame? VideoFrame => _videoFrame;

    public CinemaPlayerView(
        Window owner,
        Film film,
        int season,
        int episode,
        long startMs,
        Action<long, long> progress,
        CancellationToken ct,
        bool muted,
        TimeSpan readyTimeout,
        TimeSpan seekDelay,
        bool forceBrowserSession)
    {
        _owner = owner;
        _film = film;
        _season = season;
        _episode = episode;
        _startMs = startMs;
        _progress = progress;
        _ct = ct;
        _muted = muted;
        _readyTimeout = readyTimeout;
        _seekDelay = seekDelay;
        _forceBrowser = forceBrowserSession;
        _viewCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ctRegistration = ct.Register(static state => ((CinemaPlayerView)state!).OnExternalCancelled(), this);

        Focusable = true;
        ClipToBounds = true;
        SetResourceReference(Panel.BackgroundProperty, "InkBrush");

        _webStage = new Canvas
        {
            ClipToBounds = true,
            Background = Brushes.Black,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        _web = new WebView2
        {
            Width = 1280,
            Height = 720,
            Focusable = true,
            Visibility = Visibility.Visible,
        };
        Canvas.SetLeft(_web, HiddenWebOffset);
        Canvas.SetTop(_web, 0);
        _webStage.Children.Add(_web);
        Children.Add(_webStage);

        _loadingPanel = new Grid();
        _loadingPanel.SetResourceReference(Panel.BackgroundProperty, "InkBrush");
        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 760,
        };
        var wordmark = new TextBlock
        {
            Text = "Vesper",
            FontSize = 42,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        wordmark.SetResourceReference(TextBlock.ForegroundProperty, "PaperBrush");
        stack.Children.Add(wordmark);
        _titleText = new TextBlock
        {
            Text = LoadingTitle(film, season, episode),
            FontSize = 21,
            Margin = new Thickness(0, 18, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _titleText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        stack.Children.Add(_titleText);
        _statusText = new TextBlock
        {
            Text = "Получаем источник…",
            FontSize = 15,
            Margin = new Thickness(0, 10, 0, 0),
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        stack.Children.Add(_statusText);
        _progressBar = new ProgressBar
        {
            IsIndeterminate = true,
            Width = 220,
            Height = 3,
            Margin = new Thickness(0, 24, 0, 0),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _progressBar.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
        _progressBar.SetResourceReference(Control.BackgroundProperty, "PanelBrush");
        stack.Children.Add(_progressBar);
        _exitButton = CreateExitButton();
        _exitButton.Click += (_, _) => RequestUserExit();
        _otherSources = CreateExitButton();
        _otherSources.Content = "Другие источники";
        _otherSources.MinWidth = 210;
        _otherSources.Visibility = owner is IPlaybackShell ? Visibility.Visible : Visibility.Collapsed;
        _otherSources.Click += (_, _) =>
        {
            OtherSourcesRequested = true;
            _browserFailure = null;
            RequestUserExit();
        };
        stack.Children.Add(_otherSources);
        stack.Children.Add(_exitButton);
        _loadingPanel.Children.Add(stack);
        _loadingPanel.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
            {
                e.Handled = true;
                ToggleFullscreen();
            }
        };
        Children.Add(_loadingPanel);

        _pollTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _pollTimer.Tick += PollTimer_Tick;

        Loaded += OnLoaded;
        SizeChanged += OnSizeChanged;
        _owner.PreviewKeyDown += OnOwnerPreviewKeyDown;
        _owner.Closed += OnOwnerClosed;
        _ownerHooked = true;
    }

    private static Button CreateExitButton()
    {
        var button = new Button
        {
            Content = "Выход",
            MinWidth = 132,
            Height = 42,
            Margin = new Thickness(0, 30, 0, 0),
            BorderThickness = new Thickness(1),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand,
            FocusVisualStyle = null,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        button.SetResourceReference(Control.ForegroundProperty, "PaperBrush");
        button.SetResourceReference(Control.BackgroundProperty, "PanelBrush");
        button.SetResourceReference(Control.BorderBrushProperty, "ControlBrush");
        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
        border.SetValue(Border.PaddingProperty, new Thickness(22, 0, 22, 0));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        template.VisualTree = border;
        button.Template = template;
        return button;
    }

    private static string LoadingTitle(Film film, int season, int episode)
    {
        string title = string.IsNullOrWhiteSpace(film.Title) ? "Vesper" : film.Title.Trim();
        if (!film.Series) return title;
        return season > 1
            ? $"{title} — сезон {season}, серия {episode}"
            : $"{title} — серия {episode}";
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded || _done) return;
        _loaded = true;
        UpdateWebViewSize();
        _exitButton.Focus();
        _opening.Start();
        _pollTimer.Start();
        _ = RunAsync();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateWebViewSize();
    }

    private void UpdateWebViewSize()
    {
        double width = ActualWidth > 0 ? ActualWidth : (_owner.ActualWidth > 0 ? _owner.ActualWidth : 1280);
        double height = ActualHeight > 0 ? ActualHeight : (_owner.ActualHeight > 0 ? _owner.ActualHeight : 720);
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        _web.Width = width;
        _web.Height = height;
    }

    private async Task RunAsync()
    {
        Task initialize = Task.CompletedTask;
        try
        {
            _statusText.Text = "Получаем источник…";
            // Only initialize the local control. Never navigate before page validation.
            initialize = InitializeWebViewAsync();
            CinemaPlayback.CinemaPreparation preparation = await CinemaPlayback
                .PrepareCoreAsync(_film, _season, _episode, _viewCts.Token);
            if (_done) return;
            _preparation = preparation;
            _expectedPath = preparation.Path.TrimEnd('/');
            _statusText.Text = "Запускаем видеоплеер…";
            await initialize;
            if (_done || _viewCts.IsCancellationRequested) return;
            _core = _web.CoreWebView2 ?? throw new InvalidOperationException("Встроенный браузер не инициализирован.");
            ConfigureCore(_core);
            _core.Navigate(preparation.Address);
            _opening.Restart();
        }
        catch (OperationCanceledException) when (_viewCts.IsCancellationRequested)
        {
            if (_done) return;
            if (_ct.IsCancellationRequested) CancelByToken();
            else RequestUserExit();
        }
        catch (WebView2RuntimeNotFoundException ex)
        {
            Fail(new InvalidOperationException(
                "Не удалось запустить встроенный браузер. Установите компонент Microsoft Edge WebView2 Runtime и повторите попытку.", ex));
        }
        catch (TimeoutException)
        {
            Fail(new TimeoutException("Не удалось запустить встроенный браузер вовремя. Повторите попытку."));
        }
        catch (InvalidOperationException ex)
        {
            Fail(ex);
        }
        catch (Exception ex)
        {
            Fail(new InvalidOperationException(
                "Не удалось запустить встроенный браузер. Установите компонент Microsoft Edge WebView2 Runtime и повторите попытку.", ex));
        }
        finally
        {
            // A rejected page closes the view and cancels initialization. Preserve the page error.
            await initialize.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task InitializeWebViewAsync()
    {
        _environment = await GetPlaybackEnvironmentAsync(_readyTimeout, _viewCts.Token);
        if (_done) return;
        await _web.EnsureCoreWebView2Async(_environment).WaitAsync(_viewCts.Token);
    }

    private void ConfigureCore(CoreWebView2 core)
    {
        CoreWebView2Settings settings = core.Settings;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.IsWebMessageEnabled = true;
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
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.All);
        core.FrameCreated += Core_FrameCreated;
        core.ProcessFailed += Core_ProcessFailed;
        core.WebMessageReceived += Core_WebMessageReceived;
    }

    private void Core_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (_done) return;
        if (e.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return;
        if (IsMainAddress(e.Uri)) return;
        e.Cancel = true;
        _blockedNavigation = e.Uri;
    }

    private void Core_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_done) return;
        if (!e.IsSuccess)
        {
            if (_mainHttpStatus >= 400) return;
            QueueFail(new CinemaPlayback.PageUnavailableException(e.WebErrorStatus == CoreWebView2WebErrorStatus.Timeout
                ? CinemaPlayback.PageTimeoutMessage : CinemaPlayback.PageConnectionMessage));
        }
    }

    private void Core_WebResourceResponseReceived(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        if (_done) return;
        int status = e.Response.StatusCode;
        if (status == 451 && IsServiceHost(e.Request.Uri))
        {
            QueueFail(new InvalidOperationException(CinemaPlayback.LegalUnavailableMessage));
            return;
        }
        if (!IsMainAddress(e.Request.Uri)) return;
        _mainHttpStatus = status;
        if (status >= 400)
            QueueFail(new InvalidOperationException("Не удалось открыть страницу фильма. Возможно, она недоступна."));
    }

    private void Core_WebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
#if VESPER_QA
        if (_environment is not null && CinemaOptionDiscovery.QaInterceptRequest?.Invoke(e, _environment) == true)
            return;
#endif
        string uri = e.Request.Uri ?? string.Empty;
        if (uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)
            || uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            return;
        if (_environment is null) return;
        e.Response = _environment.CreateWebResourceResponse(Stream.Null, 403, "Blocked", "text/plain");
    }

    private void Core_FrameCreated(object? sender, CoreWebView2FrameCreatedEventArgs e)
    {
        CoreWebView2Frame frame = e.Frame;
        _frames.Add(frame);
        frame.WebMessageReceived += Frame_WebMessageReceived;
        frame.NavigationStarting += (_, args) =>
        {
            if (_done) return;
            string uri = args.Uri ?? string.Empty;
            if (uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
                return;
            args.Cancel = true;
            _blockedNavigation = uri;
        };
        frame.Destroyed += (_, _) =>
        {
            _deadFrames.Add(frame.FrameId);
            if (ReferenceEquals(_videoFrame, frame))
            {
                _videoFrame = null;
                if (_browserMode && !_done)
                    ShowRuntimeError("Видеоплеер прервал работу. Повторите запуск фильма.");
            }
        };
    }

    private void Core_ProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        if (_done) return;
        if (_browserMode)
        {
            ShowRuntimeError("Видеоплеер прервал работу. Повторите запуск фильма.");
            return;
        }
        QueueFail(new InvalidOperationException("Видеоплеер прервал работу. Повторите запуск фильма."));
    }

    private void Core_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!_done) TryHandleVesperMessage(e.WebMessageAsJson);
    }

    private void Frame_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!_done) TryHandleVesperMessage(e.WebMessageAsJson);
    }

    private void TryHandleVesperMessage(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || _done) return;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (!root.TryGetProperty("vesper", out JsonElement nonce) || nonce.ValueKind != JsonValueKind.String)
                return;
            if (!string.Equals(nonce.GetString(), _nonce, StringComparison.Ordinal)) return;
            if (!root.TryGetProperty("action", out JsonElement action) || action.ValueKind != JsonValueKind.String)
                return;
            switch (action.GetString())
            {
                case "close":
                    RequestUserExit();
                    break;
                case "escape":
                    HandleEscape();
                    break;
                case "toggle-fullscreen":
                    ToggleFullscreen();
                    break;
            }
        }
        catch (JsonException)
        {
        }
    }

    private void QueueFail(Exception error)
    {
        if (_done) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_done) Fail(error);
        }), DispatcherPriority.Background);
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
        if (_iframeOrigin.Length > 0 && Uri.TryCreate(_iframeOrigin, UriKind.Absolute, out Uri? frameOrigin))
            return string.Equals(host, frameOrigin.Host, StringComparison.OrdinalIgnoreCase);
        return false;
    }

    private bool IsMainAddress(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return false;
        string trimmed = uri.Trim();
        string address = _preparation?.Address ?? string.Empty;
        if (address.Length == 0) return false;
        return string.Equals(trimmed, address, StringComparison.OrdinalIgnoreCase)
               || string.Equals(trimmed, address + "/", StringComparison.OrdinalIgnoreCase);
    }

    private const string BrowserArguments = "--autoplay-policy=no-user-gesture-required --disable-background-timer-throttling"
        + " --disable-renderer-backgrounding --disable-backgrounding-occluded-windows";

    // Windows capture can miss audio in a child of the WebView2 browser process.
    // Keep playback audio in that browser, without changing the discovery profile.
    internal static (string Folder, string Arguments) PlaybackConfiguration() =>
        (BrowserFolder("cinema-webview2-stream"), BrowserArguments + " --disable-features=AudioServiceOutOfProcess");

    internal static (string Folder, string Arguments) DiscoveryConfiguration() =>
        (BrowserFolder("cinema-webview2"), BrowserArguments);

    private static string BrowserFolder(string profile)
    {
        string dataRoot = Environment.GetEnvironmentVariable("VESPER_DATA_DIR") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(local)) local = Path.GetTempPath();
            dataRoot = Path.Combine(local, "Vesper");
        }
        return Path.Combine(dataRoot, profile);
    }

    internal static Task<CoreWebView2Environment> GetPlaybackEnvironmentAsync(TimeSpan timeout, CancellationToken ct) =>
        GetSharedEnvironmentAsync(PlaybackConfiguration(), timeout).WaitAsync(ct);

    internal static Task<CoreWebView2Environment> GetDiscoveryEnvironmentAsync(TimeSpan timeout, CancellationToken ct) =>
        GetSharedEnvironmentAsync(DiscoveryConfiguration(), timeout).WaitAsync(ct);

    private static async Task<CoreWebView2Environment> GetSharedEnvironmentAsync(
        (string Folder, string Arguments) configuration, TimeSpan timeout)
    {
        var (folder, arguments) = configuration;
        Task<CoreWebView2Environment> pending;
        lock (EnvironmentGate)
        {
            if (!EnvironmentCache.TryGetValue(folder, out var cached) || cached.IsFaulted || cached.IsCanceled)
            {
                try { Environment.SetEnvironmentVariable("WEBVIEW2_DEFAULT_BACKGROUND_COLOR", "FF000000"); } catch { }
                Directory.CreateDirectory(folder);
                var options = new CoreWebView2EnvironmentOptions(arguments);
                EnvironmentCache[folder] = cached = CoreWebView2Environment.CreateAsync(null, folder, options)
                    .WaitAsync(TimeSpan.FromSeconds(30));
            }
            pending = cached;
        }
        // Cancelling a prefetch must not cancel the foreground waiter or duplicate the shared profile.
        return await pending.WaitAsync(timeout);
    }

    private async void PollTimer_Tick(object? sender, EventArgs e)
    {
        if (_done) return;
        // A pending WebView initialization or script must not suppress the startup timeout.
        if (_opening.IsRunning && _opening.Elapsed >= _readyTimeout)
        {
            Fail(new TimeoutException("Плеер сайта не запустил видео вовремя."));
            return;
        }
        if (_polling || _core is null) return;
        _polling = true;
        try
        {
            if (_browserMode)
            {
                await PollBrowserAsync();
                return;
            }

            if (!_fitted)
            {
                string fit = await _core.ExecuteScriptAsync(FitScript);
                if (_done) return;
                using JsonDocument? fitDoc = ParseJsonResult(fit);
                if (fitDoc is not null &&
                    fitDoc.RootElement.TryGetProperty("ok", out JsonElement ok) && ok.ValueKind == JsonValueKind.True)
                {
                    _fitted = true;
                    if (fitDoc.RootElement.TryGetProperty("origin", out JsonElement origin) &&
                        origin.ValueKind == JsonValueKind.String)
                        _iframeOrigin = origin.GetString() ?? string.Empty;
                }
            }

            if (_fitted && !_selectionChecked)
            {
                bool? selected = await CheckSelectionAsync();
                if (_done) return;
                if (selected == false)
                {
                    Fail(new InvalidOperationException("Выбранные сезон и серия недоступны на сайте."));
                    return;
                }
                if (selected == true) _selectionChecked = true;
            }

            if (_fitted && _selectionChecked && !_resolving)
                await DiscoverAndResolveAsync();
        }
        catch (OperationCanceledException) when (_done || _viewCts.IsCancellationRequested)
        {
        }
        catch (Exception ex) when ((ex is COMException or ObjectDisposedException or InvalidOperationException) && _done)
        {
        }
        catch (Exception)
        {
            if (!_done)
            {
                if (_browserMode) ShowRuntimeError("Не удалось получить состояние видео. Повторите попытку.");
                else Fail(new InvalidOperationException("Не удалось получить состояние видео. Повторите попытку."));
            }
        }
        finally
        {
            _polling = false;
        }
    }

    private async Task<bool?> CheckSelectionAsync()
    {
        string expected = JsonSerializer.Serialize(_expectedPath);
        string episodePath = _season > 0 ? expected : "''";
        string js = SelectionScript
            .Replace("__EXPECTED__", expected, StringComparison.Ordinal)
            .Replace("__WANT_EPISODE__", _season > 0 ? "true" : "false", StringComparison.Ordinal)
            .Replace("__EPISODE__", episodePath, StringComparison.Ordinal);

        string raw = await _core!.ExecuteScriptAsync(js);
        using JsonDocument? doc = ParseJsonResult(raw);
        if (doc is null || !doc.RootElement.TryGetProperty("ready", out JsonElement ready) || ready.ValueKind != JsonValueKind.True)
            return null;
        if (doc.RootElement.TryGetProperty("blocked451", out JsonElement blocked) && blocked.ValueKind == JsonValueKind.True)
        {
            Fail(new InvalidOperationException(CinemaPlayback.LegalUnavailableMessage));
            return null;
        }
        bool pathOk = doc.RootElement.TryGetProperty("pathOk", out JsonElement p) && p.ValueKind == JsonValueKind.True;
        bool episodeOk = doc.RootElement.TryGetProperty("episodeOk", out JsonElement ep) && ep.ValueKind == JsonValueKind.True;
        return pathOk && episodeOk;
    }

    private sealed record VideoCandidate(
        CoreWebView2Frame Frame,
        string Source,
        int Ready,
        long DurationMs,
        int Width,
        int Height,
        int Error,
        bool Blob,
        bool Eme);

    private async Task DiscoverAndResolveAsync()
    {
        string probe = ProbeVideosScript.Replace("__ORIGIN__", JsonSerializer.Serialize(_iframeOrigin), StringComparison.Ordinal);
        foreach (CoreWebView2Frame frame in _frames.ToList())
        {
            if (_deadFrames.Contains(frame.FrameId)) continue;
            string? raw;
            try
            {
                raw = await frame.ExecuteScriptAsync(probe);
            }
            catch (Exception)
            {
                continue;
            }
            if (_done) return;
            using JsonDocument? doc = ParseJsonResult(raw);
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Array) continue;

            VideoCandidate? best = null;
            int errorCode = 0;
            bool errorWasContent = false;
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string origin = GetString(item, "origin");
                if (_iframeOrigin.Length > 0 && !string.Equals(origin, _iframeOrigin, StringComparison.OrdinalIgnoreCase))
                    continue;
                string source = GetString(item, "src");
                if (source.Length == 0) continue;
                int ready = GetInt(item, "ready");
                long duration = GetLong(item, "duration");
                int width = GetInt(item, "width");
                int height = GetInt(item, "height");
                int error = GetInt(item, "error");
                bool blob = GetBool(item, "blob");
                bool eme = GetBool(item, "eme");
                if (error > 0)
                {
                    if (IsLikelyContentDuration(duration))
                    {
                        errorWasContent = true;
                        errorCode = error;
                    }
                    continue;
                }
                if (!IsValidContentCandidate(ready, duration, width, height)) continue;
                if (best is null || duration > best.DurationMs)
                    best = new VideoCandidate(frame, source, ready, duration, width, height, error, blob, eme);
            }

            if (best is null)
            {
                if (errorWasContent)
                {
                    Fail(new InvalidOperationException(ErrorMessageForMediaError(errorCode)));
                    return;
                }
                continue;
            }

            _resolving = true;
            try
            {
                await ResolveCandidateAsync(best);
            }
            finally
            {
                _resolving = false;
            }
            return;
        }
    }

    private bool IsLikelyContentDuration(long durationMs) =>
        CinemaPlayback.IsLikelyContentDuration(durationMs, _preparation?.DurationMs ?? 0);

    private bool IsValidContentCandidate(int ready, long durationMs, int width, int height)
    {
        if (ready < 2 || width <= 0 || height <= 0) return false;
        return IsLikelyContentDuration(durationMs);
    }

    private async Task ResolveCandidateAsync(VideoCandidate candidate)
    {
        _videoFrame = candidate.Frame;
        _videoWidth = candidate.Width;
        _videoHeight = candidate.Height;
        _durationMs = candidate.DurationMs;

        Uri? mediaUri = null;
        bool ordinary = !_forceBrowser && !candidate.Blob && !candidate.Eme &&
                        Uri.TryCreate(candidate.Source, UriKind.Absolute, out mediaUri) &&
                        CinemaPlayback.IsOrdinaryHttpsMedia(mediaUri);
        if (ordinary && mediaUri is not null)
        {
            CinemaPlayback.CinemaMediaStatus status;
            try
            {
                status = await CinemaPlayback.ProbeMediaAsync(mediaUri, _viewCts.Token);
            }
            catch (OperationCanceledException) when (_viewCts.IsCancellationRequested)
            {
                return;
            }
            if (_done) return;
            switch (status)
            {
                case CinemaPlayback.CinemaMediaStatus.Ok:
                    HandOffNative(candidate);
                    return;
                case CinemaPlayback.CinemaMediaStatus.LegalBlocked:
                    Fail(new InvalidOperationException(CinemaPlayback.LegalUnavailableMessage));
                    return;
                case CinemaPlayback.CinemaMediaStatus.Unavailable:
                    Fail(new InvalidOperationException("Сайт не открыл это видео. Возможно, оно удалено или недоступно."));
                    return;
                case CinemaPlayback.CinemaMediaStatus.SessionRequired:
                    break;
            }
        }

        await EnterBrowserModeAsync(candidate);
    }

    private void HandOffNative(VideoCandidate candidate)
    {
        if (_done) return;
        string label = candidate.Height > 0
            ? candidate.Height.ToString(CultureInfo.InvariantCulture) + "p"
            : "Онлайн";
        _nativeSource = new StreamOption(label, candidate.Source, candidate.Height, string.Empty);
        _outcome = CinemaPlaybackOutcome.Native;
        _ready = true;
        _done = true;
        StopMedia();
        CompleteFinished();
    }

    private static string PaintTheme(string script)
    {
        var colors = AppTheme.WebColors();
        return script
            .Replace("__THEME_INK__", colors.Ink, StringComparison.Ordinal)
            .Replace("__THEME_DRAWER__", colors.Drawer, StringComparison.Ordinal)
            .Replace("__THEME_PAPER__", colors.Paper, StringComparison.Ordinal)
            .Replace("__THEME_MUTED__", colors.Muted, StringComparison.Ordinal)
            .Replace("__THEME_ACCENT__", colors.Accent, StringComparison.Ordinal);
    }

    private async Task EnterBrowserModeAsync(VideoCandidate candidate)
    {
        if (_done || _videoFrame is null || _core is null) return;
        _opening.Restart();
        _browserMode = true;
        _videoWidth = candidate.Width;
        _videoHeight = candidate.Height;
        _durationMs = candidate.DurationMs;

        var tracks = (_owner as ISiteSelection)?.SiteTracks;
        string script = PaintTheme(BrowserControllerTemplate
            .Replace("__CONTROLS__", SitePlayerControls.Script, StringComparison.Ordinal)
            .Replace("__OPTIONS_MENU__", SiteOptionsMenu.Script, StringComparison.Ordinal)
            .Replace("__NONCE__", JsonSerializer.Serialize(_nonce), StringComparison.Ordinal)
            .Replace("__SAVED_TRACKS__", JsonSerializer.Serialize(new { audio = tracks?.Voice, quality = tracks?.Quality }), StringComparison.Ordinal)
            .Replace("__SEEK_DELAY__", Math.Max(50, (int)_seekDelay.TotalMilliseconds).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("__FULLSCREEN__", PlaybackHost.IsFullscreen(_owner) ? "true" : "false", StringComparison.Ordinal)
            .Replace("__PLAYBACK_TITLE__", JsonSerializer.Serialize(LoadingTitle(_film, _season, _episode)), StringComparison.Ordinal));
        string? controllerResult;
        try
        {
            controllerResult = await _videoFrame.ExecuteScriptAsync(script);
        }
        catch (Exception)
        {
            if (!_done) Fail(new InvalidOperationException("Не удалось подготовить видеоплеер. Повторите попытку."));
            return;
        }
        if (_done) return;
        string controllerState = controllerResult?.Trim('"') ?? string.Empty;
        if (controllerState != "ok" && controllerState != "already")
        {
            Fail(new InvalidOperationException("Не удалось подготовить видеоплеер. Повторите попытку."));
            return;
        }

        try
        {
            string topScript = PaintTheme(TopControllerTemplate.Replace("__NONCE__", JsonSerializer.Serialize(_nonce), StringComparison.Ordinal));
            await _core.ExecuteScriptAsync(topScript);
        }
        catch (Exception)
        {
        }
        if (_done) return;

        _core.IsMuted = _muted;
        _loadingPanel.Visibility = Visibility.Collapsed;
        Canvas.SetLeft(_web, 0);
        Canvas.SetTop(_web, 0);
        Panel.SetZIndex(_webStage, 10);
        UpdateWebViewSize();

        long target = _startMs > 0 && _startMs < candidate.DurationMs - 500 ? _startMs : 0;
        _resumeTargetMs = target;
        _resumeSeenNear = target == 0;
        _resumeStartedAt = Environment.TickCount64;
        _positionMs = target;
        _userPaused = false;
        _lastProgressReportAt = 0;

        try
        {
            string start = "(function(){if(window.__vesper&&window.__vesper.start)window.__vesper.start(" +
                target.ToString(CultureInfo.InvariantCulture) + ");})()";
            await _videoFrame.ExecuteScriptAsync(start);
        }
        catch (Exception)
        {
        }
        if (_done) return;

        try { _web.Focus(); } catch { }
        try
        {
            await _core.ExecuteScriptAsync(
                "(function(){var f=document.getElementById('z-iframe');if(f){try{f.focus();}catch(e){}}})()");
        }
        catch (Exception)
        {
        }
        try
        {
            await _videoFrame.ExecuteScriptAsync("(function(){try{window.focus();}catch(e){}})()");
        }
        catch (Exception)
        {
        }
    }

    private async Task PollBrowserAsync()
    {
        if (_videoFrame is null || _done) return;
        string? raw;
        try
        {
            raw = await _videoFrame.ExecuteScriptAsync(
                "(function(){return window.__vesper&&window.__vesper.ready?window.__vesper.state():'';})()");
        }
        catch (Exception)
        {
            if (!_done) ShowRuntimeError("Видеоплеер прервал работу. Повторите запуск фильма.");
            return;
        }
        if (_done) return;

        using JsonDocument? doc = ParseJsonResult(raw);
        if (doc is null || !doc.RootElement.TryGetProperty("found", out JsonElement found) ||
            found.ValueKind != JsonValueKind.True)
            return;

        // The controller is responding. A resume seek or track change can take longer than startup.
        _opening.Stop();
        if (GetBool(doc.RootElement, "changing")) return;
        if (_owner is ISiteSelection host)
            host.SiteTracks = (GetString(doc.RootElement, "voice"), GetString(doc.RootElement, "quality"));
        int error = GetInt(doc.RootElement, "error");
        if (error > 0)
        {
            ShowRuntimeError(ErrorMessageForMediaError(error));
            return;
        }

        int ready = GetInt(doc.RootElement, "ready");
        long duration = GetLong(doc.RootElement, "duration");
        long position = GetLong(doc.RootElement, "position");
        bool paused = GetBool(doc.RootElement, "paused");
        bool ended = GetBool(doc.RootElement, "ended");
        bool seeking = GetBool(doc.RootElement, "seeking");
        int width = GetInt(doc.RootElement, "width");
        int height = GetInt(doc.RootElement, "height");

        if (duration > 0) _durationMs = duration;
        if (width > 0) _videoWidth = width;
        if (height > 0) _videoHeight = height;
        _ready = ready >= 2 && width > 0 && height > 0;

        _userPaused = paused;
        if (!seeking)
            _positionMs = position;

        if (ended)
        {
            _positionMs = _durationMs;
            ReportProgress(force: true);
            FinishBrowserNormal();
            return;
        }

        if (_resumeTargetMs > 0 && !_resumeSeenNear)
        {
            if (position >= _resumeTargetMs - 1500 || Environment.TickCount64 - _resumeStartedAt > 3500)
                _resumeSeenNear = true;
        }

        if (_resumeSeenNear && !seeking)
            ReportProgress(force: false);
    }

    private void ReportProgress(bool force)
    {
        if (_durationMs <= 0) return;
        long now = Environment.TickCount64;
        if (!force && now - _lastProgressReportAt < 1000) return;
        _lastProgressReportAt = now;
        try
        {
            _progress(Math.Max(0, _positionMs), _durationMs);
        }
        catch
        {
        }
    }

    private async Task<string?> ExecuteInVideoFrameAsync(string script)
    {
        if (_videoFrame is null || _done) return null;
        try
        {
            return await _videoFrame.ExecuteScriptAsync(script);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void TogglePlaybackInBrowser()
    {
        if (!_browserMode || _done) return;
        _ = ExecuteInVideoFrameAsync("(function(){if(window.__vesper&&window.__vesper.toggle)window.__vesper.toggle();})()");
    }

    private void NudgeInBrowser(long deltaMs)
    {
        if (!_browserMode || _done) return;
        _ = ExecuteInVideoFrameAsync(
            "(function(){if(window.__vesper&&window.__vesper.nudge)window.__vesper.nudge(" +
            deltaMs.ToString(CultureInfo.InvariantCulture) + ");})()");
    }

    private async void HandleEscape()
    {
        if (_done) return;
        if (_browserMode && await ExecuteInVideoFrameAsync("window.__vesper?.closeOptions()") == "true") return;
        if (_done) return;
        if (PlaybackHost.IsFullscreen(_owner))
        {
            PlaybackHost.ToggleFullscreen(_owner);
            return;
        }
        RequestUserExit();
    }

    internal void NotifyFullscreenChanged(bool active)
    {
        if (_browserMode && !_done)
            _ = ExecuteInVideoFrameAsync(active ? "window.__vesper?.setFullscreen(true)" : "window.__vesper?.setFullscreen(false)");
    }

    private void ToggleFullscreen()
    {
        if (_done) return;
        PlaybackHost.ToggleFullscreen(_owner);
    }

    private void OnOwnerPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_done) return;
        if (e.Key == Key.System && e.SystemKey == Key.F4)
        {
            e.Handled = true;
            RequestUserExit();
            return;
        }
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.ImeProcessed) key = e.ImeProcessedKey;
        if (key == Key.DeadCharProcessed) key = e.DeadCharProcessedKey;

        if (key == Key.Escape)
        {
            e.Handled = true;
            if (!e.IsRepeat) HandleEscape();
            return;
        }
        if (!_browserMode) return;
        if (key == Key.M || key == Key.Up || key == Key.Down)
        {
            e.Handled = true;
            if (key == Key.M && e.IsRepeat) return;
            _ = ExecuteInVideoFrameAsync(key switch
            {
                Key.M => "window.__vesper?.toggleMute()",
                Key.Up => "window.__vesper?.adjustVolume(5)",
                _ => "window.__vesper?.adjustVolume(-5)"
            });
            return;
        }
        if (key == Key.Space)
        {
            e.Handled = true;
            if (!e.IsRepeat) TogglePlaybackInBrowser();
            return;
        }
        if (key == Key.Left)
        {
            e.Handled = true;
            NudgeInBrowser(-10_000);
            return;
        }
        if (key == Key.Right)
        {
            e.Handled = true;
            NudgeInBrowser(10_000);
        }
    }

    private void OnOwnerClosed(object? sender, EventArgs e)
    {
        if (_done) return;
        _outcome = CinemaPlaybackOutcome.UserClosed;
        _done = true;
        StopMedia();
        CompleteFinished();
    }

    private void OnExternalCancelled()
    {
        if (Dispatcher.CheckAccess()) CancelByToken();
        else Dispatcher.BeginInvoke(new Action(CancelByToken));
    }

    private void CancelByToken()
    {
        if (_done) return;
        _outcome = CinemaPlaybackOutcome.Cancelled;
        _failure = new OperationCanceledException(_ct);
        _done = true;
        try { _viewCts.Cancel(); } catch { }
        StopMedia();
        CompleteFinished();
    }

    private void RequestUserExit()
    {
        if (_done) return;
        if (_browserFailure is not null)
        {
            _outcome = CinemaPlaybackOutcome.Failed;
            _failure = _browserFailure;
        }
        else
        {
            _outcome = CinemaPlaybackOutcome.UserClosed;
        }
        _done = true;
        try { _viewCts.Cancel(); } catch { }
        StopMedia();
        CompleteFinished();
    }

    private void Fail(Exception error)
    {
        if (_done) return;
        _outcome = CinemaPlaybackOutcome.Failed;
        _failure = error;
        _done = true;
        try { _viewCts.Cancel(); } catch { }
        StopMedia();
        CompleteFinished();
    }

    private void FinishBrowserNormal()
    {
        if (_done) return;
        _outcome = CinemaPlaybackOutcome.BrowserEnded;
        _done = true;
        StopMedia();
        CompleteFinished();
    }

    private void ShowRuntimeError(string message)
    {
        if (_done) return;
        _browserFailure = new InvalidOperationException(message);
        try
        {
            if (_videoFrame is not null)
            {
                string quoted = JsonSerializer.Serialize(message);
                _ = ExecuteInVideoFrameAsync(
                    "(function(){if(window.__vesper&&window.__vesper.setError)window.__vesper.setError(" + quoted + ");})()");
            }
        }
        catch
        {
        }
        StopTimers();
        if (_core is not null)
        {
            try { _core.IsMuted = true; } catch { }
            try { _core.Stop(); } catch { }
        }
        _browserMode = false;
        _ready = false;
        Canvas.SetLeft(_web, HiddenWebOffset);
        Canvas.SetTop(_web, 0);
        _titleText.Text = "Ошибка воспроизведения";
        _statusText.Text = message;
        _progressBar.Visibility = Visibility.Collapsed;
        _exitButton.Content = "Закрыть";
        _loadingPanel.Visibility = Visibility.Visible;
        try { (_otherSources.IsVisible ? _otherSources : _exitButton).Focus(); } catch { }
    }

    private void CompleteFinished()
    {
        if (!_finished.Task.IsCompleted)
            _finished.TrySetResult();
    }

    private void StopMedia()
    {
        StopTimers();
        if (_core is not null)
        {
            try { _core.IsMuted = true; } catch { }
            try { _core.Stop(); } catch { }
        }
    }

    private void StopTimers()
    {
        try { _pollTimer.Stop(); } catch { }
    }

    internal void DisposeWebView()
    {
        if (Dispatcher.CheckAccess()) DisposeWebViewCore();
        else Dispatcher.BeginInvoke(new Action(DisposeWebViewCore));
    }

    private void DisposeWebViewCore()
    {
        if (_webDisposed) return;
        _webDisposed = true;
        StopTimers();
        CoreWebView2? core = _core;
        _core = null;
        _environment = null;
        _videoFrame = null;
        _frames.Clear();
        _deadFrames.Clear();
        try { core?.Stop(); } catch { }
        try
        {
            if (_webStage.Children.Contains(_web))
                _webStage.Children.Remove(_web);
        }
        catch
        {
        }
        try { _web.Dispose(); } catch { }
    }

    public void Dispose()
    {
        Cleanup();
    }

    internal void Cleanup()
    {
        if (_cleaned) return;
        _cleaned = true;
        if (!_done)
        {
            _done = true;
            if (_outcome == CinemaPlaybackOutcome.Pending)
                _outcome = CinemaPlaybackOutcome.UserClosed;
        }
        try { _viewCts.Cancel(); } catch { }
        StopMedia();
        CompleteFinished();
        try { _ctRegistration.Dispose(); } catch { }
        if (_ownerHooked)
        {
            try { _owner.PreviewKeyDown -= OnOwnerPreviewKeyDown; } catch { }
            try { _owner.Closed -= OnOwnerClosed; } catch { }
            _ownerHooked = false;
        }
        DisposeWebViewCore();
        try { _viewCts.Dispose(); } catch { }
    }

    private static string ErrorMessageForMediaError(int code) => code switch
    {
        1 => "Загрузка видео прервана. Повторите попытку.",
        2 => "Загрузка видео прервалась. Попробуйте выбрать другое качество или озвучку.",
        3 => "Видео не удалось декодировать на этом компьютере.",
        4 => "Сайт не открыл это видео. Возможно, формат не поддерживается или ролик недоступен.",
        _ => "Не удалось воспроизвести видео. Повторите попытку.",
    };

    private static JsonDocument? ParseJsonResult(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "null") return null;
        string inner = raw;
        if (raw.Length > 0 && raw[0] == '"')
        {
            try { inner = JsonSerializer.Deserialize<string>(raw) ?? string.Empty; }
            catch { return null; }
        }
        if (inner.Length == 0) return null;
        try { return JsonDocument.Parse(inner); }
        catch { return null; }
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
}
