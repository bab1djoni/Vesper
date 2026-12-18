package tv.luch.cinema;

import android.annotation.SuppressLint;
import android.content.Intent;
import android.graphics.Canvas;
import android.graphics.Paint;
import android.os.Bundle;
import android.os.SystemClock;
import android.view.*;
import android.webkit.*;
import android.widget.*;
import androidx.webkit.JavaScriptReplyProxy;
import androidx.webkit.WebMessageCompat;
import androidx.webkit.WebViewCompat;
import androidx.webkit.WebViewFeature;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.util.Collections;
import java.util.Set;
import org.json.JSONObject;

/** The published player remains inside its own frame, with its normal browser context. */
public final class SitePlayer extends Stage {
    private WebView page;
    private FrameLayout loading;
    private String address, title, filmId;
    private Pointer pointer;
    private boolean ready,paused;
    private int generation;
    private boolean waitForFrame;
    private TextView loadingText;
    private long openedAt,seekAt,basicStartDeadline;
    private int delay,resourceErrors;
    private boolean opening,requested,hasMetadata,playing,buffering;
    private final Runnable timeout=this::slowOpening;
    private boolean recovering;
    private final Runnable recoveryTimeout=()->{if(page!=null&&recovering&&!gone())failed();};

    private static final Set<String> PLAYERS=Collections.unmodifiableSet(new java.util.HashSet<>(
        java.util.Arrays.asList("https://kinoserial.online","https://muvanime.vip")));
    private void mark(String event){
        android.util.Log.i("VesperPlayback","web "+event+" elapsedMs="+
                (SystemClock.elapsedRealtime()-openedAt)+" resourceErrors="+resourceErrors);
    }
    private void startOpening(){
        root.removeCallbacks(timeout);
        opening=true;delay=0;
        root.postDelayed(timeout,8000);
    }
    private void endOpening(){
        root.removeCallbacks(timeout);
        opening=false;delay=0;
    }
    private void slowOpening(){
        if(!opening||page==null||gone())return;
        delay++;
        if(delay==1)root.postDelayed(timeout,12000);
        if(controls!=null&&!manual)controls.delay(delay);
        if(loading==null)return;
        loadingText.setText("Ждём ответ источника…");
        if(delay==2){
            TextView back=btn(loading,"Назад",BACK,null,48,330,140,this::finish);
            TextView again=btn(loading,"Повторить",AGAIN,null,200,330,170,this::retryOpening);
            TextView more=btn(loading,"Другие источники",TUNE,null,382,330,225,this::providers);
            route(back,null,null,null,again);route(again,null,null,back,more);route(more,null,null,again,null);
            focus(back);
        }
    }
    private JavaScriptReplyProxy channel;
    private SiteTransport controls;
    private boolean stock, manual, basicMenu, basicPlaying, basicStarted, basicEnded;
    private PlayerState.History history=new PlayerState.History();
    private int row, tab, scrollSteps;
    // Old WebViews expose only relative ten-second buttons, no media clock.
    // Combine opposite presses and space out taps from a single runnable.
    private int basicSteps;
    private String afterSteps;
    private void finishBasicSteps(){
        String action=afterSteps;afterSteps=null;
        if("pointer".equals(action))enterPointer();
        else if("quality".equals(action))basicCommand(action);
    }
    private final Runnable basicSeek=new Runnable(){
        public void run(){
            if(!ready||paused||gone()||stock||manual||channel!=null||basicMenu||basicEnded||basicSteps==0){
                basicSteps=0;afterSteps=null;return;
            }
            int direction=Integer.signum(basicSteps);
            basicSteps-=direction;
            int x=u(direction>0?145:45);
            pointer.tap(x,u(510));
            if(basicSteps!=0){
                pointer.hover(x,u(510));
                root.postDelayed(this,550);
            }else finishBasicSteps();
        }
    };
    private void cancelBasicSeek(){
        root.removeCallbacks(basicSeek);
        basicSteps=0;afterSteps=null;
    }

