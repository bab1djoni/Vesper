package tv.luch.cinema;

import android.app.*;
import android.content.*;
import android.graphics.*;
import android.graphics.drawable.*;
import android.net.Uri;
import android.os.*;
import android.speech.RecognizerIntent;
import android.text.*;
import android.text.style.ForegroundColorSpan;
import android.view.*;
import android.view.inputmethod.*;
import android.widget.*;
import java.util.*;
import org.json.*;

public final class Main extends Stage {
    final StreamMenu streams=new StreamMenu(this);
    static final int HOME=0,MOVIE=1,SERIES=2,LIB=3,SEARCH=4;
    int tab,history,sort,page,version,providerVersion;
    private volatile int searchSerial;
    int line,index,railStart;
    boolean browsing;
    private long lastMove,fastUntil;
    private String boundShelf;
    private boolean rapid(){return SystemClock.uptimeMillis()<fastUntil;}
    private void noteMove(){
        long now=SystemClock.uptimeMillis();
        if(lastMove>0&&now-lastMove<300)fastUntil=now+310;
        lastMove=now;
    }
    String activeShelf="";
    Bundle rows=new Bundle();
    final List<Film> trending=new ArrayList<>();
    TextView railName,railCount,railHint,footer,range;
    FrameLayout toolbar;
    final Cover[] strip=new Cover[7],tiles=new Cover[14];
    View firstTool,emptyAction,loadingPlaceholder;
    int visible;
    String status="";
    final Section[] sections={null,new Section(),new Section(),new Section(),new Section()};
    // Only the active catalog is rendered. Keep a small bookmark per section.
    static final class Section {
        Film.Filter filter=new Film.Filter();
        int page,sort,slot;
        boolean onCover;
        String id="",key="",action="";
        void resetPosition(){page=slot=0;id=key=action="";onCover=false;}
        Bundle save(){
            Bundle b=new Bundle();
            b.putInt("page",page);b.putInt("sort",sort);b.putInt("slot",slot);
            b.putString("id",id);b.putString("key",key);b.putString("action",action);b.putBoolean("cover",onCover);
            b.putInt("start",filter.start);b.putInt("end",filter.end);b.putInt("rating",filter.rating);
            b.putBoolean("fresh",filter.fresh);b.putBoolean("ready",filter.ready);
            b.putStringArrayList("include",new ArrayList<>(filter.include));
            b.putStringArrayList("exclude",new ArrayList<>(filter.exclude));
            b.putStringArrayList("yes",new ArrayList<>(filter.yes));
            b.putStringArrayList("no",new ArrayList<>(filter.no));return b;
        }
        void restore(Bundle b){
            if(b==null)return;
            page=b.getInt("page");sort=b.getInt("sort");slot=b.getInt("slot");
            id=b.getString("id","");key=b.getString("key","");action=b.getString("action","");onCover=b.getBoolean("cover");
            filter.start=b.getInt("start");filter.end=b.getInt("end");filter.rating=b.getInt("rating");
            filter.fresh=b.getBoolean("fresh");filter.ready=b.getBoolean("ready");
            filter.include.addAll(b.getStringArrayList("include"));filter.exclude.addAll(b.getStringArrayList("exclude"));
            filter.yes.addAll(b.getStringArrayList("yes"));filter.no.addAll(b.getStringArrayList("no"));
        }
    }
    Bundle pendingFile;
    FrameLayout base,hero,rail,grid;
    ImageView photo,featurePoster;
    Film featured;
    private boolean stopped;
    boolean stopped(){return stopped;}
    private final Runnable loadFeature=()->{
        if(!stopped&&!gone()&&tab==HOME&&photo!=null&&featured!=null){
            photo.setTag(R.id.skip_fade,rapid());
            app.art(photo,featured.backdrop(),true);
        }
    };
    TextView title,meta,synopsis,primary,bookmark,details;
    final View[] nav=new View[6];
    final ArrayList<Film> movies=new ArrayList<>(), shows=new ArrayList<>(),search=new ArrayList<>(),results=new ArrayList<>();
    final ArrayList<List<Film>> shelves=new ArrayList<>();
    final ArrayList<String> shelfNames=new ArrayList<>();
    final boolean[] busy=new boolean[4],failed=new boolean[4],end=new boolean[4];
    final int[] offset=new int[4];
    final ArrayList<Panel> panels=new ArrayList<>();
    Film.Filter filter=new Film.Filter();
    String term="";
    boolean searching,searchError,videoSearch;
    static final String[] NAV={"Главная","Фильмы","Сериалы","Моё","Поиск","Настройки"};
    static final String[] SORT={"По умолчанию","Сначала новые","По рейтингу","По названию"};
    static final String ORDER="M4,6 H20 M4,12 H15 M4,18 H10";
    static final String CHOOSE="M6,9 L12,15 L18,9";
    final Handler handler=new Handler(Looper.getMainLooper());
    @Override public void onCreate(Bundle b){
        super.onCreate(b);
        anime=app.prefs.getBoolean("animeCatalog",false);
        animeModes[MOVIE]=Math.max(0,Math.min(1,app.prefs.getInt("animeMovies",0)));
        animeModes[SERIES]=Math.max(0,Math.min(3,app.prefs.getInt("animeSeries",0)));
        version=app.libraryVersion;
        if(b!=null){videoSearch=b.getBoolean("videoSearch");pendingFile=b.getBundle("pendingFile");tab=b.getInt("tab");history=b.getInt("history");term=b.getString("term","");index=b.getInt("index");line=b.getInt("line");
            activeShelf=b.getString("shelf","");browsing=b.getBoolean("browsing");
            if(b.getBundle("rows")!=null)rows=b.getBundle("rows");
            for(int i=MOVIE;i<=SEARCH;i++)sections[i].restore(b.getBundle("section"+i));
            restoreSection();
        }
        if(b==null&&Intent.ACTION_SEARCH.equals(getIntent().getAction())){
            String q=getIntent().getStringExtra(SearchManager.QUERY);
            if(q!=null&&!q.trim().isEmpty()&&q.length()<=120){tab=SEARCH;term=q.trim();}
        }
        draw();
    }
    @Override protected void onNewIntent(Intent intent){
        super.onNewIntent(intent);
        if(!Intent.ACTION_SEARCH.equals(intent.getAction()))return;
        String query=intent.getStringExtra(SearchManager.QUERY);
        if(query==null||query.trim().isEmpty()||query.length()>120)return;
        setIntent(intent);
        while(!panels.isEmpty())pop();
        rememberSection();
        searchSerial++;search.clear();searchError=searching=false;
        term=query.trim();tab=SEARCH;sections[SEARCH]=new Section();restoreSection();draw();
    }
    @Override protected void onSaveInstanceState(Bundle b){
        super.onSaveInstanceState(b);b.putBundle("pendingFile",pendingFile);b.putInt("tab",tab);b.putInt("history",history);b.putString("term",term);b.putBoolean("videoSearch",videoSearch);b.putInt("line",line);b.putInt("index",index);
        b.putString("shelf",activeShelf);b.putBoolean("browsing",browsing);b.putBundle("rows",rows);
        rememberSection();
        for(int i=MOVIE;i<=SEARCH;i++)b.putBundle("section"+i,sections[i].save());
    }
    @Override protected void onStart(){
        super.onStart();
        if(!stopped)return;
        stopped=false;
        if(tab==HOME)showFeature();
        schedulePosters();
        for(Panel p:panels)if(p.preview!=null)p.showPreview(p.previewFilm);
    }
    @Override protected void onStop(){
        stopped=true;
        app.preparePosters(Collections.emptyList(),0,0);
        streams.stop();
        handler.removeCallbacks(resolvePoster);
        handler.removeCallbacks(loadFeature);handler.removeCallbacks(enrich);
        if(photo!=null)Luch.clearArt(photo);
        if(featurePoster!=null)Luch.clearArt(featurePoster);
        for(Panel p:panels)if(p.preview!=null)Luch.clearArt(p.preview);
        app.releaseBackdrops();
        super.onStop();
    }
    @Override protected void onResume(){
        super.onResume();
        if(version!=app.libraryVersion){
            version=app.libraryVersion;
            if(panels.isEmpty()){
                if(tab==HOME)restoreHome(getCurrentFocus());
                else refreshGrid();
            }
            else refreshInputs();
        }
    }
    @Override protected void onDestroy(){
        searchSerial++;
        handler.removeCallbacksAndMessages(null);
        for(Panel p:panels)streams.onPop(p);
        super.onDestroy();
    }
    @Override public void onBackPressed(){
        if(!panels.isEmpty()){pop();return;}
        if(tab!=HOME){
            if(getCurrentFocus() instanceof Cover){focus(firstTool);return;}
            to(HOME);return;
        }
        if(getCurrentFocus() instanceof Cover){focus(primary);return;}
        if(getCurrentFocus()!=primary||browsing){
            browsing=false;index=line=0;activeShelf="";rows.clear();buildShelves();showFeature();row(false);focus(primary);return;
        }
        super.onBackPressed();
    }
    @Override public boolean onSearchRequested(){
        if(!panels.isEmpty())return true;
        to(SEARCH);inputSearch();return true;
    }
    void rememberSection(){
        if(tab==HOME)return;
        Section s=sections[tab];s.filter=filter;s.sort=sort;s.page=page;
        View current=getCurrentFocus();
        if(current instanceof Cover card&&card.film!=null){
            s.onCover=true;s.slot=card.slot;s.id=card.film.id;s.key=CombinedCatalog.key(card.film);
        }else if(current!=null&&current!=loadingPlaceholder&&current.getParent()==toolbar&&current.getTag() instanceof String tag){
            s.onCover=false;s.action=tag;
        }
    }
    void restoreSection(){
        if(tab==HOME)return;
        Section s=sections[tab];filter=s.filter;sort=s.sort;page=s.page;
    }
    void to(int dest){
        if(dest==5){settings();return;}
        rememberSection();tab=dest;restoreSection();draw();
    }
    void draw(){
        if(gone())return;
        app.preparePosters(Collections.emptyList(),0,0);
        if(base!=null)root.removeView(base);
        handler.removeCallbacks(loadFeature);
        handler.removeCallbacks(enrich);
        Arrays.fill(strip,null);Arrays.fill(tiles,null);
        gridSerial++;visible=0;results.clear();
        boundShelf=null;lastMove=fastUntil=0;
        toolbar=grid=hero=rail=null;photo=featurePoster=null;footer=range=railHint=railName=railCount=null;
        title=meta=synopsis=primary=details=bookmark=null;firstTool=emptyAction=loadingPlaceholder=null;
        base=frame();root.addView(base,0,new FrameLayout.LayoutParams(u(960),u(540)));
        base.setBackgroundColor(INK);
        if(tab==HOME){
            buildShelves();photo=backdrop(base,344);
            featurePoster=put(base,new ImageView(this),652,66,144,216);
            featurePoster.setScaleType(ImageView.ScaleType.FIT_CENTER);
            featurePoster.setBackground(box(0x00000000,7,0,0));
            featurePoster.setClipToOutline(true);
            featurePoster.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
            hero=put(base,frame(),0,0,960,295);
            rail=put(base,frame(),0,294,960,242);
            railName=label(rail,"",41,5,351,32,19,PAPER,1);
            railHint=label(rail,"",400,6,393,32,12.5f,MUTED,0);
            railHint.setGravity(Gravity.END|Gravity.CENTER_VERTICAL);
            railCount=label(rail,"",800,6,118,32,13.3f,MUTED,1);
            railCount.setGravity(Gravity.END|Gravity.CENTER_VERTICAL);
            createHero();
        }else{
            wash(base,960,540,true,PANEL,INK,INK);
            grid=put(base,new CatalogGrid(),0,67,960,473);
            toolbar=put(grid,frame(),0,0,960,473);
            footer=label(grid,"",42,437,585,22,12.5f,MUTED,0);
            range=label(grid,"",635,437,283,22,12.5f,MUTED,1);
            range.setGravity(Gravity.END|Gravity.CENTER_VERTICAL);
        }
        logo(base,40,13);
        int[] left={163,259,354,450,748,794},width={93,93,93,68,42,42};
        for(int i=0;i<6;i++){
            int n=i;String txt=i<4?NAV[i]:"";
            View b=action(base,txt,i==4?FIND:i==5?GEAR:null,NAV[i],left[i],16,width[i],38,true,i==tab,()->to(n));
            nav[i]=b;b.setSelected(i==tab);
            if(i<4)fit((TextView)b,width[i]-4,11);
            if(tab==i)put(base,new View(this),left[i]+width[i]/2f-9,55,18,2.4f).setBackground(box(BEAM,2,0,0));
            b.setOnKeyListener((v,code,e)->{
                if(!arrow(code)||e.getAction()!=KeyEvent.ACTION_DOWN)return false;
                if(code==20)focus(tab==HOME?primary:firstTool);
                else if(code==21&&n>0)focus(nav[n-1]);else if(code==22&&n<5)focus(nav[n+1]);return true;
            });
        }
        TextClock clock=put(base,new TextClock(this),839,15,80,40);
        clock.setFormat24Hour("HH:mm");clock.setFormat12Hour("HH:mm");clock.setTypeface(app.bold);
        clock.setTextColor(PAPER);size(clock,16);clock.setGravity(Gravity.CENTER|Gravity.END);
        if(tab==HOME){
            if(trending.isEmpty())load(MOVIE,false);
            showFeature();row(false);focus(primary);
        }
        else{
            if(tab==MOVIE||tab==SERIES)load(tab,false);
            if(tab==SEARCH&&!term.isEmpty()&&search.isEmpty()&&!searching&&!searchError)requestSearch(false);
            else showGrid(-2);
        }
    }
    // Retain bookmarks from the retired catalog in My Library, without promoting them on Home.
    ArrayList<Film> homeLibrary(String prefix,boolean resume){
        ArrayList<Film> rows=app.library(prefix,resume);
        for(int i=rows.size()-1;i>=0;i--)if(rows.get(i).legacy)rows.remove(i);
        return rows;
    }
    private final List<Film> banners=new ArrayList<>();
    private TextView bannerPrev,bannerNext,bannerCount;
    private String shelfFilm="";
    void rotateBanner(int step){
        if(banners.size()<2)return;
        int at=indexOf(banners,featured.id);
        featured=app.feed.known(banners.get((at+step+banners.size())%banners.size()));
        showFeature();
    }
    void buildShelves(){
        shelves.clear();shelfNames.clear();
        ArrayList<Film> recent=homeLibrary("last:",true);
        shelf(anime?"Аниме · "+AnimeCatalog.MOVIES[animeModes[MOVIE]]:"Сейчас в кино",trending);
        shelf("Продолжить просмотр",recent);
        shelf("Избранное",homeLibrary("fav:",false));
        banners.clear();
        for(List<Film> items:shelves){
            for(Film item:items){
                if(banners.size()>=8)break;
                if(indexOf(banners,item.id)<0)banners.add(item);
            }
        }
        if(!banners.isEmpty()&&(featured==null||indexOf(banners,featured.id)<0))
            featured=app.feed.known(banners.get(0));
        if(shelves.isEmpty()){
            browsing=false;activeShelf="";line=index=0;
            featured=null;
        }else if(!browsing){
            line=index=0;
            shelfFilm="";
        }else{
            int previous=shelfNames.indexOf(activeShelf);
            line=previous<0?Math.min(line,shelves.size()-1):previous;
            List<Film> items=shelves.get(line);
            int match=previous<0?-1:indexOf(items,shelfFilm);
            index=match<0?Math.min(index,items.size()-1):match;
            rememberCover();
        }
    }
    static int indexOf(List<Film> items,String id){
        if(!id.isEmpty())for(int i=0;i<items.size();i++)if(items.get(i).id.equals(id))return i;
        return -1;
    }
    void shelf(String name,List<Film> list){if(!list.isEmpty()){shelves.add(list);shelfNames.add(name);}}
    String primaryCaption(Film f){
        if(app.resumePos(f)>0)return "Продолжить";
        if(app.fromSite(f))return "Смотреть";
        if(f.series&&AnimeCatalog.owns(f))return "Выбрать серию";
        if(f.series&&!f.web.isEmpty())return "Серии";
        if(!f.web.isEmpty())return "Смотреть";
        return f.series?"Серии":"Смотреть";
    }
    private void metadata(Film film,Luch.Answer<Film> done){
        if(AnimeCatalog.owns(film)){
            app.anime.detail(film,item->{if(!gone())done.accept(item);});
            return;
        }
        app.feed.resolve(film,match->{
            if(gone())return;
            if(match.web.isEmpty())done.accept(match);
            else app.cinema.detail(match,done);
        });
    }
    private void requestFeaturePoster(Film f){
        if(AnimeCatalog.owns(f)){
            if(!f.poster.isEmpty()&&!f.poster.equals(featurePoster.getTag()))app.poster(featurePoster,f,f.poster);
            return;
        }
        if(!ReleaseFeed.owns(f)||!f.backdrop().isEmpty())return;
        app.feed.requestPoster(f,url->{
            if(!url.isEmpty()&&!stopped&&!gone()&&tab==HOME&&featured==f&&featurePoster!=null
                &&panels.isEmpty()&&!url.equals(featurePoster.getTag()))
                app.poster(featurePoster,f,url);
        });
    }
    final Runnable enrich=()->{
        Film f=featured;
        if(stopped||gone()||tab!=HOME||!panels.isEmpty()||f==null)return;
        metadata(f,item->{
            if(stopped||gone()||tab!=HOME||featured!=f||!panels.isEmpty())return;
            if(item!=f){featured=item;showFeature();}
            if(item==f)requestFeaturePoster(item);
        });
    };
    void createHero(){
        title=label(hero,"",40,80,486,64,43,PAPER,2);
        title.setLetterSpacing(-.032f);
        title.setMaxLines(2);
        if(Build.VERSION.SDK_INT>=29)title.setBreakStrategy(android.graphics.text.LineBreaker.BREAK_STRATEGY_BALANCED);
        meta=label(hero,"",43,147,458,24,14.4f,MUTED,1);
        synopsis=paragraph(hero,"",43,177,414,55,Math.min(15.2f,17.4f/textFactor),2);
        int width=textFactor>1.15f?170:164,info=textFactor>1.15f?148:131;
        primary=action(hero,"Смотреть",PLAY,null,43,239,width,43,false,true,()->{
            if(featured!=null){play(featured);return;}
            if(busy[MOVIE]){to(MOVIE);return;}
            end[MOVIE]=false;offset[MOVIE]=0;
            load(MOVIE,false);showFeature();
        });
        details=btn(hero,"О фильме",INFO,null,54+width,239,info,()->detail(featured));
        bookmark=action(hero,"",SAVE,"Избранное",64+width+info,239,46,42,false,false,()->{
            Film f=featured;app.toggle(f);version=app.libraryVersion;restoreHome(bookmark);
            favoriteFeedback(f);
        });
        bookmark.setOnFocusChangeListener((v,on)->paintBookmark());
        int left=127+width+info;
        bannerPrev=action(hero,"",BACK,"Предыдущий баннер",left,239,42,42,false,false,()->rotateBanner(-1));
        bannerCount=label(hero,"",left+42,239,62,42,14,PAPER,1);
        bannerCount.setGravity(Gravity.CENTER);
        bannerNext=action(hero,"",RIGHT,"Следующий баннер",left+104,239,42,42,false,false,()->rotateBanner(1));
        View[] a={primary,details,bookmark,bannerPrev,bannerNext};
        for(int i=0;i<a.length;i++){
            int n=i;a[i].setOnKeyListener((v,k,e)->{
                if(!arrow(k)||e.getAction()!=0)return false;
                if(k==19)focus(nav[0]);if(k==20)row(true);
                if(k==21&&n>0)focus(a[n-1]);
                if(k==22&&n+1<a.length&&a[n+1].isShown())focus(a[n+1]);
                return true;
            });
        }
    }
    void paintBookmark(){
        if(featured==null)return;
        boolean marked=app.fav(featured);
        bookmark.setSelected(marked);
        bookmark.setContentDescription(marked?"Убрать из избранного":"Добавить в избранное");
        style(bookmark,"",SAVE,marked,bookmark.hasFocus(),false,marked);
    }
    void caption(TextView view,String text){
        if(text.equals(view.getTag()))return;
        view.setTag(text);
        view.setText(text);view.setContentDescription(text);
        size(view,14.5f);fit(view,Math.round(view.getLayoutParams().width/scale)-38,11);
        int pad=Math.max(u(6),(view.getLayoutParams().width-u(24)-Math.round(view.getPaint().measureText(text)))/2);
        view.setPadding(pad,0,pad,0);
    }
    void showFeature(){
        Film f=featured;
        handler.removeCallbacks(loadFeature);
        handler.removeCallbacks(enrich);
        int controls=f!=null&&banners.size()>1?View.VISIBLE:View.GONE;
        bannerPrev.setVisibility(controls);bannerNext.setVisibility(controls);bannerCount.setVisibility(controls);
        if(controls==View.VISIBLE){
            int at=indexOf(banners,f.id)+1;
            bannerCount.setText(String.format(Locale.ROOT,"%d / %d",at,banners.size()));
            bannerCount.setContentDescription("Баннер "+at+" из "+banners.size());
        }
        details.setVisibility(f==null?View.GONE:View.VISIBLE);
        bookmark.setVisibility(f==null?View.GONE:View.VISIBLE);
        if(featurePoster!=null&&(f==null||!f.backdrop().isEmpty()||(!ReleaseFeed.owns(f)&&!AnimeCatalog.owns(f))||
                !app.feed.poster(f).equals(featurePoster.getTag())))Luch.clearArt(featurePoster);
        if(f==null){
            Luch.clearArt(photo);
            boolean unavailable=failed[MOVIE]||end[MOVIE];
            size(title,32);title.setText(unavailable?"Каталог недоступен":"Загружаем фильмы…");
            meta.setText(catalogName());
            synopsis.setText(unavailable?"Проверьте интернет или откройте видео с устройства в настройках.":"");
            caption(primary,unavailable?"Повторить":"Все фильмы");
            return;
        }
        String art=f.backdrop();
        if(!stopped&&!art.equals(photo.getTag())){
            Luch.clearArt(photo);
            if(!art.isEmpty()){
                if(rapid())handler.postDelayed(loadFeature,220);
                else if(!browsing||app.cachedBackdrop(art))loadFeature.run();
                else handler.postDelayed(loadFeature,130);
            }
        }
        if(!stopped&&AnimeCatalog.owns(f))requestFeaturePoster(f);
        if(!stopped&&(!f.web.isEmpty()||ReleaseFeed.owns(f))&&art.isEmpty()){
            if(f!=app.cinema.details.get(f.id))handler.postDelayed(enrich,180);
            else requestFeaturePoster(f);
        }
        if(!f.name.contentEquals(title.getText())){
            float fitted=title.getTextSize()*u(482)/Math.max(1,title.getPaint().measureText(f.name));
            // Choose the final size before laying out a new title.
            float units=fitted<u(24)?Math.max(16,Math.min(24,1.77f*fitted/scale)):
                Math.min(Math.min(43*textFactor,47),fitted/scale);
            size(title,units/textFactor);
            title.setText(f.name);
        }
        long position=app.resumePos(f);
        String facts=f.shortFacts(),genre=f.genre();
        SpannableString line=new SpannableString(facts+(position>0?(facts.isEmpty()?"":"\u2003")+"С "+Luch.time(position):""));
        if(!genre.isEmpty())line.setSpan(new ForegroundColorSpan(BEAM),0,genre.length(),Spanned.SPAN_EXCLUSIVE_EXCLUSIVE);
        meta.setText(line);
        synopsis.setText(f.desc);
        caption(primary,primaryCaption(f));caption(details,f.series?"О сериале":"О фильме");
        paintBookmark();
    }
    void fit(TextView t,int w,float min){
        float width=t.getPaint().measureText(t.getText().toString());
        if(width>u(w))size(t,Math.max(min,(t.getTextSize()/scale/textFactor)*u(w)/width));
    }
    void restoreHome(View previous){
        boolean onCover=previous instanceof Cover;
        buildShelves();showFeature();row(false);
        if(featured==null&&(onCover||previous==details||previous==bookmark))focus(primary);
        else if(onCover)focus(strip[index-railStart]);
        else if(previous!=null&&previous.isAttachedToWindow())focus(previous);
        else focus(primary);
    }
    void rememberCover(){
        browsing=true;activeShelf=shelfNames.get(line);rows.putInt(activeShelf,index);
        shelfFilm=shelves.get(line).get(index).id;
    }
    void homeFocus(int at){
        index=at;rememberCover();
        showRailCount(shelves.get(line),true);
        homeHint();
    }
    void homeHint(){
        if(line>=shelves.size()||index>=shelves.get(line).size())return;
        Film selected=shelves.get(line).get(index);
        railHint.setText((activeShelf.equals("Продолжить просмотр")?"ОК · Продолжить":"ОК · Подробнее")
            +"    Удержать ОК · "+(app.fav(selected)?"Убрать":"В избранное"));
        size(railHint,12.5f);fit(railHint,389,10.5f);
    }
    void favoriteFeedback(Film film){
        TextView hint=tab==HOME?railHint:footer;
        String text=app.fav(film)?"Добавлено в избранное":"Удалено из избранного";
        hint.setText(text);hint.announceForAccessibility(text);
        handler.postDelayed(()->{
            if(gone()||hint!=(tab==HOME?railHint:footer)||!text.contentEquals(hint.getText()))return;
            View current=getCurrentFocus();
            if(tab==HOME){
                if(current instanceof Cover)homeHint();else railHint.setText("");
            }else if(current instanceof Cover c&&c.film!=null)gridFocus(c);
            else footer.setText(status);
        },1800);
    }
    private void showRailCount(List<Film> list,boolean selected){
        railCount.setText(list==trending&&busy[MOVIE]?"Загрузка…":selected?(index+1)+" из "+list.size():"");
    }
    void row(boolean select){
        if(shelves.isEmpty()){
            rail.setVisibility(View.GONE);boundShelf=null;
            for(Cover cover:strip)if(cover!=null)cover.bind(null);
            return;
        }
        rail.setVisibility(View.VISIBLE);
        List<Film> list=shelves.get(line);
        String shelf=shelfNames.get(line);
        if(!shelf.contentEquals(railName.getText()))railName.setText(shelf);
        showRailCount(list,select);
        String offsetKey="start."+shelfNames.get(line);
        int start=rows.getInt(offsetKey,0);
        if(index<start||index>=start+strip.length)start=index-4;
        int old=railStart;
        railStart=Math.max(0,Math.min(start,list.size()-strip.length));
        // Keep overlapping posters and their in-progress image requests.
        if(shelf.equals(boundShelf)&&old!=railStart&&Math.abs(old-railStart)<strip.length){
            Collections.rotate(Arrays.asList(strip),old-railStart);
            for(int i=0;i<strip.length;i++)strip[i].moveTo(i);
        }
        boundShelf=shelf;
        rows.putInt(offsetKey,railStart);
        for(int k=0;k<strip.length;k++){
            if(strip[k]==null)strip[k]=new Cover(rail,k,true);
            int i=railStart+k;
            strip[k].bind(i<list.size()?list.get(i):null);
        }
        if(!stopped)app.preparePosters(list,railStart+strip.length,strip.length);
        if(select){
            Cover dest=strip[index-railStart];
            if(dest.hasFocus())homeFocus(index);else focus(dest);
        }
    }
    void moveHome(int slot,int key){
        if(shelves.isEmpty()||key==19&&line==0){focus(primary);return;}
        if(key==19||key==20){
            int next=line+(key==19?-1:1);
            if(next>=shelves.size()){railHint.setText("↑  Предыдущая подборка");return;}
            line=next;
            index=Math.min(rows.getInt(shelfNames.get(line),0),shelves.get(line).size()-1);
            row(true);return;
        }
        int next=railStart+slot+(key==21?-1:1);
        if(next<0||next>=shelves.get(line).size())return;
        if(next>=railStart&&next<railStart+strip.length)focus(strip[next-railStart]);
        else{index=next;row(true);}
        if(key==22&&shelves.get(line)==trending&&nearEnd(key,next,trending.size(),strip.length)
            &&!failed[MOVIE]&&offset[MOVIE]>0&&applied[MOVIE].equals(anime?animeRules(MOVIE):""))load(MOVIE,true);
    }

