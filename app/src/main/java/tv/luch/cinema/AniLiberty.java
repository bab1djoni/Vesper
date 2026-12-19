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
    static boolean allowed(JSONObject row){
        JSONObject age=row.optJSONObject("age_rating");
        return row.has("is_blocked_by_geo")&&row.has("is_blocked_by_copyrights")&&
            !row.optBoolean("is_blocked_by_geo",true)&&!row.optBoolean("is_blocked_by_copyrights",true)&&
            (age==null||!age.optBoolean("is_adult",false));
    }
    static Film latest(JSONObject row)throws JSONException{
        int id=row.optInt("id",0),year=row.optInt("year",0);
        String kind=text(row.optJSONObject("type"),"value");
        if(!allowed(row)||!kind.matches("TV|ONA|OVA")||year<1900||id<=0)return null;
        String title=text(row.optJSONObject("name"),"main"),original=text(row.optJSONObject("name"),"english");
        JSONObject latest=row.optJSONObject("latest_episode");
        if(title.isEmpty()||title.length()>180||latest==null||latest.optInt("release_id",0)!=id)return null;
        int episode=latest.optInt("ordinal",0);
        if(episode<2||episode>9999||quality(latest).isEmpty())return null;
        String poster=text(row.optJSONObject("poster"),"preview");
        if(!poster.matches("/storage/releases/posters/"+id+"/[0-9a-zA-Z_-]{1,95}\\.(jpg|webp|png)"))poster="";
        String desc=text(row,"description");
        return new Film(new JSONObject().put("id","anime-lib-"+id).put("liberty",id)
            .put("shiki",row.optJSONObject("shikimori")==null?0:row.optJSONObject("shikimori").optInt("id"))
            .put("name",title).put("original",original).put("year",year).put("type","series")
            .put("poster",poster.isEmpty()?"":LIB+poster).put("genres",new JSONArray().put("Аниме"))
            .put("season",season(title+" "+original)).put("episodes",episode)
            .put("desc",desc.substring(0,Math.min(3000,desc.length()))));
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
    private static List<Source> quality(JSONObject ep){
        List<Source> result=new ArrayList<>();
        for(int h:new int[]{1080,720,480}){
            String url=text(ep,"hls_"+h);
            if(video(url))result.add(new Source(url,h+"p",h,-1));
        }
        return result;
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
