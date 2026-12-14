package tv.luch.cinema;

import android.app.Instrumentation;
import android.webkit.*;
import java.io.*;
import java.util.concurrent.*;
import java.nio.charset.StandardCharsets;
import org.json.JSONObject;

/** Offline WebView test. All markup and messages are synthetic, including the parent handshake. */
final class PlayerUiCheck {
    private final Instrumentation test;
    private WebView web;
    PlayerUiCheck(Instrumentation test){this.test=test;}
    private String asset(String file)throws Exception{
        return new String(Luch.read(test.getTargetContext().getAssets().open(file),65536),StandardCharsets.UTF_8);
    }
    private String js(String expression)throws Exception{
        ArrayBlockingQueue<String> data=new ArrayBlockingQueue<>(1);
        test.runOnMainSync(()->web.evaluateJavascript(expression,value->data.offer(String.valueOf(value))));
        return data.poll(3,TimeUnit.SECONDS);
    }
    private void check(String expression)throws Exception{
        if(!"true".equals(js(expression)))throw new AssertionError(expression);
    }
    private void await(String expression)throws Exception{
        for(int i=0;i<80;i++){
            if("true".equals(js(expression)))return;
            Thread.sleep(100);
        }
        throw new AssertionError(expression+" "+js("[v.currentTime,v.readyState,v.paused,v.seeking,count,v.error&&v.error.code,last]"));
    }
    private String playMovie()throws Exception{
        js("""
            var v=document.querySelector('video'),count=0;
            v.onseeking=()=>count++;
            fetch('/movie.mp4').then(r=>r.blob()).then(blob=>{
                v.src=URL.createObjectURL(blob);v.currentTime=80;v.play();
            });
            """);
        await("v.currentTime>80 && !v.seeking && v.readyState>=3");
        StringBuilder results=new StringBuilder("WebView");
        for(String keys:new String[]{">>>>>","<<<<<",">>><<","<"}){
            int delta=0;
            js("count=0;var before=v.currentTime");
            for(char ch:keys.toCharArray()){
                delta+=ch=='>'?10:-10;
                js(ch=='>'?"command('forward')":"command('backward')");
                Thread.sleep(120);
            }
            await("count>0 && !v.seeking && !v.paused && v.readyState>=3 && Math.abs(v.currentTime-before-("+delta+"))<3");
            js("var at=v.currentTime");
            Thread.sleep(600);
            String sample=js("[before,at,v.currentTime,count]");
            results.append(" ").append(keys).append(sample);
            if(!"true".equals(js("count===1 && v.currentTime>at+0.2")))throw new AssertionError(results);
        }
        return results.toString();
    }
    String run(File movie)throws Exception{
        CountDownLatch loaded=new CountDownLatch(1);
        String[] capabilities={""};
        test.runOnMainSync(()->{
            web=new WebView(test.getTargetContext());
            web.getSettings().setBlockNetworkLoads(true);
            web.getSettings().setJavaScriptEnabled(true);
            web.getSettings().setMediaPlaybackRequiresUserGesture(false);
            web.getSettings().setAllowFileAccess(false);
            web.getSettings().setAllowContentAccess(false);
            capabilities[0]="documentStart="+androidx.webkit.WebViewFeature.isFeatureSupported(
                androidx.webkit.WebViewFeature.DOCUMENT_START_SCRIPT);
            web.setWebViewClient(new WebViewClient(){
                @Override public WebResourceResponse shouldInterceptRequest(WebView w,WebResourceRequest r){
                    if(movie!=null&&"https://example.invalid/movie.mp4".equals(r.getUrl().toString())){
                        try{return new WebResourceResponse("video/mp4",null,new FileInputStream(movie));}
                        catch(IOException ignored){}
                    }
                    return new WebResourceResponse("text/plain","utf-8",new ByteArrayInputStream(new byte[0]));
                }
                @Override public void onPageFinished(WebView w,String url){loaded.countDown();}
            });
            web.loadDataWithBaseURL("https://example.invalid/","""
                <!doctype html><body><div class="player-wrapper"><div class="video-js vjs-default-skin">
                <video></video><span class="vjs-duration">1:05:12</span>
                <div class="vjs-control-bar">
                  <button class="vjs-play-control" onclick="window.clicked='play'"></button>
                  <button class="vjs-forward-button" onclick="window.clicked='seek';if(window.v)v.currentTime+=10"></button>
                  <button class="vjs-rewind-button" onclick="if(window.v)v.currentTime-=10"></button>
                  <button class="vjs-quality-button" onclick="createMenu()"></button>
                </div></div></div>
                <script>
                window.vesperControls={postMessage:s=>window.last=s};
                function createMenu(){
                    const menu=document.createElement('div');
                    menu.className='vjs-settings-popup vjs-settings-popup-visible';
                    menu.innerHTML='<button class="vjs-settings-closeBtn"></button>';
                    menu.firstChild.onclick=()=>menu.remove();
                    const replace=()=>{menu.lastChild.innerHTML='<button class="vjs-audio-option" disabled>Off</button>'+
                        '<button class="vjs-audio-option">A</button><button class="vjs-audio-option">B</button>'};
                    window.loadChoices=()=>{
                        menu.insertAdjacentHTML('beforeend','<button class="vjs-quality-option">720</button>'+
                            '<button class="vjs-quality-option vjs-quality-option-active">480</button><div class="vjs-audio-block"></div>');
                        replace();
                        menu.children[1].onclick=replace;
                    };
                    if(!window.deferChoices)loadChoices();
                    menu.onclick=e=>window.clicked=e.target.textContent;
                    document.querySelector('.video-js').appendChild(menu);
                }
                function start(origin){dispatchEvent(new MessageEvent('message',{source:window,origin,data:'vesper:controls'}))}
                function command(data){vesperControls.onmessage({data})}
                function focused(){return document.querySelector('[data-v-focus]').textContent}
                </script>
                ""","text/html","UTF-8",null);
        });
        try{
            if(!loaded.await(6,TimeUnit.SECONDS))throw new AssertionError("Fixture timeout");
            String script=asset("vesper-player.js").replace("window === top || window.parent !== top || ","");
            String css=asset("vesper-video.css")+"\n"+asset("vesper-player.css");
            js(script+"("+JSONObject.quote(css)+");");
            check("start('https://wrong.invalid'); !window.last");
            check("start('https://w1."+CatalogContract.WEB+".im'); JSON.parse(last).duration===3912000");
            if(movie!=null)return playMovie();
            check("command('toggle'); clicked==='play'");
            check("command('forward'); clicked==='seek'");
            check("command('quality'); focused()==='480' && JSON.parse(last).menu");
            js("const button=document.querySelector('[data-v-focus]'); button.replaceWith(button.cloneNode(true))");
            check("command('left'); focused()==='720'");
            check("command('ok'); focused()==='A'");
            check("command('down'); focused()==='B'");
            check("command('ok'); !JSON.parse(last).menu && !document.querySelector('[data-v-menu]')");
            check("command('quality'); command('back'); !document.querySelector('.vjs-settings-popup')");
            check("window.deferChoices=true; command('quality'); JSON.parse(last).menu && !document.querySelector('[data-v-focus]')");
            check("command('back'); !JSON.parse(last).menu && !document.querySelector('.vjs-settings-popup')");
            js("command('quality'); loadChoices()");
            check("focused()==='480' && JSON.parse(last).menu");
            check("command('down'); focused()==='A'");
            check("command('back'); !JSON.parse(last).menu");
            check("command('crop'); JSON.parse(last).cover");
            check("command('pointer'); !document.documentElement.hasAttribute('data-vesper')");
            check("command('panel'); document.documentElement.hasAttribute('data-vesper') && JSON.parse(last).cover");
            return "PASS: local HTML controls, two resolutions, delayed choices, track replacement, disabled rows, close and restore. "+capabilities[0];
        }finally{test.runOnMainSync(()->web.destroy());}
    }
}
