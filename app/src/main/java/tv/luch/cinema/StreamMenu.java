package tv.luch.cinema;

import android.app.AlertDialog;
import android.content.Intent;
import android.text.SpannableString;
import android.text.Spanned;
import android.text.style.RelativeSizeSpan;
import android.widget.TextView;
import java.io.IOException;
import java.util.*;
import java.util.concurrent.Future;
import static tv.luch.cinema.Stage.*;
import static tv.luch.cinema.DirectVideo.*;

/** Source panels own only a cancellable search. Watch owns the playback session. */
final class StreamMenu {
    private static final String JACRED="https://jac.red";
    private static final String NOTICE="Сайты поиска увидят название и ваш IP. При просмотре ваш IP виден участникам раздачи. VPN не используется. Встроенный режим включается только по вашему выбору.";
    private final Main a;
    private Main.Panel owner,animePanel;
    private final List<Future<?>> checks=new ArrayList<>();
    private Main.Panel videoOwner;
    private Main.Panel choicesPanel;
    private Main.Panel sourcePanel;
    private String sourceKey;
    void refreshProviders(StreamTarget t){
        if(choicesPanel!=null&&top(choicesPanel))a.pop();
        if(a.app.video!=null)a.app.video.cancel();
        providers(t);
    }
    private volatile int generation;
    private RemoteStreams request;
    private Probes probes;
    private AlertDialog connecting;
    StreamMenu(Main activity){a=activity;}

    void choose(StreamTarget target,ArrayList<String> queue){
        if(target==null){a.message("Выберите сезон и серию ещё раз");return;}
        if(sourcePanel!=null&&sourcePanel.active()&&target.key.equals(sourceKey)){
            // A failed torrent can return here from inside the release or voice list.
            while(!top(sourcePanel))a.pop();
            return;
        }
        Film f=target.film;
        Main.Panel p=a.panel("Как смотреть?",target.title());
        sourcePanel=p;
        sourceKey=target.key;
        preload(p,target);
        if(AnimeCatalog.owns(f)){
            sourceRow(p,AnimeRoute.ANIMEGO.menu,"Выбрать озвучку на сайте",RIGHT,()->online(target,AnimeRoute.ANIMEGO));
            sourceRow(p,"Провайдеры","Выбрать студию озвучки",RIGHT,()->animeProviders(target));
        }else{
            prepare(p,target,false);
            if(!f.web.isEmpty()){
                sourceRow(p,"Плеер сайта","Открыть видео на сайте Кино",PLAY,()->a.launchCinema(target));
            }else{
                String hint=f.media.isEmpty()?"Своя ссылка или видеосервис":"Открыть видео в Vesper";
                sourceRow(p,"Плеер",hint,PLAY,()->a.sources(f,target.key,target.title(),false,false,queue));
            }
            TextView providers=sourceRow(p,"Провайдеры","Выбрать озвучку и качество",RIGHT,()->providers(target));
            if(f.web.isEmpty()&&f.media.isEmpty()&&a.app.provider().isEmpty()&&!a.app.prefs.contains("link:"+target.key))
                a.focus(providers);
        }
        sourceRow(p,"Торренты","Видео от других пользователей",RIGHT,()->search(target));
        a.paragraph(p.layer,"Стрелки вверх и вниз меняют выбор.\nОК — открыть     Назад — вернуться",527,428,401,74,14,2);
    }

    private TextView sourceRow(Main.Panel p,String name,String hint,String icon,Runnable action){
        TextView item=row(p,name,hint,icon,action);
        a.size(item,17);
        return item;
    }

    private void animeProviders(StreamTarget target){
        Main.Panel p=a.panel("Провайдеры",target.title());
        animePanel=p;
        for(AnimeRoute route:AnimeRoute.values()){
            if(route==AnimeRoute.ANIMEGO||!route.available(target.film))continue;
            TextView button=row(p,route.menu,"Проверяем выпуск…",PLAY,()->online(target,route));
            checks.add(a.app.io.submit(()->{
                String message;
                try{
                    List<Source> found=route.resolve(a.app.anime,target);
                    List<String> sizes=new ArrayList<>();
                    if(found!=null)for(Source item:found)sizes.add(item.height+"p");
                    message=sizes.isEmpty()?"Нет этого выпуска":Film.join(sizes,"  ·  ");
                }catch(Exception e){message="Нет ответа · ОК для повтора";}
                String detail=message;
                a.app.ui.post(()->{if(p.active())rowText(button,route.menu,detail);});
            }));
        }
    }

