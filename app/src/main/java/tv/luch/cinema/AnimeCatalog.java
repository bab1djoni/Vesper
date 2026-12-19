package tv.luch.cinema;

import java.io.*;
import java.util.*;
import java.util.concurrent.*;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
import org.json.*;

/** One Shikimori entry is one film or season. Video links never enter a Film. */
final class AnimeCatalog {
    static final String SHIKI="https://shikimori.io";
    static final String LIB="https://aniliberty.top";
    static final String[] SERIES={"Популярное","Сейчас выходят","Новинки","Новые серии"};
    static final String[] MOVIES={"Популярное","Новинки"};
    private final Luch app;
    private final Executor worker=Executors.newSingleThreadExecutor();
    private final Luch.Requests<List<Film>> pending=new Luch.Requests<>();
    private final Map<String,List<Film>> pages=new LinkedHashMap<String,List<Film>>(16,.75f,true){
        protected boolean removeEldestEntry(Map.Entry<String,List<Film>> e){return size()>12;}
    };
    private final Map<String,Long> fetched=new HashMap<>();
    private final Map<String,Film> details=new LinkedHashMap<String,Film>(24,.75f,true){
        protected boolean removeEldestEntry(Map.Entry<String,Film> e){return size()>32;}
    };
    private final Luch.Requests<Film> looking=new Luch.Requests<>();
    private long nextRequest,tryPrimaryAfter;
    private final RussianReleases russian=new RussianReleases();
    final AniLiberty online;
    final VideoProviders videos;
    AnimeCatalog(Luch app){
        this.app=app;
        videos=app.videos;
        online=new AniLiberty(EmbeddedStreams.launcher(app));
    }
    static boolean owns(Film f){return f!=null&&f.id.startsWith("anime-");}
    static String text(JSONObject obj,String field){
        if(obj==null||!(obj.opt(field) instanceof String value))return "";
        return value.replaceAll("[\\p{Cntrl}]+"," ").trim();
    }
    static int value(Film film,String field){
        try{return new JSONObject(film.json).optInt(field,0);}catch(JSONException bad){return 0;}
    }
    static int season(String title)throws JSONException{
        return CatalogCore.call("anime.season",new JSONObject().put("title",title)).getInt("season");
    }
    static String page(boolean tv,int mode,int index){
        if(tv&&mode==3)return LIB+"/api/v1/anime/releases/latest?limit=28&page="+(index+1);
        String query=mode==0?"order=popularity&kind="+(tv?"tv":"movie"):
            "kind="+(tv?"tv":"movie")+"&status="+(tv&&mode==1?"ongoing&order=popularity":"released&order=aired_on");
        return SHIKI+"/api/animes?"+query+"&page="+(index+1)+"&limit=28&censored=true";
    }
    static int queryYear(String term){
        String q=term.trim();
        return q.matches("(?:19|20)[0-9]{2}")?Integer.parseInt(q):ReleaseFeed.queryYear(q);
    }
    static String searchUrl(String term)throws IOException{
        int year=queryYear(term);
        if(year!=0&&term.trim().equals(String.valueOf(year)))
            return SHIKI+"/api/animes?season="+year+"&order=popularity&limit=40&censored=true";
        String q=year==0?term.trim():term.trim().replaceFirst("\\s*\\(?\\d{4}\\)?$","").trim();
        if(q.isEmpty()||q.length()>150)throw new IOException();
        return SHIKI+"/api/animes?search="+URLEncoder.encode(q,"UTF-8").replace("+","%20")+
            "&limit=40&censored=true"+(year>0?"&season="+year:"");
    }
    // Retain the Android history schema. Only catalog fields may reach a saved Film.
    static List<Film> cards(JSONObject result)throws JSONException{
        JSONArray items=result.getJSONArray("items");
        List<Film> films=new ArrayList<>(items.length());
        for(int i=0;i<items.length();i++){
            JSONObject row=items.getJSONObject(i);
            JSONObject data=new JSONObject().put("id",row.getString("id")).put("name",row.getString("title"))
                .put("original",row.getString("original")).put("type",row.getBoolean("series")?"series":"movie")
                .put("year",row.getInt("year")).put("shiki",row.getInt("shiki"))
                .put("season",row.getInt("season")).put("episodes",row.getInt("episodes"))
                .put("genres",row.getJSONArray("genres")).put("poster",row.getString("poster"))
                .put("desc",row.getString("overview"));
            if(row.getInt("liberty")>0)data.put("liberty",row.getInt("liberty"));
            else data.put("animeKind",row.getString("kind")).put("imdbRating",row.getDouble("rating"));
            if(row.getInt("minutes")>0)data.put("minutes",row.getInt("minutes"));
            if(row.getInt("anime365")>0)data.put("anime365",row.getInt("anime365"));
            films.add(new Film(data));
        }
        return films;
    }
    static Film parseTitle(JSONObject row)throws JSONException{
        List<Film> items=parse(new JSONArray().put(row).toString(),false,0);
        return items.isEmpty()?null:items.get(0);
    }
    static List<Film> parse(String json,boolean updates,int year)throws JSONException{
        return cards(CatalogCore.call(updates?"anime.liberty":"anime.shiki",new JSONObject()
            .put("tv",true).put("body",json).put("latest",updates).put("year",year)));
    }
    private String read(String url)throws Exception{
        long wait=nextRequest-android.os.SystemClock.elapsedRealtime();
        if(wait>0)Thread.sleep(wait);
        nextRequest=android.os.SystemClock.elapsedRealtime()+700;
        return new String(Luch.get(url,3*1024*1024),StandardCharsets.UTF_8);
    }
    private List<Film> load(String url,boolean tv,int mode,int index,String term,int archiveYear,Luch.Answer<List<Film>> preview)throws Exception{
        if(url.startsWith(LIB+"/"))return VideoSearch.latest(read(url));
        int year=term.isEmpty()?archiveYear:queryYear(term);
        if(android.os.SystemClock.elapsedRealtime()>=tryPrimaryAfter){
            List<Film> primary=null;
            try{primary=parse(read(url),false,year);}
            catch(IOException|JSONException e){
                tryPrimaryAfter=android.os.SystemClock.elapsedRealtime()+TimeUnit.MINUTES.toMillis(10);
            }
            if(primary!=null)return russian.filter(primary,preview);
        }
        int current=Calendar.getInstance().get(Calendar.YEAR);
        String other=AnimeBackup.url(tv,mode,index,term,archiveYear,current);
        int exact=term.isEmpty()&&mode!=0&&!(tv&&mode==1)?current:year;
        return russian.filter(AnimeBackup.parse(read(other),exact,term.isEmpty()?(tv?"tv":"movie"):""),preview);
    }
    void list(boolean tv,int mode,int index,String term,int archiveYear,Luch.Answer<List<Film>> preview,Luch.Answer<List<Film>> done){
        String url;
        try{url=term.isEmpty()?page(tv,mode,index)+(archiveYear>0&&mode==0?"&season="+archiveYear:""):searchUrl(term);}
        catch(IOException e){app.ui.post(()->done.accept(null));return;}
        cached(url,()->load(url,tv,mode,index,term,archiveYear,rows->app.ui.post(()->preview.accept(rows))),done);
    }
    void videoSearch(String term,Luch.Answer<List<Film>> done){
        cached("video:"+term,()->VideoSearch.search(term),done);
    }
    private void cached(String url,Callable<List<Film>> load,Luch.Answer<List<Film>> done){
        List<Film> hit=pages.get(url);
        if(hit!=null&&android.os.SystemClock.elapsedRealtime()-fetched.get(url)<TimeUnit.MINUTES.toMillis(8)){
            app.ui.post(()->done.accept(hit));return;
        }
        if(!pending.first(url,done))return;
        worker.execute(()->{
            try{
                List<Film> rows=load.call();
                app.ui.post(()->{
                    pages.put(url,rows);fetched.keySet().retainAll(pages.keySet());
                    fetched.put(url,android.os.SystemClock.elapsedRealtime());
                    pending.finish(url,rows);
                });
            }catch(Exception e){app.ui.post(()->pending.finish(url,hit));}
        });
    }
    void detail(Film f,Luch.Answer<Film> done){
        int id=value(f,"shiki");
        if(id<=0||value(f,"anime365")>0||value(f,"liberty")>0||!f.desc.isEmpty()){done.accept(f);return;}
        Film cached=details.get(f.id);
        if(cached!=null){done.accept(cached);return;}
        if(!looking.first(f.id,done))return;
        worker.execute(()->{
            Film result=null;
            try{
                Film item=parseTitle(new JSONObject(read(SHIKI+"/api/animes/"+id)));
                if(item!=null&&item.id.equals(f.id)&&item.series==f.series&&item.year==f.year)result=item;
            }catch(Exception ignored){}
            Film found=result;
            app.ui.post(()->{
                if(found!=null)details.put(f.id,found);
                looking.finish(f.id,found==null?f:found);
            });
        });
    }
    void clear(){pages.clear();details.clear();fetched.clear();for(AnimeRoute route:AnimeRoute.values())route.clear(this);}
}
