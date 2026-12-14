package tv.luch.cinema;

import java.util.Locale;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/** One movie or one specific episode. Never search for an entire series by accident. */
final class StreamTarget {
    private static final Pattern EPISODE=Pattern.compile(":([1-9][0-9]{0,2}):([1-9][0-9]{0,4})");
    final Film film;
    final String key;
    final int season,episode;
    private StreamTarget(Film f,String key,int season,int episode){
        this.film=f;this.key=key;this.season=season;this.episode=episode;
    }
    static StreamTarget of(Film f,String key){
        if(f==null||key==null||!key.startsWith(f.id))return null;
        if(!f.series)return f.id.equals(key)?new StreamTarget(f,key,0,0):null;
        Matcher m=EPISODE.matcher(key.substring(f.id.length()));
        if(!m.matches())return null;
        return new StreamTarget(f,key,Integer.parseInt(m.group(1)),Integer.parseInt(m.group(2)));
    }
    String title(){
        return episode==0?film.name:film.name+" · Сезон "+season+", серия "+episode;
    }
    String cinemaUrl(){
        if(episode==0)return film.web;
        return film.web.isEmpty()?"":film.web.replaceFirst("/season-[0-9]+$","")+"/season-"+season;
    }
    RemoteStreams.Query query(){
        boolean chiq="CHiQ".equalsIgnoreCase(android.os.Build.BRAND)&&"AI PONT".equalsIgnoreCase(android.os.Build.MODEL);
        boolean anime=AnimeCatalog.owns(film);
        return new RemoteStreams.Query(film.name,CinemaWeb.original(film),film.year,season,episode,chiq,anime,
                anime?AnimeCatalog.value(film,"shiki"):0,anime?AnimeCatalog.value(film,"liberty"):0);
    }
    static String size(long bytes){
        if(bytes<=0)return "";
        if(bytes<1073741824L)return Math.max(1,bytes/1048576)+" МиБ";
        return String.format(Locale.ROOT,"%.1f",bytes/1073741824d).replace('.',',')+" ГиБ";
    }
}