    VideoSearchSession prepare(Main.Panel owner,StreamTarget t,boolean refresh){
        VideoSearchSession session=a.app.video;
        if(refresh||session==null||!session.fresh(t.key)){
            if(session!=null)session.cancel();
            a.app.video=session=new VideoSearchSession(t);
            session.start(a.app);
        }
        if(videoOwner==null||!videoOwner.active())videoOwner=owner;
        return session;
    }
    void returnedFromVideo(){
        if(videoOwner==null&&a.app.video!=null){
            a.app.video.cancel();
            a.app.video=null;
        }
    }
    private void launchDirect(StreamTarget target,Option item){
        a.app.remember(target.film);
        a.startActivityForResult(new Intent(a,Watch.class).putExtra("parent",target.film.id)
            .putExtra("key",target.key).putExtra("name",target.title()).putExtra("source",item.url)
            .putExtra("route","direct").putExtra("videoKey",item.identity()).putExtra("videoLabel",item.label())
            .putExtra("videoPreference",item.preference())
            .putExtra("hls",item.provider==Provider.RUTUBE||item.provider==Provider.MOSFILM),13);
    }
    void continueDirect(StreamTarget target){
        String preference=a.app.prefs.getString("directPick:"+target.key,"");
        String identity=a.app.prefs.getString("directId:"+target.key,"");
        if(preference.isEmpty()){providers(target);return;}
        Main.Panel progress=a.panel("Продолжить просмотр","Ищем прежнюю озвучку и качество…");
        VideoSearchSession session=prepare(progress,target,false);
        progress.reloadOnReturn=false;
        Runnable choose=()->{
            session.changed=null;
            if(videoOwner==progress)videoOwner=null;
            a.pop();
            providers(target);
        };
        progress.item("Выбрать другой вариант",RIGHT,choose);
        session.changed=()->{
            if(!top(progress)||a.stopped())return;
            Option match=session.resume(identity,preference);
            if(match!=null){
                session.changed=null;
                // Keep the search alive for the player's track menu, without leaving
                // an intermediate screen between playback and the original card.
                if(videoOwner==progress)videoOwner=null;
                a.pop();
                launchDirect(target,match);
            }else if(session.pending==0)choose.run();
        };
        session.changed.run();
    }
    void providers(StreamTarget target){
        Main.Panel p=a.panel("Провайдеры",target.title());
        choicesPanel=p;
        class Choices {
            Provider filter;
            boolean expanded;
            String voice;
            int height;
            void play(Option item){
                if(session.fresh(target.key)){launchDirect(target,item);return;}
                VideoSearchSession current=session;
                Main.Panel progress=a.panel("Обновляем ссылку",item.display(target));
                Future<?> refresh=a.app.playback.submit(()->{
                    Option updated=null;
                    try{updated=item.refresh(target,a.app.videos);}catch(Exception ignored){}
                    Option match=updated;
                    a.app.ui.post(()->{
                        if(!top(progress))return;
                        a.pop();
                        if(a.stopped()||!top(p)||session!=current||current.cancelled||a.app.video!=current)return;
                        if(match!=null){launchDirect(target,match);return;}
                        a.message("Выбранный вариант недоступен. Обновляем список.");
                        show(true);
                    });
                });
                progress.onClose=()->refresh.cancel(true);
            }
            VideoSearchSession session;
            void show(boolean refresh){
                session=prepare(p,target,refresh);
                p.reload=()->render(false);
                session.changed=()->{
                    if(top(p))render(false);else p.dirty=true;
                };
                render(true);
            }
            void render(boolean initial){
                Object active=p.list.getFocusedChild()==null?null:p.list.getFocusedChild().getTag();
                boolean back=!initial&&p.back.hasFocus()&&p.list.getChildCount()>0;
                p.clear();
                p.subtitle.setText(target.title()+"\n"+session.status());
                java.util.Set<Provider> available=new java.util.LinkedHashSet<>();
                for(Option option:session.options)available.add(option.provider);
                if(filter!=null&&!available.contains(filter))filter=null;
                Set<String> voices=new LinkedHashSet<>();
                SortedSet<Integer> levels=new TreeSet<>(Collections.reverseOrder());
                for(Option option:session.options){
                    if(filter!=null&&filter!=option.provider)continue;
                    voices.add(option.voice);
                    if(voice==null||voice.equals(option.voice))levels.add(option.height);
                }
                List<Option> visible=new ArrayList<>();
                for(Option item:session.options)if((filter==null||item.provider==filter)
                    &&(voice==null||voice.equals(item.voice))&&(height==0||height==item.height))visible.add(item);
                Option best=session.preferred(a.app.quality(),filter,visible);
                boolean grouped=visible.size()>3;
                TextView selected=null;
                if(grouped){
                    String action=a.app.pos(target.key)>5000?"Продолжить":"Смотреть";
                    if(best.preference().equals(session.saved))action+=" · как в прошлый раз";
                    selected=row(p,action,best.display(target),PLAY,()->play(best));
                    selected.setTag("quick");
                }
                if(available.size()>1){
                    p.item(filter==null?"Все источники":filter.label,TUNE,()->{
                        Main.Panel pick=a.panel("Источник",target.title());
                        pick.item("Все источники",filter==null?CHECK:null,()->select(null));
                        for(Provider provider:available){
                            TextView button=pick.item(provider.label,filter==provider?CHECK:null,()->select(provider));
                            if(filter==provider)a.focus(button);
                        }
                    }).setTag("filter");
                }
                if(voices.size()>1||voice!=null){
                    p.item(voice==null?"Все озвучки":voice.isEmpty()?"Без названия":voice,TUNE,()->{
                        Main.Panel pick=a.panel("Озвучка",target.title());
                        pick.item("Все озвучки",voice==null?CHECK:null,()->setVoice(null));
                        for(String v:voices){
                            TextView button=pick.item(v.isEmpty()?"Без названия":v,v.equals(voice)?CHECK:null,()->setVoice(v));
                            if(v.equals(voice))a.focus(button);
                        }
                    }).setTag("voice");
                }
                if(levels.size()>1||height!=0){
                    p.item(height==0?"Любое качество":height+"p",TUNE,()->{
                        Main.Panel pick=a.panel("Качество",target.title());
                        pick.item("Любое качество",height==0?CHECK:null,()->setHeight(0));
                        for(int h:levels){
                            TextView button=pick.item(h+"p",h==height?CHECK:null,()->setHeight(h));
                            if(h==height)a.focus(button);
                        }
                    }).setTag("height");
                }
                if(grouped){
                    p.item(expanded?"Свернуть варианты":"Все варианты · "+visible.size(),TUNE,()->{
                        expanded=!expanded;render(false);
                    }).setTag("expand");
                }
                if(grouped&&!expanded){
                    java.util.Map<String,List<Option>> groups=new java.util.LinkedHashMap<>();
                    for(Option item:visible){
                        String voice=item.voice.isEmpty()?"Без указания озвучки":item.voice;
                        String group=voice+" · ~"+item.tier()+"p";
                        if(!groups.containsKey(group))groups.put(group,new ArrayList<>());
                        groups.get(group).add(item);
                    }
                    for(var entry:groups.entrySet()){
                        List<Option> items=entry.getValue();
                        p.item(entry.getKey()+" ("+items.size()+")",RIGHT,()->{
                            Main.Panel pick=a.panel(entry.getKey(),target.title());
                            for(Option item:items)pick.item(item.display(target),PLAY,()->{a.pop();play(item);});
                        }).setTag("group:"+entry.getKey());
                    }
                }else for(Option item:visible){
                    TextView button=p.item(item.display(target),PLAY,()->play(item));
                    button.setTag(item.identity());
                    if(!grouped&&item==best)selected=button;
                }
                if(session.pending==0){
                    p.item("Обновить список",AGAIN,()->show(true)).setTag("refresh");
                    if(session.options.isEmpty())p.item("Другие источники",RIGHT,()->{
                        a.pop();
                        choose(target,null);
                    });
                }
                if(back)a.focus(p.back);
                else if(!initial&&active!=null&&p.list.findViewWithTag(active)!=null)a.focus(p.list.findViewWithTag(active));
                else if(selected!=null)a.focus(selected);
                else if(p.list.getChildCount()==0)a.focus(p.back);
            }
            void select(Provider provider){
                filter=provider;setVoice(null);
            }
            void setVoice(String value){voice=value;setHeight(0);}
            void setHeight(int value){
                height=value;expanded=false;a.pop();render(true);
            }
        }
        Choices choices=new Choices();
        choices.show(false);
    }

