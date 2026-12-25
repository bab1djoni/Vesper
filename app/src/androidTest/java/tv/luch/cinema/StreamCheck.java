package tv.luch.cinema;

import android.app.*;
import android.os.*;
import androidx.media3.datasource.*;
import java.io.*;
import java.util.*;

/** Offline instrumented regression. No DHT, trackers, LAN discovery or remote peers. */
public class StreamCheck extends Instrumentation {
    private boolean checkJacRed;
    private String certificate;
    @Override public void onCreate(Bundle b){
        super.onCreate(b);
        checkJacRed=b!=null&&"true".equals(b.getString("catalog"));
        certificate=b==null?null:b.getString("fixtureCertificate");
        start();
    }
    // Synthetic local page, network explicitly disabled. No remote page or script is loaded.
    void checkVideoElement() throws Exception{
        java.util.concurrent.CountDownLatch latch=new java.util.concurrent.CountDownLatch(1);
        String[] result={null,null,null};
        android.webkit.WebView[] instance={null};
        runOnMainSync(()->{
            android.webkit.WebView w=new android.webkit.WebView(getTargetContext());instance[0]=w;
            w.getSettings().setBlockNetworkLoads(true);w.getSettings().setJavaScriptEnabled(true);
            w.getSettings().setAllowFileAccess(false);w.getSettings().setAllowContentAccess(false);
            w.setWebViewClient(new android.webkit.WebViewClient(){
                @Override public void onPageFinished(android.webkit.WebView view,String u){
                    view.evaluateJavascript(CinemaWebMedia.script(0),v->{
                        result[0]=v;
                        view.evaluateJavascript(CinemaWebMedia.script(2),s->{
                            result[1]=s;
                            view.evaluateJavascript(CinemaWebMedia.script(2),t->{result[2]=t;latch.countDown();});
                        });
                    });
                }
            });
            w.loadDataWithBaseURL("https://example.invalid/", "<!doctype html><body><div class='entity-player'>"+
                "<video preload='none' src='https://example.invalid/first.mp4'></video></div>"+
                "<button class='entity-episode-link' data-episode='2' onclick=\"document.querySelector('video').src='https://example.invalid/second.mp4'\">2</button>",
                "text/html","UTF-8",null);
        });
        boolean ok=latch.await(10,java.util.concurrent.TimeUnit.SECONDS);
        runOnMainSync(()->instance[0].destroy());
        if(!ok||result[0]==null||!result[0].contains("first.mp4")||!"\"\"".equals(result[1])||
            result[2]==null||!result[2].contains("second.mp4"))throw new AssertionError("HTML handoff: "+Arrays.toString(result));
    }
    void checkLocalPlayback() throws Exception{
        byte[] mp4=Luch.read(getContext().getAssets().open("fixture.mp4"),5*1024*1024);
        Handler main=new Handler(Looper.getMainLooper());
        java.util.concurrent.CountDownLatch latch=new java.util.concurrent.CountDownLatch(1);
        String[] result={null,null};android.webkit.WebView[] instance={null};
        runOnMainSync(()->{
            android.webkit.WebView w=new android.webkit.WebView(getTargetContext());instance[0]=w;
            w.getSettings().setJavaScriptEnabled(true);w.getSettings().setBlockNetworkLoads(true);
            w.getSettings().setMediaPlaybackRequiresUserGesture(false);
            w.getSettings().setAllowFileAccess(false);w.getSettings().setAllowContentAccess(false);
            w.setWebViewClient(new android.webkit.WebViewClient(){
                public android.webkit.WebResourceResponse shouldInterceptRequest(android.webkit.WebView v,android.webkit.WebResourceRequest r){
                    if(!"https://fixture.invalid/test.mp4".equals(r.getUrl().toString()))
                        return new android.webkit.WebResourceResponse("text/plain","utf-8",new ByteArrayInputStream(new byte[0]));
                    Map<String,String> headers=new HashMap<>();
                    headers.put("Content-Length",""+mp4.length);
                    return new android.webkit.WebResourceResponse("video/mp4",null,200,"OK",headers,new ByteArrayInputStream(mp4));
                }
                public void onPageFinished(android.webkit.WebView view,String u){
                    view.evaluateJavascript(CinemaWebMedia.MOUNT,null);
                    waitForPlayback(view);
                }
                private void waitForPlayback(android.webkit.WebView view){
                    if(instance[0]!=view)return;
                    view.evaluateJavascript(CinemaWebMedia.STATE,v->{
                        if(instance[0]!=view)return;
                        result[0]=v;
                        try{
                            org.json.JSONObject state=new org.json.JSONObject(v);
                            if(state.optInt("error")==0&&(state.optLong("position")<=0||state.optInt("height")<=0)){
                                main.postDelayed(()->waitForPlayback(view),150);
                                return;
                            }
                        }catch(org.json.JSONException e){latch.countDown();return;}
                        view.evaluateJavascript("(function(){var v="+CinemaWebMedia.ELEMENT+";v.pause();v.playbackRate=1.25;})()",s->
                           view.evaluateJavascript(CinemaWebMedia.STATE,t->{result[1]=t;latch.countDown();}));
                    });
                }
            });
            w.loadDataWithBaseURL("https://fixture.invalid/", "<!doctype html><body><div class='entity-player'>"+
                "<video preload='none' src='https://fixture.invalid/test.mp4'></video></div>","text/html","UTF-8",null);
        });
        boolean ok=latch.await(9,java.util.concurrent.TimeUnit.SECONDS);
        runOnMainSync(()->{main.removeCallbacksAndMessages(null);instance[0].destroy();instance[0]=null;});
        if(!ok||result[0]==null||result[1]==null)throw new AssertionError("HTML playback did not start: "+result[0]);
        org.json.JSONObject before=new org.json.JSONObject(result[0]),after=new org.json.JSONObject(result[1]);
        if(before.optInt("height")<=0||before.optLong("position")<=0||!after.optBoolean("paused")||after.optDouble("speed")!=1.25)
            throw new AssertionError("HTML media state "+Arrays.toString(result));
    }
    private String checkRewind() throws Exception{
        Luch app=(Luch)getTargetContext().getApplicationContext();
        byte[] bytes=new byte[5*1024*1024];
        new Random(7).nextBytes(bytes);
        java.util.concurrent.atomic.AtomicInteger reads=new java.util.concurrent.atomic.AtomicInteger();
        DataSource.Factory network=()->{
            reads.incrementAndGet();
            return new ByteArrayDataSource(bytes);
        };
        String session=UUID.randomUUID().toString();
        DataSpec spec=new DataSpec(android.net.Uri.parse("https://fixture.invalid/movie.mp4"));
        DataSource first=app.rewind.wrap(network,session).createDataSource();
        try{
            first.open(spec);
            for(int i=0;i<64;i++)DataSourceUtil.readExactly(first,65536);
        }finally{first.close();}
        int before=reads.get();
        DataSource.Factory offline=()->new ByteArrayDataSource(new byte[]{0});
        DataSource second=app.rewind.wrap(offline,session).createDataSource();
        try{
            second.open(spec.subrange(1048576,65536));
            if(!Arrays.equals(DataSourceUtil.readExactly(second,65536),Arrays.copyOfRange(bytes,1048576,1114112)))
                throw new AssertionError("Wrong video bytes");
        }finally{second.close();}
        DataSource next=app.rewind.wrap(network,UUID.randomUUID().toString()).createDataSource();
        try{next.open(spec.subrange(1048576,65536));}finally{next.close();}
        if(reads.get()<=before)throw new AssertionError("Cache crossed sessions");
        return "PASS: 4 MiB read, replay at 1 MiB with upstream disabled, new session isolated";
    }

