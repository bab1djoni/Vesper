package tv.luch.cinema;

import android.app.Application;
import android.content.*;
import android.graphics.*;
import android.net.Uri;
import android.os.*;
import android.util.LruCache;
import android.widget.ImageView;
import java.io.*;
import java.lang.ref.WeakReference;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.util.*;
import java.util.concurrent.*;
import org.json.*;

public final class Luch extends Application {
    final RewindCache rewind=new RewindCache(this);
    final ReleaseFeed feed=new ReleaseFeed(this);
    final VideoProviders videos=new VideoProviders(EmbeddedStreams.launcher(this));
    final AnimeCatalog anime=new AnimeCatalog(this);
    private static final int PICTURE_SLOTS=3;
    final ExecutorService io=Executors.newFixedThreadPool(4), pictures=Executors.newFixedThreadPool(PICTURE_SLOTS);
    final Handler ui=new Handler(Looper.getMainLooper());
    final HashMap<String,Film> byId=new HashMap<>();
    final Map<String,List<Film>> pages=new LinkedHashMap<String,List<Film>>(24,.75f,true){
        protected boolean removeEldestEntry(Map.Entry<String,List<Film>> e){return size()>24;}
    };
    final LruCache<String,Bitmap> images=new LruCache<String,Bitmap>((int)Math.min(40*1024*1024,Runtime.getRuntime().maxMemory()/5)){
        protected int sizeOf(String key,Bitmap b){return b.getByteCount();}
    };
    final CinemaWeb cinema=new CinemaWeb(this);
    VideoSearchSession video;
    SharedPreferences prefs,streamsHistory;
    Typeface font,bold,display;
    int libraryVersion;
    // Keep local catalog jobs ordered and independent of slow provider downloads.
    private final Executor catalog=Executors.newSingleThreadExecutor();
    interface CatalogJob<T>{ T run()throws JSONException; }
    <T> void browse(CatalogJob<T> job,Answer<T> done){
        catalog.execute(()->{
            try{
                T result=job.run();
                ui.post(()->done.accept(result));
            }catch(JSONException failure){
                ui.post(()->done.accept(null));
            }
        });
    }