    private void online(StreamTarget target,AnimeRoute route){
        String studio=route.title;
        Main.Panel p=a.panel(route.menu,"Проверяем выпуск и качество…");
        p.reloadOnReturn=false;
        p.reload=()->{
            p.clear();a.focus(p.back);
            p.subtitle.setText("Проверяем выпуск и качество…");
            // EpisodeCache joins the exact provider + episode already in flight, or starts
            // the selected studio immediately if its background check is still queued.
            Future<?> selection=a.app.playback.submit(()->{
                List<Source> found=null;
                try{found=route.resolve(a.app.anime,target);}catch(Exception ignored){}
                List<Source> options=found;
                a.app.ui.post(()->{
                    if(!top(p))return;
                    if(options==null||options.isEmpty()){
                        p.subtitle.setText(options==null?studio+" не отвечает. Попробуйте другой источник.":"У "+studio+" нет озвучки этого выпуска.");
                        p.item(route==AnimeRoute.ANIMEGO?"Другие источники":"Выбрать другую студию",BACK,a::pop);
                        p.item("Повторить",AGAIN,p.reload);
                        return;
                    }
                    p.subtitle.setText(target.title()+" · Русская озвучка");
                    int saved=a.app.prefs.getInt("animeHeight:"+target.key,a.app.prefs.getInt("animeQuality",a.app.quality()));
                    TextView first=null,selected=null;
                    for(Source item:options){
                        boolean chosen=route==AnimeRoute.ANIMEGO
                            ?item.voice.equals(a.app.prefs.getString("animeVoice:"+target.film.id,"")):item.height==saved;
                        TextView quality=p.item(item.label,chosen?CHECK:PLAY,()->{
                            if(route==AnimeRoute.ANIMEGO)a.app.prefs.edit().putString("animeVoice:"+target.film.id,item.voice).apply();
                            playAnime(target,item.height,route,item.voice);
                        });
                        if(first==null)first=quality;
                        if(chosen)selected=quality;
                    }
                    a.focus(selected!=null?selected:first);
                });
            });
            p.onClose=()->selection.cancel(true);
        };
        p.reload.run();
    }
    void playAnime(StreamTarget t,int height,AnimeRoute route){
        playAnime(t,height,route,null);
    }
    private void playAnime(StreamTarget t,int height,AnimeRoute route,String selectedVoice){
        a.app.remember(t.film);a.app.persist(t.film);
        a.app.prefs.edit().putInt("animeQuality",height).putInt("animeHeight:"+t.key,height).apply();
        a.startActivityForResult(new Intent(a,Watch.class).putExtra("parent",t.film.id)
            .putExtra("key",t.key).putExtra("name",t.title()).putExtra("source","")
            .putExtra("route",route.route).putExtra("animeHeight",height).putExtra("selectedVoice",selectedVoice),13);
    }
    private StreamTarget last(Film f){
        String key=a.app.streamItem(f);
        if(key.isEmpty())key=f.series?LocalStream.itemBase(a.app.episode(f)):f.id;
        return StreamTarget.of(f,key);
    }
    void changeAction(Main.Panel p,Film film){
        StreamTarget target=last(film);
        if(target!=null)p.item("Сменить источник",RIGHT,()->choose(target,null)).setTag("changeSource");
    }
    boolean resume(Film f){
        if(a.app.streamItem(f).isEmpty()||a.app.resumePos(f)<=0)return false;
        StreamTarget target=last(f);
        if(target==null)return false;
        String release=a.app.streamPick(target.key);
        if(release.isEmpty())return false;
        watch(target,release,a.app.streamsHistory.getString("studio:"+target.key+":"+release,""),true);
        return true;
    }
    private void selectRelease(StreamTarget target,RemoteStreams.Result row){
        if(row.studios.size()<2){watch(target,row.id,"");return;}
        Main.Panel p=a.panel("Озвучка",target.title()+" · "+(row.height>0?row.height+"p · ":"")+row.provider);
        for(String name:row.studios)p.item(name,PLAY,()->watch(target,row.id,AnimeVoices.track(row,name)));
        p.item("Первая русская дорожка",PLAY,()->watch(target,row.id,""));
    }
    private void watch(StreamTarget target,String release,String studio){watch(target,release,studio,false);}
    private void watch(StreamTarget target,String release,String studio,boolean resume){
        if(probes!=null)probes.stop();
        a.app.remember(target.film);
        a.app.persist(target.film);
        a.startActivityForResult(new Intent(a,Watch.class).putExtra("parent",target.film.id)
            .putExtra("key",target.key).putExtra("name",target.title())
            .putExtra("route","remote").putExtra("release",release).putExtra("studio",studio).putExtra("resumeFile",resume),15);
    }
    private TextView row(Main.Panel p,String headline,String detail,String icon,Runnable action){
        TextView t=p.item(headline,icon,action);
        rowText(t,headline,detail);
        t.setLineSpacing(a.u(3),1f);
        t.getLayoutParams().height=a.u(a.textFactor>1.10f?78:68);
        return t;
    }
    private void rowText(TextView t,String headline,String detail){
        SpannableString lines=new SpannableString(headline+"\n"+detail);
        lines.setSpan(new RelativeSizeSpan(.82f),headline.length()+1,lines.length(),Spanned.SPAN_EXCLUSIVE_EXCLUSIVE);
        t.setText(lines);
    }
    private boolean top(Main.Panel p){
        return p.active()&&a.panels.get(a.panels.size()-1)==p;
    }
    void onPop(Main.Panel p){
        if(probes!=null&&probes.panel==p)probes.stop();
        if(animePanel==p){
            for(Future<?> job:checks)job.cancel(true);
            checks.clear();animePanel=null;
        }
        if(warm!=null&&warm.owner==p)clearWarm();
        if(warm!=null&&warm.waiter==p)warm.waiter=null;
        if(owner==p)cancel();
        if(p==sourcePanel){sourcePanel=null;sourceKey=null;}
        if(p==choicesPanel){
            choicesPanel=null;
            if(a.app.video!=null)a.app.video.changed=null;
        }
        if(videoOwner==p){
            if(a.app.video!=null)a.app.video.cancel();
            a.app.video=null;videoOwner=null;
        }
    }
    private void cancel(){
        if(probes!=null)probes.stop();
        generation++;
        if(request!=null)request.cancel();
        request=null;owner=null;
    }
    void stop(){
        Main.Panel p=owner;
        if(warm!=null&&warm.waiter!=null)p=warm.waiter;
        clearWarm();
        cancel();
        if(connecting!=null)connecting.dismiss();
        if(p!=null&&top(p)&&p.list.getChildCount()==0){
            p.subtitle.setText("Поиск остановлен");
            if(p.reload!=null)p.item("Повторить поиск",AGAIN,p.reload);
        }
    }
    // A single, short-lived lookup. Only search after the user configured torrents.
    private Lookup warm;
    private void clearWarm(){
        if(warm==null)return;
        if(warm.client!=null)warm.client.cancel();
        if(warm.task!=null)warm.task.cancel(true);
        warm=null;
    }
    void preload(Main.Panel panel,StreamTarget target){
        if(target==null||!a.app.prefs.getBoolean("preloadTorrents",true))return;
        if(warm!=null&&warm.fresh(target.key))return;
        clearWarm();
        warm=new Lookup(panel,target);
        warm.start();
    }
    private final class Lookup {
        final Main.Panel owner;
        final StreamTarget target;
        final long created=System.nanoTime();
        Main.Panel waiter;
        RemoteStreams client;
        Future<?> task;
        List<RemoteStreams.Result> rows;
        Lookup(Main.Panel owner,StreamTarget target){this.owner=owner;this.target=target;}
        boolean fresh(String key){
            return owner.active()&&target.key.equals(key)&&System.nanoTime()-created<90000000000L;
        }
        void start(){
            task=a.app.io.submit(()->{
                RemoteStreams.Config cfg=RemoteStreams.load(a.getApplicationContext());
                a.app.ui.post(()->{
                    if(warm!=this)return;
                    if(cfg==null){finish(null);return;}
                    client=new RemoteStreams(cfg);
                    task=a.app.io.submit(()->{
                        try{
                            List<RemoteStreams.Result> result=client.search(target.query());
                            a.app.ui.post(()->finish(result));
                        }catch(IOException e){a.app.ui.post(()->finish(null));}
                    });
                });
            });
        }
        void finish(List<RemoteStreams.Result> result){
            if(warm!=this)return;
            rows=result;
            if(rows==null)warm=null;
            if(waiter!=null&&top(waiter)){
                if(rows==null)waiter.reload.run();
                else show(waiter,target,generation,rows,null,client.sourceSummary());
            }
        }
    }
    void search(StreamTarget target){
        a.app.io.execute(()->EmbeddedStreams.warm(a.app));
        Main.Panel p=a.panel("Торренты",target.title());
        p.reload=()->{
            if(!top(p)||owner==p)return;
            cancel();
            p.clear();a.focus(p.back);
            p.subtitle.setText("Ищем раздачи с русской озвучкой…");
            if(warm!=null&&warm.fresh(target.key)&&warm.waiter==null){
                warm.waiter=p;
                if(warm.rows!=null)warm.finish(warm.rows);
                return;
            }
            clearWarm();
            owner=p;
            int run=generation;
            a.app.io.execute(()->{
                RemoteStreams.Config config=RemoteStreams.load(a.getApplicationContext());
                a.app.ui.post(()->{
                    if(run!=generation||!top(p))return;
                    if(config==null){
                        owner=null;
                        p.subtitle.setText(NOTICE);
                        row(p,"Включить и искать",AnimeCatalog.owns(target.film)?"JacRed, AniLiberty, SENU и другие сайты":"JacRed, RuTor, MegaPeer и The Pirate Bay",PLAY,()->enableLocal(p,p,JACRED));
                        p.item("Настроить подключение",TUNE,()->settings(p));
                        p.item("К выбору источника",BACK,a::pop);
                        return;
                    }
                    RemoteStreams client=new RemoteStreams(config);
                    request=client;
                    a.app.io.execute(()->{
                        try{
                            List<RemoteStreams.Result> results=client.search(target.query());
                            a.app.ui.post(()->show(p,target,run,results,null,client.sourceSummary()));
                        }catch(IOException e){
                            a.app.ui.post(()->show(p,target,run,null,e.getMessage(),""));
                        }
                    });
                });
            });
        };
        p.reload.run();
        // Returning from playback should refresh the card, not repeat the search.
        p.reloadOnReturn=false;
    }
    private void show(Main.Panel p,StreamTarget target,int run,List<RemoteStreams.Result> results,String error,String summary){
        if(run!=generation||!top(p))return;
        request=null;owner=null;
        if(results==null||results.isEmpty()){
            p.subtitle.setText(error!=null?error:summary+"Нет раздач с подтверждённой русской озвучкой.");
            p.item("Повторить поиск",AGAIN,p.reload);
            p.item("К выбору источника",BACK,a::pop);
            p.item("Настройки торрентов",TUNE,()->settings(p));
            return;
        }
        class Filters {
            int height;
            String voice="";
            boolean hideEmpty=a.app.prefs.getBoolean("hideEmptySeeds",false);
            void render(){
                p.clear();
                List<RemoteStreams.Result> rows=filterResults(results,hideEmpty,height);
                List<AnimeVoices.Group> groups=AnimeVoices.groups(rows);
                Set<Integer> levels=new TreeSet<>(Collections.reverseOrder());
                for(RemoteStreams.Result r:results)if(r.height>0)levels.add(r.height);
                p.item("Скрыть без сидов",hideEmpty?CHECK:PLUS,()->{
                    hideEmpty=!hideEmpty;voice="";
                    a.app.prefs.edit().putBoolean("hideEmptySeeds",hideEmpty).apply();
                    render();a.focus(p.list.getChildAt(0));
                });
                if(!levels.isEmpty())p.item(height==0?"Любое качество":height+"p",TUNE,()->{
                    Main.Panel pick=a.panel("Качество",target.title());
                    pick.item("Любое качество",height==0?CHECK:null,()->level(0));
                    for(int h:levels){
                        TextView option=pick.item(h+"p",height==h?CHECK:null,()->level(h));
                        if(height==h)a.focus(option);
                    }
                });
                if(!groups.isEmpty()){
                    p.item(voice.isEmpty()?"Все озвучки":voice,TUNE,()->{
                        Main.Panel pick=a.panel("Озвучка",target.title());
                        pick.item("Все русские озвучки",voice.isEmpty()?CHECK:null,()->studio(""));
                        for(AnimeVoices.Group group:groups){
                            TextView option=row(pick,group.name,group.hint(),voice.equals(group.name)?CHECK:RIGHT,()->studio(group.name));
                            if(voice.equals(group.name))a.focus(option);
                        }
                    });
                    for(AnimeVoices.Group group:groups)if(voice.equals(group.name))rows=group.releases;
                }
                List<RemoteStreams.Result> candidates=probeCandidates(rows);
                if(!candidates.isEmpty()){
                    TextView check=row(p,"Проверить раздачи","Пиры увидят ваш IP. До шести раздач.\nЗагрузим первый фрагмент каждой.",RIGHT,()->{
                        if(!top(p)||a.stopped()||probes!=null)return;
                        probes=new Probes(target,candidates,voice);
                        probes.start();
                    });
                    check.setMaxLines(3);
                    check.getLayoutParams().height=a.u(a.textFactor>1.10f?98:84);
                }
                p.subtitle.setText(rows.isEmpty()?"Нет раздач по этим условиям. Измените фильтры.":summary+target.title());
                int first=p.list.getChildCount();
                for(RemoteStreams.Result r:rows)releaseRow(p,target,r,voice,false);
                if(!rows.isEmpty()&&p.list.getChildAt(0).hasFocus())a.focus(p.list.getChildAt(first));
                p.item("Обновить список",AGAIN,p.reload);
            }
            void level(int h){a.pop();height=h;voice="";render();}
            void studio(String v){a.pop();voice=v;render();}
        }
        new Filters().render();
    }
    static List<RemoteStreams.Result> filterResults(List<RemoteStreams.Result> results,boolean hideEmpty,int height){
        List<RemoteStreams.Result> visible=new ArrayList<>();
        for(RemoteStreams.Result r:results)
            if((!hideEmpty||r.seeds!=0)&&(height==0||r.height==height))visible.add(r);
        return visible;
    }
    static List<RemoteStreams.Result> probeCandidates(List<RemoteStreams.Result> rows){
        List<RemoteStreams.Result> candidates=new ArrayList<>();
        Set<String> seen=new HashSet<>();
        for(RemoteStreams.Result r:rows){
            if(r.canProbe()&&seen.add(r.id))candidates.add(r);
            if(candidates.size()==6)break;
        }
        return candidates;
    }
    private void releaseRow(Main.Panel p,StreamTarget target,RemoteStreams.Result r,String voice,boolean verified){
        boolean selected=a.app.streamPick(target.key).equals(r.id);
        String quality=r.height==0?"Видео":r.height+"p";
        String hints=r.provider+(r.codec.isEmpty()?"":" · "+r.codec)
            +(r.bytes>0?" · "+StreamTarget.size(r.bytes):"")+(r.seeds>=0?" · Сидов по каталогу "+r.seeds:"");
        String voices=!voice.isEmpty()?voice:!r.studios.isEmpty()?Film.join(r.studios," · "):r.audio;
        String title=quality+"   "+voices;
        TextView t=row(p,title,hints,selected?CHECK:PLAY,()->{
            if(probes!=null)probes.stop();
            if(voice.isEmpty())selectRelease(target,r);
            else watch(target,r.id,AnimeVoices.track(r,voice));
        });
        t.setContentDescription(title+", "+hints+", "+r.title);
        if(selected&&!verified)a.focus(t);
    }

