package tv.luch.cinema;

import org.json.*;
import java.util.*;
import java.util.concurrent.ConcurrentHashMap;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.io.IOException;

/** Reads the HTML listings. There is no dependency on a proprietary app or its credentials. */
final class CinemaWeb {
    static final String PLAYER_ORIGIN=CatalogPlan.origin("player");
    static final String BASE=CatalogPlan.origin("origin");
    final Map<String,String> countries=new ConcurrentHashMap<>(), genres=new ConcurrentHashMap<>();
    final Luch app;
    private volatile long retryWebAt;
    private final Luch.Requests<Film> fetching=new Luch.Requests<>();
    final CatalogCache<Film> details=new CatalogCache<>("Detail",40);
    CinemaWeb(Luch app){this.app=app;}

    static boolean allowed(String url) {
        try {
            URI u=new URI(url);
            return "https".equals(u.getScheme())&&u.getRawAuthority()!=null&&
                u.getRawAuthority().matches("[we][0-9]{1,4}\\."+CatalogContract.WEB+"\\.(plus|im)")&&
                u.getRawPath().matches("/(movies|tvseries)/(embed/)?[a-zA-Z0-9_-]+(/season-[0-9]{1,3})?");
        }catch(Exception e){return false;}
    }
    // Only public title pages are handed to an external browser. Never forward a query or a fragment.
    static String titlePage(String url){
        if(!allowed(url))return "";
        String path=URI.create(url).getRawPath();
        if(path.contains("/embed/"))return "";
        return BASE+path.replaceFirst("/season-[0-9]+$","");
    }
    static String modern(String url){
        String title=titlePage(url);
        return title.isEmpty()?"":PLAYER_ORIGIN+title.substring(BASE.length());
    }
    // The catalog lists seasons. The desktop player opens an individual episode, even for episode 1.
    static String playerAddress(String card,int season,int episode){
        if(!allowed(card)||card.length()>512)return "";
        URI uri=URI.create(card);
        if(uri.getRawQuery()!=null||uri.getRawFragment()!=null)return "";
        return PlaybackCore.call("catalog.plan","kind","player","path",uri.getRawPath(),
            "season",season,"episode",episode).optString("url");
    }
    static String original(Film film){
        try{
            String title=new JSONObject(film.json).optString("original","").trim();
            if(!title.isEmpty()&&title.length()<=180)return title;
        }catch(JSONException ignored){}
        return film.name;
    }
    static String serviceId(String imdb,String filmId,String key,boolean series){
        if(imdb==null||!imdb.matches("tt[0-9]{5,12}")||key==null)return "";
        if(!series)return key.equals(filmId)?imdb:"";
        if(!key.startsWith(filmId+":"))return "";
        String episode=key.substring(filmId.length());
        return episode.matches(":[1-9][0-9]{0,2}:[1-9][0-9]{0,4}")?imdb+episode:"";
    }
    static boolean mediaUrl(String url){
        try{
            URI u=new URI(url);
            String host=u.getHost();
            return url.length()<8192&&"https".equals(u.getScheme())&&host!=null&&
              host.matches("(?i)[a-z0-9.-]+\\.[a-z]{2,}")&&!host.endsWith(".local")&&
              !host.endsWith(".internal")&&!host.endsWith(".localhost")&&
              (u.getPort()==-1||u.getPort()==443)&&u.getUserInfo()==null;
        }catch(Exception e){return false;}
    }
    private static JSONObject page(String html)throws JSONException{
        return new JSONObject().put("profile","tv").put("html",html);
    }
    static Map<Integer,String> parseEpisodes(String html)throws JSONException{
        JSONArray episodes=CatalogCore.call("zona.episodes",page(html)).getJSONArray("episodes");
        Map<Integer,String> titles=new LinkedHashMap<>();
        for(int i=0;i<episodes.length();i++){
            JSONObject row=episodes.getJSONObject(i);
            titles.put(row.getInt("number"),row.getString("title"));
        }
        return titles;
    }
    void episodes(String url,Luch.Answer<Map<Integer,String>> done){
        if(!allowed(url)){done.accept(Collections.emptyMap());return;}
        app.io.execute(()->{
            try{
                Map<Integer,String> titles=parseEpisodes(html(url));
                app.ui.post(()->done.accept(titles));
            }catch(Exception e){app.ui.post(()->done.accept(Collections.emptyMap()));}
        });
    }
    static String cap(String s){return s.isEmpty()?"":Character.toUpperCase(s.charAt(0))+s.substring(1);}
    static String html(String url)throws IOException{
        return new String(Luch.get(url,3*1024*1024),StandardCharsets.UTF_8);
    }
    private static void collect(JSONObject options,Map<String,String> out)throws JSONException{
        Iterator<String> keys=options.keys();
        while(keys.hasNext()){
            String label=keys.next();
            out.put(label,options.getString(label));
        }
    }
    static String filters(Film.Filter filter,Map<String,String> genres, Map<String,String> countries){
        JSONArray selected=new JSONArray(),nations=new JSONArray();
        for(String g:filter.include)if(genres.containsKey(g))selected.put(genres.get(g));
        for(String c:filter.yes)if(countries.containsKey(c))nations.put(countries.get(c));
        return CatalogPlan.filters(filter,selected,nations);
    }
    static List<Film> parse(String html,Map<String,String> genres,Map<String,String> countries) throws Exception {
        JSONObject listing;
        try{listing=CatalogCore.call("zona.list",page(html));}
        catch(JSONException e){throw new IOException("Недоступная страница",e);}
        return cards(listing,genres,countries);
    }
    static List<Film> cards(JSONObject listing,Map<String,String> genres,Map<String,String> countries)throws JSONException{
        collect(listing.getJSONObject("genres"),genres);
        collect(listing.getJSONObject("countries"),countries);
        JSONArray cards=listing.getJSONArray("cards");
        List<Film> out=new ArrayList<>(cards.length());
        for(int i=0;i<cards.length();i++){
            JSONObject card=cards.getJSONObject(i);
            if(listing.optBoolean("mobile")){
                card.put("name",card.getString("title")).put("type",card.getBoolean("series")?"series":"movie")
                    .put("imdbRating",card.optDouble("rating",0)).put("desc",card.optString("overview"))
                    .put("bg",card.optString("backdrop")).put("country",Film.joined(card.optJSONArray("countries")));
                out.add(new Film(card));
                continue;
            }
            String path=card.getString("path");
            if(!allowed(BASE+path))continue;
            JSONObject obj=new JSONObject().put("id",CatalogContract.WEB+path).put("web",BASE+path)
                .put("name",card.getString("title")).put("type",card.getBoolean("series")?"series":"movie")
                .put("year",card.getInt("year")).put("imdbRating",card.getDouble("rating"))
                .put("poster",card.getString("poster"));
            out.add(new Film(obj));
        }
        return out;
    }
    void list(boolean series,String term,int page,String rules,Luch.Answer<List<Film>> done){
        String url=CatalogPlan.listing(series,term,rules,page);
        List<Film> hit=app.pages.get(url);
        if(hit!=null){app.ui.post(()->done.accept(hit));return;}
        if(!app.listings.first(url,done))return;
        app.io.execute(()->{
            try{
                boolean cooling=android.os.SystemClock.elapsedRealtime()<retryWebAt;
                JSONObject listing=app.providers.exchange(new JSONObject().put("op","tvlisting").put("series",series)
                    .put("query",term).put("rules",rules).put("page",page+1).put("cooldown",cooling),17000);
                List<Film> rows=cards(listing,genres,countries);
                if(!listing.optBoolean("mobile"))retryWebAt=0;
                else if(!cooling)retryWebAt=android.os.SystemClock.elapsedRealtime()+listing.getLong("retryMs");
                app.ui.post(()->{
                    if(!rows.isEmpty()||!term.isEmpty()||page>0||!rules.isEmpty())app.pages.put(url,rows);
                    app.listings.finish(url,rows);
                });
            }catch(Exception e){app.ui.post(()->app.listings.finish(url,app.pages.offline(url)));}
        });
    }
    static Film parseDetail(Film f,String html)throws Exception{
        JSONObject detail=CatalogCore.call("zona.detail",page(html).put("web",f.web).put("series",f.series));
        JSONObject obj=new JSONObject(f.json);
        obj.put("stills",detail.getJSONArray("stills"));
        String embed=detail.optString("embed");
        if(allowed(embed))obj.put("embed",embed);
        String photo=detail.getString("backdrop");
        if(photo.startsWith("https://"))obj.put("bg",photo);
        String original=detail.getString("original");
        if(!original.isEmpty())obj.put("original",original);
        obj.put("desc",detail.getString("overview")).put("author",detail.getString("author"))
            .put("runtime",detail.getString("runtime")).put("genres",detail.getJSONArray("genres"));
        int minutes=detail.getInt("minutes");
        if(minutes>0)obj.put("minutes",minutes);
        JSONArray numbers=detail.getJSONArray("seasons"),seasons=new JSONArray();
        for(int i=0;i<numbers.length();i++){
            String link=f.web+"/season-"+numbers.getInt(i);
            if(allowed(link))seasons.put(link);
        }
        obj.put("seasons",seasons);
        JSONArray labels=detail.getJSONArray("countries");
        List<String> countries=new ArrayList<>(labels.length());
        for(int i=0;i<labels.length();i++)countries.add(labels.getString(i));
        obj.put("country",Film.join(countries,", "));
        return new Film(obj);
    }
    void detail(Film f,Luch.Answer<Film> done){
        Film hit=details.get(f.id);
        if(hit!=null){done.accept(hit);return;}
        if(!allowed(f.web)){done.accept(f);return;}
        if(!fetching.first(f.id,item->done.accept(item==null?f:item)))return;
        app.io.execute(()->{
            try{
                Film item=parseDetail(f,html(f.web));
                app.ui.post(()->{details.put(f.id,item);fetching.finish(f.id,item);});
            }catch(Exception e){app.ui.post(()->fetching.finish(f.id,null));}
        });
    }
}
