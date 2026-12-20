package tv.luch.cinema;

import android.os.SystemClock;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import org.json.JSONArray;
import org.json.JSONObject;

/** Rust owns keys, ages, LRU order and negative entries. Keep UI objects by ticket. */
final class CatalogCache<T> {
    interface Clock {long now();}
    private final long scope=PlaybackCore.call("request.open").optLong("scope");
    private final HashMap<Long,T> objects=new HashMap<>();
    private final int limit;
    private final long ttl,stale;
    private final Clock clock;

    CatalogCache(String kind,int limit){
        this(limit,CatalogPlan.ttl(kind),CatalogPlan.ttl("staleRaw"),SystemClock::elapsedRealtime);
    }

    CatalogCache(int limit,long ttl,long stale,Clock clock){
        this.limit=limit;
        this.ttl=ttl;
        this.stale=stale;
        this.clock=clock;
    }

    private void retire(JSONObject result){
        JSONArray ids=result.optJSONArray("retired");
        if(ids==null)return;
        for(int i=0;i<ids.length();i++)objects.remove(ids.optLong(i));
    }

    void put(String key,T value){
        JSONObject result=PlaybackCore.call("request.put","scope",scope,"key",key,"kind","catalog",
            "capacity",limit,"ttl",ttl,"stale",stale,"now",clock.now());
        retire(result);
        objects.put(result.optLong("ticket"),value);
    }

    private long ticket(String key,boolean offline){
        JSONObject result=PlaybackCore.call("request.get","scope",scope,"key",key,
            "offline",offline,"now",clock.now());
        retire(result);
        return result.optLong("ticket");
    }

    T get(String key){return objects.get(ticket(key,false));}
    T offline(String key){return objects.get(ticket(key,true));}

    List<T> values(){
        JSONArray ids=PlaybackCore.call("request.values","scope",scope,"now",clock.now()).optJSONArray("tickets");
        List<T> result=new ArrayList<>(ids.length());
        for(int i=0;i<ids.length();i++)result.add(objects.get(ids.optLong(i)));
        return result;
    }

    boolean containsKey(String key){return ticket(key,false)!=0;}
    void remove(String key){retire(PlaybackCore.call("request.remove","scope",scope,"key",key));}
    void clear(){PlaybackCore.call("request.clear","scope",scope);objects.clear();}
}
