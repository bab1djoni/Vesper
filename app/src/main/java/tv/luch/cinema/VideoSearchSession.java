package tv.luch.cinema;

import java.util.*;
import org.json.JSONArray;
import java.util.concurrent.*;
import static tv.luch.cinema.DirectVideo.*;

/** One film or episode. Only the main thread publishes results and updates the selection. */
final class VideoSearchSession {
    private static final ExecutorService pool=Executors.newFixedThreadPool(5);
    final StreamTarget target;
    private final long created=System.nanoTime();
    private final List<Future<?>> work=new ArrayList<>();
    private final List<Option> found=new ArrayList<>();
    List<Option> options=Collections.emptyList();
    Runnable changed;
    int pending,failures;
    boolean cancelled;

    VideoSearchSession(StreamTarget target){this.target=target;}
    boolean fresh(String key){
        return !cancelled&&target.key.equals(key)&&System.nanoTime()-created<TimeUnit.SECONDS.toNanos(DirectVideo.TTL);
    }
    static List<Provider> providers(StreamTarget target,String saved){
        List<Provider> order=new ArrayList<>();
        Provider preferred=null;
        // Change only dispatch order. Stream ranking still uses provider.order and selection.order.
        for(Provider provider:Provider.values()){
            if(!provider.supports(target))continue;
            if(saved.startsWith(provider.name()+"|"))preferred=provider;
            else if(provider==Provider.MOBILE)order.add(0,provider);
            else order.add(provider);
        }
        if(preferred!=null)order.add(0,preferred);
        return order;
    }
    void start(Luch app){
        saved=app.prefs.getString("directPick:"+target.key,app.prefs.getString("lastDirect",""));
        for(Provider provider:providers(target,saved)){
            pending++;
            work.add(pool.submit(()->{
                List<Option> result=null;
                try{result=app.videos.direct(provider,target,null);}catch(Exception ignored){}
                List<Option> rows=result;
                app.ui.post(()->complete(rows));
            }));
        }
    }
    void complete(List<Option> rows){
        if(cancelled)return;
        pending--;
        if(rows==null)failures++;
        else if(!rows.isEmpty()){
            found.addAll(rows);
            options=merge(found,target);
        }
        if(changed!=null)changed.run();
    }
    void cancel(){
        cancelled=true;changed=null;
        for(Future<?> job:work)job.cancel(true);
        work.clear();
    }
    String status(){
        if(pending>0)return options.isEmpty()?"Ищем видео…":"Найдено "+options.size()+" · поиск продолжается";
        if(!options.isEmpty()){
            int n=options.size(),last=n%10;
            String unit=n%100>=11&&n%100<=14?"вариантов":last==1?"вариант":last>=2&&last<=4?"варианта":"вариантов";
            return n+" "+unit+" · качество и озвучка";
        }
        return failures>0?"Часть источников не ответила":"Нет подходящих видео";
    }
    String saved="";
    Option preferred(int limit,Provider filter){
        return preferred(limit,filter,options);
    }
    private JSONArray candidates(List<Option> rows){
        JSONArray candidates=new JSONArray();
        for(Option item:rows)candidates.put(PlaybackCore.fields(
            "provider",item.provider.name(),"voice",item.voice,"height",item.height,
            "identity",item.identity(),"preference",item.preference(),"rank",runtimeRank(target,item.seconds)));
        return candidates;
    }
    Option preferred(int limit,Provider filter,List<Option> rows){
        JSONArray order=PlaybackCore.call("selection.order","limit",limit,"saved",saved,
            "filter",filter==null?null:filter.name(),"rows",candidates(rows)).optJSONArray("order");
        return order.length()==0?null:rows.get(order.optInt(0));
    }
    Option resume(String identity,String preference){
        int i=PlaybackCore.call("selection.resume","identity",identity==null?"":identity,
            "saved",preference,"complete",pending==0,"rows",candidates(options)).optInt("index",-1);
        return i<0?null:options.get(i);
    }
}
