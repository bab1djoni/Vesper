package tv.luch.cinema;

import java.io.*;
import java.nio.charset.StandardCharsets;
import java.util.*;
import org.json.*;

/** Public release lists. Never store or follow the feed's torrent links. */
final class ReleaseFeed {
    private static final int LIMIT=4*1024*1024;
    private static final Locale RU=Locale.forLanguageTag("ru");
    private final Luch app;
    private final java.util.concurrent.Executor extras=java.util.concurrent.Executors.newSingleThreadExecutor();
    ReleaseFeed(Luch app){this.app=app;}

    static boolean owns(Film f){return f.id.startsWith(CatalogContract.FEED+"-");}
    static String url(boolean series,int year){
        return CatalogPlan.feed(series,year).optString("url");
    }
    static String genre(int n){
        return switch(n){
            case 28->"Боевик";case 12->"Приключения";case 16->"Мультфильм";
            case 35->"Комедия";case 80->"Криминал";case 99->"Документальный";
            case 18->"Драма";case 10751->"Семейный";case 14->"Фэнтези";
            case 36->"История";case 27->"Ужасы";case 10402->"Музыка";
            case 9648->"Детектив";case 10749->"Мелодрама";case 878->"Фантастика";
            case 10770->"Телефильм";case 53->"Триллер";case 10752->"Военный";
            case 37->"Вестерн";case 10759->"Боевик и приключения";case 10762->"Детский";
            case 10763->"Новости";case 10764->"Реалити";case 10765->"Фантастика и фэнтези";
            case 10766->"Мыльная опера";case 10767->"Ток-шоу";case 10768->"Война и политика";
            default->"";
        };
    }
    static String country(String code){
        return switch(code){
            case "US"->"США";case "GB"->"Великобритания";case "SU"->"СССР";
            case "RU"->"Россия";case "KR"->"Южная Корея";
            default->code.matches("[A-Z]{2}")?new Locale("",code).getDisplayCountry(RU):"";
        };
    }
    interface Decoder {byte[] decode(byte[] raw)throws IOException;}
    static List<Film> parse(byte[] raw,Decoder engine)throws IOException,JSONException{
        if(raw.length>LIMIT)throw new IOException("Слишком большая лента релизов");
        byte[] reply=engine.decode(raw);
        JSONArray rows=new JSONArray(new String(reply,StandardCharsets.UTF_8));
        if(rows.length()>3000)throw new IOException("Слишком много релизов");
        List<Film> out=new ArrayList<>(rows.length());
        for(int i=0;i<rows.length();i++){
            JSONObject row=rows.getJSONObject(i);
            String name=row.getString("title");
            int number=row.getInt("id"),year=row.getInt("year");
            double rating=row.getDouble("rating");
            boolean tv=row.getBoolean("series");
            JSONArray ids=row.getJSONArray("genreIds"),countries=row.getJSONArray("countries");
            if(number<=0||number>999_999_999||year<1900||year>2099||rating<0||rating>10||
                    ids.length()>10||countries.length()>12||name.isEmpty()||name.length()>180||
                    name.contains("://")||name.toLowerCase(Locale.ROOT).contains("magnet:"))
                throw new IOException("Неверная карточка релиза");
            String id=CatalogContract.FEED+(tv?"-tv-":"-movie-")+number;
            JSONArray genres=new JSONArray();
            for(int j=0;j<ids.length();j++){
                String genre=genre(ids.getInt(j));if(!genre.isEmpty())genres.put(genre);
            }
            List<String> nations=new ArrayList<>();
            for(int j=0;j<countries.length();j++){
                String country=country(countries.getString(j));if(!country.isEmpty())nations.add(country);
            }
            JSONObject data=new JSONObject().put("id",id).put("name",name).put("type",tv?"series":"movie")
                .put("year",Integer.toString(year)).put("genres",genres).put("country",Film.join(nations,", "))
                .put("imdbRating",rating);
            out.add(new Film(data));
        }
        return out;
    }
    static List<Film> matches(List<Film> all,CatalogCore.Query query)throws JSONException{
        if(query==null||all.isEmpty())return all;
        return CatalogCore.select(all,CatalogCore.call("tvFeed",new JSONObject()
            .put("items",CatalogCore.titles(all)).put("query",query.title).put("year",query.year)));
    }

