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
    Option preferred(int limit,Provider filter){
        Option best=null;
        for(Option item:options){
            if(filter!=null&&item.provider!=filter)continue;
            if(item.height<=limit)return item;
            if(best==null||item.height<best.height)best=item;
        }
        return best;
    }
}
