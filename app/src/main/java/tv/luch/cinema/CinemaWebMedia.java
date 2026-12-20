package tv.luch.cinema;

import android.webkit.*;
import android.graphics.Bitmap;
import java.io.ByteArrayInputStream;
import android.view.View;
import java.util.*;
import org.json.*;

/**
 * An explicit play action opens the public document in Android WebView.
 * Media stays in its original browsing context. Only HTMLMediaElement state
 * is used by the TV transport. No exported JS bridge or replay of URLs.
 */
final class CinemaWebMedia {
    static final String PREFIX=CatalogContract.WEB+"+";
    final Watch activity;
    final Luch.Answer<String> result;
    long position,duration,buffered,initial;
    boolean playing,ready,waiting;
    volatile String mediaHost;
    android.net.Uri currentMedia;
    int mediaStatus;
    private int seekGeneration;
    int height;
    float speed=1f;
    JSONArray sound=new JSONArray(),subs=new JSONArray();
    WebView page;
    final int episode;
    final String link;
    boolean started;
    final Runnable expiry=()->fail("Сайт не передал доступное видео. Проверьте сеть и повторите попытку.");
    final Runnable poll=this::read;
    CinemaWebMedia(Watch a,String source,long initial,Luch.Answer<String> done){
        this.initial=initial;
        activity=a;result=done;
        String[] parts=source.substring(PREFIX.length()).split("#",2);
        link=parts[0];episode=parts.length==2&&parts[1].matches("[0-9]{1,5}")?Integer.parseInt(parts[1]):0;
    }
    void open(){
        if(!CinemaWeb.allowed(link)){fail("Этот адрес не относится к каталогу Кино.");return;}
        try{
            page=activity.put(activity.root,new WebView(activity),0,0,960,540);
            page.setBackgroundColor(0xff000000);page.setFocusable(false);
            page.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO_HIDE_DESCENDANTS);
            page.setVerticalScrollBarEnabled(false);page.setHorizontalScrollBarEnabled(false);
            activity.overlay.bringToFront();activity.overlay.setBackgroundColor(Stage.INK);
            WebSettings cfg=page.getSettings();
            cfg.setAllowContentAccess(false);cfg.setAllowFileAccess(false);
            cfg.setMixedContentMode(WebSettings.MIXED_CONTENT_NEVER_ALLOW);
            cfg.setSupportMultipleWindows(true);
            cfg.setJavaScriptCanOpenWindowsAutomatically(false);
            cfg.setMediaPlaybackRequiresUserGesture(false);cfg.setGeolocationEnabled(false);
            cfg.setBlockNetworkImage(true);cfg.setDomStorageEnabled(true);
            cfg.setJavaScriptEnabled(true);
            CookieManager.getInstance().setAcceptThirdPartyCookies(page,false);
            page.setWebViewClient(new WebViewClient(){
                @Override public boolean onRenderProcessGone(WebView w,RenderProcessGoneDetail detail){
                    if(page==w){
                        page=null;
                        activity.root.removeView(w);
                        w.destroy();
                        fail("Видеоплеер прервал работу. Повторите запуск фильма.");
                    }
                    return true;
                }
                public boolean shouldOverrideUrlLoading(WebView w,String url){return !CinemaWeb.allowed(url);}
                public boolean shouldOverrideUrlLoading(WebView w,WebResourceRequest r){return !CinemaWeb.allowed(r.getUrl().toString());}
                public WebResourceResponse shouldInterceptRequest(WebView w,WebResourceRequest r){
                    android.net.Uri u=r.getUrl();
                    if("https".equals(u.getScheme())&&u.getHost()!=null&&u.getHost().matches("[we][0-9]{1,4}\\."+CatalogContract.WEB+"\\.(plus|im)")&&u.getPort()==-1)return null;
                    if("https".equals(u.getScheme())&&u.getHost()!=null&&u.getHost().equals(mediaHost))return null;
                    return new WebResourceResponse("text/plain","utf-8",new ByteArrayInputStream(new byte[0]));
                }
                public void onPageStarted(WebView w,String u,Bitmap b){
                    if(page==w&&!CinemaWeb.allowed(u))fail("Переход за пределы страницы фильма остановлен.");
                }
                public void onPageFinished(WebView w,String url){
                    if(page!=w||started||!CinemaWeb.allowed(url))return;
                    started=true;activity.root.postDelayed(poll,230);
                }
                public void onReceivedError(WebView w,WebResourceRequest r,WebResourceError e){
                    if(page==w&&r.isForMainFrame())fail("Сайт не открыл видео. Проверьте подключение или выберите свою ссылку.");
                }
                public void onReceivedHttpError(WebView w,WebResourceRequest r,WebResourceResponse r2){
                    if(page!=w)return;
                    if(r.isForMainFrame()){
                        mediaStatus=r2.getStatusCode();
                        fail("Не удалось открыть страницу фильма. Попробуйте позже.");
                    }else if(currentMedia!=null&&currentMedia.equals(r.getUrl())){
                        mediaStatus=r2.getStatusCode();
                        if(mediaStatus==403&&!ready)activity.root.post(()->{
                            if(page==w&&!ready&&mediaStatus==403)fail("Кино отклонил запрос к видео.");
                        });
                    }
                }
            });
            activity.root.postDelayed(expiry,18000);
            page.loadUrl(link);
        }catch(RuntimeException|LinkageError e){fail("Не удалось запустить WebView. Обновите компонент Android System WebView.");}
    }
    // Access the active HTML media element only. A trailer is not the selected movie.
    static String script(int ep){
        return "(function(){var el=document.querySelector('.entity-player');if(!el)return '';"+
          "var play=document.querySelector('.entity-play-btn');"+
          "if(!play&&document.querySelector('.js-trailer'))return '';"+
          "var v=el.querySelector('video');if(!v)return '';"+
          "var s=v.currentSrc||v.src||'';"+
          "if(!s){var nested=v.querySelector('source[src]');if(nested)s=nested.src;}"+
          "if(!s||el.querySelector('.vjs-ad-playing,.vast-ad-playing'))return '';"+
          (ep>1?"var pick=document.querySelector('.entity-episode-link[data-episode=\""+ep+"\"]');"+
          "if(!pick)return ''; if(!pick.dataset.luchPrev){pick.dataset.luchPrev=s;pick.click();return '';}"+
          "if(s===pick.dataset.luchPrev)return '';":"")+
          "return s;})()";
    }
    static final String ELEMENT="document.getElementById('luch-screen')";
    // Mount a plain HTML5 player with no page toolbar or third-party ad plugins.
    static final String MOUNT="(function(){var orig=document.querySelector('.entity-player video');if(!orig)return;"+
      "var src=orig.currentSrc||orig.src||(orig.querySelector('source[src]')||{}).src;"+
      "if(!src||src.indexOf('https://')!==0)return;orig.pause();"+
      "var v=document.createElement('video');v.id='luch-screen';v.controls=false;v.playsInline=true;"+
      "v.style.cssText='position:fixed!important;left:0!important;top:0!important;width:100vw!important;height:100vh!important;"+
      "background:#000!important;object-fit:contain!important;z-index:2147483647!important;';"+
      "document.documentElement.style.overflow='hidden';document.body.appendChild(v);"+
      "v.src=src;v.play();})()";
    static final String STATE="(function(){var v="+ELEMENT+";if(!v)return null;"+
      "function tracks(list){var out=[];if(list)for(var j=0;j<Math.min(32,list.length);j++){var t=list[j];"+
      "out.push([t.label||t.language||('Дорожка '+(j+1)),!!(t.enabled||t.mode==='showing')]);}return out;}"+
      "let loadedEnd=0;for(let i=0;i<v.buffered.length;i++){if(v.buffered.start(i)<=v.currentTime&&v.currentTime<=v.buffered.end(i))loadedEnd=v.buffered.end(i);}"+
      "return {position:v.currentTime*1000,duration:v.duration*1000,loaded:loadedEnd*1000,"+
      "height:v.videoHeight,speed:v.playbackRate,paused:v.paused,seeking:v.seeking,ended:v.ended,ready:v.readyState,error:v.error?v.error.code:0,"+
      "sound:tracks(v.audioTracks),subs:tracks(v.textTracks)};})()";
    void read(){
        if(page==null||activity.gone())return;
        if(mediaHost!=null){
            int request=seekGeneration;
            page.evaluateJavascript(STATE,value->{
                if(request==seekGeneration)observed(value);
            });return;
        }
        page.evaluateJavascript(script(episode),value->{
            if(page==null)return;
            try{
                Object src=new JSONTokener(value).nextValue();
                if(src instanceof String&&CinemaWeb.mediaUrl((String)src)){
                    currentMedia=android.net.Uri.parse((String)src).buildUpon().fragment(null).build();
                    mediaHost=currentMedia.getHost();
                }
            }catch(Exception ignored){}
            if(mediaHost!=null){
                activity.status.setText("Открываем фильм в Vesper…");
                page.evaluateJavascript(MOUNT,null);
            }
            queue(350);
        });
    }
    void queue(long delay){
        activity.root.removeCallbacks(poll);if(page!=null)activity.root.postDelayed(poll,delay);
    }
    void observed(String value){
        if(page==null||activity.gone())return;
        try{
            JSONObject data=new JSONObject(value);
            if(data.optInt("error")>0){
                fail(mediaStatus>0?"Сервер Кино вернул HTTP "+mediaStatus+". Попробуйте позже или добавьте свою ссылку.":"Сайт не открыл это видео. Возможно, нет доступа к фильму или его формат не поддерживается.");return;
            }
            position=data.optLong("position");duration=data.optLong("duration");buffered=data.optLong("loaded");
            playing=!data.optBoolean("paused");speed=(float)data.optDouble("speed",1);height=data.optInt("height");
            waiting=data.optBoolean("seeking")||data.optInt("ready")<3;
            activity.playbackScreen(playing&&!data.optBoolean("ended"),waiting);
            sound=data.optJSONArray("sound");subs=data.optJSONArray("subs");
            if(!ready&&data.optInt("ready")>=2&&height>0){
                ready=true;activity.root.removeCallbacks(expiry);
                if(initial>0&&initial<duration)seek(initial);
                result.accept(null);
            }
            if(ready&&data.optBoolean("ended")){
                activity.finished=true;activity.record(true);activity.finish();return;
            }
        }catch(Exception ignored){}
        queue(!ready?350:activity.controls!=null&&activity.controls.visible()?500:1300);
    }
    void command(String operation){
        if(page!=null)page.evaluateJavascript("(function(){var v="+ELEMENT+";if(v){"+operation+"}})()",null);
    }
    void seek(long value){seekGeneration++;position=value;waiting=true;command("v.currentTime="+value+"/1000;");queue(260);}
    void running(boolean yes){playing=yes;command(yes?"v.play();":"v.pause();");queue(180);}
    void rate(float rate){speed=rate;command("v.playbackRate="+rate+";");}
    void track(boolean text,int index){
        String list=text?"v.textTracks":"v.audioTracks";
        command("var t="+list+";if(t)for(var i=0;i<t.length;i++){"+
          (text?"t[i].mode=i==="+index+"?'showing':'disabled';":"t[i].enabled=i==="+index+";")+"}");
        queue(190);
    }
    void fail(String why){if(!activity.gone())result.accept(why);}
    void dispose(){
        activity.root.removeCallbacks(poll);activity.root.removeCallbacks(expiry);
        currentMedia=null;mediaHost=null;
        if(page!=null){
            WebView child=page;page=null;
            activity.root.removeView(child);
            child.onPause();child.stopLoading();child.setWebViewClient(null);child.destroy();
        }
    }
}
