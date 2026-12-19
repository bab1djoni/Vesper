package tv.luch.cinema;

import org.json.*;
import java.util.*;
import java.io.IOException;
import java.io.InterruptedIOException;
import java.net.URI;
import static tv.luch.cinema.AnimeCatalog.*;

/** Resolve a public, available AniLiberty episode on demand. No playback URLs on disk. */
final class AniLiberty {
    private final EmbeddedStreams.Launcher launcher;
    private volatile Cached last;
    AniLiberty(EmbeddedStreams.Launcher launcher){this.launcher=launcher;}
    private static final class Cached {
        final String key;
        final List<Source> options;
        final long time=System.nanoTime();
        Cached(String key,List<Source> options){this.key=key;this.options=options;}
    }
    void clear(){last=null;}
    static Film latest(JSONObject row)throws JSONException{
        List<Film> items=parse(new JSONArray().put(row).toString(),true,0);
        return items.isEmpty()?null:items.get(0);
    }
    static boolean video(String url){
        if(url.length()>4096)return false;
        try{
            URI u=new URI(url);
            String host=u.getHost();
            return "https".equals(u.getScheme())&&host!=null&&u.getRawUserInfo()==null&&u.getPort()==-1&&
                host.matches("(?:[a-zA-Z0-9-]+\\.)*(?:libria\\.fun|aniliberty\\.top|anilibria\\.top)")&&
                u.getRawFragment()==null&&u.getPath().endsWith(".m3u8")&&!u.getPath().contains("..");
        }catch(Exception e){return false;}
    }
    private static List<Source> streams(JSONObject reply)throws IOException{
        JSONArray rows=reply.optJSONArray("streams");
        if(rows==null||rows.length()>3)throw new IOException("Неверный ответ AniLiberty");
        List<Source> options=new ArrayList<>();
        int previous=Integer.MAX_VALUE;
        for(int i=0;i<rows.length();i++){
            JSONObject row=rows.optJSONObject(i);
            if(row==null||!(row.opt("height") instanceof Integer h)||h>=previous||
                    (h!=1080&&h!=720&&h!=480)||!(row.opt("url") instanceof String url)||!video(url))
                throw new IOException("Неверный ответ AniLiberty");
            options.add(new Source(url,h+"p",h,-1));
            previous=h;
        }
        return options;
    }
    synchronized List<Source> resolve(StreamTarget target)throws IOException,JSONException{
        if(target==null||!owns(target.film))return Collections.emptyList();
        if(Thread.currentThread().isInterrupted())throw new InterruptedIOException();
        RemoteStreams.Query q=target.query();
        JSONObject query=new JSONObject().put("title",q.title).put("anime",q.anime).put("year",q.year)
            .put("season",q.season).put("episode",q.episode).put("shiki",q.shiki).put("liberty",q.liberty);
        // A catalog refresh can correct the provider ID for the same card.
        String key=query.toString();
        Cached cache=last;
        if(cache!=null&&cache.key.equals(key)&&System.nanoTime()-cache.time<120_000_000_000L)return cache.options;
        JSONObject request=new JSONObject().put("op","aniliberty").put("query",query);
        EmbeddedStreams.Channel channel=new EmbeddedStreams.Channel(launcher);
        try{
            List<Source> options=streams(channel.start(request,14000));
            if(!options.isEmpty())last=new Cached(key,options);
            return options;
        }finally{channel.stop();}
    }
}
