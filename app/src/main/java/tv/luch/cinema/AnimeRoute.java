package tv.luch.cinema;

import java.util.*;

/** Persisted route values for manual online voiceover selection. */
enum AnimeRoute {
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
    boolean available(Film film){
        return AnimeCatalog.owns(film)&&(film.series||this==ANILIBERTY||this==ANIMEVOST||this==ANIDUB);
    }
    boolean progressive(){return this==ANIMEVOST;}
    boolean fallbackOn(int httpCode){return this==ANIMEVOST&&(httpCode==404||httpCode==410);}
    /** Exclude one failed link from a single release without touching cache or preference. */
    static List<Source> withoutFailed(List<Source> options,String failedUri){
        if(options==null||options.isEmpty())return Collections.emptyList();
        List<Source> left=new ArrayList<>();
        for(Source item:options)if(item!=null&&(failedUri==null||!failedUri.equals(item.uri)))left.add(item);
        return left;
    }
    List<Source> resolve(AnimeCatalog anime,StreamTarget target)throws Exception{
        List<Source> found=switch(this){
            case ANILIBERTY -> anime.online.resolve(target);
            case SAMEBAND -> anime.band.resolve(target);
            case ANIMEVOST -> anime.vost.resolve(target);
            case TSM -> anime.mir.resolve(target);
            case ANIMEDIA -> anime.media.resolve(target);
            case ANIDUB -> anime.dub.resolve(target);
        };
        if(this!=ANIMEVOST||found==null)return found;
        List<Source> safe=new ArrayList<>();
        for(Source item:found)if(item!=null&&AnimeVost.video(item.uri))safe.add(item);
        return safe;
    }
    void clear(AnimeCatalog anime){
        switch(this){
            case ANILIBERTY -> anime.online.clear();
            case SAMEBAND -> anime.band.clear();
            case ANIMEVOST -> anime.vost.clear();
            case TSM -> anime.mir.clear();
            case ANIMEDIA -> anime.media.clear();
            case ANIDUB -> anime.dub.clear();
        }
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
