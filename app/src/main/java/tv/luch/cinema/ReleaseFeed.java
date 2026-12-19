package tv.luch.cinema;

import java.io.*;
import java.nio.charset.StandardCharsets;
import java.util.*;
import java.util.regex.*;
import java.util.zip.GZIPInputStream;
import org.json.*;

/** Public release lists. Never store or follow the feed's torrent links. */
final class ReleaseFeed {
    private static final String BASE="https://releases.yourok.ru/releases/";
    private static final int LIMIT=4*1024*1024;
    private static final Locale RU=Locale.forLanguageTag("ru");
    private static final Pattern YEAR=Pattern.compile("(?:^|\\s|\\()((?:19|20)\\d{2})\\)?$");
    private static final Pattern PUNCT=Pattern.compile("[^\\p{L}\\p{Nd}]+");
    private final Luch app;
    private final java.util.concurrent.Executor extras=java.util.concurrent.Executors.newSingleThreadExecutor();
    ReleaseFeed(Luch app){this.app=app;}

    static boolean owns(Film f){return f.id.startsWith(CatalogContract.FEED+"-");}
    static String url(boolean series,int year){
        return BASE+(series?"tv_id":year>=1900&&year<=2099?"movies_id_"+year:"movies_id")+".json";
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
    static String mode(Boolean series){return series==null?"all":series?"tv":"movie";}
    static List<Film> parse(byte[] raw,EmbeddedStreams.Launcher engine)throws IOException,JSONException{
        if(raw.length>LIMIT)throw new IOException("Слишком большая лента релизов");
        if(raw.length>2&&raw[0]==(byte)0x1f&&raw[1]==(byte)0x8b)
            raw=Luch.read(new GZIPInputStream(new ByteArrayInputStream(raw)),LIMIT);
        byte[] reply=new EmbeddedStreams.Channel(engine).exchange(raw,LIMIT,10000);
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
    static String normalized(String name){return PUNCT.matcher(Film.fold(name)).replaceAll(" ").trim();}
    static int queryYear(String term){
        Matcher m=YEAR.matcher(term.trim());
        return m.find()&&m.start()>0?Integer.parseInt(m.group(1)):0;
    }
    static List<Film> matches(List<Film> all,String term){
        if(term.isEmpty())return all;
        int year=queryYear(term);
        String query=normalized(year==0?term:YEAR.matcher(term.trim()).replaceFirst(""));
        List<Film> results=new ArrayList<>();
        if(!query.isEmpty())for(Film f:all){
            if((year==0||year==f.year)&&normalized(f.name).contains(query))results.add(f);
        }
        return results;
    }

    // A name-only search also includes the smaller collections. A year selects one archive.
    private static final String[] EXTRA={"legends_id","4k_id","cartoons_id","cartoons_tv_id","anime_id"};
    private final java.util.concurrent.Executor suggestions=java.util.concurrent.Executors.newFixedThreadPool(2);
    private final Luch.Requests<List<Film>> inFlight=new Luch.Requests<>();
    private final Map<String,List<Film>> suggested=new LinkedHashMap<String,List<Film>>(32,.75f,true){
        protected boolean removeEldestEntry(Map.Entry<String,List<Film>> e){return size()>32;}
    };
    private final Map<String,String> posters=new LinkedHashMap<String,String>(120,.75f,true){
        protected boolean removeEldestEntry(Map.Entry<String,String> e){return size()>160;}
    };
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
    void search(String term,Luch.Answer<List<Film>> partial,Runnable complete){
        int year=queryYear(term);
        String name=year==0?term:YEAR.matcher(term.trim()).replaceFirst("").trim();
        suggest(name,rows->{
            List<Film> hits=new ArrayList<>();
            for(Film f:rows)if(year==0||year==f.year)hits.add(f);
            if(hits.isEmpty())searchFeeds(term,partial,complete);
            else{partial.accept(hits);complete.run();}
        });
    }
    private void searchFeeds(String term,Luch.Answer<List<Film>> partial,Runnable complete){
        int year=queryYear(term);
        int[] left={2+(year==0?EXTRA.length:0)};
        Luch.Answer<List<Film>> reply=hits->{
            partial.accept(hits);
            if(--left[0]==0)complete.run();
        };
        list(false,year,term,reply);
        list(true,0,term,reply);
        if(year==0)for(String name:EXTRA)feed(BASE+name+".json",null,term,reply);
    }
    // Shared by the grid and search, with one additional slot for the year archive.
    private final Map<String,List<Film>> lists=new LinkedHashMap<String,List<Film>>(4,.75f,true){
        protected boolean removeEldestEntry(Map.Entry<String,List<Film>> entry){return size()>3+EXTRA.length;}
    };
    private final Luch.Requests<List<Film>> requests=new Luch.Requests<>();
    private final Map<String,Long> fetched=new HashMap<>();
    void remember(String address,List<Film> rows){
        lists.put(address,rows);
        fetched.put(address,android.os.SystemClock.elapsedRealtime());
    }
    void clear(){lists.clear();fetched.clear();covers.clear();suggested.clear();posters.clear();}
    private static final long TTL=30*60*1000L;
    void list(boolean series,int year,String term,Luch.Answer<List<Film>> done){
        feed(url(series,year),series,term,done);
    }
    private void feed(String address,Boolean series,String term,Luch.Answer<List<Film>> done){
        Luch.Answer<List<Film>> filter=rows->{
            if(rows==null||term.isEmpty()){done.accept(rows);return;}
            app.io.execute(()->{
                List<Film> hits=matches(rows,term);
                app.ui.post(()->done.accept(hits));
            });
        };
        List<Film> hit=lists.get(address);
        if(hit!=null&&android.os.SystemClock.elapsedRealtime()-fetched.get(address)<TTL){
            app.ui.post(()->filter.accept(hit));return;
        }
        if(!requests.first(address,filter))return;
        (series==null?extras:app.io).execute(()->{
            try{
                List<Film> rows=parse(Luch.get(address,LIMIT),EmbeddedStreams.launcher(app,"release-feed",mode(series)));
                app.ui.post(()->{
                    if(!rows.isEmpty())remember(address,rows);
                    requests.finish(address,rows);
                });
            }catch(Exception e){app.ui.post(()->requests.finish(address,hit));}
        });
    }

    // CinemaWeb supplies optional artwork and episode labels only on a unique exact match.
    static Film match(Film f,List<Film> rows){
        if(rows==null||f.year==0)return null;
        Film found=null;
        String key=normalized(f.name);
        if(key.isEmpty())return null;
        for(Film row:rows){
            if(row.series!=f.series||row.year!=f.year||!key.equals(normalized(row.name))||!CinemaWeb.allowed(row.web))continue;
            if(found!=null&&!row.web.equals(found.web))return null;
            found=row;
        }
        if(found==null)return null;
        try{
            return new Film(new JSONObject(f.json).put("web",found.web).put("poster",found.poster));
        }catch(JSONException e){return null;}
    }
    // A distribution year may follow a festival premiere. A nearby year
    // can supply only artwork, never a playback URL, season or description.
    static String adjacentPoster(Film f,List<Film> rows){
        if(!owns(f)||rows==null||f.year==0)return "";
        String key=normalized(f.name);
        if(key.isEmpty())return "";
        Film found=null;
        for(Film row:rows){
            if(row.series!=f.series||!key.equals(normalized(row.name))||!CinemaWeb.allowed(row.web))continue;
            if(row.year==f.year)return "";
            if(Math.abs(row.year-f.year)!=1)continue;
            if(found!=null&&!found.web.equals(row.web))return "";
            found=row;
        }
        return found!=null&&CoverCache.publicImage(found.poster)?found.poster:"";
    }
    private final Map<String,String> adjacent=new LinkedHashMap<String,String>(80,.75f,true){
        protected boolean removeEldestEntry(Map.Entry<String,String> e){return size()>80;}
    };
    private final Map<String,Film> covers=new LinkedHashMap<String,Film>(180,.75f,true){
        protected boolean removeEldestEntry(Map.Entry<String,Film> e){return size()>160;}
    };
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