    // Keep the original filtered list underneath. Append successes without moving TV focus.
    private final class Probes {
        final StreamTarget target;
        final List<RemoteStreams.Result> rows;
        final String voice;
        final Main.Panel panel;
        final List<Future<?>> jobs=new ArrayList<>();
        TextView stop;
        int next,done,verified;
        Probes(StreamTarget target,List<RemoteStreams.Result> rows,String voice){
            this.target=target;this.rows=rows;this.voice=voice;
            panel=a.panel("Проверенные раздачи",target.title());
        }
        void start(){
            stop=panel.item("Остановить проверку",null,this::stop);
            panel.item("Показать все",BACK,a::pop);
            progress();
            submit();submit();
        }
        void submit(){
            if(next>=rows.size())return;
            RemoteStreams.Result r=rows.get(next++);
            jobs.add(a.app.io.submit(()->{
                boolean ok=r.probe();
                a.app.ui.post(()->{
                    if(probes!=this)return;
                    if(!top(panel)||a.stopped()){stop();return;}
                    done++;
                    if(ok){
                        verified++;
                        releaseRow(panel,target,r,voice,true);
                    }
                    if(done==rows.size())stop();
                    else {progress();submit();}
                });
            }));
        }
        void progress(){
            panel.subtitle.setText("Проверено "+done+" из "+rows.size()+" · Подтверждено "+verified+"\n"+target.title());
        }
        void stop(){
            if(probes!=this)return;
            probes=null;
            for(Future<?> job:jobs)job.cancel(true);
            if(!panel.active())return;
            boolean focused=stop.hasFocus();
            panel.list.removeView(stop);
            if(focused&&top(panel)&&!a.stopped())a.focus(panel.list.getChildAt(0));
            if(done<rows.size())panel.subtitle.setText("Проверка остановлена. Проверено "+done+" из "+rows.size()+". Подтверждено "+verified+".");
            else if(verified==0)panel.subtitle.setText("Не удалось подтвердить запуск. Нажмите «Показать все», чтобы открыть раздачу вручную или обновить список.");
            else progress();
        }
    }

