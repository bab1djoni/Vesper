package tv.luch.cinema;

import android.app.ActivityManager;
import android.content.Context;
import android.util.Base64;
import androidx.media3.common.C;
import androidx.media3.common.MediaItem;
import androidx.media3.common.MimeTypes;
import androidx.media3.common.util.Util;
import androidx.media3.database.StandaloneDatabaseProvider;
import androidx.media3.datasource.*;
import androidx.media3.datasource.cache.*;
import androidx.media3.exoplayer.DefaultLoadControl;
import androidx.media3.exoplayer.hls.HlsMediaSource;
import androidx.media3.exoplayer.source.*;
import org.json.JSONObject;
import java.io.File;
import java.nio.charset.StandardCharsets;
import java.security.*;

@androidx.annotation.OptIn(markerClass=androidx.media3.common.util.UnstableApi.class)
final class RewindCache {
    private final Context context;
    private volatile SimpleCache disk;

    RewindCache(Context context){this.context=context;}

    private JSONObject policy(){
        ActivityManager manager=(ActivityManager)context.getSystemService(Context.ACTIVITY_SERVICE);
        return PlaybackCore.call("downloads.cache","tv",true,"free",context.getCacheDir().getUsableSpace(),
            "lowRam",manager.isLowRamDevice(),"heapMiB",manager.getMemoryClass());
    }

    long capacity(){return policy().optLong("capacity");}

    void initialize(){
        File directory=new File(context.getCacheDir(),"rewind");
        long budget=Math.min(capacity(),128L<<20);
        if(budget<=0)return;
        try{
            SimpleCache cache=new SimpleCache(directory,new LeastRecentlyUsedCacheEvictor(budget),
                new StandaloneDatabaseProvider(context));
            try{
                cache.checkInitialization();
                disk=cache;
            }catch(Cache.CacheException e){cache.release();}
        }catch(RuntimeException ignored){
            // Playback can continue with the in-memory back buffer alone.
        }
    }

    DefaultLoadControl buffers(){
        JSONObject p=policy();
        return new DefaultLoadControl.Builder()
            .setBufferDurationsMs(p.optInt("minMs"),p.optInt("maxMs"),p.optInt("startMs"),p.optInt("restartMs"))
            .setTargetBufferBytes(p.optInt("buffer"))
            .setBackBuffer(p.optInt("backMs"),true)
            .setPrioritizeTimeOverSizeThresholds(false).build();
    }

    DataSource.Factory wrap(DataSource.Factory upstream,String session){
        SimpleCache cache=disk;
        if(cache==null)return upstream;
        JSONObject p=policy();
        if(!p.optBoolean("usable"))return upstream;
        CacheDataSource.Factory cached=new CacheDataSource.Factory()
            .setCache(cache).setUpstreamDataSourceFactory(upstream)
            .setCacheKeyFactory(spec->session+":"+digest(spec.uri.toString()))
            .setCacheWriteDataSinkFactory(new CacheDataSink.Factory().setCache(cache).setFragmentSize(p.optLong("fragment")))
            .setFlags(CacheDataSource.FLAG_IGNORE_CACHE_ON_ERROR);
        return new ResolvingDataSource.Factory(cached,spec->spec.buildUpon()
            .setFlags(spec.flags|DataSpec.FLAG_ALLOW_CACHE_FRAGMENTATION).build());
    }

    private static String digest(String value){
        try{
            byte[] hash=MessageDigest.getInstance("SHA-256").digest(value.getBytes(StandardCharsets.UTF_8));
            return Base64.encodeToString(hash,Base64.NO_WRAP|Base64.URL_SAFE);
        }catch(NoSuchAlgorithmException e){throw new AssertionError(e);}
    }

    MediaSource source(MediaItem item,boolean direct,String session){
        MediaItem.LocalConfiguration config=java.util.Objects.requireNonNull(item.localConfiguration);
        DataSource.Factory network=new DefaultHttpDataSource.Factory().setUserAgent(direct?VideoHttp.AGENT:null);
        DataSource.Factory raw=new DefaultDataSource.Factory(context,network);
        int type=Util.inferContentTypeForUriAndMimeType(config.uri,config.mimeType);
        if(!"https".equalsIgnoreCase(config.uri.getScheme())||type!=C.CONTENT_TYPE_HLS&&type!=C.CONTENT_TYPE_OTHER)
            return new DefaultMediaSourceFactory(raw).createMediaSource(item);
        DataSource.Factory cached=wrap(raw,session);
        if(type==C.CONTENT_TYPE_HLS)
            return new HlsMediaSource.Factory(dataType->(dataType==C.DATA_TYPE_MEDIA
                ||dataType==C.DATA_TYPE_MEDIA_INITIALIZATION?cached:raw).createDataSource()).createMediaSource(item);
        return new DefaultMediaSourceFactory(cached).createMediaSource(item);
    }
}
