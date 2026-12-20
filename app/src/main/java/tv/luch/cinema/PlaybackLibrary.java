package tv.luch.cinema;

import android.content.SharedPreferences;
import java.util.ArrayList;
import java.util.HashMap;
import org.json.JSONArray;
import org.json.JSONObject;

/** Adapts the two existing TV preference stores. Never export URLs or whole cards. */
final class PlaybackLibrary {
    private static final JSONObject EMPTY=new JSONObject();
    private final Luch app;
    private final HashMap<String,JSONObject> bookmarks=new HashMap<>();
    private int version;

    PlaybackLibrary(Luch app){this.app=app;}

    void write(String kind,String id,String item,long duration,JSONObject update,
               String route,String release,String preference,String identity){
        JSONObject plan=PlaybackCore.call("library.tv","kind",kind,"id",id,"item",item,
            "stamp",System.currentTimeMillis(),"duration",duration,"update",update,
            "route",route,"release",release,"preference",preference,"identity",identity);
        if(!plan.has("local"))return;
        if(!kind.equals("remote")&&!app.prefs.contains("last:"+id)&&app.byId.containsKey(id))
            app.persist(app.byId.get(id));
        apply(app.streamsHistory,plan.optJSONObject("remote"));
        apply(app.prefs,plan.optJSONObject("local"));
        app.libraryVersion++;
    }

    private static void apply(SharedPreferences store,JSONObject changes){
        SharedPreferences.Editor editor=store.edit();
        java.util.Iterator<String> keys=changes.keys();
        while(keys.hasNext()){
            String key=keys.next();
            Object value=changes.opt(key);
            if(changes.isNull(key))editor.remove(key);
            else if(value instanceof String text)editor.putString(key,text);
            else if(value instanceof Boolean flag)editor.putBoolean(key,flag);
            else if(key.startsWith("track:"))editor.putInt(key,changes.optInt(key));
            else editor.putLong(key,changes.optLong(key));
        }
        editor.apply();
    }

    static JSONObject progress(long position,long duration,boolean ended,boolean site){
        return PlaybackCore.call("library.progress","kind",site?"site":"android",
            "position",position,"duration",duration,"ended",ended);
    }

    static JSONObject directProgress(boolean ready,boolean failed,long position,long duration,boolean ended){
        return PlaybackCore.call("library.progress","kind","direct","ready",ready,"failed",failed,
            "position",position,"duration",duration,"ended",ended);
    }

    static long torrentPosition(String saved,String selected,long position){
        return PlaybackCore.call("library.torrentPosition","saved",saved,
            "selected",selected,"position",position).optLong("position");
    }

    static JSONObject torrentCheckpoint(boolean started,boolean ready,boolean buffering,
            long position,long seek,boolean ended,String file,String studio,int track){
        return PlaybackCore.call("library.torrentCheckpoint","started",started,"ready",ready,
            "buffering",buffering,"position",position,"seek",seek,"ended",ended,
            "file",file,"studio",studio,"track",track);
    }

    static boolean toggleFavorite(String id,boolean present){
        JSONArray keys=new JSONArray();
        if(present)keys.put(id);
        return PlaybackCore.call("library.edit","action","favorite","key",id,"keys",keys).optBoolean("insert");
    }

    private static JSONObject clock(long position,long duration,boolean finished){
        return PlaybackCore.fields("position",position,"duration",duration,"finished",finished);
    }

    // A card reads the route, progress and watched flag several times per render.
    // Invalidate all three together whenever either preference store changes.
    JSONObject bookmark(Film film){
        if(version!=app.libraryVersion){
            bookmarks.clear();
            version=app.libraryVersion;
        }
        String id=film.id;
        JSONObject cached=bookmarks.get(id);
        if(cached!=null)return cached;
        JSONObject result=readBookmark(app,film);
        if(result!=EMPTY)bookmarks.put(id,result);
        return result;
    }

    // The catalog worker reads preferences without touching the UI cache.
    static JSONObject readBookmark(Luch app,Film film){
        String id=film.id;
        SharedPreferences local=app.prefs,remote=app.streamsHistory;
        if(!local.contains("last:"+id)&&!local.contains("ep:"+id)&&!local.contains("route:"+id)
            &&!local.contains("pos:"+id)&&!local.contains("done:"+id))return EMPTY;
        String episode=app.episode(film),active=remote.getString("active:"+id,"");
        String release=active+":"+app.streamPick(active);
        return PlaybackCore.call("library.bookmark",
            "last",local.getLong("last:"+id,0),"stamp",remote.getLong("stamp:"+id,-1),
            "active",active,"route",local.getString("route:"+id,""),
            "local",clock(app.pos(episode),local.getLong("dur:"+episode,0),local.getBoolean("done:"+episode,false)),
            "site",clock(app.webPos(id),local.getLong("webDur:"+id,0),local.getBoolean("webDone:"+id,false)),
            "remote",clock(remote.getLong("pos:"+release,0),remote.getLong("dur:"+release,0),app.episodeDone(active)));
    }

    ArrayList<Film> list(String prefix,boolean watching){
        ArrayList<Film> items=new ArrayList<>();
        JSONArray rows=new JSONArray();
        for(Film film:app.byId.values()){
            long stamp=app.prefs.getLong(prefix+film.id,0);
            if(stamp<=0)continue;
            JSONObject mark=watching?bookmark(film):EMPTY;
            rows.put(PlaybackCore.fields("id",film.id,"stamp",stamp,
                "hidden",prefix.equals("last:")&&app.prefs.getBoolean("hidden:"+film.id,false),
                "position",mark.optLong("position"),"finished",mark.optBoolean("finished"),
                "site","site".equals(mark.optString("route"))));
            items.add(film);
        }
        JSONArray order=PlaybackCore.call("library.history","android",true,
            "watching",watching,"rows",rows).optJSONArray("indices");
        ArrayList<Film> result=new ArrayList<>(order.length());
        for(int i=0;i<order.length();i++)result.add(items.get(order.optInt(i)));
        return result;
    }
}