    // Only the published player frame is expanded. The parent can't read its document.
    static final String FIT="""
        (function(){
            var f=document.getElementById('z-iframe');
            if(!f || f.tagName!=='IFRAME')return false;
            var allowed=['https://kinoserial.online','https://muvanime.vip'];
            function site(){
                try {return new URL(f.src,location.href).origin;}catch(_){return '';}
            }
            if(allowed.indexOf(site())<0)return false;
            document.documentElement.style.overflow='hidden';
            document.body.style.overflow='hidden';
            f.style.cssText='position:fixed!important;top:0!important;left:0!important;width:100vw!important;height:100vh!important;max-width:none!important;max-height:none!important;margin:0!important;border:0!important;z-index:2147483646!important';
            window.scrollTo(0,0);
            if(Math.abs(f.getBoundingClientRect().top)>2)f.scrollIntoView();
            function send(data){
                var origin=site();
                if(f.isConnected && allowed.indexOf(origin)>=0)f.contentWindow.postMessage(data,origin);
            }
            window.vesperDismiss=function(){send({type:'outside_click'});};
            var loaded=false;
            function attach(){
                if(loaded && window.vesperEvents)window.vesperEvents.postMessage('frame_changed');
                loaded=true;
                send('vesper:controls');
            }
            function receive(e){
                if(!window.vesperEvents || e.source!==f.contentWindow ||
                    allowed.indexOf(e.origin)<0 || e.origin!==site())return;
                var m=e.data;
                if(typeof m==='string'){try{m=JSON.parse(m);}catch(_){return;}}
                if(m && ['player_ready','video_started','video_paused','video_ended'].indexOf(m.type)>=0)
                    window.vesperEvents.postMessage(m.type);
            }
            window.addEventListener('message',receive);
            f.addEventListener('load',attach);
            if(window.vesperEvents){
                var observer=new MutationObserver(function(){
                    if(f.isConnected && document.getElementById('z-iframe')===f)return;
                    observer.disconnect();
                    window.removeEventListener('message',receive);
                    f.removeEventListener('load',attach);
                    window.vesperEvents.postMessage('frame_replaced');
                });
                observer.observe(f.parentNode,{childList:true});
            }
            send('vesper:controls');
            return true;
        })()
        """;

