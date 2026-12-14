package tv.luch.cinema;

import org.json.*;
import java.util.*;
import java.io.*;
import java.net.*;
import java.nio.charset.StandardCharsets;
import static tv.luch.cinema.AnimeCatalog.*;

/** Resolve a public, available AniLiberty episode on demand. No playback URLs on disk. */
final class AniLiberty {
    private static final String API=LIB+"/api/v1/";
    private volatile Cached last;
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
        if(episode<1||episode>9999||quality(latest).isEmpty())return null;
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
    static boolean same(Film f,JSONObject row){
        String kind=text(row.optJSONObject("type"),"value");
        if(row.optInt("id",0)<=0||!allowed(row)||row.optInt("year",0)!=f.year||
                !(f.series?kind.matches("TV|ONA|OVA"):kind.equals("MOVIE")))return false;
        int own=value(f,"liberty");
        if(own>0)return row.optInt("id")==own;
        JSONObject shiki=row.optJSONObject("shikimori");
        int expected=value(f,"shiki");
        if(expected<=0)return false;
        if(shiki!=null&&shiki.optInt("id",0)>0)return shiki.optInt("id")==expected;
        JSONObject mal=row.optJSONObject("mal");
        return mal!=null&&mal.optInt("id",0)==expected&&NumReleases.normalized(f.name)
            .equals(NumReleases.normalized(text(row.optJSONObject("name"),"main")));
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
    static List<Source> episode(StreamTarget target,JSONObject data){
        if(!same(target.film,data))return Collections.emptyList();
        JSONArray episodes=data.optJSONArray("episodes");
        if(episodes==null)return Collections.emptyList();
        List<Source> found=null;
        for(int i=0;i<episodes.length();i++){
            JSONObject row=episodes.optJSONObject(i);
            if(row==null||row.optInt("release_id")!=data.optInt("id")||
                row.optDouble("ordinal",-1)!=Math.max(1,target.episode))continue;
            if(found!=null)return Collections.emptyList();
            found=quality(row);
        }
        return found==null?Collections.emptyList():found;
    }
    private static String get(String path)throws IOException{
        return new String(Luch.get(API+path,4*1024*1024),StandardCharsets.UTF_8);
    }
    synchronized List<Source> resolve(StreamTarget target)throws Exception{
        if(target==null||!owns(target.film))return Collections.emptyList();
        Cached cache=last;
        if(cache!=null&&cache.key.equals(target.key)&&System.nanoTime()-cache.time<120_000_000_000L)return cache.options;
        Film film=target.film;
        int release=value(film,"liberty");
        if(release<=0){
            JSONArray rows=new JSONArray(get("app/search/releases?query="+URLEncoder.encode(film.name,"UTF-8").replace("+","%20")));
            for(int i=0;i<rows.length();i++){
                JSONObject row=rows.optJSONObject(i);
                if(row!=null&&same(film,row)){
                    if(release!=0&&release!=row.optInt("id"))return Collections.emptyList();
                    release=row.optInt("id");
                }
            }
        }
        if(release<=0)return Collections.emptyList();
        JSONObject data=new JSONObject(get("anime/releases/"+release));
        if(data.optInt("id")!=release)return Collections.emptyList();
        List<Source> options=episode(target,data);
        if(!options.isEmpty())last=new Cached(target.key,options);
        return options;
    }
}
