package tv.luch.cinema;

import android.content.Context;
import java.io.*;
import java.net.HttpURLConnection;
import java.util.*;
import java.util.regex.Pattern;

/** Compressed public catalogue images only. All calls run on background threads. */
final class CoverCache {
    private static final long BUDGET=16L*1024*1024, LIFETIME=3L*24*60*60*1000;
    private static final int COUNT=200, MAX_ENTRY=2*1024*1024;
    private static final Pattern PUBLIC=Pattern.compile("https://(?:"+
        "smotret-anime\\.org/posters/[0-9]{1,10}\\.[0-9]{1,20}\\.(?:jpg|jpeg|png|webp)|"+
        "shikimori\\.io/(?:system/animes/original/[0-9]{1,10}|uploads/poster/animes/[0-9]{1,9}/main(?:_alt)?-[a-f0-9]{32})\\.(?:jpg|jpeg|png|webp)|"+
        "aniliberty\\.top/storage/releases/posters/[0-9]{1,10}/[A-Za-z0-9_-]{1,95}\\.(?:jpg|webp|png)|"+
        "image\\.tmdb\\.org/t/p/(?:w92|w154|w185|w342|w500|w780|original)/[A-Za-z0-9_-]{1,90}\\.(?:jpg|png|webp)|"+
        "img[1-4]\\."+CatalogContract.WEB+"pic\\.com/images/film_[0-9]{2,4}/[0-9]{1,8}/[0-9]{1,12}\\.jpg|"+
        "img-vibio\\.img"+CatalogContract.WEB+"\\.video/[0-9]{1,8}/[0-9]{1,12}/frame[0-9]{1,8}\\.jpg)");
    private final Context app;
    private final LinkedHashMap<File,Long> sizes=new LinkedHashMap<>();
    private boolean indexed;
    private long total;

    CoverCache(Context app){this.app=app;}

    static boolean publicImage(String uri){return uri!=null&&uri.length()<=180&&PUBLIC.matcher(uri).matches();}
    File entry(String uri){
        if(!publicImage(uri))return null;
        File root=app.getCacheDir();
        if(root==null)return null;
        // The entire URL is allowlisted, with no userinfo, query, port, or fragment.
        return new File(new File(root,"covers-v1"),uri.substring(8).replace('/','_'));
    }
    static boolean storable(HttpURLConnection connection,String uri){
        if(!uri.equals(connection.getURL().toString()))return false;
        String control=connection.getHeaderField("Cache-Control");
        if(control==null)return true;
        String policy=control.toLowerCase(Locale.ROOT);
        return !policy.contains("no-store")&&!policy.contains("private")&&!policy.contains("no-cache")
            &&!policy.contains("max-age=0");
    }
    static boolean fresh(File file){
        if(file==null)return false;
        long age=System.currentTimeMillis()-file.lastModified();
        return age>=0&&age<LIFETIME&&file.length()>0&&file.length()<=MAX_ENTRY;
    }
    // Index once, on first write. The UI never waits for this lock.
    private void index(File root){
        File[] entries=root.listFiles();
        if(entries==null)return;
        Arrays.sort(entries,(a,b)->Long.compare(a.lastModified(),b.lastModified()));
        for(File f:entries){
            if(f.getName().endsWith(".tmp")||!fresh(f)){f.delete();continue;}
            long bytes=f.length();
            sizes.put(f,bytes);total+=bytes;
        }
        indexed=true;
    }
    synchronized void save(File file,byte[] image){
        if(file==null||image.length>MAX_ENTRY)return;
        File temp=null;
        try{
            File root=file.getParentFile();
            if(root==null||(!root.isDirectory()&&!root.mkdirs()))return;
            if(!indexed)index(root);
            if(!indexed)return;
            temp=File.createTempFile("cover",".tmp",root);
            try(FileOutputStream stream=new FileOutputStream(temp)){stream.write(image);}
            if(!temp.renameTo(file))return;
            temp=null;
            Long old=sizes.remove(file);
            if(old!=null)total-=old;
            sizes.put(file,(long)image.length);total+=image.length;
            Iterator<Map.Entry<File,Long>> entries=sizes.entrySet().iterator();
            while((total>BUDGET||sizes.size()>COUNT)&&entries.hasNext()){
                Map.Entry<File,Long> e=entries.next();
                if(e.getKey().delete()||!e.getKey().exists()){total-=e.getValue();entries.remove();}
            }
        }catch(IOException|SecurityException ignored){
            // A full cache must not prevent playback.
        }finally{if(temp!=null)temp.delete();}
    }
}