    private String asset(String file)throws IOException{
        return new String(Luch.read(getAssets().open(file),65536),StandardCharsets.UTF_8);
    }
    private void connect(WebView web){
        try{
            if(!WebViewFeature.isFeatureSupported(WebViewFeature.WEB_MESSAGE_LISTENER))return;
            WebViewCompat.addWebMessageListener(web,"vesperEvents",Collections.singleton(CinemaWeb.PLAYER_ORIGIN),
                (view,msg,origin,main,reply)->{
                    if(view!=page||!main||stock||gone()||!CinemaWeb.PLAYER_ORIGIN.equals(origin.toString())||
                        msg.getType()!=WebMessageCompat.TYPE_STRING)return;
                    String type=msg.getData();
                    if("frame_changed".equals(type)||"frame_replaced".equals(type)){
                        resetFrame("frame_replaced".equals(type));return;
                    }
                    if(channel!=null)return;
                    if("video_started".equals(type)){basicPlaying=true;basicStarted=true;basicEnded=false;}
                    else if("video_ended".equals(type)){basicPlaying=false;basicEnded=basicStarted;}
                    else if("video_paused".equals(type))basicPlaying=false;
                    else if(!"player_ready".equals(type))return;
                    confirmPlayer();basicState();
                });
            if(!WebViewFeature.isFeatureSupported(WebViewFeature.DOCUMENT_START_SCRIPT))return;
            String css=asset("vesper-video.css")+"\n"+asset("vesper-player.css");
            boolean preferDash="CHiQ".equalsIgnoreCase(android.os.Build.BRAND)
                && "AI PONT".equalsIgnoreCase(android.os.Build.MODEL);
            String script=asset("vesper-player.js")+"("+JSONObject.quote(css)+","+preferDash+");";
            WebViewCompat.addWebMessageListener(web,"vesperControls",PLAYERS,(view,msg,origin,main,reply)->{
                if(view!=page||main||stock||gone()||!PLAYERS.contains(origin.toString())||
                    msg.getType()!=WebMessageCompat.TYPE_STRING)return;
                String data=msg.getData();
                if("detached".equals(data)){
                    if(channel==reply)resetFrame(false);
                    return;
                }
                if("stock".equals(data)){stock=true;manual=false;dropControls();confirmPlayer();endOpening();return;}
                if("unavailable".equals(data)){
                    if(channel==null||channel==reply){mark("unavailable");failed();}
                    return;
                }
                if("first_frame".equals(data)){if(channel==reply)mark("firstFrame");return;}
                PlayerState state=PlayerState.parse(data);
                if(state==null)return;
                confirmPlayer();
                if(channel==null){
                    dropControls();
                    manual=false;
                    basicMenu=false;
                }
                channel=reply;
                if(controls==null){
                    pointer.hide();
                    controls=new SiteTransport(this,title,selectedFilm(),false);
                }
                display(state,false);
            });
            WebViewCompat.addDocumentStartJavaScript(web,script,PLAYERS);
            waitForFrame=true;
        }catch(IOException|RuntimeException|LinkageError unsupported){
            // Older WebViews still have the regular web player and the remote pointer.
            stock=true;waitForFrame=false;
        }
    }
    private Film selectedFilm(){return app.byId.get(filmId);}
    private void display(PlayerState state,boolean basic){
        if((state.metadata||state.resume>0||state.duration>0||state.started)&&!hasMetadata){
            hasMetadata=true;mark("metadata");
        }
        if(state.started)basicStartDeadline=0;
        boolean starting=state.starting||!state.started&&state.playing;
        if(state.opening()){
            if(!opening||starting&&!requested)startOpening();
            if(state.retry){root.removeCallbacks(timeout);delay=2;}
        }else if(opening)endOpening();
        if(starting&&!requested)mark("start");
        requested=starting;
        if(state.seeking&&seekAt==0)seekAt=SystemClock.elapsedRealtime();
        else if(!state.seeking&&seekAt!=0){
            mark("seekEnd durationMs="+(SystemClock.elapsedRealtime()-seekAt));
            seekAt=0;
        }
        playing=state.playing&&!state.ended;
        buffering=state.waiting||!state.started||state.recovering;
        playbackScreen(!paused&&playing,buffering);
        if(!basic && recovering!=state.recovering){
            recovering=state.recovering;
            root.removeCallbacks(recoveryTimeout);
            if(recovering)root.postDelayed(recoveryTimeout,90000);
        }
        history.observe(state,basic);
        saveHistory(false);
        if(!manual)controls.update(state,delay);
    }
    private void saveHistory(boolean leaving){
        if(filmId==null||filmId.isEmpty())return;
        PlayerState item=history.checkpoint(leaving);
        if(item!=null)app.webPlayed(filmId,item.position>0?item.position:-1,item.duration,item.ended);
    }
    WebView playerView(){return page;}
    void expanded(boolean full){
        // V1 reserves 60 logical pixels for its own toolbar. Give that space back
        // to the movie while the Android panel is hidden on legacy WebViews.
        if(page==null)return;
        ViewGroup.LayoutParams lp=page.getLayoutParams();
        int h=u(full?600:540);
        if(lp.height!=h){lp.height=h;page.setLayoutParams(lp);}
    }
    private void basicState(){
        if(controls==null){
            pointer.hide();
            controls=new SiteTransport(this,title,selectedFilm(),true);
        }
        display(PlayerState.basic(basicPlaying,basicStarted,basicMenu,basicEnded),true);
    }
    private void dismissBasicMenu(){
        if(!basicMenu)return;
        // The site's own dismiss command also works for an empty or disabled row.
        page.evaluateJavascript("if(window.vesperDismiss)window.vesperDismiss()",null);
        basicMenu=false;
        pointer.hide();
        basicState();
    }
    private void basicCommand(String action){
        if(basicMenu){
            if("back".equals(action)){dismissBasicMenu();return;}
            if("play".equals(action)||"pause".equals(action)||"toggle".equals(action)){
                dismissBasicMenu();
                basicCommand(action);return;
            }
            if("ok".equals(action)){
                pointer.press(false);
                if(row>=0){
                    int run=generation;
                    root.postDelayed(()->{if(run==generation&&channel==null&&!gone())dismissBasicMenu();},150);
                }else {scrollSteps=0;row=0;pointAtOption();}
                return;
            }
            switch(action){
                case "up" -> {
                    if(row==0&&scrollSteps>0){pointer.scroll(1);scrollSteps--;}
                    else row=Math.max(-1,row-1);
                }
                case "down" -> {
                    if(row==7){pointer.scroll(-1);scrollSteps++;}
                    else row++;
                }
                case "left" -> {if(row>=0)row=-1;else tab=Math.max(0,tab-1);}
                case "right" -> {if(row<0)tab=Math.min(4,tab+1);}
                default -> {return;}
            }
            pointAtOption();
            return;
        }
        if(!basicStarted&&("toggle".equals(action)||"play".equals(action))){
            long now=SystemClock.elapsedRealtime();
            if(now<basicStartDeadline)return;
            basicStartDeadline=now+20000;
            mark("basicStart");
            startOpening();
            controls.delay(0);
        }
        switch(action){
            case "toggle" -> pointer.press(true);
            case "play" -> {if(!basicPlaying)pointer.press(true);}
            case "pause" -> {if(basicPlaying)pointer.press(true);}
            case "backward","forward" -> {
                basicSteps+="forward".equals(action)?1:-1;
                if(controls!=null)controls.requested(basicSteps);
                pointer.hover(u(basicSteps>0?145:45),u(510));
                root.removeCallbacks(basicSeek);
                if(basicSteps!=0)root.postDelayed(basicSeek,300);
                else finishBasicSteps();
            }
            case "quality" -> {
                if(basicSteps!=0){afterSteps=action;return;}
                int x=u(830);
                pointer.hover(x,u(510));
                int run=generation;
                root.postDelayed(()->{
                    if(!ready||generation!=run||gone()||paused||stock||manual||channel!=null||basicMenu)return;
                    if(basicSteps!=0){afterSteps="quality";return;}
                    pointer.tap(x,u(510));
                    basicMenu=true;row=scrollSteps=0;basicState();pointAtOption();
                    root.announceForAccessibility("Вверх к разрешениям, вниз по списку озвучек");
                },160);
            }
            case "wake" -> pointer.hover(u(480),u(270));
        }
    }
    private void pointAtOption(){
        // Visible targets on the original 16:9 player. Never select on a direction key.
        int[] tabs={500,569,634,704,762};
        pointer.point(row<0?tabs[tab]:553,row<0?82:142+37*row);
    }
    void send(String action){
        if(channel==null){if(!stock&&pointer!=null)basicCommand(action);return;}
        if(!WebViewFeature.isFeatureSupported(WebViewFeature.WEB_MESSAGE_LISTENER))return;
        try{channel.postMessage(action);}catch(RuntimeException e){dropControls();}
    }
    private void dropControls(){
        cancelBasicSeek();
        channel=null;
        if(controls!=null){controls.dispose();controls=null;expanded(false);}
        if(ready&&page!=null)focus(page);
    }
    void enterPointer(){
        if(manual||controls==null||page==null)return;
        if(channel==null&&basicSteps!=0){afterSteps="pointer";return;}
        cancelBasicSeek();
        manual=true;
        controls.suspend();
        if(channel!=null)send("pointer");
        expanded(false);focus(page);
        pointer.point(830,510);
        root.announceForAccessibility("Стрелки двигают указатель. ОК выбирает. «Назад» вернёт кнопки");
    }
    private void exitPointer(){
        if(!manual)return;
        manual=false;
        pointer.hide();
        page.evaluateJavascript("if(window.vesperDismiss)window.vesperDismiss()",null);
        if(channel!=null)send("panel");
        else if(!stock)basicState();
        if(controls!=null)controls.resume();
    }

