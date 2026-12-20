package tv.luch.cinema;

import android.os.SystemClock;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;

/** UI thread owns entries. Reading an offline result never changes its timestamp. */
final class CatalogCache<T> {
    interface Clock {long now();}
    private static final class Entry<T> {
        final T value;
        final long saved;
        Entry(T value,long saved){this.value=value;this.saved=saved;}
    }

    private final LinkedHashMap<String,Entry<T>> entries=new LinkedHashMap<>(16,.75f,true);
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

    void put(String key,T value){
        entries.put(key,new Entry<>(value,clock.now()));
        if(entries.size()>limit)entries.remove(entries.keySet().iterator().next());
    }

    private Entry<T> entry(String key,long maxAge){
        Entry<T> entry=entries.get(key);
        if(entry==null)return null;
        long age=clock.now()-entry.saved;
        return age>=0&&age<maxAge?entry:null;
    }

    T get(String key){
        Entry<T> entry=entry(key,ttl);
        return entry==null?null:entry.value;
    }

    T offline(String key){
        Entry<T> entry=entry(key,stale);
        return entry==null?null:entry.value;
    }

    List<T> values(){
        List<T> result=new ArrayList<>(entries.size());
        long now=clock.now();
        for(Entry<T> entry:entries.values()){
            long age=now-entry.saved;
            if(age>=0&&age<ttl)result.add(entry.value);
        }
        return result;
    }

    boolean containsKey(String key){return entry(key,ttl)!=null;}
    void remove(String key){entries.remove(key);}
    void clear(){entries.clear();}
}
