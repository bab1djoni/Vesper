package tv.luch.cinema;

import java.io.IOException;
import java.net.*;
import java.util.concurrent.TimeUnit;

/** Only public TMDB poster identifiers may be sent to the image cache. */
final class PosterSource {
    private static final long RETRY_NANOS=TimeUnit.MINUTES.toNanos(10);
    private volatile long failedAt;
    interface Fetch<T> {T get(String url)throws IOException;}

    static String backup(String uri){
        return ReleaseIndex.poster(uri).isEmpty()?"":"https://wsrv.nl/?url="+uri+"&output=jpg";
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
        String other=backup(uri);
        if(other.isEmpty())return fetch.get(uri);
        long failed=failedAt;
        if(failed==0||now-failed>=RETRY_NANOS){
            try{
                T result=fetch.get(uri);
                if(result!=null){failedAt=0;return result;}
            }catch(UnknownHostException|ConnectException|SocketTimeoutException e){
                failedAt=now;
            }catch(IOException ignored){}
        }
        return fetch.get(other);
    }
}
