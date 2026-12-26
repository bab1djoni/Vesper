package tv.luch.cinema;

import java.io.*;
import java.net.*;
import java.util.concurrent.TimeUnit;
import org.json.JSONArray;

/** Rust selects trusted image origins. Only public TMDB posters use the external image cache. */
final class PosterSource {
    private final long scope=PlaybackCore.call("request.open").optLong("scope");
    interface Fetch<T> {T get(String url,long deadline)throws IOException;}

    static String backup(String uri){
        return uri==null?"":PlaybackCore.call("poster.public","url",uri).optString("backup");
    }

    static boolean external(InetAddress[] addresses){
        if(addresses.length==0)return false;
        for(InetAddress ip:addresses){
            if(ip.isLoopbackAddress()||ip.isAnyLocalAddress()||ip.isSiteLocalAddress()||
                    ip.isLinkLocalAddress()||ip.isMulticastAddress())return false;
        }
        return true;
    }

    // Work on an existing picture thread. An unreachable CDN shouldn't hold
    // every new row of posters in the connection queue.
    <T> T fetch(String uri,long now,Fetch<T> fetch)throws IOException{
        JSONArray urls=PlaybackCore.call("poster.sources","url",uri).optJSONArray("urls");
        if(urls==null||urls.length()==0)return null;
        if(urls.length()>1)return mirrors(urls,fetch);
        String target=urls.optString(0);
        String other=backup(target);
        if(other.isEmpty())return fetch.get(target,0);
        long millis=TimeUnit.NANOSECONDS.toMillis(now);
        if(!PlaybackCore.call("request.get","scope",scope,"key","tmdb","now",millis).has("ticket")){
            try{
                T result=fetch.get(target,0);
                if(result!=null){
                    PlaybackCore.call("request.clear","scope",scope);
                    return result;
                }
            }catch(UnknownHostException|ConnectException|SocketTimeoutException e){
                PlaybackCore.call("request.put","scope",scope,"key","tmdb","kind","poster.cooldown","now",millis);
            }catch(IOException ignored){}
        }
        return fetch.get(other,0);
    }

    private static <T> T mirrors(JSONArray urls,Fetch<T> fetch)throws IOException{
        for(int i=0;i<urls.length();i++){
            if(Thread.currentThread().isInterrupted())throw new InterruptedIOException();
            String url=urls.optString(i);
            long start=System.nanoTime();
            T image=null;
            try{
                image=fetch.get(url,start+TimeUnit.MILLISECONDS.toNanos(2200));
            }catch(IOException ignored){}
            if(Thread.currentThread().isInterrupted())throw new InterruptedIOException();
            long elapsed=TimeUnit.NANOSECONDS.toMillis(System.nanoTime()-start);
            PlaybackCore.call("poster.report","url",url,"elapsedMs",elapsed,"ok",image!=null);
            if(image!=null)return image;
        }
        return null;
    }

    static int remaining(long deadline)throws IOException{
        if(Thread.currentThread().isInterrupted())throw new InterruptedIOException();
        long ms=TimeUnit.NANOSECONDS.toMillis(deadline-System.nanoTime());
        if(ms<=0)throw new SocketTimeoutException();
        return (int)ms;
    }

    // Socket read timeouts restart on each chunk. Both readFully and the
    // chunked download must also honor the original attempt deadline.
    static InputStream timed(InputStream body,long deadline){
        return new FilterInputStream(body){
            @Override public int read(byte[] b,int off,int len)throws IOException{
                remaining(deadline);
                int n=super.read(b,off,len);
                remaining(deadline);
                return n;
            }
        };
    }
}