    @Override public void onCreate(){
        super.onCreate();
        CatalogCore.install(this);
        io.execute(rewind::initialize);
        prefs=getSharedPreferences("cinema",MODE_PRIVATE);
        streamsHistory=getSharedPreferences("stream_bookmarks",MODE_PRIVATE);
        font=type("onest",440);bold=type("onest",675);display=type("unbounded",710);
        for(String key:prefs.getAll().keySet()) if(key.startsWith("item:")){
            try{Film f=new Film(prefs.getString(key,""));byId.put(f.id,f);}catch(Exception ignored){}
        }
        io.execute(()->{
            File[] files=getCacheDir().listFiles();
            if(files!=null)for(File f:files)if(f.getName().startsWith("luch-transfer-")&&f.lastModified()<System.currentTimeMillis()-60000)cleanLegacyCache(f);
        });
    }
    private static void cleanLegacyCache(File file){
        try{
            if(new File(file.getParentFile().getCanonicalFile(),file.getName()).equals(file.getCanonicalFile())){
                File[] children=file.listFiles();
                if(children!=null)for(File child:children)cleanLegacyCache(child);
            }
            file.delete();
        }catch(IOException ignored){}
    }
    private Typeface type(String name,int weight){
        try{
            if(Build.VERSION.SDK_INT>=26)return new Typeface.Builder(getAssets(),"fonts/"+name+".ttf")
              .setFontVariationSettings("'wght' "+weight).build();
        }catch(Exception ignored){}
        return Typeface.create("sans-serif",weight>=600?Typeface.BOLD:Typeface.NORMAL);
    }
    @Override public void onTrimMemory(int level){
        super.onTrimMemory(level);
        if(level==TRIM_MEMORY_UI_HIDDEN){
            images.trimToSize(images.maxSize()/2);
        }else if(level>=TRIM_MEMORY_RUNNING_LOW){
            images.evictAll();
            if(level>=TRIM_MEMORY_BACKGROUND){pages.clear();cinema.details.clear();feed.clear();anime.clear();}
        }
    }
    int quality(){return prefs.getInt("quality",1080);}
    String provider(){return prefs.getString("provider","");}
    boolean available(Film f){return !f.media.isEmpty()||Source.accepts(prefs.getString("link:"+f.id,""));}
    boolean fav(Film f){return prefs.getLong("fav:"+f.id,0)>0;}
    void remember(Film f){
        byId.put(f.id,f);
        if(f.media.isEmpty()&&(fav(f)||prefs.contains("last:"+f.id)||prefs.contains("link:"+f.id)))persist(f);
    }
    void persist(Film f){if(f.media.isEmpty())prefs.edit().putString("item:"+f.id,f.json).apply();}
    private final PlaybackLibrary libraryLogic=new PlaybackLibrary(this);
    void toggle(Film f){
        remember(f);persist(f);
        if(PlaybackLibrary.toggleFavorite(f.id,fav(f)))prefs.edit().putLong("fav:"+f.id,System.currentTimeMillis()).apply();
        else prefs.edit().remove("fav:"+f.id).apply();
        libraryVersion++;
    }
    void played(String item,String id,long pos,long dur,boolean ended,String route){
        saveLocal(item,id,dur,route,PlaybackLibrary.progress(pos,dur,ended,false),null,null);
    }
    void saveLocal(String item,String id,long dur,String route,JSONObject update,String preference,String identity){
        if(!update.optBoolean("save"))return;
        useLocalClock(id,LocalStream.itemBase(item));
        if(!prefs.contains("last:"+id)&&byId.containsKey(id))persist(byId.get(id));
        long last=update.optLong("resume");
        SharedPreferences.Editor edit=prefs.edit().putLong("last:"+id,System.currentTimeMillis()).remove("hidden:"+id)
              .putString("route:"+id,route==null?"media":route).putString("ep:"+id,item)
              .putString("fileKey:"+LocalStream.itemBase(item),item)
              .putLong("pos:"+item,last).putLong("dur:"+item,dur).putBoolean("done:"+item,update.optBoolean("finished"));
        if(preference!=null&&identity!=null)
            edit.putString("directPick:"+item,preference).putString("directId:"+item,identity);
        edit.apply();
        libraryVersion++;
    }
    // The site owns its seek position. A visit with no available clock must
    // never replace a file position or masquerade as a known playback time.
    void webPlayed(String id,long pos,long dur,boolean ended){
        if(id==null||!byId.containsKey(id)||!PlaybackLibrary.progress(pos,dur,ended,true).optBoolean("save"))return;
        useLocalClock(id,id);
        if(!prefs.contains("last:"+id))persist(byId.get(id));
        SharedPreferences.Editor ed=prefs.edit().putLong("last:"+id,System.currentTimeMillis())
            .remove("hidden:"+id).putString("route:"+id,"site").putBoolean("webDone:"+id,ended);
        if(ended)ed.remove("webPos:"+id).remove("webDur:"+id);
        else if(pos>=0)ed.putLong("webPos:"+id,pos).putLong("webDur:"+id,Math.max(0,dur));
        ed.apply();libraryVersion++;
    }
    private void useLocalClock(String film,String item){
        if(streamsHistory.contains("active:"+film)||streamsHistory.contains("pick:"+item))
            streamsHistory.edit().remove("active:"+film).remove("pick:"+item).apply();
    }
    void streamed(String film,String item,String release,long pos,long dur,boolean ended){
        saveStream(film,item,release,dur,PlaybackLibrary.progress(pos,dur,ended,false));
    }
    void saveStream(String film,String item,String release,long dur,JSONObject update){
        if(!update.optBoolean("save"))return;
        long stamp=System.currentTimeMillis();
        String version=item+":"+release;
        SharedPreferences.Editor edit=streamsHistory.edit().putString("active:"+film,item).putLong("stamp:"+film,stamp)
            .putString("pick:"+item,release).putLong("pos:"+version,update.optLong("resume"))
            .putLong("dur:"+version,Math.max(0,dur)).putBoolean("done:"+version,update.optBoolean("finished"));
        String file=update.optString("file");
        if(!file.isEmpty())edit.putString("torrentFile:"+version,file);
        if(update.has("studio"))edit.putString("studio:"+version,update.optString("studio"))
            .putInt("track:"+version,update.optInt("track"));
        edit.apply();
        prefs.edit().putLong("last:"+film,stamp).remove("hidden:"+film).apply();
        libraryVersion++;
    }
    String streamPick(String key){return streamsHistory.getString("pick:"+key,"");}
    long streamPos(String key,String release){return streamsHistory.getLong("pos:"+key+":"+release,0);}
    String streamItem(Film f){return libraryLogic.bookmark(f).optString("item");}
    String route(Film f){return libraryLogic.bookmark(f).optString("route");}
    boolean fromSite(Film f){return "site".equals(route(f));}
    long webPos(String id){return prefs.getLong("webPos:"+id,0);}
    long resumePos(Film f){return libraryLogic.bookmark(f).optLong("position");}
    String mediaKey(String base){return prefs.getString("fileKey:"+base,base);}
    long mediaPos(String base){
        String pick=streamPick(base);
        return pick.isEmpty()?pos(mediaKey(base)):streamPos(base,pick);
    }
    boolean episodeDone(String base){
        String pick=streamPick(base);
        return pick.isEmpty()?prefs.getBoolean("done:"+mediaKey(base),false):
                streamsHistory.getBoolean("done:"+base+":"+pick,false);
    }
    void hideHistory(Film f){
        prefs.edit().putBoolean("hidden:"+f.id,true).apply();libraryVersion++;
    }
    void resetHistory(Film f){
        SharedPreferences.Editor remote=streamsHistory.edit();
        for(String key:HistoryKeys.matching(streamsHistory.getAll().keySet(),f.id,true))remote.remove(key);
        remote.apply();
        SharedPreferences.Editor ed=prefs.edit();
        for(String key:HistoryKeys.matching(prefs.getAll().keySet(),f.id,false))ed.remove(key);
        ed.apply();libraryVersion++;
    }
    String episode(Film f){return prefs.getString("ep:"+f.id,f.id);}
    boolean watched(Film f){return libraryLogic.bookmark(f).optBoolean("finished");}
    long pos(String id){return prefs.getLong("pos:"+id,0);}
    float fraction(Film f){return (float)libraryLogic.bookmark(f).optDouble("fraction",0);}
    ArrayList<Film> library(String prefix,boolean resume){return libraryLogic.list(prefix,resume);}
    static String time(long millis){
        int total=(int)Math.max(0,millis/1000);
        return String.format(Locale.ROOT,total>=3600?"%d:%02d:%02d":"%2$d:%3$02d",total/3600,total/60%60,total%60);
    }
    static byte[] read(InputStream is,int limit)throws IOException{
        if(is==null)throw new IOException("Нет данных");
        try(InputStream input=is;ByteArrayOutputStream out=new ByteArrayOutputStream()){
            byte[] buf=new byte[16384];int n;
            while((n=input.read(buf))!=-1){
                if(n+out.size()>limit)throw new IOException("Файл слишком большой");
                out.write(buf,0,n);
            }
            return out.toByteArray();
        }
    }
    private static HttpURLConnection connection(String uri)throws IOException{
        URL url=new URL(uri);
        if(!"https".equals(url.getProtocol())||url.getUserInfo()!=null)throw new IOException("Нужен адрес HTTPS");
        HttpURLConnection conn=(HttpURLConnection)url.openConnection();
        conn.setConnectTimeout(7000);conn.setReadTimeout(11000);
        conn.setRequestProperty("User-Agent",uri.startsWith(AnimeCatalog.SHIKI+"/")||uri.startsWith(AnimeCatalog.LIB+"/")||uri.startsWith(AnimeBackup.SITE+"/")?"VesperTV/"+BuildConfig.VERSION_NAME+" Android TV":"VesperTV/"+BuildConfig.VERSION_NAME+" Android");
        return conn;
    }
    static byte[] get(String uri,int max)throws IOException{
        HttpURLConnection conn=connection(uri);
        try {
            int code=conn.getResponseCode();
            if(code<200||code>299)throw new IOException("Сервер ответил "+code);
            return read(conn.getInputStream(),max);
        }finally{conn.disconnect();}
    }
    interface Answer<T> {void accept(T result);}
    // Both registration and delivery run on the UI thread. Clear the entry
    // before notifying observers so a retry can start from inside a callback.
    static final class Requests<T>{
        private final Map<String,List<Answer<T>>> pending=new HashMap<>();
        boolean first(String key,Answer<T> callback){
            List<Answer<T>> group=pending.get(key);
            if(group==null){group=new ArrayList<>();pending.put(key,group);}
            group.add(callback);
            return group.size()==1;
        }
        void finish(String key,T result){
            for(Answer<T> callback:pending.remove(key))callback.accept(result);
        }
    }
    final Requests<List<Film>> listings=new Requests<>();
    void json(String url,Answer<JSONObject> done){
        io.execute(()->{
            try{
                JSONObject obj=new JSONObject(new String(get(url,5*1024*1024),StandardCharsets.UTF_8));
                ui.post(()->done.accept(obj));
            }catch(Exception e){ui.post(()->done.accept(null));}
        });
    }
    void streams(String key,boolean series,Answer<List<Source>> done){
        String link=prefs.getString("link:"+key,"");
        if(Source.accepts(link)){ done.accept(Collections.singletonList(new Source(link,"Мой источник",0,-1)));return; }
        if(provider().isEmpty()){ done.accept(new ArrayList<>());return; }
        String endpoint=provider()+"/stream/"+(series?"series":"movie")+"/"+Uri.encode(key,":")+".json";
        json(endpoint,obj->done.accept(obj==null?null:Source.unpack(obj)));
    }
    // Only the main thread touches views and the pending queues.
    private final Map<String,ArtJob> pending=new HashMap<>();
    private final ArrayDeque<ArtJob> downloads=new ArrayDeque<>();
    private final Set<String> upcoming=new HashSet<>();
    void preparePosters(List<Film> films,int start,int count){
        upcoming.clear();
        for(int i=start;i<Math.min(films.size(),start+count);i++){
            String uri=feed.poster(films.get(i)),key="p"+uri;
            if(uri.isEmpty()||images.get(key)!=null)continue;
            upcoming.add(key);
            if(pending.containsKey(key))continue;
            ArtJob job=new ArtJob(uri,key,false);
            pending.put(key,job);
            localArt.execute(job::local);
        }
    }
    private final ExecutorService localArt=Executors.newSingleThreadExecutor();
    private final CoverCache covers=new CoverCache(this);
    private final PosterSource posterSource=new PosterSource();
    private int downloading;

