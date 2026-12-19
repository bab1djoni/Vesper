package tv.luch.cinema;

import java.io.IOException;
import java.io.InterruptedIOException;
import java.util.*;
import org.json.*;
import static tv.luch.cinema.DirectVideo.*;

/** One channel per lookup. Only the current anime episode for each studio is kept in memory. */
final class VideoProviders {
    private final EmbeddedStreams.Launcher launcher;
    private final Map<AnimeRoute,Cached> cache=new EnumMap<>(AnimeRoute.class);

    VideoProviders(EmbeddedStreams.Launcher launcher){this.launcher=launcher;}

    private static JSONObject query(StreamTarget t)throws JSONException{
        Film film=t.film;
        JSONObject data=new JSONObject(film.json);
        return new JSONObject().put("filmId",film.id).put("title",film.name)
            .put("original",CinemaWeb.original(film)).put("year",film.year).put("poster",film.poster)
            .put("minutes",film.minutes).put("season",t.season).put("episode",t.episode)
            .put("episodes",data.optInt("episodes")).put("shiki",data.optInt("shiki")).put("liberty",data.optInt("liberty"));
    }

    private static IOException invalid(){return new IOException("Неверный ответ источника видео");}

    private JSONObject exchange(String provider,String mode,JSONObject args)throws IOException,JSONException{
        if(Thread.currentThread().isInterrupted())throw new InterruptedIOException();
        args.put("op","provider").put("provider",provider).put("mode",mode).put("userAgent",VideoHttp.AGENT);
        EmbeddedStreams.Channel channel=new EmbeddedStreams.Channel(launcher);
        try{return channel.start(args,32000);}
        finally{channel.stop();}
    }

    List<Film> catalog(String term)throws IOException,JSONException{
        int year=ReleaseFeed.queryYear(term);
        String title=year==0?term:term.replaceFirst("\\(?\\d{4}\\)?$","").trim();
        if(title.isEmpty())return Collections.emptyList();
        JSONObject query=new JSONObject().put("title",title).put("year",year);
        JSONArray rows=exchange("rutube","catalog",new JSONObject().put("query",query)).optJSONArray("films");
        if(rows==null||rows.length()>100)throw invalid();
        List<Film> result=new ArrayList<>(rows.length());
        for(int i=0;i<rows.length();i++){
            JSONObject row=rows.optJSONObject(i);
            if(row==null||!row.optString("id").matches("rutube-[0-9a-fA-F]{32}")||
                    !VideoHttp.allowed(row.optString("poster"),"pic\\.rtbcdn\\.ru")||
                    row.has("media")||row.has("embed")||row.has("web"))throw invalid();
            result.add(new Film(row));
        }
        return result;
    }

    private JSONArray request(String provider,String mode,JSONObject args)throws IOException,JSONException{
        JSONArray rows=exchange(provider,mode,args).optJSONArray("streams");
        if(rows==null||rows.length()>64)throw invalid();
        for(int i=0;i<rows.length();i++){
            JSONObject row=rows.optJSONObject(i);
            if(row==null||!(row.opt("height") instanceof Integer h)||h<0||h>4320||
                    (h==0)!=provider.equals("published")||!(row.opt("url") instanceof String url)||
                    !Source.accepts(url))throw invalid();
            String actual=row.optString("provider","");
            if(provider.equals("mobile")?!actual.equals("ok")&&!actual.equals("rutube"):!provider.equals(actual))throw invalid();
        }
        return rows;
    }

    List<Option> direct(Provider provider,StreamTarget target,Option selected)throws IOException,JSONException{
        if(!provider.supports(target))return Collections.emptyList();
        String id=provider.name().toLowerCase(Locale.ROOT);
        JSONObject args=new JSONObject().put("query",query(target));
        if(selected!=null)args.put("source",new JSONObject().put("provider",id).put("key",selected.key)
            .put("voice",selected.voice).put("channel",selected.channel).put("seconds",selected.seconds));
        JSONArray rows=request(id,selected==null?"resolve":"extract",args);
        List<Option> result=new ArrayList<>(rows.length());
        for(int i=0;i<rows.length();i++){
            JSONObject row=rows.getJSONObject(i);
            String key=row.optString("key","");
            if(key.isEmpty()||key.length()>128||key.contains("://")||!(row.opt("voice") instanceof String voice)
                    ||voice.length()>512||!(row.opt("seconds") instanceof Integer seconds)||seconds<0||seconds>86400)throw invalid();
            Provider actual=Provider.valueOf(row.getString("provider").toUpperCase(Locale.ROOT));
            String hosts=switch(actual){
                case RUTUBE,MOSFILM -> "(?:[a-zA-Z0-9-]+\\.)*(?:rutube|rtbcdn)\\.ru";
                case OK -> "(?:[a-zA-Z0-9-]+\\.)+okcdn\\.ru";
                case ARCHIVE -> "(?:[a-zA-Z0-9-]+\\.)+archive\\.org";
                case COMMONS -> "upload\\.wikimedia\\.org";
                case MOBILE -> throw invalid();
            };
            String url=row.getString("url");
            if(!VideoHttp.allowed(url,hosts))throw invalid();
            result.add(new Option(actual,key,voice,row.getInt("height"),url,seconds,row.optString("channel","")));
        }
        return result;
    }

