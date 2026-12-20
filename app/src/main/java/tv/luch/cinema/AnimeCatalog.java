package tv.luch.cinema;

import java.io.*;
import java.util.*;
import java.util.concurrent.*;
import java.nio.charset.StandardCharsets;
import org.json.*;

/** One Shikimori entry is one film or season. Video links never enter a Film. */
final class AnimeCatalog {
    static final String SHIKI="https://shikimori.io";
    static final String LIB="https://api.anilibria.app";
    static final String[] SERIES={"Популярное","Сейчас выходят","Новинки","Новые серии"};
    static final String[] MOVIES={"Популярное","Новинки"};
    private final Luch app;
    private final Executor worker=Executors.newSingleThreadExecutor();
    private final Luch.Requests<List<Film>> pending=new Luch.Requests<>();
    private final CatalogCache<List<Film>> pages=new CatalogCache<>("anime",CatalogPlan.limit("pageLimit"));
    private final CatalogCache<Film> details=new CatalogCache<>("Detail",CatalogPlan.limit("detailsLimit"));
    private final Luch.Requests<Film> looking=new Luch.Requests<>();
    private long nextRequest;
    private volatile long tryPrimaryAfter;
    private final RussianReleases russian=new RussianReleases();
    final AniLiberty online;
    final VideoProviders videos;
    AnimeCatalog(Luch app){
        this.app=app;
        videos=app.videos;
        online=new AniLiberty(app.providers);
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
        return CatalogPlan.anime(tv,mode,index,null,0).primary;
    }
    static int queryYear(String term){return new CatalogCore.Query(term,true).year;}
    static String searchUrl(String term)throws IOException{
        CatalogPlan plan=CatalogPlan.anime(false,0,0,new CatalogCore.Query(term,true),0);
        if(plan.primary.isEmpty())throw new IOException();
        return plan.primary;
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
        nextRequest=android.os.SystemClock.elapsedRealtime()+CatalogPlan.limit("spacingMs");
        return new String(Luch.get(url,3*1024*1024),StandardCharsets.UTF_8);
    }
    private static final class Page {
        final String key;
        final List<Film> rows;
        Page(String key,List<Film> rows){this.key=key;this.rows=rows;}
    }
    private JSONObject route(CatalogPlan plan,boolean failed){
        return plan.route(android.os.SystemClock.elapsedRealtime(),tryPrimaryAfter,failed);
    }
    private Page load(CatalogPlan plan,Luch.Answer<List<Film>> preview)throws Exception{
        // Another queued page may have failed since the UI checked the cache.
        JSONObject choice=route(plan,false);
        String url=choice.getString("url");
        if("latest".equals(choice.getString("source")))return new Page(url,VideoSearch.latest(read(url)));
        List<Film> candidates=null;
        if("primary".equals(choice.getString("source"))){
            try{candidates=parse(read(url),false,plan.year);}
            catch(IOException|JSONException failure){
                choice=route(plan,true);
                tryPrimaryAfter=choice.getLong("retryAt");
                url=choice.getString("url");
            }
        }
        if(candidates==null)candidates=AnimeBackup.parse(read(url),plan.exact,plan.type);
        return new Page(url,russian.filter(candidates,preview));
    }
    void list(boolean tv,int mode,int index,CatalogCore.Query term,int archiveYear,Luch.Answer<List<Film>> preview,Luch.Answer<List<Film>> done){
        CatalogPlan plan=CatalogPlan.anime(tv,mode,index,term,archiveYear);
        if(plan.primary.isEmpty()){app.ui.post(()->done.accept(null));return;}
        String key=route(plan,false).optString("url");
        cached(plan.primary,key,()->{
            if(term==null&&mode!=0)return load(plan,rows->app.ui.post(()->preview.accept(rows)));
            Future<List<Film>> extra=app.io.submit(()->videos.animeCatalog(term,tv,index+1,archiveYear));
            List<Film> items=new ArrayList<>();
            String loadedKey=key;
            Exception failure=null;
            try{
                Page page=load(plan,rows->app.ui.post(()->preview.accept(rows)));
                loadedKey=page.key;
                items.addAll(page.rows);
            }catch(IOException|JSONException e){failure=e;}
            try{
                items.addAll(extra.get(6,TimeUnit.SECONDS));
            }catch(ExecutionException|TimeoutException e){extra.cancel(true);}
            if(items.isEmpty()&&failure!=null)throw failure;
            return new Page(loadedKey,CombinedCatalog.unique(items));
        },done);
    }
    void videoSearch(CatalogCore.Query term,Luch.Answer<List<Film>> done){
        String key="video:"+term.title+"|"+term.year;
        cached(key,key,()->new Page(key,VideoSearch.search(term)),done);
    }
    private void cached(String request,String key,Callable<Page> load,Luch.Answer<List<Film>> done){
        List<Film> hit=pages.get(key);
        if(hit!=null){
            app.ui.post(()->done.accept(hit));return;
        }
        if(!pending.first(request,done))return;
        worker.execute(()->{
            try{
                Page page=load.call();
                app.ui.post(()->{
                    pages.put(page.key,page.rows);
                    pending.finish(request,page.rows);
                });
            }catch(Exception e){app.ui.post(()->{
                List<Film> stale=pages.offline(key);
                pending.finish(request,stale!=null?stale:pages.offline(request));
            });}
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
                Film item=parseTitle(new JSONObject(read(CatalogPlan.detail(id,"shiki"))));
                if(item!=null&&item.id.equals(f.id)&&item.series==f.series&&item.year==f.year)result=item;
            }catch(Exception ignored){}
            Film found=result;
            app.ui.post(()->{
                if(found!=null)details.put(f.id,found);
                looking.finish(f.id,found==null?f:found);
            });
        });
    }
    void clear(){pages.clear();details.clear();for(AnimeRoute route:AnimeRoute.values())route.clear(this);}
}
