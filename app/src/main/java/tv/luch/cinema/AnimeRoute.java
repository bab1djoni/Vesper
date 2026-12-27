package tv.luch.cinema;

import java.util.*;

/** Persisted route values for manual online voiceover selection. */
enum AnimeRoute {
    ANIMEGO("animego","Аниме","Плеер сайта"),
    ANILIBERTY("anime","AniLiberty","AniLiberty"),
    SAMEBAND("sameband","SameBand","Студийная Банда"),
    ANIMEVOST("animevost","AnimeVost","AnimeVost"),
    TSM("tsm","Студия МИР","Студия МИР · TSM"),
    ANIMEDIA("animedia","AniMedia","AniMedia"),
    ANIDUB("anidub","AniDUB","AniDUB");
    final String route,title,menu;
    AnimeRoute(String route,String title,String menu){this.route=route;this.title=title;this.menu=menu;}
    static AnimeRoute of(String value){
        if(value==null)return null;
        for(AnimeRoute item:values())if(item.route.equals(value))return item;
        return null;
    }
    org.json.JSONObject policy(boolean series,int season,int declared,int status){
        return PlaybackCore.call("provider.policy","provider",name().toLowerCase(Locale.ROOT),
            "series",series,"season",season,"declared",declared,"status",status,"tv",true);
    }
    boolean available(Film film){
        return AnimeCatalog.owns(film)&&policy(film.series,0,0,0).optBoolean("allowed");
    }
    boolean progressive(){return this==ANIMEVOST;}
    // The rewind helper accepts media playlists only. AnimeGO needs the master's audio groups.
    boolean masterPlaylist(){return this==ANIMEGO;}
    static Source exact(List<Source> rows,String voice,int height){
        for(Source row:rows)if(row.height==height&&row.voice.equals(voice))return row;
        return null;
    }
    boolean fallbackOn(int httpCode){return policy(false,0,0,httpCode).optBoolean("fallback");}
    /** Exclude one failed link from a single release without touching cache or preference. */
    static List<Source> withoutFailed(List<Source> options,String failedUri){
        if(options==null||options.isEmpty())return Collections.emptyList();
        List<Source> left=new ArrayList<>();
        for(Source item:options)if(item!=null&&(failedUri==null||!failedUri.equals(item.uri)))left.add(item);
        return left;
    }
    List<Source> resolve(AnimeCatalog anime,StreamTarget target)throws Exception{
        return this==ANILIBERTY?anime.online.resolve(target):anime.videos.anime(this,target);
    }
    void clear(AnimeCatalog anime){
        if(this==ANILIBERTY)anime.online.clear();
        else anime.videos.clear(this);
    }
    static String nextEpisode(StreamTarget current){
        if(current==null||!AnimeCatalog.owns(current.film)||!current.film.series||current.episode<=0)return "";
        int total=AnimeCatalog.value(current.film,"episodes");
        if(total<=current.episode)return "";
        int explicit=AnimeCatalog.value(current.film,"season");
        if(explicit>0&&current.season>0&&current.season!=explicit)return "";
        int season=explicit>0?explicit:current.season;
        if(season<=0)season=1;
        String key=current.film.id+":"+season+":"+(current.episode+1);
        return StreamTarget.of(current.film,key)==null?"":key;
    }
}