    List<Source> published(String page)throws IOException,JSONException{
        if(!PublishedVideo.validPage(page))return Collections.emptyList();
        JSONArray rows=request("published","resolve",new JSONObject().put("query",new JSONObject().put("filmId",page)));
        List<Source> result=new ArrayList<>(2);
        Set<String> formats=new HashSet<>();
        for(int i=0;i<rows.length();i++){
            JSONObject row=rows.getJSONObject(i);
            String url=row.getString("url"),format=row.optString("voice","");
            if(!formats.add(format)||!format.equals("HLS")&&!format.equals("MP4")||
                    !VideoHttp.allowed(url,"(?:[a-zA-Z0-9-]+\\.)*vibio\\.tv")||
                    !java.net.URI.create(url).getPath().toLowerCase(Locale.ROOT).endsWith(format.equals("HLS")?".m3u8":".mp4"))throw invalid();
            result.add(new Source(url,"Кино\u2003"+format,0,-1));
        }
        return result;
    }

    private static final class Cached {
        final String key;
        List<Source> rows;
        long expires;
        Cached(String key){this.key=key;}
    }

    void clear(AnimeRoute route){synchronized(cache){cache.remove(route);}}

    List<Source> anime(AnimeRoute route,StreamTarget target)throws IOException,JSONException{
        if(target==null||!route.available(target.film)||route==AnimeRoute.ANILIBERTY)return Collections.emptyList();
        if(Thread.currentThread().isInterrupted())throw new InterruptedIOException();
        JSONObject query=query(target);
        int declared=AnimeCatalog.value(target.film,"season");
        if(route==AnimeRoute.ANIMEVOST&&declared>0&&target.season>0&&declared!=target.season)return Collections.emptyList();
        if(route==AnimeRoute.TSM){
            if(declared<0||declared>99||declared>1&&target.season!=declared)return Collections.emptyList();
            query.put("declaredSeason",declared);
        }
        String key=query.toString();
        Cached entry=new Cached(key);
        synchronized(cache){
            Cached hit=cache.get(route);
            if(hit!=null&&key.equals(hit.key)&&hit.rows!=null&&System.nanoTime()<hit.expires)return hit.rows;
            cache.put(route,entry);
        }
        JSONArray rows=request(route.route,"resolve",new JSONObject().put("query",query));
        List<Source> result=new ArrayList<>(rows.length());
        for(int i=0;i<rows.length();i++){
            Source source=animeSource(route,rows.getJSONObject(i));
            if(i>0&&source.height>result.get(i-1).height)throw invalid();
            result.add(source);
        }
        List<Source> options=Collections.unmodifiableList(result);
        if(!options.isEmpty())synchronized(cache){
            // A clear or a newer lookup during the request must win.
            if(cache.get(route)==entry){
                entry.rows=options;
                long ttl=route==AnimeRoute.ANIDUB||route==AnimeRoute.ANIMEDIA?45:120;
                entry.expires=System.nanoTime()+ttl*1_000_000_000L;
            }
        }
        return options;
    }

    private static Source animeSource(AnimeRoute route,JSONObject row)throws IOException,JSONException{
        String url=row.getString("url"),master=row.optString("master","");
        int height=row.getInt("height");
        String hosts=switch(route){
            case SAMEBAND -> "sameband\\.studio";
            case ANIMEVOST -> "video\\.animetop\\.info";
            case TSM -> "nero\\.studiomir\\.club";
            case ANIMEDIA -> "a\\d+\\.aser\\.pro";
            case ANIDUB -> "cdn\\d+\\.anivids\\.link";
            default -> throw invalid();
        };
        if(!VideoHttp.allowed(url,hosts)||!java.net.URI.create(url).getPath().endsWith(route.progressive()?".mp4":".m3u8")
                ||(route==AnimeRoute.ANIDUB?!master.matches("/s[0-9]{1,3}/[a-f0-9]{32}"):!master.isEmpty()))throw invalid();
        return new Source(url,height+"p",height,-1,master);
    }

    Source prepare(Source selected)throws IOException,JSONException{
        if(selected.master.isEmpty())return selected;
        JSONArray rows=request("anidub","refresh",new JSONObject().put("master",selected.master).put("height",selected.height));
        if(rows.length()==0)return null;
        if(rows.length()!=1)throw invalid();
        Source fresh=animeSource(AnimeRoute.ANIDUB,rows.getJSONObject(0));
        if(fresh.height!=selected.height||!fresh.master.equals(selected.master))throw invalid();
        return fresh;
    }
}