    @Override public void onCreate(Bundle state){
        super.onCreate(state);
        String card=getIntent().getStringExtra("card");
        if(!PublishedVideo.validPage(card)){finish();return;}
        address=CinemaWeb.modern(card);
        filmId=getIntent().getStringExtra("film");
        title=getIntent().getStringExtra("name");
        if(title==null)title="Фильм";
        open();
    }
    @SuppressLint("SetJavaScriptEnabled")
    private void open(){
        release();
        openedAt=SystemClock.elapsedRealtime();
        resourceErrors=0;
        mark("open");
        root.removeAllViews();
        root.setBackgroundColor(0xff000000);
        final int run=generation;
        try{
            page=put(root,new WebView(this),0,0,960,540);
            page.setBackgroundColor(0xff000000);
            page.setVerticalScrollBarEnabled(false);
            page.setHorizontalScrollBarEnabled(false);
            page.setOverScrollMode(View.OVER_SCROLL_NEVER);
            WebSettings s=page.getSettings();
            s.setAllowContentAccess(false);s.setAllowFileAccess(false);
            s.setGeolocationEnabled(false);s.setMixedContentMode(WebSettings.MIXED_CONTENT_NEVER_ALLOW);
            s.setJavaScriptCanOpenWindowsAutomatically(false);s.setSupportMultipleWindows(true);
            s.setJavaScriptEnabled(true);s.setDomStorageEnabled(true);
            s.setMediaPlaybackRequiresUserGesture(false);
            CookieManager.getInstance().setAcceptThirdPartyCookies(page,false);
            page.setDownloadListener((u,a,d,m,l)->{});
            page.setWebViewClient(new WebViewClient(){
                @Override public boolean shouldOverrideUrlLoading(WebView w,String url){return !address.equals(url);}
                @Override public boolean shouldOverrideUrlLoading(WebView w,WebResourceRequest r){
                    return r.isForMainFrame()?!address.equals(r.getUrl().toString()):!"https".equals(r.getUrl().getScheme());
                }
                @Override public void onPageStarted(WebView w,String u,android.graphics.Bitmap icon){
                    if(w==page&&!address.equals(u))failed();
                }
                @Override public void onReceivedError(WebView w,WebResourceRequest r,WebResourceError e){
                    if(w!=page)return;
                    if(r.isForMainFrame())failed();
                    else if(++resourceErrors<=3)mark("resourceError="+e.getErrorCode());
                }
                @Override public void onReceivedHttpError(WebView w,WebResourceRequest r,WebResourceResponse e){
                    if(w!=page)return;
                    if(r.isForMainFrame())failed();
                    else if(++resourceErrors<=3)mark("resourceHttp="+e.getStatusCode());
                }
                @Override public boolean onRenderProcessGone(WebView w,RenderProcessGoneDetail d){
                    if(w==page){
                        page=null;
                        root.removeView(w);w.destroy();
                        failed();
                    }
                    return true;
                }
            });
            pointer=put(root,new Pointer(),0,0,960,540);
            showLoading("Открываем плеер Кино…");
            waitForFrame=stock=manual=basicEnded=basicStarted=basicPlaying=basicMenu=false;
            tab=0;
            connect(page);
            page.loadUrl(address);
            root.postDelayed(()->fit(run),500);
            startOpening();
        }catch(RuntimeException|LinkageError e){failed();}
    }
    private void fit(int run){
        if(page==null||generation!=run||gone()||ready)return;
        if(!address.equals(page.getUrl())){root.postDelayed(()->fit(run),350);return;}
        page.evaluateJavascript(FIT,value->{
            if(page==null||generation!=run||gone())return;
            if(!"true".equals(value)){root.postDelayed(()->fit(run),380);return;}
            // Legacy WebView can miss a one-shot player_ready sent before FIT.
            // Make the verified frame usable immediately. A later event upgrades it.
            if(!waitForFrame)confirmPlayer();
        });
    }
    private void showLoading(String message){
        if(loading!=null)return;
        loading=put(root,frame(),0,0,960,540);
        loading.setBackgroundColor(INK);
        logo(loading,44,21);
        label(loading,title,46,194,868,65,28,PAPER,2);
        loadingText=label(loading,message,48,267,860,44,17,FOCUS_COLOR,1);
    }
    private void confirmPlayer(){
        if(ready||page==null)return;
        ready=true;
        mark("panel");
        if(stock)endOpening();
        if(loading!=null){root.removeView(loading);loading=null;loadingText=null;}
        if(controls==null)focus(page);
    }
    private void resetFrame(boolean replaced){
        resetPlayback();
        saveHistory(true);history=new PlayerState.History();
        ready=false;generation++;
        dropControls();
        pointer.hide();
        manual=basicEnded=basicStarted=basicPlaying=basicMenu=false;
        if(recovering)showLoading("Возобновляем после перемотки…");
        tab=0;
        if(!recovering)startOpening();
        if(replaced)fit(generation);
        else if(!waitForFrame)confirmPlayer();
    }
    private void providers(){
        setResult(RESULT_OK,new Intent().putExtra("film",filmId).putExtra("key",filmId).putExtra("providers",true).putExtra("reuse",true));
        finish();
    }
    private void failed(){
        release();root.removeAllViews();
        root.setBackgroundColor(INK);
        logo(root,44,21);
        label(root,"Плеер Кино не загрузился",46,177,867,60,25,PAPER,2);
        label(root,"Проверьте подключение и доступность видео на сайте.",48,245,865,48,16,MILK,1);
        btn(root,"Повторить",AGAIN,null,48,330,170,this::open);
        focus(btn(root,"Другие источники",TUNE,null,377,330,225,this::providers));
        btn(root,"Назад",BACK,null,230,330,135,this::finish);
    }
    void retryOpening(){
        if(opening&&delay>=2&&!playing)open();
    }
    private void resetPlayback(){
        endOpening();
        playing=buffering=requested=hasMetadata=false;
        playbackScreen(false,false);
        seekAt=basicStartDeadline=0;
    }
    private void release(){
        resetPlayback();
        recovering=false;
        loading=null;
        loadingText=null;
        root.removeCallbacks(recoveryTimeout);
        saveHistory(true);history=new PlayerState.History();
        generation++;ready=false;
        root.removeCallbacks(timeout);
        dropControls();
        if(pointer!=null){pointer.hide();pointer=null;}
        if(page!=null){
            WebView web=page;page=null;
            root.removeView(web);web.setWebViewClient(null);web.stopLoading();web.destroy();
        }
    }
    @Override protected void onPause(){
        paused=true;
        playbackScreen(false,false);
        cancelBasicSeek();
        saveHistory(true);
        if(page!=null)page.onPause();
        super.onPause();
    }
    @Override protected void onResume(){
        super.onResume();paused=false;
        playbackScreen(playing,buffering);
        if(page!=null)page.onResume();
    }
    @Override protected void onStop(){
        super.onStop();
        if(!isChangingConfigurations()){release();finish();}
    }
    @Override protected void onDestroy(){release();super.onDestroy();}
    @Override public void onBackPressed(){
        if(manual&&page!=null){exitPointer();return;}
        if(controls==null||!controls.key(KeyEvent.KEYCODE_BACK,0))finish();
    }

