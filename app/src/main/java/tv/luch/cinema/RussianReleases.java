package tv.luch.cinema;

import java.io.*;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.util.*;
import java.util.concurrent.*;
import org.json.*;
import static tv.luch.cinema.AnimeCatalog.*;

/** Public credits only. Never fetch the player, keep its URLs or start a torrent. */
final class RussianReleases {
    interface Read { JSONArray get(String path)throws Exception; }
    private static final class Check {
        final boolean ok;
        final long expires;
        Check(boolean ok){this.ok=ok;expires=System.nanoTime()+TimeUnit.SECONDS.toNanos(CatalogPlan.limit(ok?"positiveSeconds":"negativeSeconds"));}
    }
    private final Read read;
    private final ExecutorService pool=Executors.newFixedThreadPool(2);
    private final Map<String,Check> checked=new LinkedHashMap<String,Check>(128,.75f,true){
        protected boolean removeEldestEntry(Map.Entry<String,Check> e){return size()>CatalogPlan.limit("creditsLimit");}
    };
    RussianReleases(){this(RussianReleases::get);}
    RussianReleases(Read read){this.read=read;}
    private static JSONArray get(String path)throws Exception{
        HttpURLConnection c=(HttpURLConnection)new URL(AnimeBackup.SITE+"/api/"+path).openConnection();
        c.setConnectTimeout(CatalogPlan.limit("creditConnectMs"));c.setReadTimeout(CatalogPlan.limit("creditReadMs"));c.setInstanceFollowRedirects(false);
        c.setRequestProperty("User-Agent","VesperTV/"+BuildConfig.VERSION_NAME+" Android TV");
        try{
            if(c.getResponseCode()!=200)throw new IOException();
            return new JSONObject(new String(Luch.read(c.getInputStream(),2048*1024),StandardCharsets.UTF_8)).getJSONArray("data");
        }finally{c.disconnect();}
    }
    private static String kind(Film f){
        try{return new JSONObject(f.json).getString("animeKind");}catch(JSONException e){return "";}
    }
    private static JSONObject credits(Film f,JSONArray rows)throws JSONException{
        return new JSONObject().put("tv",true).put("body",rows).put("shiki",value(f,"shiki"))
            .put("year",f.year).put("kind",kind(f)).put("series",f.series).put("episodes",value(f,"episodes"));
    }
    static boolean confirmed(Film f,int id,JSONArray rows)throws JSONException{
        return CatalogCore.call("anime.voices",credits(f,rows).put("seriesId",id)).getBoolean("confirmed");
    }
    boolean verify(Film f)throws Exception{
        String key=f.id+"/"+f.year+"/"+kind(f)+"/"+value(f,"episodes");
        synchronized(checked){
            Check hit=checked.get(key);
            if(hit!=null&&System.nanoTime()-hit.expires<0)return hit.ok;
        }
        int id=value(f,"anime365");
        if(id<=0){
            JSONArray matches=read.get(CatalogPlan.detail(value(f,"shiki"),"series"));
            id=CatalogCore.call("anime.series",credits(f,matches)).getInt("seriesId");
        }
        boolean ok=id>0&&confirmed(f,id,read.get(CatalogPlan.voices(id,f.series)));
        synchronized(checked){
            checked.put(key,new Check(ok));
        }
        return ok;
    }
    List<Film> filter(List<Film> candidates,Luch.Answer<List<Film>> preview)throws Exception{
        List<Film> result=new ArrayList<>();
        int errors=0,shown=0;
        // Submit only two at a time so an unavailable service cannot queue a whole page.
        long deadline=System.nanoTime()+TimeUnit.SECONDS.toNanos(CatalogPlan.limit("deadlineSeconds"));
        for(int i=0;i<candidates.size();i+=2){
            Film a=candidates.get(i),b=i+1<candidates.size()?candidates.get(i+1):null;
            Future<Boolean> first=pool.submit(()->verify(a));
            Future<Boolean> second=b==null?null:pool.submit(()->verify(b));
            try{if(first.get())result.add(a);}catch(ExecutionException e){errors++;}
            try{if(second!=null&&second.get())result.add(b);}catch(ExecutionException e){errors++;}
            if(i+2<candidates.size()&&(shown==0&&!result.isEmpty()||result.size()>=shown+CatalogPlan.limit("previewRows"))){
                preview.accept(new ArrayList<>(result));
                shown=result.size();
            }
            if(errors>=CatalogPlan.limit("maxErrors")||i+2<candidates.size()&&System.nanoTime()>deadline)throw new IOException();
        }
        if(result.isEmpty()&&errors>0)throw new IOException();
        return result;
    }
}