    void releaseBackdrops(){
        // Keep the small grid images for the trip back from the player.
        for(String key:images.snapshot().keySet())if(key.startsWith("w"))images.remove(key);
    }
    boolean cachedBackdrop(String uri){return images.get("w"+uri)!=null;}
    static void clearArt(ImageView target){
        target.animate().cancel();target.setAlpha(1f);
        target.setTag(R.id.poster_failure,null);
        target.setTag(null);target.setImageDrawable(null);
    }
    // A recycled card clears its failure handler along with its image.
    void poster(ImageView target,Film film,String uri){
        art(target,uri,false);
        if(uri.isEmpty()||!ReleaseFeed.owns(film)||!ReleaseIndex.poster(uri).isEmpty()
            ||target.getDrawable()!=null)return;
        Runnable retry=()->feed.requestReleasePoster(film,other->{
            if(!other.isEmpty()&&target.isAttachedToWindow()&&uri.equals(target.getTag()))
                art(target,other,false);
        });
        target.setTag(R.id.poster_failure,retry);
    }
    void art(ImageView target,String uri,boolean wide){
        clearArt(target);
        target.setTag(uri);
        if(uri.isEmpty())return;
        String key=(wide?"w":"p")+uri;
        Bitmap hit=images.get(key);
        if(hit!=null){target.setImageBitmap(hit);return;}
        ArtJob job=pending.get(key);
        if(job==null){
            job=new ArtJob(uri,key,wide);
            pending.put(key,job);
            localArt.execute(job::local);
        }
        for(WeakReference<ImageView> ref:job.targets)if(ref.get()==target)return;
        job.targets.add(new WeakReference<>(target));
    }
    private void pump(){
        // Recheck interest at the moment a network slot is free. Paging past a
        // grid must not put its remaining covers ahead of the visible ones.
        while(downloading<PICTURE_SLOTS&&!downloads.isEmpty()){
            ArtJob job=downloads.peekFirst();
            for(ArtJob next:downloads)if(next.wanted()){job=next;break;}
            boolean ahead=!job.wanted()&&upcoming.contains(job.key);
            if(ahead&&downloading>=PICTURE_SLOTS-1)return;
            downloads.remove(job);
            if(!ahead&&!job.wanted()){pending.remove(job.key);continue;}
            downloading++;
            pictures.execute(job::download);
        }
    }
    private final class ArtJob {
        final String uri,key;
        final boolean wide;
        final List<WeakReference<ImageView>> targets=new ArrayList<>();
        File entry;
        ArtJob(String uri,String key,boolean wide){this.uri=uri;this.key=key;this.wide=wide;}
        boolean wanted(){
            for(WeakReference<ImageView> ref:targets){
                ImageView v=ref.get();
                if(v!=null&&v.isAttachedToWindow()&&uri.equals(v.getTag()))return true;
            }
            return false;
        }
        void local(){
            Bitmap image=null;
            try{
                entry=covers.entry(uri);
                if(CoverCache.fresh(entry)){
                    BitmapFactory.Options opts=new BitmapFactory.Options();
                    opts.inJustDecodeBounds=true;
                    BitmapFactory.decodeFile(entry.getPath(),opts);
                    if(sample(opts,wide))image=BitmapFactory.decodeFile(entry.getPath(),opts);
                }
            }catch(RuntimeException ignored){}
            if(image!=null)deliver(image,false);
            else ui.postDelayed(()->{
                if(wide)downloads.addFirst(this);else downloads.addLast(this);
                pump();
            },wide?80:30);
        }
        byte[] cachedBytes;
        void download(){
            Bitmap ready=null;
            try{
                ready=posterSource.fetch(uri,System.nanoTime(),this::fetchImage);
            }catch(RuntimeException|IOException ignored){}
            deliver(ready,true);
            if(cachedBytes!=null){
                covers.save(entry,cachedBytes);
                cachedBytes=null;
            }
        }
        private Bitmap fetchImage(String url)throws IOException{
            boolean tmdb=!ReleaseIndex.poster(uri).isEmpty();
            if(tmdb&&url.equals(uri)&&!PosterSource.external(InetAddress.getAllByName("image.tmdb.org")))
                throw new UnknownHostException("Недоступен сервер постеров");
            HttpURLConnection conn=connection(url);
            try{
                if(tmdb){
                    conn.setInstanceFollowRedirects(false);
                    conn.setConnectTimeout(2500);conn.setReadTimeout(4000);
                }
                if(conn.getResponseCode()!=200)return null;
                if(tmdb){
                    String type=conn.getContentType();
                    if(type==null||!type.toLowerCase(Locale.ROOT).startsWith("image/"))return null;
                }
                int max=tmdb?2*1024*1024:6*1024*1024;
                int length=conn.getContentLength();
                if(length>max)throw new IOException("Слишком большое изображение");
                byte[] data;
                if(length>0&&conn.getContentEncoding()==null){
                    data=new byte[length];
                    try(DataInputStream s=new DataInputStream(conn.getInputStream())){s.readFully(data);}
                }else data=read(conn.getInputStream(),max);
                BitmapFactory.Options opts=new BitmapFactory.Options();
                opts.inJustDecodeBounds=true;
                BitmapFactory.decodeByteArray(data,0,data.length,opts);
                Bitmap image=sample(opts,wide)?BitmapFactory.decodeByteArray(data,0,data.length,opts):null;
                if(entry!=null&&image!=null&&CoverCache.storable(conn,url))cachedBytes=data;
                return image;
            }finally{conn.disconnect();}
        }
        void deliver(Bitmap ready,boolean network){
            ui.post(()->{
                pending.remove(key);
                if(ready!=null&&(!wide||wanted()))images.put(key,ready);
                for(WeakReference<ImageView> ref:targets){
                    ImageView dest=ref.get();
                    if(dest==null||!uri.equals(dest.getTag()))continue;
                    dest.setImageBitmap(ready);
                    Object retry=dest.getTag(R.id.poster_failure);
                    dest.setTag(R.id.poster_failure,null);
                    if(ready==null&&retry instanceof Runnable action&&dest.isShown())action.run();
                    if(wide&&ready!=null&&dest.isAttachedToWindow()&&!Boolean.TRUE.equals(dest.getTag(R.id.skip_fade))){
                        dest.setAlpha(0f);dest.animate().alpha(1).setDuration(180).start();
                    }
                }
                if(network){downloading--;pump();}
            });
        }
    }
    private static boolean sample(BitmapFactory.Options o,boolean wide){
        if(o.outWidth<=0||o.outHeight<=0||o.outWidth>9000||o.outHeight>9000)return false;
        o.inJustDecodeBounds=false;o.inSampleSize=1;
        while(o.outWidth/o.inSampleSize>(wide?2130:470)||o.outHeight/o.inSampleSize>(wide?1280:680))o.inSampleSize*=2;
        return true;
    }
}
