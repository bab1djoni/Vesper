package tv.luch.cinema;

import java.io.IOException;
import java.io.InterruptedIOException;
import java.util.Collections;
import java.util.List;
import java.util.concurrent.ExecutionException;
import java.util.concurrent.FutureTask;
import java.util.concurrent.TimeUnit;
import org.json.JSONException;

/** One in-memory episode per studio. A reset detaches the old lookup immediately. */
final class EpisodeCache {
    interface Loader { List<Source> load() throws IOException,JSONException; }

    private static final class Entry {
        final String key;
        final FutureTask<List<Source>> task;
        volatile long saved;
        volatile boolean reusable;

        Entry(String key,Loader loader){
            this.key=key;
            task=new FutureTask<>(()->{
                List<Source> rows=Collections.unmodifiableList(loader.load());
                saved=System.nanoTime();
                reusable=!rows.isEmpty();
                return rows;
            });
        }
        boolean matches(String key,long ttl){
            return this.key.equals(key)&&(!task.isDone()||
                reusable&&System.nanoTime()-saved<TimeUnit.SECONDS.toNanos(ttl));
        }
    }

    private Entry current;
    synchronized void clear(){current=null;}

    List<Source> resolve(String key,long ttl,Loader loader)throws IOException,JSONException{
        Entry entry;
        boolean owner;
        synchronized(this){
            owner=current==null||!current.matches(key,ttl);
            if(owner)current=new Entry(key,loader);
            entry=current;
        }
        if(owner)entry.task.run();
        try{return entry.task.get();}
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
