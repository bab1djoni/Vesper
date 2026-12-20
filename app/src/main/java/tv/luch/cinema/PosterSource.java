package tv.luch.cinema;

import java.io.IOException;
import java.net.*;
import java.util.concurrent.TimeUnit;

/** Only public TMDB poster identifiers may be sent to the image cache. */
final class PosterSource {
    private final long scope=PlaybackCore.call("request.open").optLong("scope");
    interface Fetch<T> {T get(String url)throws IOException;}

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
        org.json.JSONObject resolved=PlaybackCore.call("poster.resolve","url",uri);
        if(resolved.isNull("url"))return null;
        String target=resolved.optString("url");
        String other=backup(target);
        if(other.isEmpty())return fetch.get(target);
        long millis=TimeUnit.NANOSECONDS.toMillis(now);
        if(!PlaybackCore.call("request.get","scope",scope,"key","tmdb","now",millis).has("ticket")){
            try{
                T result=fetch.get(uri);
                if(result!=null){
                    PlaybackCore.call("request.clear","scope",scope);
                    return result;
                }
            }catch(UnknownHostException|ConnectException|SocketTimeoutException e){
                PlaybackCore.call("request.put","scope",scope,"key","tmdb","kind","poster.cooldown","now",millis);
            }catch(IOException ignored){}
        }
        return fetch.get(other);
    }
}
