package tv.luch.cinema;

import java.io.IOException;
import java.io.InterruptedIOException;
import java.util.Collections;
import java.util.List;
import java.util.concurrent.ExecutionException;
import java.util.concurrent.FutureTask;
import org.json.JSONException;
import org.json.JSONObject;

/** One Java task per Rust ticket. No player objects cross JNI. */
final class EpisodeCache {
    interface Loader { List<Source> load() throws IOException,JSONException; }
    private final long scope=PlaybackCore.call("request.open").optLong("scope");
    private final String provider;
    private FutureTask<List<Source>> current;

    EpisodeCache(String provider){this.provider=provider;}

    synchronized void clear(){
        PlaybackCore.call("request.clear","scope",scope);
        current=null;
    }

    List<Source> resolve(String key,Loader loader)throws IOException,JSONException{
        FutureTask<List<Source>> task;
        boolean owner;
        synchronized(this){
            JSONObject decision=PlaybackCore.call("request.begin","kind","episode","scope",scope,"key",key);
            owner="start".equals(decision.getString("status"));
            if(owner){
                long ticket=decision.getLong("ticket");
                current=new FutureTask<>(()->{
                    boolean keep=false;
                    try{
                        List<Source> rows=Collections.unmodifiableList(loader.load());
                        keep=!rows.isEmpty();
                        return rows;
                    }finally{
                        synchronized(EpisodeCache.this){
                            PlaybackCore.call("request.finish","kind","episode","scope",scope,
                                "key",key,"ticket",ticket,"provider",provider,"keep",keep);
                        }
                    }
                });
            }
            task=current;
        }
        if(owner)task.run();
        try{return task.get();}
        catch(InterruptedException stopped){
            Thread.currentThread().interrupt();
            throw new InterruptedIOException();
        }catch(ExecutionException failed){
            Throwable cause=failed.getCause();
            if(cause instanceof IOException e)throw e;
            if(cause instanceof JSONException e)throw e;
            if(cause instanceof RuntimeException e)throw e;
            if(cause instanceof Error e)throw e;
            throw new IOException(cause);
        }
    }
}