    // A name-only search also includes the smaller collections. A year selects one archive.
    private static final JSONArray EXTRA=CatalogPlan.feed(false,0).optJSONArray("extra");
    private final java.util.concurrent.Executor suggestions=java.util.concurrent.Executors.newFixedThreadPool(2);
    private final Luch.Requests<List<Film>> inFlight=new Luch.Requests<>();
    private final CatalogCache<List<Film>> suggested=new CatalogCache<>("search",32);
    private final CatalogCache<String> posters=new CatalogCache<>("Detail",160);
    private void suggest(String title,Luch.Answer<List<Film>> done){
        String key=Film.fold(title);
        List<Film> hit=suggested.get(key);
        if(hit!=null){app.ui.post(()->done.accept(hit));return;}
        if(!inFlight.first(key,done))return;
        android.os.CancellationSignal cancellation=new android.os.CancellationSignal();
        // Cancelling a remote content provider can block on Binder. Keep that off the UI thread.
        java.util.concurrent.atomic.AtomicBoolean expired=new java.util.concurrent.atomic.AtomicBoolean();
        Runnable timeout=()->{
            expired.set(true);
            app.io.execute(cancellation::cancel);
            inFlight.finish(key,Collections.emptyList());
        };
        app.ui.postDelayed(timeout,6500);
        suggestions.execute(()->{
            if(expired.get())return;
            List<Film> rows=ReleaseIndex.search(app,title,cancellation);
            app.ui.post(()->{
                if(expired.get())return;
                app.ui.removeCallbacks(timeout);
                if(!rows.isEmpty())suggested.put(key,rows);
                for(Film row:rows)if(!row.poster.isEmpty())posters.put(row.id,row.poster);
                inFlight.finish(key,rows);
            });
        });
    }
    void search(CatalogCore.Query term,Luch.Answer<List<Film>> partial,Runnable complete){
        int year=term.year;
        String name=term.title;
        suggest(name,rows->{
            List<Film> hits=new ArrayList<>();
            for(Film f:rows)if(year==0||year==f.year)hits.add(f);
            if(hits.isEmpty())searchFeeds(term,partial,complete);
            else{partial.accept(hits);complete.run();}
        });
    }
    private void searchFeeds(CatalogCore.Query term,Luch.Answer<List<Film>> partial,Runnable complete){
        int year=term.year;
        int[] left={2+(year==0?EXTRA.length():0)};
        Luch.Answer<List<Film>> reply=hits->{
            partial.accept(hits);
            if(--left[0]==0)complete.run();
        };
        list(false,year,term,reply);
        list(true,0,term,reply);
        if(year==0)for(int i=0;i<EXTRA.length();i++)feed(EXTRA.optString(i),null,term,reply);
    }
    // Shared by the grid and search, with one additional slot for the year archive.
    private final CatalogCache<List<Film>> lists=new CatalogCache<>("Feed",3+EXTRA.length());
    private final Luch.Requests<List<Film>> requests=new Luch.Requests<>();
    void clear(){lists.clear();covers.clear();adjacent.clear();suggested.clear();posters.clear();}
    void list(boolean series,int year,CatalogCore.Query term,Luch.Answer<List<Film>> done){
        feed(url(series,year),series,term,done);
    }
    void remember(String address,List<Film> rows){lists.put(address,rows);}
    private void feed(String address,Boolean series,CatalogCore.Query term,Luch.Answer<List<Film>> done){
        Luch.Answer<List<Film>> filter=rows->{
            if(rows==null||term==null){done.accept(rows);return;}
            app.browse(()->matches(rows,term),done);
        };
        List<Film> hit=lists.get(address);
        if(hit!=null){
            app.ui.post(()->filter.accept(hit));return;
        }
        if(!requests.first(address,filter))return;
        (series==null?extras:app.io).execute(()->{
            try{
                List<Film> rows=parse(Luch.get(address,LIMIT),raw->CatalogCore.feed(series,raw,LIMIT));
                app.ui.post(()->{
                    if(!rows.isEmpty())remember(address,rows);
                    requests.finish(address,rows);
                });
            }catch(Exception e){app.ui.post(()->requests.finish(address,lists.offline(address)));}
        });
    }

