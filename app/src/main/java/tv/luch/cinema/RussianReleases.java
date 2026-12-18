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
        Check(boolean ok){this.ok=ok;expires=System.nanoTime()+TimeUnit.MINUTES.toNanos(ok?40:8);}
    }
    private final Read read;
    private final ExecutorService pool=Executors.newFixedThreadPool(2);
    private final Map<String,Check> checked=new LinkedHashMap<String,Check>(128,.75f,true){
        protected boolean removeEldestEntry(Map.Entry<String,Check> e){return size()>512;}
    };
    RussianReleases(){this(RussianReleases::get);}
    RussianReleases(Read read){this.read=read;}
    private static JSONArray get(String path)throws Exception{
        HttpURLConnection c=(HttpURLConnection)new URL(AnimeBackup.SITE+"/api/"+path).openConnection();
        c.setConnectTimeout(2200);c.setReadTimeout(3000);c.setInstanceFollowRedirects(false);
        c.setRequestProperty("User-Agent","VesperTV/"+BuildConfig.VERSION_NAME+" Android TV");
        try{
            if(c.getResponseCode()!=200)throw new IOException();
            return new JSONObject(new String(Luch.read(c.getInputStream(),2048*1024),StandardCharsets.UTF_8)).getJSONArray("data");
        }finally{c.disconnect();}
    }
    static boolean enough(boolean series,int episodes){return series?episodes>=2:episodes==1;}
    private static boolean same(Film f,JSONObject r,int id){
        return r!=null&&id>0&&r.optInt("id")==id&&r.optInt("isActive")==1&&r.optInt("isHentai",1)==0
            &&r.optInt("myAnimeListId")==value(f,"shiki")&&r.optInt("year")==f.year
            &&text(r,"type").equals(kind(f));
    }
    private static String kind(Film f){
        try{return new JSONObject(f.json).getString("animeKind");}catch(JSONException e){return "";}
    }
    static boolean confirmed(Film f,int id,JSONArray rows){
        int max=value(f,"episodes"),first=0;
        if(!enough(f.series,max)||value(f,"shiki")<=0)return false;
        for(int i=0;i<rows.length();i++){
            JSONObject t=rows.optJSONObject(i);
            if(t==null||t.optInt("isActive")!=1||!"voiceRu".equals(text(t,"type"))
                ||!"ru".equals(text(t,"typeLang"))||!"voice".equals(text(t,"typeKind"))
                ||t.optInt("seriesId")!=id||!same(f,t.optJSONObject("series"),id))continue;
            JSONObject ep=t.optJSONObject("episode");
            if(ep==null||ep.optInt("id")<=0||ep.optInt("id")!=t.optInt("episodeId")||ep.optInt("seriesId")!=id
                ||ep.optInt("isActive")!=1||!kind(f).equals(text(ep,"episodeType")))continue;
            int n=ep.optInt("episodeInt");
            if(n<1||n>max||n!=ep.optDouble("episodeInt",-1))continue;
            if(!f.series||first!=0&&first!=n)return true;
            first=n;
        }
        return false;
    }
    boolean verify(Film f)throws Exception{
        String key=f.id+"/"+f.year+"/"+kind(f)+"/"+value(f,"episodes");
        synchronized(checked){
            Check hit=checked.get(key);
            if(hit!=null&&System.nanoTime()-hit.expires<0)return hit.ok;
        }
        int id=value(f,"anime365");
        if(id<=0){
            JSONArray matches=read.get("series?myAnimeListId="+value(f,"shiki")+"&isHentai=0&limit=2");
            for(int i=0;i<matches.length();i++){
                JSONObject r=matches.optJSONObject(i);
                if(r!=null&&same(f,r,r.optInt("id"))){id=r.optInt("id");break;}
            }
        }
        boolean ok=id>0&&confirmed(f,id,read.get("translations?type=voiceRu&seriesId="+id+"&limit="+(f.series?20:5)));
        synchronized(checked){
            checked.put(key,new Check(ok));
        }
        return ok;
    }
    List<Film> filter(List<Film> candidates,Luch.Answer<List<Film>> preview)throws Exception{
        List<Film> result=new ArrayList<>();
        int errors=0,shown=0;
        // Submit only two at a time so an unavailable service cannot queue a whole page.
        long deadline=System.nanoTime()+TimeUnit.SECONDS.toNanos(12);
        for(int i=0;i<candidates.size();i+=2){
            Film a=candidates.get(i),b=i+1<candidates.size()?candidates.get(i+1):null;
            Future<Boolean> first=pool.submit(()->verify(a));
            Future<Boolean> second=b==null?null:pool.submit(()->verify(b));
            try{if(first.get())result.add(a);}catch(ExecutionException e){errors++;}
            try{if(second!=null&&second.get())result.add(b);}catch(ExecutionException e){errors++;}
            if(i+2<candidates.size()&&(shown==0&&!result.isEmpty()||result.size()>=shown+8)){
                preview.accept(new ArrayList<>(result));
                shown=result.size();
            }
            if(errors>=3||i+2<candidates.size()&&System.nanoTime()>deadline)throw new IOException();
        }
        if(result.isEmpty()&&errors>0)throw new IOException();
        return result;
    }
}