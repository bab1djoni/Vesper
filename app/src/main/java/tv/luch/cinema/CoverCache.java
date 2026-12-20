package tv.luch.cinema;

import android.content.Context;
import java.io.File;
import java.net.HttpURLConnection;
import java.nio.charset.StandardCharsets;
import java.util.Locale;
import org.json.JSONObject;

/** Android supplies the cache directory, HTTP response policy and decoder. */
final class CoverCache {
    private final Context app;
    CoverCache(Context app){this.app=app;}

    static boolean publicImage(String uri){
        return uri!=null&&PlaybackCore.call("poster.public","url",uri).optBoolean("allowed");
    }
    static final class Entry {
        final String path;
        final byte[] metadata;
        Entry(JSONObject response,String directory,String uri){
            path=response.optBoolean("fresh")?response.optString("path"):null;
            metadata=PlaybackCore.fields("directory",directory,"url",uri).toString().getBytes(StandardCharsets.UTF_8);
        }
        void save(byte[] bytes){PlaybackCore.storePoster(metadata,bytes);}
    }
    Entry entry(String uri){
        File root=app.getCacheDir();
        if(root==null||uri==null)return null;
        String directory=root.getAbsolutePath();
        JSONObject response=PlaybackCore.call("poster.lookup","directory",directory,"url",uri);
        return response.has("path")?new Entry(response,directory,uri):null;
    }
    static boolean storable(HttpURLConnection connection,String uri){
        if(!uri.equals(connection.getURL().toString()))return false;
        String control=connection.getHeaderField("Cache-Control");
        if(control==null)return true;
        String policy=control.toLowerCase(Locale.ROOT);
        return !policy.contains("no-store")&&!policy.contains("private")&&!policy.contains("no-cache")
            &&!policy.contains("max-age=0");
    }
}