    // CinemaWeb supplies optional artwork and episode labels only on a unique exact match.
    private static Film artwork(Film film,List<Film> rows,boolean adjacent){
        if(rows==null||rows.isEmpty())return null;
        JSONArray candidates=new JSONArray();
        for(Film row:rows)candidates.put(PlaybackCore.fields("title",row.name,"series",row.series,
            "year",row.year,"web",CinemaWeb.allowed(row.web)?row.web:""));
        int index=PlaybackCore.call("catalog.match","title",film.name,"year",film.year,"series",film.series,
            "adjacent",adjacent,"rows",candidates).optInt("index",-1);
        return index>=0&&index<rows.size()?rows.get(index):null;
    }
    static Film match(Film f,List<Film> rows){
        Film found=artwork(f,rows,false);
        if(found==null)return null;
        try{
            return new Film(new JSONObject(f.json).put("web",found.web).put("poster",found.poster));
        }catch(JSONException e){return null;}
    }
    static String adjacentPoster(Film f,List<Film> rows){
        Film found=owns(f)?artwork(f,rows,true):null;
        return found!=null&&CoverCache.publicImage(found.poster)?found.poster:"";
    }
    private final CatalogCache<String> adjacent=new CatalogCache<>("Detail",80);
    private final CatalogCache<Film> covers=new CatalogCache<>("Detail",160);
    private final Luch.Requests<Film> looking=new Luch.Requests<>();
    Film known(Film film){
        if(!owns(film))return film;
        Film detail=app.cinema.details.get(film.id);
        if(detail!=null)return detail;
        if(!film.web.isEmpty())return film;
        Film hit=covers.get(film.id);
        return hit==null?film:hit;
    }
    // A provider can return a valid TMDB URL even when the TV cannot reach
    // that CDN. Prefer the same exact-match cover used by the detail screen.
    static String preferredCover(Film original,Film resolved,boolean checked,String suggestion){
        if(!owns(original))return original.poster;
        if(!resolved.poster.isEmpty()&&ReleaseIndex.poster(resolved.poster).isEmpty())return resolved.poster;
        if(!checked&&resolved.web.isEmpty())return "";
        if(!resolved.poster.isEmpty())return resolved.poster;
        if(!original.poster.isEmpty())return original.poster;
        return suggestion==null?"":suggestion;
    }
    String poster(Film f){
        if(!owns(f))return f.poster;
        String near=adjacent.get(f.id);
        if(near!=null)return near;
        return preferredCover(f,known(f),covers.containsKey(f.id),posters.get(f.id));
    }
    void requestPoster(Film f,Luch.Answer<String> done){
        String ready=poster(f);
        if(!ready.isEmpty()){done.accept(ready);return;}
        resolve(f,item->{
            String link=poster(f);
            if(!link.isEmpty())done.accept(link);
            else requestReleasePoster(f,done);
        });
    }
    void requestReleasePoster(Film f,Luch.Answer<String> done){
        String original=ReleaseIndex.poster(f.poster);
        if(!original.isEmpty()){done.accept(original);return;}
        String cached=posters.get(f.id);
        if(cached!=null){done.accept(cached);return;}
        suggest(f.name,rows->{
            for(Film row:rows)if(row.id.equals(f.id)){done.accept(row.poster);return;}
            done.accept("");
        });
    }
    void resolve(Film f,Luch.Answer<Film> done){
        Film hit=known(f);
        if(!owns(f)||!hit.web.isEmpty()||covers.containsKey(f.id)){done.accept(hit);return;}
        if(!looking.first(f.id,done))return;
        for(List<Film> page:app.pages.values()){
            Film fromCache=match(f,page);
            if(fromCache!=null){covers.put(f.id,fromCache);looking.finish(f.id,fromCache);return;}
        }
        app.cinema.list(false,f.name,0,"",rows->{
            Film result=match(f,rows);
            if(rows!=null){
                covers.put(f.id,result);
                String near=result==null?adjacentPoster(f,rows):"";
                if(near.isEmpty())adjacent.remove(f.id);else adjacent.put(f.id,near);
            }
            looking.finish(f.id,result==null?f:result);
        });
    }
}