    @Override public void onStart(){
        Bundle result=new Bundle();
        if(checkJacRed){
            try{
                RemoteStreams engine=new RemoteStreams(RemoteStreams.Config.local(getTargetContext(),"https://jac.red"));
                engine.health();
                result.putString("nativeEngine","PASS");
                List<RemoteStreams.Result> movies=engine.search(new RemoteStreams.Query("Синтел","Sintel",2010,0,0,true));
                if(movies.isEmpty())throw new AssertionError("No matching Russian audio");
                java.util.Set<String> providers=new java.util.TreeSet<>();
                for(RemoteStreams.Result item:movies){
                    if(!item.audio.startsWith("Русск"))throw new AssertionError("Unexpected language");
                    providers.add(item.provider);
                }
                result.putString("catalog","PASS "+engine.sourceSummary()+movies.size()+" matches "+providers);
                engine.cancel();
            }catch(Throwable e){result.putString("failure",android.util.Log.getStackTraceString(e));}
            finish(result.containsKey("failure")?Activity.RESULT_CANCELED:Activity.RESULT_OK,result);
            return;
        }
        if(certificate!=null){
            try{result.putString("gateway",new SeekCheck(this).overHttps(certificate));}
            catch(Throwable e){result.putString("failure",android.util.Log.getStackTraceString(e));}
            finish(result.containsKey("failure")?Activity.RESULT_CANCELED:Activity.RESULT_OK,result);
            return;
        }
        try{result.putString("home",new HomeCheck(this).run());}
        catch(Throwable ex){result.putString("failure",android.util.Log.getStackTraceString(ex));}
        try{result.putString("rewind",checkRewind());}
        catch(Throwable ex){result.putString("failure",android.util.Log.getStackTraceString(ex));}
        try{result.putString("session",new MediaSessionCheck().run());}
        catch(Throwable ex){result.putString("sessionFailure",android.util.Log.getStackTraceString(ex));}
        try{result.putString("controls",new PlayerUiCheck(this).run(null));}
        catch(Throwable e){result.putString("failure",android.util.Log.getStackTraceString(e));}
        try{checkVideoElement();result.putString("video","PASS: local WebView with network disabled, film and episode 2");}
        catch(Throwable e){result.putString("failure",android.util.Log.getStackTraceString(e));}
        try{
            if(Arrays.asList(getContext().getAssets().list("")).contains("fixture.mp4")){
                checkLocalPlayback();result.putString("player","PASS: local MP4, decoded frames, elapsed time, pause, speed 1.25");
                result.putString("seeks",new SeekCheck(this).run());
            }else result.putString("player","SKIP: optional Android Emulator fixture is absent");
        }catch(Throwable e){result.putString("failure",android.util.Log.getStackTraceString(e));}
        finish(result.containsKey("failure")||result.containsKey("sessionFailure")?Activity.RESULT_CANCELED:Activity.RESULT_OK,result);
    }
}