    void settings(Main.Panel search){
        clearWarm();
        Main.Panel p=a.panel("Торренты","Проверяем настройки…");
        p.reload=()->{
            p.clear();
            a.app.io.execute(()->{
                RemoteStreams.Config old=RemoteStreams.load(a.getApplicationContext());
                a.app.ui.post(()->{
                    if(!p.active()||p.list.getChildCount()!=0)return;
                    boolean local=old!=null&&old.local();
                    String origin=local?old.origin:JACRED;
                    p.subtitle.setText(old==null?"Выберите способ просмотра. Источник можно сменить в любое время.":
                        local?"Встроенный режим · "+origin+"\nУчастники раздачи видят ваш IP.":"Защищённый сервер · "+old.origin);
                    row(p,"Встроенный режим",JACRED.equals(origin)?"JacRed, RuTor, MegaPeer и The Pirate Bay":"Только свой каталог",local?CHECK:PLAY,
                        ()->confirmLocal(p,search,origin,old!=null&&!local));
                    row(p,"Защищённый сервер","Ваш HTTPS-сервер Vesper",old!=null&&!local?CHECK:TUNE,
                        ()->remoteInfo(p,search));
                    p.item("Адрес каталога JacRed",LINK,()->catalog(p,search,origin,old!=null&&!local));
                    p.item("Как это работает",INFO,()->a.readText("Торренты в Vesper",
                        "По умолчанию поиск идёт в JacRed, RuTor, MegaPeer и The Pirate Bay. Для аниме дополнительно проверяются AniLiberty и SENU. Если указать свой адрес, запросы пойдут только в этот каталог, без обращения к публичным сайтам. Встроенный режим включается только по вашему выбору. Сайты поиска видят ваш IP и название. При просмотре ваш IP видят участники раздачи. Кеш на телевизоре занимает до 96 МиБ и очищается после выхода.\n\n"+
                        "Русский звук проверяется по пометкам в раздаче и дорожках видео. Если язык не указан, воспроизведение не начнётся.\n\n"+
                        "В защищённом режиме раздачу получает ваш удалённый сервер. Для Кино и обычных видео подключение не меняется. Используйте видео, на просмотр которых у вас есть права."));
                    if(old!=null)p.item("Отключить торренты",BACK,()->disconnect(p,search));
                });
            });
        };
        p.reload.run();
    }
    private void disconnect(Main.Panel p,Main.Panel search){
        a.app.io.execute(()->{
            try{
                RemoteStreams.save(a.getApplicationContext(),null);
                a.app.ui.post(()->{
                    if(!top(p))return;
                    a.pop();a.message("Торренты отключены");
                    if(search!=null&&top(search))search.reload.run();
                });
            }catch(IOException e){a.app.ui.post(()->a.message("Не удалось отключить торренты"));}
        });
    }
    private void remoteInfo(Main.Panel settings,Main.Panel search){
        Main.Panel info=a.panel("Защищённый сервер","Сервер видит ваш IP и запрос. Участники видят IP сервера. Полная анонимность не гарантируется.");
        info.item("Подключить сервер",TUNE,()->{a.pop();address(settings,search);});
        info.item("Назад",BACK,a::pop);
    }
    private void catalog(Main.Panel settings,Main.Panel search,String origin,boolean replacingServer){
        a.prompt("Адрес каталога JacRed",JACRED,origin,"Далее",true,null,null,(text,finish,error)->{
            String value;
            try{value=RemoteStreams.normalizeLocalOrigin(text);}
            catch(IllegalArgumentException ex){error.accept("Укажите адрес каталога без пути и ключа");return;}
            finish.run();confirmLocal(settings,search,value,replacingServer);
        });
    }
    private void confirmLocal(Main.Panel settings,Main.Panel search,String origin,boolean replacingServer){
        Main.Panel info=a.panel("Встроенный режим",NOTICE);
        if(origin.startsWith("http://")){
            info.subtitle.setText("HTTP не шифрует запросы. Каталог увидит ваш IP и запрос. Участники раздачи увидят ваш IP.");
            info.item("Назад",BACK,a::pop);
        }
        row(info,"Включить без VPN",replacingServer?"Ключ сервера потребуется ввести заново":origin,PLAY,()->{a.pop();enableLocal(settings,search,origin);});
        if(!origin.startsWith("http://"))info.item("Назад",BACK,a::pop);
    }
    private void enableLocal(Main.Panel p,Main.Panel search,String origin){
        if(!top(p)||owner==p)return;
        cancel();
        int run=generation;
        RemoteStreams.Config cfg=RemoteStreams.Config.local(a.getApplicationContext(),origin);
        RemoteStreams client=new RemoteStreams(cfg);request=client;owner=p;
        p.clear();a.focus(p.back);
        p.subtitle.setText("Проверяем встроенный плеер…");
        a.app.io.execute(()->{
            try{
                client.health();
                if(generation!=run)return;
                RemoteStreams.save(a.getApplicationContext(),cfg);
                a.app.ui.post(()->{
                    if(generation!=run||!top(p))return;
                    owner=null;request=null;
                    if(p!=search)a.pop();
                    if(search!=null&&top(search))search.reload.run();
                    else a.message("Встроенный режим включён");
                });
            }catch(IOException e){
                a.app.ui.post(()->{
                    if(generation==run&&top(p)){
                        cancel();p.subtitle.setText(e.getMessage());
                        p.item("Назад",BACK,a::pop);
                    }
                });
            }
        });
    }
    private void address(Main.Panel p,Main.Panel search){
        a.prompt("Адрес сервера Vesper","https://…","","Далее",true,null,null,(origin,finish,error)->{
            try{RemoteStreams.normalizeOrigin(origin);}
            catch(IllegalArgumentException ex){error.accept("Укажите HTTPS-адрес без пути и ключа");return;}
            finish.run();
            password(p,search,origin);
        });
    }
    private void password(Main.Panel p,Main.Panel search,String origin){
        connecting=a.prompt("Ключ сервера","Ключ доступа","","Подключить",true,null,null,(secret,finish,error)->{
            RemoteStreams.Config cfg;
            try{cfg=new RemoteStreams.Config(origin,secret);}
            catch(IllegalArgumentException ex){error.accept("Проверьте ключ сервера");return;}
            cancel();
            int run=generation;
            RemoteStreams client=new RemoteStreams(cfg);request=client;owner=p;
            a.app.io.execute(()->{
                try{
                    client.health();
                    if(run!=generation)return;
                    RemoteStreams.save(a.getApplicationContext(),cfg);
                    a.app.ui.post(()->{
                        if(run!=generation||!top(p))return;
                        owner=null;request=null;
                        finish.run();a.pop();a.message("Сервер подключён");
                        if(search!=null&&top(search))search.reload.run();
                    });
                }catch(IOException ex){
                    a.app.ui.post(()->{
                        if(run==generation&&top(p)){cancel();error.accept(ex.getMessage());}
                    });
                }
            });
        },true);
        connecting.setOnDismissListener(dialog->{connecting=null;onPop(p);});
    }
}