    @Override public boolean dispatchKeyEvent(KeyEvent event){
        int key=event.getKeyCode();
        if(!ready&&page!=null&&loading!=null&&delay<2&&(key==23||key==66||key==160))return true;
        if(!ready||page==null||paused||gone())return super.dispatchKeyEvent(event);
        if(manual&&key==KeyEvent.KEYCODE_BACK){
            if(event.getAction()==KeyEvent.ACTION_DOWN&&event.getRepeatCount()==0)exitPointer();
            return true;
        }
        if(!manual&&controls!=null&&(arrow(key)||key==4||key==23||key==66||key==160||key==85||key==89||key==90||key==126||key==127)){
            if(event.getAction()==KeyEvent.ACTION_DOWN)controls.key(key,event.getRepeatCount());
            return true;
        }
        boolean ok=key==KeyEvent.KEYCODE_DPAD_CENTER||key==KeyEvent.KEYCODE_ENTER;
        boolean play=key==KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE;
        if(!ok&&!play&&!arrow(key))return super.dispatchKeyEvent(event);
        if(event.getAction()!=KeyEvent.ACTION_DOWN)return true;
        if(arrow(key))pointer.move(key,event.getRepeatCount());
        else if(event.getRepeatCount()==0)pointer.press(play);
        return true;
    }

