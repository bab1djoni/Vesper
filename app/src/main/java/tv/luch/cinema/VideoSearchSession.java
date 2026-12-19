package tv.luch.cinema;

import java.util.*;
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
        return !cancelled&&target.key.equals(key)&&System.nanoTime()-created<TimeUnit.MINUTES.toNanos(5);
    }
    void start(Luch app){
        saved=app.prefs.getString("directPick:"+target.key,app.prefs.getString("lastDirect",""));
        for(Provider provider:Provider.values()){
            if(!provider.supports(target))continue;
            pending++;
            work.add(pool.submit(()->{
                List<Option> result=null;
                try{result=provider.resolve(target,new VideoHttp(provider.timeout));}catch(Exception ignored){}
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
            options=merge(found);
            Collections.sort(options,(a,b)->Integer.compare(runtimeRank(target,a.seconds),runtimeRank(target,b.seconds)));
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
    Option preferred(int limit,Provider filter,List<Option> rows){
        Option best=null;
        for(Option item:rows){
            if(filter!=null&&item.provider!=filter)continue;
            if(best==null||compare(item,best,limit)<0)best=item;
        }
        return best;
    }
    // A changed publication can have a different cut. Prefer the actual saved video.
    Option resume(String identity,String preference){
        String[] parts=preference.split("\\|",3);
        if(parts.length!=3)return null;
        int height;
        try{height=Integer.parseInt(parts[1]);}catch(NumberFormatException e){return null;}
        Option closest=null;
        for(Option item:options){
            if(!item.provider.name().equals(parts[0])||!item.voice.equalsIgnoreCase(parts[2]))continue;
            if(item.identity().equals(identity))return item;
            if(runtimeRank(target,item.seconds)==2)continue;
            if(closest==null||Math.abs(item.height-height)<Math.abs(closest.height-height))closest=item;
        }
        return pending==0?closest:null;
    }
    private int compare(Option a,Option b,int limit){
        int rank=Integer.compare(runtimeRank(target,a.seconds),runtimeRank(target,b.seconds));
        if(rank!=0)return rank;
        if((a.height>limit)!=(b.height>limit))return a.height>limit?1:-1;
        int previous=Boolean.compare(b.preference().equals(saved),a.preference().equals(saved));
        if(previous!=0)return previous;
        return a.height>limit?Integer.compare(a.height,b.height):Integer.compare(b.height,a.height);
    }
}