    // Only the slots still visible after scrolling may request supplemental artwork.
    private int resolving;
    private void schedulePosters(){
        handler.removeCallbacks(resolvePoster);
        handler.postDelayed(resolvePoster,260);
    }
    private final Runnable resolvePoster=()->{
        if(stopped||gone()||resolving>=2||!panels.isEmpty())return;
        for(Cover card:tab==HOME?strip:tiles){
            if(card==null||!card.isShown()||card.film==null||!ReleaseFeed.owns(card.film)
                ||card.film==card.requested||!"".equals(card.image.getTag()))continue;
            Film expected=card.film;
            card.requested=expected;
            resolving++;
            app.feed.requestPoster(expected,url->{
                resolving--;
                if(!gone()&&card.film==expected&&card.isAttachedToWindow()&&!url.isEmpty())
                    app.poster(card.image,expected,url);
                if(!gone())schedulePosters();
            });
            schedulePosters();
            break;
        }
    };
    // Seven reusable slots on the home rail, fourteen on a catalog page.
    private static final int[] COVER_TONES={0xff394f68,0xff565072,0xff305951,0xff68483e,0xff684359,0xff445165};
    final class Cover extends FrameLayout {
        int slot;
        final int initialSlot;
        int boundVersion=-1;
        Film requested;
        final TextView fallback,caption,year;
        TextView releaseYear,releaseGenre;
        final ImageView image;
        final View badge,flag,track,bar;
        Film film;
        Cover(FrameLayout parent,int slot,boolean home){
            super(Main.this);this.slot=initialSlot=slot;
            int x=42+127*(slot%7),y=home?48:65+slot/7*191,w=114,h=home?158:150;
            put(parent,this,x,y,w,h);
            setBackground(box(TILE,6,0,0));setClipToOutline(true);
            fallback=label(this,"",6,8,w-12,h-16,13,MUTED,1);
            fallback.setGravity(Gravity.CENTER);fallback.setMaxLines(5);
            fallback.setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
            image=put(this,new ImageView(Main.this),0,0,w,h);image.setScaleType(ImageView.ScaleType.CENTER_CROP);
            year=home?null:label(this,"",5,h-29,46,19,10.8f,PAPER,1);
            if(year!=null){year.setGravity(Gravity.CENTER);year.setBackground(box(0xe0100f16,4,0,0));year.setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);}
            badge=put(this,new View(Main.this),w-28,6,22,24);badge.setBackground(box(INK,6,0,0));
            flag=put(this,new View(Main.this),w-24,10,14,16);flag.setBackground(new Icon(SAVE,BEAM,14,true));
            track=put(this,new View(Main.this),0,h-5,w,5);track.setBackgroundColor(SHADE);
            bar=put(this,new View(Main.this),0,h-5,w,5);bar.setBackgroundColor(BEAM);bar.setPivotX(0);
            caption=label(parent,"",x,home?210:y+152,w,home?22:25,home?12.7f:12.9f,MILK,1);
            caption.setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
            key(this,()->{
                if(film==null)return;
                if(home&&activeShelf.equals("Продолжить просмотр"))play(film);else detail(film);
            });
            setOnFocusChangeListener((v,on)->{
                setForeground(on?new LayerDrawable(new Drawable[]{box(0,6,4,INK),box(0,6,3,FOCUS_COLOR)}):null);
                caption.setTextColor(on?FOCUS_COLOR:MILK);
                setElevation(u(on?4:0));
                float zoom=on?1.048f:1;
                if(rapid()){animate().cancel();setScaleX(zoom);setScaleY(zoom);}
                else animate().scaleX(zoom).scaleY(zoom).setDuration(125).start();
                if(!panels.isEmpty()||home!=(tab==HOME)||(home?railHint:footer)==null)return;
                if(home){
                    if(on&&film!=null)homeFocus(railStart+this.slot);
                    else {railHint.setText("");railCount.setText("");}
                }else if(on&&film!=null)gridFocus(this);
                else{footer.setText(status);footer.setTextColor(MUTED);}
            });
            setOnKeyListener((v,k,e)->{
                if(!arrow(k)||e.getAction()!=KeyEvent.ACTION_DOWN)return false;
                noteMove();
                if(home)moveHome(this.slot,k);else moveGrid(this.slot,k);
                return true;
            });
            setOnLongClickListener(v->{
                Film item=film;if(item==null)return true;
                app.toggle(item);version=app.libraryVersion;
                if(home)restoreHome(this);else refreshGrid();
                favoriteFeedback(item);return true;
            });
        }
        void moveTo(int next){
            slot=next;
            int offset=u(42+127*slot)-u(42+127*initialSlot);
            setTranslationX(offset);caption.setTranslationX(offset);
        }
        void titleCard(Film f){
            if(!ReleaseFeed.owns(f)&&!AnimeCatalog.owns(f)){
                if(releaseYear!=null){
                    releaseYear.setVisibility(GONE);releaseGenre.setVisibility(GONE);
                    fallback.setTextColor(MUTED);fallback.setMaxLines(5);
                    setBackground(box(TILE,6,0,0));
                }
                return;
            }
            if(releaseYear==null){
                int h=getLayoutParams().height;
                releaseYear=label(this,"",10,8,90,18,11.3f,0xffe6e9f1,1);
                releaseGenre=label(this,"",9,h/scale-29,96,20,10.8f,0xffcbd4df,0);
                releaseGenre.setGravity(Gravity.CENTER);
                for(TextView v:new TextView[]{releaseYear,releaseGenre}){
                    v.setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
                    removeView(v);addView(v,0);
                }
            }
            int tone=COVER_TONES[(f.id.hashCode()&0x7fffffff)%COVER_TONES.length];
            GradientDrawable gradient=new GradientDrawable(GradientDrawable.Orientation.TL_BR,new int[]{tone,0xff211c30});
            gradient.setCornerRadius(u(6));setBackground(gradient);
            fallback.setTextColor(PAPER);fallback.setMaxLines(textFactor>1.1f?3:4);
            releaseYear.setText(f.year>0?Integer.toString(f.year):"");
            releaseGenre.setText(f.genre().isEmpty()?(f.series?"Сериал":"Фильм"):f.genre());
            releaseYear.setVisibility(VISIBLE);releaseGenre.setVisibility(tab==SEARCH?GONE:VISIBLE);
        }
        void bind(Film f){
            if(f!=null&&film==f&&boundVersion==app.libraryVersion&&image.getDrawable()!=null)return;
            boundVersion=app.libraryVersion;
            film=f;
            setVisibility(f==null?GONE:VISIBLE);caption.setVisibility(getVisibility());
            if(f==null){Luch.clearArt(image);return;}
            titleCard(f);fallback.setText(f.name);caption.setText(f.name);
            String poster=app.feed.poster(f);
            if(!poster.equals(image.getTag())||image.getDrawable()==null)app.poster(image,f,poster);
            if(poster.isEmpty()&&ReleaseFeed.owns(f))schedulePosters();
            if(year!=null){year.setVisibility(tab==SEARCH&&f.year>0?VISIBLE:GONE);year.setText(String.valueOf(f.year));}
            boolean favorite=app.fav(f);
            badge.setVisibility(favorite?VISIBLE:GONE);flag.setVisibility(badge.getVisibility());
            float progress=app.fraction(f);
            track.setVisibility(progress>0?VISIBLE:GONE);bar.setVisibility(track.getVisibility());
            bar.setScaleX(Math.min(progress,1));
            setContentDescription(f.name+", "+f.facts()+(favorite?", В избранном":"")+(app.watched(f)?", Просмотрено":""));
        }
    }
    boolean anime;
    private final CombinedCatalog[] combined=new CombinedCatalog[4];
    final int[] animeModes=new int[4];
    String regularName(){return tab==SERIES?"Сериалы":tab==SEARCH?"Кино и сериалы":"Фильмы";}
    String catalogName(){return anime?"Аниме":regularName();}
    int catalogRevision;
    final int[] requestId=new int[4];
    final String[] applied={"","","",""};
    boolean cinemaGrid(){return !anime&&(tab==MOVIE||tab==SERIES);}
    int animeYear(int dest){
        return dest==tab&&animeModes[dest]==0&&filter.start==filter.end&&filter.start>=1900?filter.start:0;
    }
    String animeRules(int dest){return "anime"+animeModes[dest]+"-"+animeYear(dest);}
    String rules(){
        if(anime&&(tab==MOVIE||tab==SERIES))return animeRules(tab);
        if(cinemaGrid())return CinemaWeb.filters(filter,app.cinema.genres,app.cinema.countries);
        return "";
    }
    void changeCatalog(){
        Panel p=panel("Что показывать","Выбор действует в фильмах, сериалах и поиске. В разделе «Аниме» доступны русские озвучки.");
        for(String name:new String[]{regularName(),"Аниме"}){
            boolean selected=name.equals(catalogName());
            TextView choice=p.item(name,selected?CHECK:null,()->{
                pop();if(selected)return;
                anime=name.equals("Аниме");
                app.prefs.edit().putBoolean("animeCatalog",anime).apply();
                catalogRevision++;searchSerial++;
                shows.clear();movies.clear();search.clear();trending.clear();
                for(int i=MOVIE;i<=SEARCH;i++)sections[i]=new Section();
                for(int i=1;i<=2;i++){combined[i]=null;busy[i]=failed[i]=end[i]=false;offset[i]=0;applied[i]="";}
                filter=new Film.Filter();page=sort=0;searching=searchError=false;
                restoreSection();draw();
            });
            choice.setSelected(selected);if(selected)focus(choice);
        }
    }
    void animeCollection(){
        Panel p=panel("Подборка",tab==SERIES?"В «Новых сериях» собраны свежие выпуски AniLiberty с русской озвучкой.":"Полнометражное аниме по популярности и новизне.");
        String[] options=tab==SERIES?AnimeCatalog.SERIES:AnimeCatalog.MOVIES;
        for(int i=0;i<options.length;i++){
            int mode=i;
            TextView item=p.item(options[i],animeModes[tab]==i?CHECK:null,()->{
                pop();if(mode==animeModes[tab])return;
                animeModes[tab]=mode;
                app.prefs.edit().putInt(tab==MOVIE?"animeMovies":"animeSeries",mode).apply();
                if(tab==MOVIE)trending.clear();
                page=0;sort=0;filter=new Film.Filter();sections[tab].resetPosition();sections[tab].action="collection";
                showGrid(-2);
            });
            if(i==animeModes[tab])focus(item);
        }
    }
    void load(int dest,boolean more){
        String args=anime?animeRules(dest):dest==tab?rules():"";
        List<Film> all=dest==MOVIE?movies:shows;
        if(!args.equals(applied[dest])){
            all.clear();offset[dest]=0;busy[dest]=end[dest]=false;applied[dest]=args;
        }
        if(busy[dest]||end[dest]||!more&&offset[dest]>0)return;
        busy[dest]=true;failed[dest]=false;
        if(more&&tab==dest&&range!=null)range.setText("Загрузка…");
        if(more&&tab==HOME&&dest==MOVIE&&line<shelves.size()&&shelves.get(line)==trending)
            showRailCount(trending,true);
        int rev=catalogRevision,token=++requestId[dest],initialSize=all.size();
        if(!anime){loadCombined(dest,args,rev,token,all);return;}
        class AnimePage {
            final List<Film> input=new ArrayList<>(all);
            boolean current(){return !gone()&&rev==catalogRevision&&token==requestId[dest];}
            void receive(List<Film> items,boolean complete){
                if(!current())return;
                if(items!=null)input.addAll(items);
                List<Film> snapshot=new ArrayList<>(input);
                app.browse(()->CombinedCatalog.unique(snapshot),rows->{
                    if(!current())return;
                    if(rows!=null){
                        all.clear();all.addAll(rows);
                        if(dest==MOVIE){trending.clear();trending.addAll(all);}
                    }
                    if(complete){
                        busy[dest]=false;
                        failed[dest]=items==null||rows==null;
                        if(!failed[dest]){
                            offset[dest]++;
                            end[dest]=items.isEmpty()||all.size()==initialSize;
                        }
                    }
                    refreshCatalog(dest,dest==MOVIE);
                    if(complete)primeNext(dest);
                });
            }
        }
        AnimePage page=new AnimePage();
        app.anime.list(dest==SERIES,animeModes[dest],offset[dest],null,animeYear(dest),
            items->page.receive(items,false),items->page.receive(items,true));
    }
    private void primeNext(int dest){
        if(stopped||!panels.isEmpty()||offset[dest]!=1||end[dest]||failed[dest])return;
        if(tab==dest||tab==HOME&&dest==MOVIE&&applied[dest].equals(anime?animeRules(dest):""))
            load(dest,true);
    }
    private void refreshCatalog(int dest,boolean home){
        if(tab==dest)refreshGrid();
        else if(tab==HOME&&panels.isEmpty()&&home)restoreHome(getCurrentFocus());
    }
    private void loadCombined(int dest,String args,int rev,int token,List<Film> all){
        int index=offset[dest];
        CombinedCatalog catalog=index==0?new CombinedCatalog():new CombinedCatalog(combined[dest]);
        int year=dest==MOVIE&&dest==tab&&filter.start>=1900&&filter.start==filter.end?filter.start:0;
        class Page {
            List<Film> extras;
            boolean webDone,feedDone=index>0,webFailed,feedFailed,last;
            boolean current(){return !gone()&&rev==catalogRevision&&token==requestId[dest];}
            void fail(){
                busy[dest]=false;failed[dest]=true;
                refreshCatalog(dest,dest==MOVIE&&args.isEmpty());
            }
            void display(){
                all.clear();all.addAll(catalog.items());
                if(dest==MOVIE&&args.isEmpty()){trending.clear();trending.addAll(all);}
                refreshCatalog(dest,dest==MOVIE&&args.isEmpty());
            }
            void publish(){
                if(!webDone)return;
                if(!feedDone){display();return;}
                app.browse(()->{
                    if(extras!=null)catalog.supplement(extras);
                    catalog.appendExtras(last||webFailed);
                    return catalog;
                },result->{
                    if(!current())return;
                    if(result==null){fail();return;}
                    busy[dest]=false;
                    failed[dest]=webFailed&&(index>0||catalog.items().isEmpty())||feedFailed&&catalog.items().isEmpty();
                    if(webFailed&&!failed[dest])last=true;
                    end[dest]=last&&!failed[dest];
                    combined[dest]=catalog;
                    if(!failed[dest])offset[dest]=index+1;
                    display();
                    primeNext(dest);
                });
            }
            void web(List<Film> rows){
                if(!current())return;
                webFailed=rows==null;
                app.browse(()->!webFailed&&!catalog.primaryPage(rows),isLast->{
                    if(!current())return;
                    if(isLast==null){fail();return;}
                    webDone=true;
                    last=isLast;
                    publish();
                });
            }
            void feed(List<Film> rows){
                if(!current())return;
                feedDone=true;
                feedFailed=rows==null;
                extras=rows;
                publish();
            }
        }
        Page page=new Page();
        app.cinema.list(dest==SERIES,"",index,args,page::web);
        if(index==0)app.feed.list(dest==SERIES,year,null,page::feed);
    }
    void refreshGrid(){
        if(!panels.isEmpty()||tab==HOME)return;
        rememberSection();showGrid(-2);
    }
    String recentKey(){return anime?"recentAnime":"recentCinema";}
    List<String> recentSearches(){
        List<String> list=new ArrayList<>();
        try{
            JSONArray saved=new JSONArray(app.prefs.getString(recentKey(),"[]"));
            for(int i=0;i<Math.min(8,saved.length());i++)list.add(saved.getString(i));
        }catch(JSONException ignored){}
        return list;
    }
    void showRecent(){
        Panel p=panel("Последние запросы",anime?"Аниме":"Фильмы и сериалы");
        for(String q:recentSearches())p.item(q,null,()->{pop();find(q);});
        p.item("Очистить список",null,()->{
            app.prefs.edit().remove(recentKey()).apply();
            pop();showGrid(-2);focus(firstTool);
        });
    }
    void find(String q){
        term=q.trim();search.clear();page=0;sections[SEARCH].resetPosition();
        if(!term.isEmpty()&&term.length()<=160){
            List<String> list=recentSearches();
            for(int i=list.size()-1;i>=0;i--)if(term.equalsIgnoreCase(list.get(i)))list.remove(i);
            list.add(0,term);
            if(list.size()>8)list.remove(8);
            app.prefs.edit().putString(recentKey(),new JSONArray(list).toString()).apply();
        }
        requestSearch(false);
    }
    void requestSearch(boolean retry){
        int serial=++searchSerial;
        searchError=false;

        searching=!term.isEmpty();showGrid(-2);
        if(!searching)return;
        CatalogCore.Query parsed=new CatalogCore.Query(term,anime);
        String query=parsed.title;
        class Search {
            final List<Film> primary=new ArrayList<>(),extra=new ArrayList<>(),rutube=new ArrayList<>();
            boolean webDone,feedDone,rutubeDone,hasResponse;
            volatile int revision;
            void submit(Luch.CatalogJob<List<Film>> job,boolean complete){
                int snapshot=++revision;
                // A faster feed may already have contributed a newer, cumulative snapshot.
                app.browse(()->serial==searchSerial&&snapshot==revision?job.run():null,rows->{
                    if(snapshot==revision)update(rows,complete);
                });
            }
            boolean current(){return !gone()&&serial==searchSerial;}
            void update(List<Film> rows,boolean complete){
                if(!current())return;
                searching=!complete;
                searchError=complete&&(!hasResponse||rows==null);
                if(rows!=null){search.clear();search.addAll(rows);}
                if(tab==SEARCH)refreshGrid();
            }
            void anime(List<Film> items,boolean complete){
                if(!current())return;
                hasResponse=items!=null;
                if(items!=null)primary.addAll(items);
                List<Film> snapshot=new ArrayList<>(primary);
                submit(()->CombinedCatalog.unique(snapshot),complete);
            }
            void publish(){
                if(!current())return;
                boolean complete=webDone&&feedDone&&rutubeDone;
                List<Film> first=new ArrayList<>(primary),supplement=new ArrayList<>(extra);
                supplement.addAll(rutube);
                submit(()->CombinedCatalog.search(first,supplement,query),complete);
            }
            void web(List<Film> items){
                if(!current())return;
                webDone=true;
                if(items!=null){primary.addAll(items);hasResponse=true;}
                publish();
            }
            void feed(List<Film> items){
                if(!current()||items==null)return;
                hasResponse=true;
                extra.addAll(items);
                if(!items.isEmpty())publish();
            }
        }
        Search blend=new Search();
        if(anime){
            blend.primary.addAll(search);
            Luch.Answer<List<Film>> receive=items->blend.anime(items,true);
            if(videoSearch)app.anime.videoSearch(parsed,receive);
            else app.anime.list(false,0,0,parsed,0,items->blend.anime(items,false),receive);
            return;
        }
        app.cinema.list(false,query,0,"",items->{
            if(items!=null&&parsed.year>0){
                items=new ArrayList<>(items);
                items.removeIf(f->f.year!=parsed.year);
            }
            blend.web(items);
        });
        app.feed.search(parsed,blend::feed,()->{blend.feedDone=true;if(blend.webDone)blend.publish();});
        app.io.execute(()->{
            List<Film> rows=new ArrayList<>();
            if(serial!=searchSerial)return;
            try{rows.addAll(app.videos.catalog(parsed));}catch(Exception ignored){}
            app.ui.post(()->{
                if(!blend.current())return;
                blend.rutubeDone=true;
                blend.rutube.addAll(rows);
                if(!rows.isEmpty())blend.hasResponse=true;
                blend.publish();
            });
        });
    }
    void inputSearch(){input("Поиск",anime?"Название или год выпуска":"Название фильма или сериала",term,"Найти",this::find,false);}
    TextView tool(String tag,TextView button){
        button.setTag(tag);
        int w=button.getLayoutParams().width;
        if(button.getText().length()>0&&!"query".equals(tag))fit(button,Math.round(w/scale)-16-(button.getCompoundDrawables()[0]!=null?24:0),10);
        return button;
    }
    // -2 restores by stable action / film key, -1 uses the section default,
    // non-negative values explicitly select an item on the current page.
    void showGrid(int selected){
        if((tab==MOVIE||tab==SERIES)&&!rules().equals(applied[tab]))load(tab,false);
        int serial=++gridSerial,dest=tab;
        Section section=sections[tab];
        if(selected!=-2){section.resetPosition();section.slot=Math.max(0,selected);section.onCover=selected>=0;}
        List<Film> source=tab==MOVIE?movies:tab==SERIES?shows:tab==SEARCH?search:app.library(history==0?"fav:":"last:",false);
        if(source.isEmpty()||filter.count()==0&&sort==0){
            renderGrid(selected,source);
            return;
        }
        Film.Filter rules=filter.snapshot();
        int order=sort;
        boolean cinema=cinemaGrid();
        List<Film> snapshot=new ArrayList<>(source);
        if(firstTool==null)footer.setText("Загружаем данные каталога…");
        app.browse(()->serial!=gridSerial?null:CatalogCore.filter(snapshot,rules,order,cinema,
            film->PlaybackLibrary.readBookmark(app,film).optBoolean("finished"),app::available),items->{
            if(!gone()&&serial==gridSerial&&tab==dest&&panels.isEmpty())renderGrid(selected,items);
        });
    }
    private volatile int gridSerial;
    private void renderGrid(int selected,List<Film> items){
        View previous=getCurrentFocus();
        boolean keepNav=selected==-2&&toolbar.getChildCount()>0&&previous!=null&&Arrays.asList(nav).contains(previous);
        Section section=sections[tab];
        results.clear();
        if(items!=null)results.addAll(items);
        int match=indexOf(results,section.id);
        if(match<0&&!anime&&tab!=LIB&&!section.key.isEmpty())match=CombinedCatalog.indexByKey(results,section.key);
        if(match>=0){
            page=Math.max(0,match/7-section.slot/7);
            section.slot=match-page*7;
        }
        page=Math.max(0,Math.min(page,Math.max(0,(results.size()-1)/7-1)));
        if(match>=0)section.slot=match-page*7;
        // Removing the focused tool can make Android focus the first existing
        // cover synchronously. Do not let that intermediate focus replace the
        // section bookmark while rebuilding the controls or binding the tiles.
        grid.setDescendantFocusability(ViewGroup.FOCUS_BLOCK_DESCENDANTS);
        toolbar.removeAllViews();emptyAction=loadingPlaceholder=null;
        boolean loading=tab==SEARCH?searching:busy[tab],offline=tab==SEARCH?searchError:failed[tab];
        final String catalog=catalogName();
        ArrayList<View> tools=new ArrayList<>();
        if(tab==SEARCH){
            boolean hasHistory=!term.isEmpty()&&!recentSearches().isEmpty();
            int width=(offline?194:anime?237:305)-(hasHistory?54:0);
            tools.add(tool("query",btn(toolbar,term.isEmpty()?(anime?"Название или год":"Введите название"):term,null,term.isEmpty()?"Поиск":"Поиск, "+term,42,5,width,this::inputSearch)));
            tools.add(tool("mic",btn(toolbar,"",MIC,"Голосовой поиск",50+width,5,46,this::voice)));
            if(hasHistory){
                tools.add(tool("recent",btn(toolbar,"",RECENT,"Последние запросы",104+width,5,46,this::showRecent)));
                width+=54;
            }
            tools.add(tool("catalog",btn(toolbar,catalog,null,"Каталог, "+catalog,105+width,5,offline?118:anime?102:158,this::changeCatalog)));
            if(anime&&!offline){
                TextView toggle=tool("available",action(toolbar,"С видео",videoSearch?CHECK:null,
                    "Только с видео AniLiberty, "+(videoSearch?"включено":"выключено"),452,5,116,42,false,videoSearch,()->{
                        videoSearch=!videoSearch;
                        search.clear();page=0;sections[SEARCH].resetPosition();
                        sections[SEARCH].action="available";requestSearch(false);
                    }));
                toggle.setSelected(videoSearch);tools.add(toggle);
            }
            if(offline)tools.add(tool("retry",btn(toolbar,"Повторить",null,null,426,5,142,()->requestSearch(true))));
        }else if(tab==LIB){
            for(int i=0;i<2;i++){
                int n=i;
                TextView choice=tool(n==0?"favorites":"history",action(toolbar,n==0?"Избранное":"История",null,null,42+n*146,6,139,41,false,n==history,()->{
                    if(history!=n){history=n;page=0;showGrid(-1);}
                }));
                choice.setSelected(n==history);tools.add(choice);
            }
        }else{
            TextView heading=label(toolbar,"Каталог",42,4,184,45,23,PAPER,2);fit(heading,181,16);
            tools.add(tool("catalog",action(toolbar,catalog,CHOOSE,"Каталог, "+catalog,233,5,150,42,true,false,this::changeCatalog)));
            if(anime&&!offline){
                String collection=(tab==SERIES?AnimeCatalog.SERIES:AnimeCatalog.MOVIES)[animeModes[tab]];
                tools.add(tool("collection",action(toolbar,collection,CHOOSE,"Подборка, "+collection,393,5,175,42,true,false,this::animeCollection)));
            }
            else if(!end[tab]&&(offline||!anime&&results.size()<=tiles.length))tools.add(tool("more",action(toolbar,loading?"Загружаем…":offline?"Повторить":"Загрузить ещё",offline?AGAIN:PLUS,null,393,5,175,42,true,false,()->{
                if(!busy[tab]){load(tab,true);refreshGrid();}
            })));
        }
        View filters=tool("filters",action(toolbar,filter.count()>0?"Фильтры "+filter.count():"Фильтры",TUNE,null,578,5,142,42,true,false,this::filters));tools.add(filters);
        tools.add(tool("sort",action(toolbar,SORT[sort],ORDER,"Сортировка, "+SORT[sort],730,5,188,42,true,false,()->{
            Panel p=panel("Сортировка","");
            for(int i=0;i<SORT.length;i++){
                int n=i;
                TextView choice=p.item(SORT[n],i==sort?CHECK:null,()->{
                    pop();if(sort!=n){sort=n;page=0;section.resetPosition();section.action="sort";showGrid(-2);}
                });
                choice.setSelected(i==sort);if(i==sort)focus(choice);
            }
        })));
        firstTool=tools.get(tab==LIB?history:0);
        if(results.isEmpty()){
            boolean emptyQuery=tab==SEARCH&&term.isEmpty();
            String msg=loading?(anime&&!videoSearch?"Проверяем русскую озвучку…":"Загружаем…"):offline?"Нет связи с каталогом":emptyQuery?"Что посмотрим?":filter.count()>0?"Нет совпадений по фильтрам":tab==LIB?(history==1?"История пуста":"В избранном пока пусто"):"Ничего не найдено";
            String tip=loading?"":offline?"Проверьте интернет и выберите «Повторить».":emptyQuery?(anime?"Введите название, год или оба сразу. Например, «Ария 2005».":"Введите название или воспользуйтесь микрофоном на пульте."):filter.count()>0?"Измените условия или сбросьте фильтры.":tab==LIB?(history==1?"Здесь появятся фильмы и сериалы, которые вы смотрите в Vesper.":"Удерживайте ОК на обложке, чтобы добавить фильм."):tab==SEARCH&&anime?"Попробуйте другое название или введите год, например «2005».":tab==SEARCH&&!anime?"Для поиска в архиве добавьте год, например «Интерстеллар 2014».":"Попробуйте другое название.";
            if(items==null){
                msg="Не удалось обработать каталог";
                tip="Выберите «Повторить».";
            }else if(tab==SEARCH&&anime&&videoSearch&&!loading&&filter.count()==0&&!emptyQuery){
                msg=offline?"AniLiberty не отвечает":"У AniLiberty нет видео по этому запросу";
                tip="Вернитесь ко всему каталогу, чтобы найти другие озвучки и раздачи.";
            }
            if(items!=null&&!anime&&!loading&&!offline&&(tab==MOVIE||tab==SERIES)&&!end[tab]&&filter.count()>0)
                tip="Среди загруженных нет совпадений. Выберите «Загрузить ещё» или сбросьте фильтры.";
            label(toolbar,msg,60,177,840,43,24,PAPER,1).setGravity(Gravity.CENTER);
            label(toolbar,tip,60,223,840,38,15,MUTED,0).setGravity(Gravity.CENTER);
            if(items==null){
                emptyAction=btn(toolbar,"Повторить",AGAIN,null,355,277,250,()->showGrid(-2));
                emptyAction.setTag("empty");route(emptyAction,firstTool,null,null,null);
            }else if(!loading&&tab==SEARCH&&anime&&videoSearch&&!emptyQuery&&filter.count()==0){
                emptyAction=btn(toolbar,"Искать во всём каталоге",null,null,333,277,294,()->{videoSearch=false;find(term);});
                emptyAction.setTag("empty");route(emptyAction,firstTool,null,null,null);
            }else if(emptyQuery&&!recentSearches().isEmpty()){
                emptyAction=btn(toolbar,"Последние запросы",null,null,345,277,270,this::showRecent);
                emptyAction.setTag("empty");route(emptyAction,firstTool,null,null,null);
            }else if(!loading&&!offline&&!emptyQuery){
                if(filter.count()>0)emptyAction=btn(toolbar,"Сбросить фильтры",null,null,355,277,250,()->{filter=new Film.Filter();page=0;showGrid(0);});
                else if(tab==LIB)emptyAction=btn(toolbar,"Выбрать фильм",null,null,355,277,250,()->to(MOVIE));
                if(emptyAction!=null){emptyAction.setTag("empty");route(emptyAction,firstTool,null,null,null);}
            }
        }
        status=tab==LIB?(history==1?"":"Удерживайте ОК на обложке, чтобы убрать из избранного"):
            tab==SEARCH?(anime?videoSearch?"С видео · русская озвучка AniLiberty":"Аниме · русский звук · сериалы от двух озвученных серий":"Поиск · "+catalog):anime?tab==SERIES?"Каждый сезон доступен отдельной карточкой":"Полнометражные аниме":"Удерживайте ОК на обложке, чтобы добавить в избранное";
        if(offline)status=!anime&&!results.isEmpty()?"Часть каталога недоступна. Выберите «Повторить».":"Каталог недоступен. Выберите «Повторить».";
        else if(loading)status="Загружаем данные каталога…";
        if(results.isEmpty())status="";
        footer.setText(status);footer.setTextColor(MUTED);
        for(int i=0;i<tools.size();i++){
            int n=i;tools.get(i).setOnKeyListener((v,k,e)->{
                if(!arrow(k)||e.getAction()!=KeyEvent.ACTION_DOWN)return false;
                if(k==19)focus(nav[tab]);
                if(k==20)focus(visible>0?tiles[Math.min(section.slot,visible-1)]:emptyAction);
                if(k==21&&n>0)focus(tools.get(n-1));
                if(k==22&&n+1<tools.size())focus(tools.get(n+1));
                return true;
            });
        }
        drawPage();
        grid.setDescendantFocusability(ViewGroup.FOCUS_AFTER_DESCENDANTS);
        if(keepNav){focus(previous);return;}
        if(section.onCover&&visible>0)focusTile(section.slot);
        else{
            View target=section.action.isEmpty()?null:toolbar.findViewWithTag(section.action);
            if(target==null&&items==null)target=emptyAction;
            if(target==null&&offline&&results.isEmpty())target=toolbar.findViewWithTag(tab==SEARCH?"retry":"more");
            if(target==null)target=firstTool;
            if(loading&&section.onCover&&visible==0)loadingPlaceholder=target;
            focus(target);
        }
    }
    void drawPage(){
        visible=Math.min(tiles.length,results.size()-page*7);
        for(int k=0;k<tiles.length;k++){
            if(tiles[k]==null)tiles[k]=new Cover(grid,k,false);
            tiles[k].slot=k;
            int shift=u(191*(k/7-tiles[k].initialSlot/7));
            tiles[k].setTranslationY(shift);tiles[k].caption.setTranslationY(shift);
            tiles[k].bind(k<visible?results.get(page*7+k):null);
        }
        boolean catalog=tab==MOVIE||tab==SERIES;
        if(!stopped)app.preparePosters(results,page*7+tiles.length,tiles.length);
        int loaded=tab==MOVIE?movies.size():shows.size();
        String count=pageCount(page*7+1,visible,results.size(),loaded,catalog&&!end[tab]);
        boolean loading=tab==SEARCH?searching:busy[tab],offline=tab==SEARCH?searchError:failed[tab];
        range.setText(visible==0?"":offline?"Сбой сети · Повторить ↑":loading?"Загрузка…":count);
        size(range,12.5f);fit(range,282,10.5f);
        range.setTextColor(offline?BEAM:MUTED);
    }
    static String pageCount(int first,int visible,int matches,int loaded,boolean open){
        if(visible<=0)return "";
        String span=first+(visible>1?"–"+(first+visible-1):"");
        return open?span+"  ·  Загружено "+loaded:span+" из "+matches;
    }
    void gridFocus(Cover cover){
        Section section=sections[tab];Film f=cover.film;
        section.id=f.id;section.key=CombinedCatalog.key(f);section.slot=cover.slot;section.onCover=true;section.page=page;
        footer.setText(f.name+(f.year>0?"\u2003"+f.year:"")+(f.series?"\u2003Сериал":""));
        footer.setTextColor(FOCUS_COLOR);
    }
    void focusTile(int slot){
        Cover dest=tiles[Math.min(slot,visible-1)];
        if(dest.hasFocus())gridFocus(dest);else focus(dest);
    }
    private final class CatalogGrid extends FrameLayout {
        private float startX,startY;
        private boolean tracking;
        CatalogGrid(){
            super(Main.this);
            setClipChildren(false);setClipToPadding(false);
        }
        @Override public boolean onInterceptTouchEvent(MotionEvent event){
            int action=event.getActionMasked();
            if(action==MotionEvent.ACTION_DOWN){
                startX=event.getX();startY=event.getY();
                tracking=startY>u(58)&&visible>0;
            }
            if(event.getPointerCount()!=1)tracking=false;
            return tracking&&action==MotionEvent.ACTION_MOVE&&Math.abs(startY-event.getY())>u(18)
                &&Math.abs(startY-event.getY())>Math.abs(startX-event.getX());
        }
        @Override public boolean onTouchEvent(MotionEvent event){
            if(event.getActionMasked()==MotionEvent.ACTION_CANCEL||event.getPointerCount()!=1)tracking=false;
            if(tracking&&event.getActionMasked()==MotionEvent.ACTION_UP){
                tracking=false;
                float delta=startY-event.getY();
                if(Math.abs(delta)>u(42)&&visible>0){
                    boolean forward=delta>0;
                    if(!forward&&page==0)return true;
                    int old=page;
                    moveGrid(forward?visible-1:0,forward?22:21);
                    if(old!=page){
                        setTranslationY(u(forward?24:-24));
                        animate().translationY(0).setDuration(120).start();
                    }
                }
            }
            return true;
        }
    }
    static int gridTarget(int current,int key,int count){
        int next=current+switch(key){case 19->-7;case 20->7;case 21->-1;default->1;};
        if(key==20&&next>=count&&current/7<(count-1)/7)return count-1;
        return next;
    }
    void moveGrid(int slot,int k){
        int current=page*7+slot;
        int next=gridTarget(current,k,results.size());
        if(next<0){focus(firstTool);return;}
        if(next>=results.size()){
            if((tab==MOVIE||tab==SERIES)&&!end[tab]&&!busy[tab])load(tab,true);
            return;
        }
        int direction=next<page*7?-1:next>=page*7+tiles.length?1:0;
        if(direction!=0){
            page+=direction;
            // Keep the shared row, including its loaded bitmaps and pending requests.
            Collections.rotate(Arrays.asList(tiles),7);
            drawPage();
        }
        focusTile(next-page*7);
        if((tab==MOVIE||tab==SERIES)&&offset[tab]>0&&!failed[tab]&&
            nearEnd(k,next,results.size(),tiles.length))load(tab,true);
    }
    static boolean nearEnd(int key,int position,int count,int screen){
        return (key==20||key==22)&&count>0&&position>=count-CatalogPlan.AHEAD_SCREENS*screen;
    }

    class Panel {
        final FrameLayout layer;
        final View previous;
        final LinearLayout list;
        final ScrollView scroll;
        final TextView subtitle,headline,back;
        Runnable reload,onClose;
        StillGallery gallery;
        ImageView preview;
        Film previewFilm;
        void showPreview(Film film){
            previewFilm=film;
            if(stopped)return;
            String still=film.backdrop();
            boolean wide=!still.isEmpty();
            String uri=wide?still:app.feed.poster(film);
            if(!uri.isEmpty()&&uri.equals(preview.getTag()))return;
            preview.setScaleType(wide?ImageView.ScaleType.CENTER_CROP:ImageView.ScaleType.CENTER_INSIDE);
            if(wide)app.art(preview,uri,true);
            else{
                app.poster(preview,film,uri);
                if(uri.isEmpty()&&ReleaseFeed.owns(film))app.feed.requestPoster(film,url->{
                    if(!url.isEmpty()&&previewFilm==film&&!stopped&&active()&&preview.isAttachedToWindow()
                        &&!url.equals(preview.getTag()))app.poster(preview,film,url);
                });
            }
        }
        boolean dirty,reloadOnReturn=true;
        Panel(String name,String hint){
            previous=getCurrentFocus();
            FrameLayout parent=panels.isEmpty()?base:panels.get(panels.size()-1).layer;
            parent.setDescendantFocusability(ViewGroup.FOCUS_BLOCK_DESCENDANTS);
            parent.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO_HIDE_DESCENDANTS);
            layer=put(root,frame(),0,0,960,540);
            layer.setClickable(true);layer.setBackgroundColor(alpha(INK,176));
            FrameLayout pane=put(layer,frame(),486,0,474,540);
            pane.setBackgroundColor(DRAWER);
            back=action(pane,"",BACK,"Назад",22,26,43,41,true,false,Main.this::pop);
            headline=label(pane,name,77,14,368,59,21,PAPER,2);
            headline.setMaxLines(2);
            if(headline.getPaint().measureText(name)>u(365)){
                size(headline,Math.min(18f,20/textFactor));
                if(Build.VERSION.SDK_INT>=29)headline.setBreakStrategy(android.graphics.text.LineBreaker.BREAK_STRATEGY_BALANCED);
                headline.setEllipsize(TextUtils.TruncateAt.END);
                if(headline.getPaint().measureText(name)>u(660)){
                    size(headline,16/textFactor);
                    if(headline.getPaint().measureText(name)>u(675))
                        headline.setText(TextUtils.ellipsize(name,headline.getPaint(),u(650),TextUtils.TruncateAt.MIDDLE));
                }
            }
            headline.setContentDescription(name);
            subtitle=label(pane,hint,41,77,401,61,13.4f,MUTED,0);
            subtitle.setMaxLines(3);subtitle.setGravity(Gravity.TOP|Gravity.START);
            int top=hint.isEmpty()?82:textFactor>1.1f?143:132;
            scroll=put(pane,new ScrollView(Main.this),22,top,430,526-top);
            scroll.setVerticalScrollBarEnabled(false);
            scroll.setVerticalFadingEdgeEnabled(true);scroll.setFadingEdgeLength(u(15));
            scroll.setClipToPadding(false);scroll.setPadding(u(5),u(3),u(5),u(16));
            list=new LinearLayout(Main.this);list.setOrientation(LinearLayout.VERTICAL);list.setClipChildren(false);list.setFocusable(false);
            scroll.addView(list,new ScrollView.LayoutParams(-1,-2));focus(back);
            panels.add(this);
            back.setOnKeyListener((v,k,e)->{
                if(!arrow(k)||e.getAction()!=0)return false;
                if(k==20)focus(list.getChildAt(0));else if(k==21)pop();return true;
            });
            pane.setTranslationX(u(42));pane.animate().translationX(0).setDuration(145).start();
        }
        boolean active(){return !gone()&&panels.contains(this);}
        void reloadHere(){
            if(reload==null||!active())return;
            int at=list.indexOfChild(list.getFocusedChild());
            boolean isBack=back.hasFocus();
            reload.run();dirty=false;
            if(panels.get(panels.size()-1)!=this)return;
            if(isBack)focus(back);
            else if(at>=0&&list.getChildCount()>0)focus(list.getChildAt(Math.min(at,list.getChildCount()-1)));
        }
        void clear(){list.removeAllViews();}
        TextView item(String name,String icon,Runnable run){
            TextView t=label(null,name,0,0,0,0,14.6f,MILK,1);t.setMaxLines(2);t.setPadding(u(14),0,u(14),0);
            key(t,run);
            boolean checked=CHECK.equals(icon);
            t.setSelected(checked);
            Icon mark=icon==null?null:new Icon(icon,checked?BEAM:MUTED,18,PLAY.equals(icon));
            t.setCompoundDrawablePadding(u(12));
            t.setCompoundDrawables(null,null,mark,null);
            LinearLayout.LayoutParams lp=new LinearLayout.LayoutParams(-1,u(textFactor>1.15f?56:49));lp.bottomMargin=u(4);
            t.setOnFocusChangeListener((v,on)->{
                t.setBackground(on?box(FOCUS_COLOR,6,0,0):null);
                t.setTextColor(on?INK:MILK);
                if(mark!=null){mark.paint.setColor(on?INK:checked?BEAM:MUTED);mark.invalidateSelf();}
            });
            list.addView(t,lp);
            t.setOnKeyListener((v,k,e)->{
                if(e.getAction()!=0||!arrow(k))return false;
                int at=list.indexOfChild(v);
                if(k==21){pop();return true;}
                if(k==19)focus(at==0?back:list.getChildAt(at-1));
                if(k==20)focus(list.getChildAt(at+1));
                return true;
            });
            if(list.getChildCount()==1&&panels.get(panels.size()-1)==this)focus(t);
            return t;
        }
    }
    Panel panel(String name,String hint){return new Panel(name,hint);}
    void pop(){
        if(panels.isEmpty())return;
        Panel last=panels.remove(panels.size()-1);
        if(last.onClose!=null)last.onClose.run();
        streams.onPop(last);
        root.removeView(last.layer);
        FrameLayout parent=panels.isEmpty()?base:panels.get(panels.size()-1).layer;
        parent.setDescendantFocusability(ViewGroup.FOCUS_AFTER_DESCENDANTS);
        parent.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_AUTO);
        if(panels.isEmpty())schedulePosters();
        if(panels.isEmpty()&&tab==HOME){restoreHome(last.previous);return;}
        if(last.previous!=null&&last.previous.isAttachedToWindow())focus(last.previous);
        else if(panels.isEmpty())focus(tab==HOME?primary:firstTool);
        else {Panel p=panels.get(panels.size()-1);focus(p.list.getChildCount()==0?p.back:p.list.getChildAt(0));}
        if(panels.isEmpty())refreshGrid();
        else{
            Panel shown=panels.get(panels.size()-1);
            if(shown.dirty)shown.reloadHere();
        }
    }
    void input(String name,String hint,String value,String ok,Luch.Answer<String> done,boolean url){
        prompt(name,hint,value,ok,url,null,null,(text,finish,error)->{finish.run();done.accept(text);});
    }
    interface Submit {void accept(String text,Runnable finish,Luch.Answer<String> error);}
    void prompt(String name,String hint,String value,String ok,boolean url,String extra,Runnable remove,Submit submit){
        prompt(name,hint,value,ok,url,extra,remove,submit,false);
    }
    AlertDialog prompt(String name,String hint,String value,String ok,boolean url,String extra,Runnable remove,Submit submit,boolean secret){
        EditText t=new EditText(this);size(t,17);t.setTypeface(app.font);t.setTextColor(PAPER);t.setHintTextColor(MUTED);
        t.setSingleLine(true);t.setHint(hint);t.setText(value);t.setSelectAllOnFocus(false);t.setSelection(t.length());t.setImeOptions(EditorInfo.IME_ACTION_DONE);
        t.setInputType(InputType.TYPE_CLASS_TEXT|(url?InputType.TYPE_TEXT_VARIATION_URI|InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS:InputType.TYPE_TEXT_FLAG_CAP_SENTENCES));
        if(secret){
            t.setInputType(InputType.TYPE_CLASS_TEXT|InputType.TYPE_TEXT_VARIATION_PASSWORD|InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS);
            t.setSaveEnabled(false);
            if(Build.VERSION.SDK_INT>=26){
                t.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO);
                t.setImeOptions(EditorInfo.IME_ACTION_DONE|EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING);
            }
        }
        t.setFilters(new InputFilter[]{new InputFilter.LengthFilter(url?8192:110)});
        LinearLayout panel=new LinearLayout(this);
        panel.setOrientation(LinearLayout.VERTICAL);panel.setPadding(u(25),u(13),u(25),u(3));
        panel.addView(t,new LinearLayout.LayoutParams(-1,u(52)));
        TextView feedback=label(null,"",0,0,0,0,13,BEAM,0);
        feedback.setMaxLines(2);feedback.setVisibility(View.GONE);
        feedback.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        panel.addView(feedback,new LinearLayout.LayoutParams(-1,-2));
        AlertDialog.Builder builder=new AlertDialog.Builder(this,android.R.style.Theme_Material_Dialog_Alert)
             .setTitle(name).setView(panel).setNegativeButton("Отмена",null)
             .setPositiveButton(ok,null);
        if(remove!=null)builder.setNeutralButton(extra,(dialog,which)->remove.run());
        AlertDialog d=builder.create();
        final boolean[] busy={false};
        Runnable check=()->{
            if(busy[0]||!d.isShowing())return;
            busy[0]=true;
            String text=t.getText().toString().trim();
            feedback.setVisibility(View.GONE);
            d.getButton(-1).setEnabled(false);
            submit.accept(text,d::dismiss,reason->{
                if(!d.isShowing())return;
                busy[0]=false;d.getButton(-1).setEnabled(true);t.requestFocus();
                t.setSelection(t.length());feedback.setText(reason);feedback.setVisibility(View.VISIBLE);
            });
        };
        t.setOnEditorActionListener((v,action,e)->{
            if(action==EditorInfo.IME_ACTION_DONE||action==EditorInfo.IME_ACTION_SEARCH){check.run();return true;}return false;
        });
        if(secret&&d.getWindow()!=null)d.getWindow().addFlags(WindowManager.LayoutParams.FLAG_SECURE);
        d.show();
        d.getButton(-1).setOnClickListener(v->check.run());
        if(remove!=null)d.getButton(-3).setTextColor(BEAM);
        if(url)d.setOnDismissListener(ignored->providerVersion++);
        Window win=d.getWindow();
        if(win!=null){win.setLayout(u(550),-2);win.setBackgroundDrawable(box(PANEL,18,0,0));win.setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_STATE_ALWAYS_VISIBLE);}
        d.getButton(-1).setTextColor(FOCUS_COLOR);d.getButton(-2).setTextColor(MILK);t.requestFocus();
        return d;
    }
    void cinemaChoice(Panel parent,boolean genre){
        Map<String,String> opts=genre?app.cinema.genres:app.cinema.countries;
        Set<String> selected=genre?filter.include:filter.yes;
        Panel p=panel(genre?"Жанр":"Страна","Фильтр применяется к общей подборке.");
        p.item(genre?"Все жанры":"Все страны",selected.isEmpty()?CHECK:null,()->{selected.clear();pop();parent.reloadHere();});
        for(String s:new TreeSet<>(opts.keySet())){
            TextView choice=p.item(s,selected.contains(s)?CHECK:null,()->{
                selected.clear();selected.add(s);pop();parent.reloadHere();
            });
            if(selected.contains(s))focus(choice);
        }
    }
    void filters(){
        Panel p=panel("Фильтры",cinemaGrid()?"Жанр, страна и рейтинг применяются к обеим лентам. Диапазон лет уточняет загруженную подборку.":!anime&&tab==SEARCH?"Для фильтра по жанру и стране откройте раздел «Фильмы» или «Сериалы».":"Выберите несколько условий. Повторное нажатие исключает жанр или страну.");
        p.reload=()->{
            p.clear();
            p.item("Показать результаты",RIGHT,()->{page=0;pop();showGrid(0);});
            if(!(!anime&&tab==SEARCH))p.item("Жанры"+chosen(filter.include,filter.exclude),TUNE,()->multi(p,true));
            if(!(!anime&&tab==SEARCH))p.item("Страны"+chosen(filter.yes,filter.no),TUNE,()->multi(p,false));
            p.item("Год выпуска\u2003"+filter.years(),null,()->yearFilter(p));
            p.item("Рейтинг\u2003"+(filter.rating==0?"любой":"от "+filter.rating),null,()->{
                Panel q=panel("Рейтинг","");
                for(int r:new int[]{0,5,6,7,8,9}){
                    TextView choice=q.item(r==0?"Любой рейтинг":"От "+r+" из 10",filter.rating==r?CHECK:null,()->{filter.rating=r;pop();p.reloadHere();});
                    if(filter.rating==r)focus(choice);
                }
            });
            p.item("Скрыть просмотренное",filter.fresh?CHECK:PLUS,()->{filter.fresh=!filter.fresh;p.reloadHere();});
            p.item("Со своей ссылкой",filter.ready?CHECK:PLUS,()->{filter.ready=!filter.ready;p.reloadHere();});
            p.item("Сбросить фильтры",AGAIN,()->{filter=new Film.Filter();p.reload.run();});
        };p.reload.run();
    }
    String chosen(Set<String> include,Set<String> exclude){
        ArrayList<String> a=new ArrayList<>(include);for(String s:exclude)a.add("без "+s);
        return a.isEmpty()?"\u2003все":"\u2003"+Film.join(a,", ");
    }
    void multi(Panel parent,boolean genre){
        if(cinemaGrid()){cinemaChoice(parent,genre);return;}
        Set<String> a=genre?filter.include:filter.yes,b=genre?filter.exclude:filter.no;
        TreeSet<String> opts=new TreeSet<>();
        for(List<Film> list:Arrays.asList(movies,shows,search,new ArrayList<>(app.byId.values())))
            for(Film f:list)opts.addAll(genre?f.genres:Arrays.asList(f.country.split(", ")));
        opts.remove("");opts.addAll(a);opts.addAll(b);
        Panel p=panel(genre?"Жанры":"Страны","ОК меняет условие. Сначала включить, затем исключить, затем снять выбор.");
        p.reload=()->{
            p.clear();p.item("Готово",CHECK,this::pop);
            for(String s:opts){
                int n=p.list.getChildCount();
                p.item((a.contains(s)?"Включить\u2003":b.contains(s)?"Исключить\u2003":"")+s,
                    a.contains(s)?CHECK:b.contains(s)?CROSS:null,()->{
                        if(a.remove(s))b.add(s);else if(!b.remove(s))a.add(s);
                        parent.dirty=true;
                        p.reload.run();focus(p.list.getChildAt(n));
                    });
            }
        };p.reload.run();
    }
    void yearFilter(Panel parent){
        int current=Calendar.getInstance().get(Calendar.YEAR);
        Panel p=panel("Год выпуска","Стрелки влево и вправо меняют год. ОК снимает ограничение.");
        int[] years={filter.start,filter.end};
        for(int i=0;i<2;i++){
            int n=i;String pre=i==0?"Начало\u2003":"Конец\u2003";
            TextView t=p.item(pre+(years[i]==0?"без ограничения":years[i]),null,()->{});
            Runnable text=()->t.setText(pre+(years[n]==0?"без ограничения":years[n]));
            t.setOnClickListener(v->{years[n]=0;text.run();});
            t.setOnKeyListener((v,k,e)->{
                if(e.getAction()!=0)return false;
                if(k==21||k==22){int next=years[n]==0?current-(n==0?10:0):years[n]+(k==22?1:-1);
                    years[n]=next>current+3||next<1888?0:next;text.run();return true;}
                if(k==20)focus(p.list.getChildAt(n+1));if(k==19)focus(n==0?p.back:p.list.getChildAt(0));return arrow(k);
            });
        }
        p.item("Применить",CHECK,()->{
            if(years[1]>0&&years[0]>years[1]){message("Начальный год должен быть не позже конечного");return;}
            filter.start=years[0];filter.end=years[1];pop();parent.reloadHere();
        });
        p.item("Все годы",AGAIN,()->{filter.start=filter.end=0;pop();parent.reloadHere();});
    }
    private void webPlayer(Film f){
        if(!f.series||!f.embed.isEmpty()||app.cinema.details.containsKey(f.id)){openCinema(f);return;}
        Panel p=panel(f.name,"Получаем список сезонов…");
        app.cinema.detail(f,item->{
            if(!p.active()||panels.get(panels.size()-1)!=p)return;
            pop();openCinema(item);
        });
    }
    void detail(Film seed){
        Film cached=app.cinema.details.get(seed.id);
        Film f=cached==null?app.feed.known(seed):cached;
        Panel p=panel(f.name,f.facts().isEmpty()?"Карточка фильма":f.facts());
        app.remember(f);
        StreamTarget preload=StreamTarget.of(f,f.series?lastEpisode(f):f.id);
        if(!f.series||app.resumePos(f)>0)streams.preload(p,preload);
        if(!f.series&&!AnimeCatalog.owns(f)&&app.prefs.getBoolean("prefetchVideo",true))
            streams.prepare(p,StreamTarget.of(f,f.id),false);
        p.preview=put(p.layer,new ImageView(this),0,0,486,317);
        p.preview.setCropToPadding(true);p.showPreview(f);
        FrameLayout info=put(p.layer,frame(),0,0,486,540);
        wash(info,486,540,true,alpha(INK,0),alpha(INK,0),alpha(INK,0),alpha(INK,160),INK,INK,INK,INK);
        boolean fetch=(!f.web.isEmpty()||ReleaseFeed.owns(f)||AnimeCatalog.owns(f))&&cached==null;
        TextView author=label(info,directorLine(f),38,289,415,34,16,FOCUS_COLOR,1);
        TextView description=paragraph(info,f.desc.isEmpty()?(fetch?"Загружаем описание…":"Описание пока недоступно"):f.desc,38,331,412,177,15.8f,8);
        p.reload=()->detailActions(p,f);
        p.reload.run();
        StillGallery gallery=new StillGallery(this,p);
        if(!fetch)gallery.load(f);
        if(fetch)metadata(f,item->{
            if(!p.active())return;
            app.remember(item);
            author.setText(directorLine(item));
            description.setText(item.desc.isEmpty()?"Описание пока недоступно":item.desc);
            p.showPreview(item);
            gallery.load(item);
            p.reload=()->detailActions(p,item);
            if(panels.get(panels.size()-1)==p)p.reload.run();else p.dirty=true;
        });
    }
    String directorLine(Film f){
        if(f.author.isEmpty())return f.country;
        String[] people=f.author.split(", ");
        return people.length>2?people[0]+" и ещё "+(people.length-1):f.author;
    }
    void historyActions(Panel p,Film f){
        if(!app.prefs.contains("last:"+f.id))return;
        if(!app.prefs.getBoolean("hidden:"+f.id,false))
            p.item("Скрыть из истории",CROSS,()->{
                app.hideHistory(f);p.reloadHere();message("Скрыто. Позиция просмотра сохранена");
            });
        p.item(f.series?"Сбросить прогресс всех сезонов":"Сбросить прогресс",AGAIN,()->{
            Panel ask=panel("Сбросить прогресс?",f.name+"\n"+(f.series?"Будут удалены отметки всех серий и сезонов.":"Позиция в Vesper будет удалена."));
            ask.item("Отмена",BACK,this::pop);
            ask.item(f.series?"Сбросить все сезоны":"Сбросить",CROSS,()->{
                pop();app.resetHistory(f);p.reloadHere();message("Прогресс в Vesper сброшен");
            });
        });
    }
    void detailActions(Panel p,Film f){
        int selected=p.list.indexOfChild(p.list.getFocusedChild());
        boolean atBack=p.back.hasFocus()&&p.list.getChildCount()>0;
        p.clear();
        long at=app.resumePos(f);
        boolean resume=at>0&&!app.fromSite(f);
        String time=resume?"\u2003"+Luch.time(at):"";
        if(!f.web.isEmpty()){
            if(at>0)p.item("Продолжить  "+Luch.time(at),PLAY,()->play(f));
            if(f.series){
                if(at>0)streams.changeAction(p,f);
                p.item("Выбрать серию",RIGHT,()->webPlayer(f));
            }else{
                StreamTarget target=StreamTarget.of(f,f.id);
                p.item("Смотреть онлайн · Провайдеры",RIGHT,()->streams.providers(target));
                p.item("Плеер сайта",PLAY,()->launchCinema(target));
                p.item("Торренты",RIGHT,()->streams.search(target));
            }
            String note=!app.streamItem(f).isEmpty()?"Торренты · русская озвучка":app.fromSite(f)?"Позицию хранит сайт Кино":"";
            if(note.isEmpty())p.subtitle.setText(f.facts());
            else{
                CharSequence facts=TextUtils.ellipsize(f.facts(),p.subtitle.getPaint(),u(399),TextUtils.TruncateAt.END);
                p.subtitle.setText(facts.length()==0?note:facts+"\n"+note);
            }
        }else{
            if(AnimeCatalog.owns(f)){
                int total=AnimeCatalog.value(f,"episodes");
                String info=total>0&&f.series?"   Серий "+total:"";
                p.subtitle.setText(f.facts()+info);
            }
            boolean needsLink=!AnimeCatalog.owns(f)&&!f.series&&!app.available(f)&&app.provider().isEmpty();
            if(needsLink)p.subtitle.setText(f.facts()+"\nВыберите источник при запуске");
            p.item((needsLink&&!resume?"Смотреть":primaryCaption(f))+time,PLAY,()->play(f));
            if(resume)streams.changeAction(p,f);
            if(f.series&&resume)p.item("Все серии",RIGHT,()->episodes(f));
            if(!AnimeCatalog.owns(f)&&!f.series&&resume&&app.streamItem(f).isEmpty()&&!"direct".equals(app.route(f)))p.item("С начала",AGAIN,()->sources(f,f.id,f.name,false,true,null));
            if(!f.series&&f.media.isEmpty()&&app.available(f))p.item("Изменить ссылку",LINK,()->attach(f,f.id,f.name));
        }
        p.item(app.fav(f)?"Убрать из избранного":"В избранное",SAVE,()->{
            app.toggle(f);version=app.libraryVersion;p.reload.run();
            p.list.announceForAccessibility(app.fav(f)?"Фильм добавлен в избранное":"Фильм убран из избранного");
        });
        if(!f.desc.isEmpty()||f.author.contains(", "))p.item("Полное описание",INFO,
            ()->readText(f.name,(f.author.isEmpty()?"":f.author+"\n\n")+f.desc));
        historyActions(p,f);
        if(p.gallery!=null)p.gallery.addAction();
        if(panels.get(panels.size()-1)==p){
            if(atBack)focus(p.back);
            else if(selected>0)focus(p.list.getChildAt(Math.min(selected,p.list.getChildCount()-1)));
        }
    }
    String matchedService(Film f,String key){
        if(app.provider().isEmpty())return "";
        String imdb=app.prefs.getString("matched:"+f.id,"");
        return CinemaWeb.serviceId(imdb,f.id,key,f.series).isEmpty()?"":imdb;
    }
    void play(Film f){
        if(streams.resume(f))return;
        if(AnimeCatalog.owns(f)){
            AnimeRoute route=AnimeRoute.of(app.route(f));
            if(route!=null&&route.available(f)&&app.resumePos(f)>0){
                StreamTarget target=StreamTarget.of(f,app.episode(f));
                if(target!=null){streams.playAnime(target,app.prefs.getInt("animeHeight:"+target.key,app.prefs.getInt("animeQuality",app.quality())),route);return;}
            }
            if(f.series)episodes(f);else streams.choose(StreamTarget.of(f,f.id),null);
            return;
        }
        if(app.fromSite(f)&&!f.web.isEmpty()&&app.resumePos(f)>0){webPlayer(f);return;}
        if(app.resumePos(f)>0){

            String key=LocalStream.itemBase(app.episode(f));
            String[] parts=key.split(":");
            String title=f.name;
            if(f.series&&parts.length>=3)title+="\u2003Сезон "+parts[parts.length-2]+", серия "+parts[parts.length-1];
            switch(app.route(f)){
                case "direct" -> {
                    StreamTarget t=StreamTarget.of(f,key);
                    if(t!=null){streams.continueDirect(t);return;}
                }
                case "" -> {
                    if(!f.web.isEmpty()&&!app.prefs.contains("link:"+key)){webPlayer(f);return;}
                }
                case "file" -> {chooseFile(f,key,title);return;}
                case "published" -> {launch(f.id,key,title,new Source(PublishedVideo.PREFIX+f.web,"Кино",0,-1),false,null);return;}
                case "legacy", "episodeSite" -> {
                    StreamTarget target=StreamTarget.of(f,key);
                    if(target!=null&&!target.playerAddress().isEmpty()){launchCinema(target);return;}
                }
                case "service" -> {
                    String imdb=matchedService(f,key);
                    if(!imdb.isEmpty()){serviceStreams(f,key,title,imdb);return;}
                    if(!f.web.isEmpty()){webPlayer(f);return;}
                }
                case "link" -> {
                    String link=app.prefs.getString("link:"+key,"");
                    if(Source.accepts(link)){launch(f.id,app.episode(f),title,new Source(link,"Моя ссылка",0,-1),false,null);return;}
                    if(!f.web.isEmpty()){webPlayer(f);return;}
                }
            }
            if(f.series&&!f.web.isEmpty()&&!key.equals(f.id)){
                webPlayer(f);
                return;
            }
        }
        playOther(f);
    }
    void playOther(Film f){
        if(f.series){if(f.web.isEmpty())episodes(f);else webPlayer(f);return;}
        if(app.resumePos(f)>0&&f.web.isEmpty()){sources(f,f.id,f.name,false,false,null);return;}
        streams.choose(StreamTarget.of(f,f.id),null);
    }
    void serviceStreams(Film f,String key,String title,String imdb){
        String serviceKey=CinemaWeb.serviceId(imdb,f.id,key,f.series);
        if(serviceKey.isEmpty())return;
        Panel p=panel(title,"Запрашиваем варианты у вашего сервиса…");
        app.streams(serviceKey,f.series,items->{
            if(!p.active())return;
            p.subtitle.setText(items==null?"Сервис не ответил.":items.isEmpty()?"У вашего сервиса нет видео для этого фильма.":"Выберите видео. Этот фильм запомнится для следующего просмотра.");
            if(items!=null)for(Source item:items)p.item(item.label,item.torrent()?LINK:PLAY,()->{
                app.prefs.edit().putString("matched:"+f.id,imdb).apply();
                launch(f.id,key,title,item,false,null);
            });
            p.item("Вернуться к выбору",BACK,this::pop);
        });
    }
    void chooseFile(Film f,String key,String title){
        pendingFile=new Bundle();
        pendingFile.putString("json",f.json);pendingFile.putString("key",key);pendingFile.putString("title",title);
        try{
            startActivityForResult(new Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE)
                .setType("video/*").addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION),14);
        }catch(ActivityNotFoundException e){pendingFile=null;message("На телевизоре нет приложения для выбора файлов");}
    }
    void launchCinema(StreamTarget target){
        if(target==null||target.playerAddress().isEmpty()){message("Не удалось открыть страницу видео");return;}
        Film f=target.film;
        app.remember(f);
        startActivityForResult(new Intent(this,SitePlayer.class)
            .putExtra("card",f.web).putExtra("film",f.id).putExtra("name",target.title())
            .putExtra("season",target.season).putExtra("episode",target.episode),13);
    }
    void cinemaSeason(Film f,String url,boolean selected){
        String season=url.substring(url.lastIndexOf('-')+1);
        Panel p=panel(f.name,"Получаем список серий…");
        app.cinema.episodes(url,map->{
            if(!p.active())return;
            p.subtitle.setText(map.isEmpty()?"Список серий недоступен":"Сезон "+season);
            if(map.isEmpty()){
                p.item("Указать сезон и серию",RIGHT,()->pickEpisode(f,selected?season:""));
                p.item("Повторить",AGAIN,()->{pop();cinemaSeason(f,url,selected);});
            }
            else {
                p.reload=()->{
                    p.clear();
                    for(int ep:map.keySet()){
                        String key=f.id+":"+season+":"+ep;
                        long pos=app.mediaPos(key);
                        p.item(map.get(ep)+(pos>0?"\u2003"+Luch.time(pos):""),app.episodeDone(key)?CHECK:RIGHT,()->streams.choose(StreamTarget.of(f,key),null));
                    }
                };
                p.reload.run();
            }
        });
    }
    void openCinema(Film f){
        if(f.series)try{
            JSONArray list=new JSONObject(f.json).optJSONArray("seasons");
            if(list!=null&&list.length()>0){
                Panel p=panel("Сезоны","Выберите сезон и серию для просмотра в Vesper.");
                for(int i=0;i<list.length();i++){
                    String url=list.optString(i);
                    if(CinemaWeb.allowed(url))p.item("Сезон "+url.substring(url.lastIndexOf('-')+1),PLAY,()->cinemaSeason(f,url,true));
                }
                p.item("Указать сезон и серию",RIGHT,()->episodes(f));
                return;
            }
        }catch(JSONException ignored){}
        if(f.series){
            String base=f.web.replaceFirst("/season-[0-9]+$","");
            cinemaSeason(f,base+"/season-1",false);
        }else launchCinema(StreamTarget.of(f,f.id));
    }
    // Release feeds do not always have a matching season guide. Never invent episode counts.
    void animeEpisodes(Film f,int count,int start){
        int season=AnimeCatalog.value(f,"season");
        boolean latest=AnimeCatalog.value(f,"liberty")>0;
        String note=latest?"AniLiberty · Последняя серия "+count:"Сезон "+season+" · Серий "+count;
        Panel p=panel(f.name,note);
        if(count>50&&start==0){
            if(latest)p.item("Последняя серия · "+count,PLAY,()->streams.choose(StreamTarget.of(f,f.id+":"+season+":"+count),null));
            for(int i=1;i<=count;i+=25){
                int first=i;
                p.item("Серии "+i+"–"+Math.min(count,i+24),RIGHT,()->animeEpisodes(f,count,first));
            }
            return;
        }
        int first=start==0?1:start,last=start==0?count:Math.min(count,start+24);
        String previous=lastEpisode(f);
        for(int i=first;i<=last;i++){
            int n=latest&&start==0?count-i+1:i;
            String key=f.id+":"+season+":"+n;
            long time=app.mediaPos(key);
            TextView item=p.item("Серия "+n+(time>0?"      "+Luch.time(time):""),app.episodeDone(key)?CHECK:RIGHT,
                ()->streams.choose(StreamTarget.of(f,key),null));
            if(key.equals(previous))focus(item);
        }
    }
    static String lastEpisode(String local,String streamed){
        return streamed.isEmpty()?LocalStream.itemBase(local):streamed;
    }
    private String lastEpisode(Film f){
        return lastEpisode(app.episode(f),app.streamItem(f));
    }
    static int[] episodeSelection(StreamTarget previous,String selectedSeason){
        if(selectedSeason.matches("[1-9][0-9]{0,2}")){
            int season=Integer.parseInt(selectedSeason);
            if(previous==null||previous.season!=season)return new int[]{season,1};
        }
        return new int[]{previous==null?1:previous.season,previous==null?1:previous.episode};
    }
    static void adjustEpisode(int[] number,int n,int key){
        int next=number[n]+(key==KeyEvent.KEYCODE_DPAD_RIGHT?1:-1);
        if(next<1||next>(n==0?999:99999))return;
        number[n]=next;
        if(n==0)number[1]=1;
    }
    void episodes(Film f){
        if(AnimeCatalog.owns(f)){
            int count=AnimeCatalog.value(f,"episodes");
            if(count>0){animeEpisodes(f,count,0);return;}
        }
        pickEpisode(f,"");
    }
    void pickEpisode(Film f,String selectedSeason){
        Panel p=panel(f.name,"Выберите сезон и серию стрелками влево и вправо.");
        StreamTarget previous=StreamTarget.of(f,lastEpisode(f));
        int[] number=episodeSelection(previous,selectedSeason);
        TextView[] fields=new TextView[2];
        Runnable update=()->{
            fields[0].setText("Сезон    ‹  "+number[0]+"  ›");
            fields[1].setText("Серия    ‹  "+number[1]+"  ›");
        };
        for(int i=0;i<2;i++){
            int n=i;
            fields[n]=p.item("",null,()->focus(p.list.getChildAt(n+1)));
            fields[n].setOnKeyListener((v,k,e)->{
                if(e.getAction()!=KeyEvent.ACTION_DOWN||!arrow(k))return false;
                if(k==19)focus(n==0?p.back:fields[0]);
                else if(k==20)focus(p.list.getChildAt(n+1));
                else{
                    adjustEpisode(number,n,k);
                    update.run();
                }
                return true;
            });
        }
        update.run();
        p.item("Выбрать источник",RIGHT,()->streams.choose(StreamTarget.of(f,f.id+":"+number[0]+":"+number[1]),null));
    }
    void attach(Film f,String id,String name){
        String current=app.prefs.getString("link:"+id,"");
        Runnable remove=current.isEmpty()?null:()->{
            app.prefs.edit().remove("link:"+id).apply();
            refreshInputs();message("Ссылка удалена");
        };
        prompt("Источник видео","HTTPS-ссылка на видео",Source.accepts(current)?current:"","Сохранить",true,
            "Удалить",remove,(link,finish,error)->{
                if(!Source.accepts(link)){error.accept("Укажите HTTPS-ссылку на видео");return;}
                app.remember(f);app.persist(f);
                app.prefs.edit().putString("link:"+id,link).apply();
                finish.run();refreshInputs();
                message("Ссылка сохранена");
            });
    }
    void refreshInputs(){
        for(Panel p:new ArrayList<>(panels)){
            if(!p.active()||!p.reloadOnReturn)continue;
            if(panels.get(panels.size()-1)==p)p.reloadHere();else p.dirty=true;
        }
    }
    void sources(Film f,String id,String name,boolean select,boolean restart,ArrayList<String> next){
        app.remember(f);
        if(!select&&!f.media.isEmpty()){launch(f.id,id,name,Source.best(f.media,app.quality()),restart,next);return;}
        Panel p=panel(name,"Ищем доступное видео…");
        boolean[] initial={true};
        Luch.Answer<List<Source>> show=list->{
            if(!p.active())return;
            boolean autoStart=initial[0]&&!select;
            initial[0]=false;
            p.clear();
            if(list!=null&&!list.isEmpty()){
                Source best=Source.best(list,app.quality());
                if(autoStart&&!best.torrent()&&panels.get(panels.size()-1)==p){pop();launch(f.id,id,name,best,restart,next);return;}
                p.subtitle.setText("Выберите вариант воспроизведения");
                for(Source src:list)p.item(src.label,src.torrent()?LINK:PLAY,()->launch(f.id,id,name,src,restart,next));
            }else{
                p.subtitle.setText(list==null?"Источник не отвечает. Проверьте подключение.":app.provider().isEmpty()?"У этой карточки нет видео. Добавьте ссылку или подключите сервис источников.":"Сервис не нашёл видео. Можно добавить свою ссылку.");
            }
            if(f.media.isEmpty()){
                p.item(app.prefs.contains("link:"+id)?"Изменить ссылку":"Указать свою ссылку",LINK,()->attach(f,id,name));
                p.item("Настроить сервис источников",TUNE,()->providerInput(p));
                p.item("Проверить ещё раз",AGAIN,()->p.reload.run());
            }
        };
        p.reload=()->{if(!f.media.isEmpty())show.accept(f.media);else app.streams(id,f.series,show);};
        p.reload.run();
    }
    void launch(String film,String id,String title,Source src,boolean start,ArrayList<String> queue){
        if(src.torrent()){message("Выберите «Торренты» в карточке фильма");return;}
        String base=LocalStream.itemBase(id);
        String route=src.uri.startsWith("content:")?"file":src.uri.startsWith(PublishedVideo.PREFIX)?"published":
            src.uri.startsWith(CinemaWebMedia.PREFIX)?"legacy":src.uri.equals(app.prefs.getString("link:"+base,""))?"link":
            app.byId.containsKey(film)&&app.byId.get(film).media.isEmpty()?"service":"media";
        startActivityForResult(new Intent(this,Watch.class)
            .putExtra("route",route).putExtra("parent",film).putExtra("key",base).putExtra("name",title)
            .putExtra("source",src.uri).putExtra("file",src.file)
            .putExtra("start",start).putStringArrayListExtra("queue",queue),13);
    }

    void themePicker(TvTheme current){
        Panel picker=panel("Тема","Выберите оформление Vesper. Настройка сохранится на этом устройстве.");
        for(TvTheme theme:TvTheme.values()){
            TextView button=picker.item(theme.title,theme==current?CHECK:null,()->{
                pop();
                if(theme==current)return;
                app.prefs.edit().putString("theme",theme.name()).apply();
                pop();
                applyTheme(theme);
                ((View)root.getParent()).setBackgroundColor(INK);
                draw();focus(nav[5]);settings();
            });
            GradientDrawable swatch=box(theme.ink,6,3,theme.focus);
            swatch.setColors(new int[]{theme.ink,theme.panel,theme.accent});
            swatch.setOrientation(GradientDrawable.Orientation.LEFT_RIGHT);
            swatch.setBounds(0,0,u(62),u(23));
            button.setCompoundDrawables(swatch,null,button.getCompoundDrawables()[2],null);
            if(theme==current)focus(button);
        }
    }
    void settings(){
        Panel p=panel("Настройки","Vesper "+BuildConfig.VERSION_NAME);
        p.reload=()->{
            p.clear();
            TvTheme theme=TvTheme.from(app.prefs.getString("theme",""));
            p.item("Тема · "+theme.title,TUNE,()->themePicker(theme));
            boolean preload=app.prefs.getBoolean("prefetchVideo",true);
            p.item("Поиск видео при открытии фильма · "+(preload?"вкл.":"выкл."),preload?CHECK:TUNE,()->{
                app.prefs.edit().putBoolean("prefetchVideo",!preload).apply();p.reloadHere();
            });
            boolean torrents=app.prefs.getBoolean("preloadTorrents",true);
            p.item("Поиск раздач в карточке · "+(torrents?"вкл.":"выкл."),torrents?CHECK:TUNE,()->{
                app.prefs.edit().putBoolean("preloadTorrents",!torrents).apply();p.reloadHere();
            });
            p.item("Открыть видео по ссылке",LINK,()->prompt("Открыть ссылку","HTTPS-ссылка на видео","","Открыть",true,null,null,(s,finish,error)->{
                if(!Source.accepts(s)){error.accept("Укажите HTTPS-ссылку на видео");return;}
                finish.run();openLink(s);
            }));
            p.item("Открыть видео с устройства",FOLDER,()->{
                try{startActivityForResult(new Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE).setType("video/*"),12);}
                catch(ActivityNotFoundException ex){message("На устройстве нет приложения для выбора файлов");}
            });
            p.item("Качество видео\u2003"+app.quality()+"p",TUNE,()->{
                Panel q=panel("Качество видео","Если нужного разрешения нет, плеер может выбрать более высокое. В плеере сайта качество меняется через «Качество и озвучка».");
                for(int h:new int[]{480,720,1080,2160}){
                    boolean current=h==app.quality();
                    TextView option=q.item(h+"p"+(h==2160?"  (4K)":""),current?CHECK:null,()->{
                        app.prefs.edit().putInt("quality",h).apply();pop();p.reloadHere();
                    });
                    if(current)focus(option);
                }
            });
            p.item("Торренты · режим и поиск",TUNE,()->streams.settings(null));
            p.item(app.provider().isEmpty()?"Подключить источник видео":"Источник\u2003"+Uri.parse(app.provider()).getHost(),LINK,()->providerInput(p));
            p.item("Как пользоваться",INFO,this::help);
            p.item("Авторы и лицензии",INFO,()->{
                try{readText("Авторы",new String(Luch.read(getAssets().open("credits.txt"),200000),java.nio.charset.StandardCharsets.UTF_8));}
                catch(Exception e){message("Не удалось прочитать список авторов");}
            });
        };p.reload.run();
    }
    void help(){
        Panel p=panel("Как пользоваться","");
        p.item("Пульт и закладки",RIGHT,()->readText("Пульт и закладки",
            "ОК на обложке открывает карточку. Удерживайте ОК, чтобы сохранить фильм в «Моё» или убрать из избранного.\n\nНа главной стрелки вверх и вниз меняют подборку. Нажмите «Назад» на обложке, чтобы перейти к действиям фильма. В каталоге «Назад» вернёт к фильтрам, а стрелка вниз к выбранному фильму."));
        p.item("Провайдеры",RIGHT,()->readText("Провайдеры",
            "Нажмите «Смотреть» или выберите серию, затем откройте «Провайдеры». Список пополняется по мере поиска. Вверху можно выбрать один источник. В плеере нажмите вниз и выберите «Источник», чтобы сменить качество или озвучку с сохранением позиции. У разных версий фильма монтаж может отличаться.\n\nВ поиске участвует RUTUBE. При открытии карточки фильма или выборе серии запросы с названием и данными выпуска получают RUTUBE, ОК и мобильный каталог. Для фильмов также проверяются «Мосфильм», Internet Archive и Wikimedia Commons. Фоновый поиск при открытии фильма можно отключить в настройках."));
        p.item("Плеер и озвучка",RIGHT,()->readText("Плеер и озвучка",
            "ОК запускает видео или ставит его на паузу. При просмотре стрелки влево и вправо перематывают на 10 секунд.\n\nНажмите вниз, чтобы перейти к настройкам плеера. Стрелками выберите озвучку или качество. ОК подтверждает выбор, «Назад» закрывает меню.\n\nЕсли кнопки сайта недоступны, включите «Указатель». Чтобы вернуться к кнопкам Vesper, нажмите «Назад»."));
        p.item("Источники и история",RIGHT,()->readText("Источники и история",
            "В «Фильмах» и «Сериалах» обе ленты объединены. Для перехода к аниме нажмите название раздела в панели фильтров. В поиске выберите «Кино и сериалы» или «Аниме». В «Сериалах» выберите подборку «Новые серии» для свежих выпусков с озвучкой AniLiberty. В поиске аниме кнопка «С видео» оставляет выпуски, для которых AniLiberty указала русскую озвучку и видеопоток. Нажмите повторно для поиска по всему каталогу. Для старого фильма добавьте год к названию. Для поиска раздач выберите «Торренты».\n\nЧтобы открыть встроенный плеер Кино, нажмите «Смотреть» и выберите «Плеер сайта». На сайте возможна реклама. Позицию хранит сайт. В старых версиях WebView в истории виден только факт просмотра.\n\nЧтобы посмотреть файл с устройства, откройте «Настройки» и выберите «Открыть видео с устройства»."));
        p.item("Приватность и торренты",RIGHT,()->readText("Приватность и торренты",
            "В «Аниме» поиск и карточки загружаются из Shikimori и AnimeGO. «Плеер сайта» получает видео из AniBoom. Anime365 получает идентификаторы тайтлов для проверки русской озвучки и служит резервным каталогом. В режиме «С видео» и за новыми сериями Vesper обращается к AniLiberty. При открытии списка озвучек Vesper параллельно проверяет доступные студии. Среди них AniLiberty, SameBand, AnimeVost, AniMedia, AniDUB или Студия МИР (TSM). Эти сервисы видят запросы и ваш IP.\n\nVesper запрашивает названия у приложения релизов и загружает его списки с releases.yourok.ru. Обложки и описания поступают из TMDB и Кино. Если постер TMDB не загрузился, кеш wsrv.nl получит открытый адрес картинки и увидит ваш IP. История и избранное хранятся на телевизоре. Скрытие из истории сохраняет позицию. Сброс прогресса удаляет её в Vesper.\n\nВо встроенном режиме запрос получают JacRed, RuTor, MegaPeer и The Pirate Bay. Для аниме дополнительно проверяются AniLiberty и SENU. Если указать свой каталог, запросы пойдут только в него, без обращения к публичным сайтам. Встроенный режим включается только по вашему выбору. Сайты поиска и участники раздачи видят ваш IP. Для приватного просмотра можно подключить собственный удалённый сервер. При обрыве связи Vesper не меняет режим автоматически. Для торрентов воспроизводятся только дорожки с пометкой русского языка."));
    }
    void readText(String heading,String body){
        Panel p=panel(heading,"");
        TextView t=label(null,body,0,0,0,0,15,MILK,0);t.setMaxLines(Integer.MAX_VALUE);
        t.setGravity(Gravity.TOP|Gravity.START);t.setLineSpacing(u(4),1);t.setPadding(u(12),0,u(8),0);
        p.list.addView(t,-1,-2);p.scroll.setFocusable(true);p.scroll.setFocusableInTouchMode(true);
        p.scroll.setVerticalScrollBarEnabled(true);
        p.scroll.setScrollbarFadingEnabled(false);
        p.scroll.setOnFocusChangeListener((v,on)->p.back.setSelected(!on));
        p.scroll.setOnKeyListener((v,k,e)->{
            if(e.getAction()!=0||!arrow(k))return false;
            if(k==21)pop();
            else if(k==19&&v.getScrollY()==0)focus(p.back);
            else if(k==19||k==20)p.scroll.smoothScrollBy(0,u(k==19?-117:117));
            return true;
        });focus(p.scroll);
        p.back.setOnKeyListener((v,k,e)->{if(k==20)focus(p.scroll);return k==20;});
    }
    void providerInput(Panel p){
        String current=app.provider();
        Runnable remove=current.isEmpty()?null:()->{
            providerVersion++;app.prefs.edit().remove("provider").apply();
            refreshInputs();message("Сервис отключён");
        };
        prompt("Источник Stremio","https://…/manifest.json",current.isEmpty()?"":current+"/manifest.json",
            "Проверить",true,"Отключить",remove,(url,finish,error)->{
            if(!Source.accepts(url)||!url.startsWith("https://")||!url.endsWith("/manifest.json")){
                error.accept("Укажите полный HTTPS-адрес manifest.json");return;
            }
            int generation=++providerVersion;
            app.json(url,o->{
                if(!p.active()||generation!=providerVersion)return;
                JSONArray r=o==null?null:o.optJSONArray("resources");boolean stream=false;
                if(r!=null)for(int i=0;i<r.length();i++)if("stream".equals(r.optString(i))||r.optJSONObject(i)!=null&&"stream".equals(r.optJSONObject(i).optString("name")))stream=true;
                if(!stream){error.accept("Сервис недоступен или не поддерживает видео");return;}
                app.prefs.edit().putString("provider",url.substring(0,url.length()-14)).apply();
                finish.run();refreshInputs();message("Сервис подключён");
            });
        });
    }
    void openLink(String uri){
        String name="Моё видео";
        String id="direct-"+UUID.nameUUIDFromBytes(uri.getBytes(java.nio.charset.StandardCharsets.UTF_8));
        Source src=new Source(uri,name,0,-1);
        Panel p=panel("Открыть видео?",name);
        p.item("Смотреть",PLAY,()->{pop();launch(id,id,name,src,false,null);});
    }
    void voice(){
        try{
            startActivityForResult(new Intent(RecognizerIntent.ACTION_RECOGNIZE_SPEECH)
              .putExtra(RecognizerIntent.EXTRA_LANGUAGE_MODEL,RecognizerIntent.LANGUAGE_MODEL_FREE_FORM)
              .putExtra(RecognizerIntent.EXTRA_LANGUAGE,"ru-RU").putExtra(RecognizerIntent.EXTRA_PROMPT,"Название фильма"),11);
        }catch(Exception e){message("Голосовой поиск недоступен. Введите название.");inputSearch();}
    }
    @Override public void onActivityResult(int request,int result,Intent data){
        super.onActivityResult(request,result,data);
        if(request==13&&result!=RESULT_OK)streams.returnedFromVideo();
        if(result!=RESULT_OK||data==null){if(request==14)pendingFile=null;return;}
        if(request==15){
            Film f=app.byId.get(data.getStringExtra("film"));
            StreamTarget t=StreamTarget.of(f,data.getStringExtra("key"));
            if(data.getBooleanExtra("configure",false))streams.settings(null);
            else if(t!=null)streams.choose(t,null);
        }else if(request==14){
            Bundle saved=pendingFile;pendingFile=null;
            Uri file=data.getData();
            if(saved==null||file==null||!"content".equals(file.getScheme()))return;
            try{
                Film item=new Film(new JSONObject(saved.getString("json","")));
                app.remember(item);
                launch(item.id,saved.getString("key"),saved.getString("title"),new Source(file.toString(),"Мой файл",0,-1),false,null);
            }catch(JSONException e){message("Откройте карточку фильма ещё раз");}
        }else if(request==13){
            Film f=app.byId.get(data.getStringExtra("film"));
            if(data.getBooleanExtra("providers",false)){
                StreamTarget target=StreamTarget.of(f,data.getStringExtra("key"));
                if(target!=null){
                    if(app.video!=null&&app.video.fresh(target.key)&&!app.video.options.isEmpty()
                        &&data.getBooleanExtra("reuse",false))streams.providers(target);
                    else streams.refreshProviders(target);
                }
                return;
            }
            if(data.getBooleanExtra("chooseFile",false)){
                if(f!=null)chooseFile(f,LocalStream.itemBase(data.getStringExtra("key")),data.getStringExtra("name"));
                else try{startActivityForResult(new Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE).setType("video/*"),12);}
                catch(ActivityNotFoundException e){message("На устройстве нет приложения для выбора файлов");}
            }
        }else if(request==11){
            List<String> words=data.getStringArrayListExtra(RecognizerIntent.EXTRA_RESULTS);
            if(words!=null&&!words.isEmpty())find(words.get(0));
        }else if(request==12&&data.getData()!=null){
            Uri uri=data.getData();if(!"content".equals(uri.getScheme()))return;
            openLink(uri.toString());
        }
    }
}