    /** Remote navigation within the player, including the site's own track selectors. */
    final class Pointer extends View {
        final Paint paint=new Paint(Paint.ANTI_ALIAS_FLAG);
        float x=u(480),y=u(270);
        final Runnable clear=this::hide;
        Pointer(){super(SitePlayer.this);setVisibility(INVISIBLE);setFocusable(false);}
        void hide(){removeCallbacks(clear);setVisibility(INVISIBLE);x=u(480);y=u(270);}
        void move(int key,int repeats){
            // Start near the bottom controls. No action is taken until OK.
            if(getVisibility()!=VISIBLE&&key!=KeyEvent.KEYCODE_DPAD_UP){
                x=u(key==20?830:key==21?45:145);y=u(510);
            }else{
                float delta=u(repeats>8?34:repeats>3?20:11);
                x=Math.max(u(5),Math.min(u(955),x+(key==21?-delta:key==22?delta:0)));
                y=Math.max(u(5),Math.min(u(535),y+(key==19?-delta:key==20?delta:0)));
            }
            removeCallbacks(clear);setVisibility(VISIBLE);invalidate();
            postDelayed(clear,4500);
            hover(x,y);
        }
        void point(int px,int py){
            removeCallbacks(clear);x=u(px);y=u(py);
            setVisibility(VISIBLE);invalidate();hover(x,y);
        }
        void scroll(int direction){
            long now=SystemClock.uptimeMillis();
            MotionEvent.PointerProperties p=new MotionEvent.PointerProperties();
            p.id=0;p.toolType=MotionEvent.TOOL_TYPE_MOUSE;
            MotionEvent.PointerCoords c=new MotionEvent.PointerCoords();
            c.x=u(553);c.y=u(275);
            float step=android.os.Build.VERSION.SDK_INT>=26?
                ViewConfiguration.get(getContext()).getScaledVerticalScrollFactor():u(48);
            c.setAxisValue(MotionEvent.AXIS_VSCROLL,direction*u(37)/Math.max(1f,step));
            MotionEvent ev=MotionEvent.obtain(now,now,MotionEvent.ACTION_SCROLL,1,
                new MotionEvent.PointerProperties[]{p},new MotionEvent.PointerCoords[]{c},
                0,0,1,1,0,0,InputDevice.SOURCE_MOUSE,0);
            page.dispatchGenericMotionEvent(ev);ev.recycle();
        }
        void hover(float x,float y){
            long now=SystemClock.uptimeMillis();
            MotionEvent hover=MotionEvent.obtain(now,now,MotionEvent.ACTION_HOVER_MOVE,x,y,0);
            hover.setSource(InputDevice.SOURCE_MOUSE);page.dispatchGenericMotionEvent(hover);hover.recycle();
        }
        void press(boolean center){
            boolean cursor=!center&&getVisibility()==VISIBLE;
            float px=cursor?x:u(480),py=cursor?y:u(270);
            tap(px,py);
            if(cursor){removeCallbacks(clear);if(!basicMenu)postDelayed(clear,2300);}else hide();
        }
        void tap(float px,float py){
            long t=SystemClock.uptimeMillis();
            for(int action:new int[]{MotionEvent.ACTION_DOWN,MotionEvent.ACTION_UP}){
                if(page==null)break;
                MotionEvent ev=MotionEvent.obtain(t,SystemClock.uptimeMillis(),action,px,py,0);
                ev.setSource(InputDevice.SOURCE_TOUCHSCREEN);
                page.dispatchTouchEvent(ev);ev.recycle();
            }

        }
        @Override protected void onDraw(Canvas c){
            if(basicMenu&&!stock){
                float half=u(row<0?15:17);
                int[] edges={465,544,604,666,742,786};
                float left=u(row<0?edges[tab]+1:470),right=u(row<0?edges[tab+1]-1:909);
                paint.setStyle(Paint.Style.FILL);paint.setColor(0x20cdbbff);
                c.drawRoundRect(left,y-half,right,y+half,u(5),u(5),paint);
                paint.setStyle(Paint.Style.STROKE);paint.setColor(FOCUS_COLOR);paint.setStrokeWidth(u(2));
                c.drawRoundRect(left,y-half,right,y+half,u(5),u(5),paint);
                return;
            }
            paint.setStyle(Paint.Style.STROKE);paint.setColor(0xdd0a0a0a);
            paint.setStrokeWidth(u(4));c.drawCircle(x,y,u(8),paint);
            paint.setStrokeWidth(u(2));paint.setColor(PAPER);c.drawCircle(x,y,u(8),paint);
            paint.setStyle(Paint.Style.FILL);paint.setColor(BEAM);c.drawCircle(x,y,u(2),paint);
        }
    }
}
