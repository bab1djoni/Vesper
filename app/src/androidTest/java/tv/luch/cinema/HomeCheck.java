package tv.luch.cinema;

import android.app.Instrumentation;
import android.content.Intent;
import android.graphics.Bitmap;
import android.graphics.drawable.BitmapDrawable;
import java.util.ArrayList;
import java.io.ByteArrayOutputStream;
import android.os.SystemClock;
import android.widget.TextView;
import java.util.Collections;

/** Drive the real home view with an empty catalog, a cached image and three offline pages. */
final class HomeCheck {
    final Instrumentation test;
    HomeCheck(Instrumentation test){this.test=test;}
    private interface Ready { boolean check(); }
    private void awaitCatalog(Ready condition,String message){
        boolean[] ready={false};
        long deadline=SystemClock.elapsedRealtime()+12000;
        while(SystemClock.elapsedRealtime()<deadline){
            test.runOnMainSync(()->ready[0]=condition.check());
            if(ready[0])return;
            SystemClock.sleep(25);
        }
        throw new AssertionError(message);
    }
    private String focused(Main m){
        return m.getCurrentFocus() instanceof TextView text?text.getText().toString():"";
    }
    private void controls(Main m,Luch app,Film sample){
        String[] fail={null};
        test.runOnMainSync(()->{
            try{
                m.row(true);
                Main.Cover cover=(Main.Cover)m.getCurrentFocus();
                boolean fav=app.fav(cover.film);
                cover.performLongClick();
                if(!m.railHint.getText().toString().contains("избран")||m.resultBar!=null)
                    throw new AssertionError("Favorite blocks the cover");
                cover.performLongClick();
                if(fav!=app.fav(cover.film))throw new AssertionError("Bookmark lost");
                m.moveHome(cover.slot,21);
                if(!m.railHint.getText().toString().contains("Подробнее"))throw new AssertionError("Hint stuck");
                app.remember(sample);
                app.webPlayed(sample.id,36000L,600000L,false);
                if(!"Продолжить".equals(m.primaryCaption(sample)))throw new AssertionError("Known clock");
                app.webPlayed(sample.id,-1,0,false);
                if(app.webPos(sample.id)!=36000L||!"Продолжить".equals(m.primaryCaption(sample)))
                    throw new AssertionError("Unknown clock erased a known position");
                app.webPlayed(sample.id,36000,600000,true);
                if(!"Смотреть".equals(m.primaryCaption(sample)))throw new AssertionError("End");
                Film movie=new Film("{'id':'web-example','name':'Example','web':'https://w1."+CatalogContract.WEB+".im/movies/example'}");
                Main.Panel detail=m.panel(movie.name,"");
                m.detailActions(detail,movie);
                if(!focused(m).startsWith("Смотреть онлайн")||
                    !"Плеер сайта".contentEquals(((TextView)detail.list.getChildAt(1)).getText())||
                    !"Торренты".contentEquals(((TextView)detail.list.getChildAt(2)).getText()))
                    throw new AssertionError("Missing card sources");
                // The home banner and episode picker still use the compact source menu.
                m.streams.choose(StreamTarget.of(movie,movie.id),null);
                Main.Panel choice=m.panels.get(m.panels.size()-1);
                if(choice.list.getChildCount()!=3||!focused(m).startsWith("Провайдеры\n")||
                    !((TextView)choice.list.getChildAt(1)).getText().toString().startsWith("Плеер сайта\n")||
                    !((TextView)choice.list.getChildAt(2)).getText().toString().startsWith("Торренты\n"))
                    throw new AssertionError("Wrong source menu "+focused(m));
                choice.list.getChildAt(0).performClick();
                Main.Panel providers=m.panels.get(m.panels.size()-1);
                if(!"Обновить список".equals(focused(m)))throw new AssertionError("Empty provider menu");
                app.video.pending=1;
                app.video.complete(java.util.Arrays.asList(
                    new DirectVideo.Option(DirectVideo.Provider.RUTUBE,"example","",720,"https://example.invalid/a"),
                    new DirectVideo.Option(DirectVideo.Provider.OK,"1","",480,"https://example.invalid/b")));
                providers.list.getChildAt(0).performClick();
                m.panels.get(m.panels.size()-1).list.getChildAt(2).performClick();
                if(!"ОК · 480p".equals(focused(m))||providers.list.getChildCount()!=3)
                    throw new AssertionError("Wrong provider filter "+focused(m));
                app.video.pending=1;
                app.video.complete(java.util.Arrays.asList(
                    new DirectVideo.Option(DirectVideo.Provider.OK,"2","",1072,"https://example.invalid/c"),
                    new DirectVideo.Option(DirectVideo.Provider.OK,"3","",1080,"https://example.invalid/d"),
                    new DirectVideo.Option(DirectVideo.Provider.OK,"4","",720,"https://example.invalid/e")));
                if(!focused(m).startsWith("Смотреть")||providers.list.getChildCount()!=8||providers.list.findViewWithTag("height")==null)
                    throw new AssertionError("Groups "+providers.list.getChildCount()+" "+focused(m));
                providers.list.findViewWithTag("expand").performClick();
                if(providers.list.getChildCount()!=9)throw new AssertionError("Missing exact options");
                providers.list.findViewWithTag("expand").performClick();
                providers.list.findViewWithTag("group:Без указания озвучки · ~1080p").performClick();
                if(m.panels.get(m.panels.size()-1).list.getChildCount()!=2)
                    throw new AssertionError("Expected 1080p and 1072p");
                m.pop();
                m.pop();
                if(!focused(m).startsWith("Провайдеры"))throw new AssertionError("Lost focus after providers");
                m.pop();
                if(!focused(m).startsWith("Смотреть онлайн"))throw new AssertionError("Lost focus after source menu");
                app.remember(movie);
                app.webPlayed(movie.id,36000L,600000L,false);
                String pick="abcdefghijklmnopqrstuv";
                String version=movie.id+":"+pick;
                String file="3|500000|movie.mkv";
                app.saveStream(movie.id,movie.id,pick,601000L,
                    PlaybackLibrary.torrentCheckpoint(true,false,true,65000,85000,false,file,"Студия",2));
                app.saveStream(movie.id,movie.id,pick,601000L,
                    PlaybackLibrary.torrentCheckpoint(false,false,true,0,-1,false,"4|123|other.mkv","Другая",1));
                if(!file.equals(app.streamsHistory.getString("torrentFile:"+version,""))
                    ||!"Студия".equals(app.streamsHistory.getString("studio:"+version,""))
                    ||app.streamsHistory.getInt("track:"+version,0)!=2)
                    throw new AssertionError("Failed playback replaced the previous torrent bookmark");
                m.detailActions(detail,movie);
                if(!"remote".equals(app.route(movie))||app.resumePos(movie)!=85000L||app.streamPos(movie.id,pick+"2")!=0||
                    !((TextView)detail.list.getChildAt(0)).getText().toString().startsWith("Продолжить"))
                    throw new AssertionError("Wrong remote position or action");
                app.webPlayed(movie.id,40000L,600000L,false);
                if(!app.fromSite(movie)||app.resumePos(movie)!=40000L||app.streamPos(movie.id,pick)!=85000L)
                    throw new AssertionError("Lost history switching back to Кино");
                app.resetHistory(movie);
                if(app.streamPos(movie.id,pick)!=0||app.streamsHistory.contains("torrentFile:"+version)
                    ||app.streamsHistory.contains("track:"+version)||app.streamsHistory.contains("studio:"+version))
                    throw new AssertionError("Remote progress survived reset");
                app.byId.remove(movie.id);
                m.pop();
            }catch(Throwable e){fail[0]=e.toString();}
            finally{app.resetHistory(sample);app.byId.remove(sample.id);}
        });
        if(fail[0]!=null)throw new AssertionError(fail[0]);
    }
    private void filters(Main m){
        String[] fail={null};
        test.runOnMainSync(()->{
            try{
                if(m.toolbar.findViewWithTag("more")!=null)throw new AssertionError("Redundant load");
                m.filters();
                Main.Panel p=m.panels.get(0);
                p.list.getChildAt(4).requestFocus();
                m.getCurrentFocus().performClick();
                m.panels.get(1).list.getChildAt(3).performClick();
                if(!focused(m).startsWith("Рейтинг")||m.filter.rating!=7)throw new AssertionError("Rating focus "+focused(m));
                m.getCurrentFocus().performClick();
                if(!focused(m).startsWith("От 7"))throw new AssertionError("Rating choice "+focused(m));
                // Reset the server-side rating before closing. The next check is local only.
                m.pop();m.filter.rating=0;m.pop();
                m.filter.start=2200;m.showGrid(0);
            }catch(Throwable e){fail[0]=e.toString();}
        });
        if(fail[0]!=null)throw new AssertionError(fail[0]);
        awaitCatalog(()->m.visible==0&&m.toolbar.findViewWithTag("more")!=null,"Empty catalog");
        test.runOnMainSync(()->{m.failed[Main.MOVIE]=true;m.showGrid(-2);});
        awaitCatalog(()->m.toolbar.findViewWithTag("more") instanceof TextView text
            &&"Повторить".contentEquals(text.getText()),"Retry missing");
    }
    String run()throws Exception{
        test.runOnMainSync(()->{});
        Luch app=(Luch)test.getTargetContext().getApplicationContext();
        boolean anime=app.prefs.getBoolean("animeCatalog",false);
        String catalog=ReleaseFeed.url(false,0);
        String image="https://img-vibio.img"+CatalogContract.WEB+".video/1/1/frame9999999.jpg";
        Film small=new Film("{'id':'tiny','name':'Tiny','poster':'https://example.invalid/tiny'}");
        ArrayList<Film> page=new ArrayList<>();
        for(int i=0;i<18;i++)page.add(new Film("{'id':'local"+i+"','name':'Movie "+i+"','year':2024,'bg':'"+(i==1?image:"")+"'}"));
        CoverCache cache=new CoverCache(app);
        ByteArrayOutputStream png=new ByteArrayOutputStream();
        Bitmap.createBitmap(160,90,Bitmap.Config.ARGB_8888).compress(Bitmap.CompressFormat.PNG,100,png);
        cache.entry(image).save(png.toByteArray());
        Film old=new Film("{'id':'tt000000000001','name':'Saved title'}");
        Film second=new Film("{'id':'second','name':'Second page','year':2023}");
        ArrayList<Film> prefetched=new ArrayList<>(page);
        prefetched.add(second);
        Film next=new Film("{'id':'next','name':'B','year':2099}");
        test.runOnMainSync(()->{
            app.prefs.edit().putBoolean("animeCatalog",false).apply();
            app.remember(old);
            app.played(old.id,old.id,42000,900000,false,"link");
            app.images.remove("w"+image);
            app.feed.remember(catalog,Collections.emptyList());
            app.pages.put(CinemaWeb.BASE+"/movies",Collections.emptyList());
            app.pages.put(CinemaWeb.BASE+"/movies?page=2",Collections.singletonList(second));
            app.pages.put(CinemaWeb.BASE+"/movies?page=3",Collections.singletonList(next));
        });
        Main m=(Main)test.startActivitySync(new Intent(app,Main.class).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK));
        try{
            awaitCatalog(()->!m.busy[Main.MOVIE],"Empty catalog timeout");
            boolean[] ok=new boolean[4];
            test.runOnMainSync(()->{
                m.row(true);
                ok[0]=app.library("last:",true).contains(old)&&app.resumePos(old)==42000&&m.shelves.isEmpty()&&m.featured==null&&"Повторить".equals(focused(m))
                    &&!m.details.isShown()&&!m.bookmark.isShown()&&!m.rail.isShown();
                app.pages.put(CinemaWeb.BASE+"/movies",page);
                app.feed.remember(catalog,page);
                m.primary.performClick();
            });
            if(!ok[0])throw new AssertionError("Unexpected content on empty home");
            awaitCatalog(()->!m.busy[Main.MOVIE],"Catalog retry timeout");
            test.runOnMainSync(()->ok[0]=m.shelves.size()==1&&m.featured==page.get(0)
                &&m.offset[Main.MOVIE]==2&&m.shelves.get(0).equals(prefetched)
                &&m.movies.equals(prefetched)&&m.primary.hasFocus()&&!m.railCount.getText().toString().contains("Загрузка"));
            if(!ok[0])throw new AssertionError("Catalog retry or first movie");
            test.runOnMainSync(()->{
                m.browsing=true;m.featured=page.get(0);m.showFeature();
                ok[0]=m.photo.getDrawable()==null&&m.photo.getTag()==null;
                for(int i=1;i<=15;i++)m.homeFocus(i);
                ok[1]=m.photo.getDrawable()==null&&m.featured==page.get(0);
                m.rotateBanner(1);
            });
            for(int i=0;i<60&&!ok[2];i++){
                SystemClock.sleep(50);
                test.runOnMainSync(()->{
                    Film f=m.shelves.get(m.line).get(1);
                    ok[2]=f.name.contentEquals(m.title.getText())&&m.featured==f&&
                            m.photo.getDrawable() instanceof BitmapDrawable d&&
                            d.getBitmap()==app.images.get("w"+f.bg);
                });
            }
            if(!ok[0]||!ok[1]||!ok[2])throw new AssertionError("Home pictures "+java.util.Arrays.toString(ok));
            String poster="https://image.tmdb.org/t/p/w342/local-test.jpg";
            cache.entry(poster).save(png.toByteArray());
            Film portrait=new Film("{'id':'"+CatalogContract.FEED+"-movie-9','name':'Local poster','year':2026,'poster':'"+poster+"'}");
            test.runOnMainSync(()->{
                app.pages.put(CinemaWeb.BASE+"/search/Local%20poster",Collections.emptyList());
                app.images.remove("p"+poster);
                m.featured=portrait;m.showFeature();
                app.poster(m.strip[0].image,portrait,poster);
                m.strip[0].bind(page.get(0));
                ok[2]=false;
            });
            for(int i=0;i<60&&!ok[2];i++){
                SystemClock.sleep(50);
                test.runOnMainSync(()->ok[2]=m.featurePoster.getDrawable() instanceof BitmapDrawable d&&
                    d.getBitmap()==app.images.get("p"+poster)&&m.strip[0].image.getDrawable()==null&&m.photo.getDrawable()==null);
            }
            if(!ok[2])throw new AssertionError("Poster missed or recycled slot overwritten");
            test.runOnMainSync(()->{
                m.featured=page.get(15);m.showFeature();
                ok[2]=m.featurePoster.getDrawable()==null;
            });
            if(!ok[2])throw new AssertionError("Old poster remains on next film");
            controls(m,app,small);
            test.runOnMainSync(()->{
                m.to(Main.MOVIE);
                ok[3]=!m.anime&&!m.end[Main.MOVIE]&&m.results.equals(prefetched)&&m.toolbar.findViewWithTag("more")==null;
                m.changeCatalog();
                Main.Panel menu=m.panels.get(0);
                ok[3]&=menu.list.getChildCount()==2&&m.catalogName().equals("Фильмы")&&
                    ((TextView)menu.list.getChildAt(1)).getText().toString().equals("Аниме");
                menu.list.getChildAt(0).performClick();
            });
            if(!ok[3])throw new AssertionError("Release list or catalog switch");
            test.waitForIdleSync();
            String[] selected={null};
            test.runOnMainSync(()->{
                m.showGrid(10);
                Main.Cover recycled=m.tiles[10];
                m.moveGrid(10,20);
                if(m.tiles[3]!=recycled||m.tiles[10].film!=page.get(17)||!m.tiles[10].hasFocus())
                    throw new AssertionError("Lost row or column on down");
                m.moveGrid(10,19);m.moveGrid(3,19);
                if(!m.tiles[3].hasFocus()||m.tiles[3].film!=page.get(3))
                    throw new AssertionError("Lost row or column on up");
                m.sort=1;m.showGrid(10);
                selected[0]=m.tiles[11].film.id;
                m.moveGrid(10,22);
                ok[3]=m.busy[Main.MOVIE]&&"Загрузка…".contentEquals(m.range.getText());
            });
            awaitCatalog(()->m.offset[Main.MOVIE]==3&&!m.results.isEmpty()&&m.results.get(0)==next,"Sorted prefetch timeout");
            test.runOnMainSync(()->{
                ok[3]&=!m.anime&&m.offset[Main.MOVIE]==3&&m.results.get(0)==next&&!"Загрузка…".contentEquals(m.range.getText())&&
                        m.getCurrentFocus() instanceof Main.Cover c&&c.film.id.equals(selected[0]);
            });
            if(!ok[3])throw new AssertionError("Catalog prefetch or sorted focus");
            filters(m);
            return "PASS: legacy history retained outside home, empty home, retry, catalog only, pictures, poster reuse, favorite feedback, resume, early second page, loading indicator, sorted prefetch, filter focus, empty page, retry";
        }finally{
            test.runOnMainSync(()->{
                m.finish();
                app.prefs.edit().putBoolean("animeCatalog",anime).apply();
                app.resetHistory(old);app.byId.remove(old.id);app.prefs.edit().remove("item:"+old.id).apply();
                app.feed.clear();app.pages.remove(CinemaWeb.BASE+"/movies");app.pages.remove(CinemaWeb.BASE+"/movies?page=2");
                app.pages.remove(CinemaWeb.BASE+"/movies?page=3");
            });
            test.waitForIdleSync();
        }
    }
}
