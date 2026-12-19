package tv.luch.cinema;

import android.view.*;
import android.widget.*;
import androidx.media3.common.*;
import androidx.media3.exoplayer.ExoPlayer;
import java.util.*;

import static tv.luch.cinema.Stage.*;

/** Transport stays idle when hidden. The primary remote target doubles as a seek bar. */
@androidx.annotation.OptIn(markerClass=androidx.media3.common.util.UnstableApi.class)
final class Transport {
    static final String PAUSE="M6,4 H10 V20 H6 Z M14,4 H18 V20 H14 Z";
    static final String AUDIO="M3,10 H7 L12,5 V19 L7,14 H3 Z M16,9 Q19,12 16,15 M19,6 Q25,12 19,18";
    static final String CC="M5,4 H19 Q22,4 22,7 V17 Q22,20 19,20 H5 Q2,20 2,17 V7 Q2,4 5,4 Z M6,11 H11 M15,11 H18 M6,15 H8 M12,15 H18";
    static final String SCREEN="M3,4 H21 V17 H3 Z M8,21 H16";
    static final String SPEED="M4,18 A10,10 0 1,1 20,18 M12,14 L17,9 M11,14 A1,1 0 1,1 13,14 A1,1 0 1,1 11,14";
    final Watch a;
    final ExoPlayer player;
    final CinemaWebMedia web;
    final FrameLayout panel;
    final PlaybackRail timeline;
    final TextView elapsed,remaining,play,state,speed,quality,seek;
    final TextView[] options;
    final String[] glyphs={AUDIO,CC,SCREEN,SPEED};
    FrameLayout menu;
    int which=-1;
    boolean disposed;
    long lastTime=-1;
    private long target=-1, origin;
    private final Runnable commit=this::flushSeek;
    final Runnable hideTask=this::hide;
    final Runnable tick=new Runnable(){
        public void run(){
            if(!visible()||menu!=null||disposed)return;
            update();panel.postDelayed(this,450);
        }
    };
    Transport(Watch activity){
        a=activity;player=a.player;web=a.resolver;
        panel=a.put(a.root,a.frame(),0,0,960,540);
        panel.setVisibility(View.GONE);
        a.wash(panel,960,540,true,0xb5000000,0x35000000,0x00000000,0x00000000,0x01000000,0x12000000,0x72000000,0xcf000000,0xf9000000);
        a.logo(panel,39,14);
        state=a.label(panel,"",176,17,439,40,14,MILK,1);
        TextClock clock=a.put(panel,new TextClock(a),797,18,120,40);
        clock.setFormat24Hour("HH:mm");clock.setFormat12Hour("HH:mm");clock.setTypeface(a.app.bold);
        clock.setTextColor(PAPER);a.size(clock,16);clock.setGravity(Gravity.END|Gravity.CENTER_VERTICAL);
        Film film=a.app.byId.get(a.film);
        TextView title=a.label(panel,a.name,40,344,874,53,28,PAPER,2);
        title.setLetterSpacing(-.026f);
        float width=title.getPaint().measureText(a.name);
        if(width>a.u(866))a.size(title,Math.max(16,28*a.u(866)/width));
        if(film!=null)a.label(panel,film.year>0?Integer.toString(film.year):"",43,393,855,27,14,MUTED,0);
        timeline=a.put(panel,new PlaybackRail(a),43,422,873,23);
        elapsed=a.label(panel,"",43,443,230,25,14.4f,PAPER,1);
        remaining=a.label(panel,"",663,443,254,25,14.4f,PAPER,1);
        remaining.setGravity(Gravity.END|Gravity.CENTER_VERTICAL);
        play=a.label(panel,"",43,474,49,39,16,PAPER,1);
        play.setGravity(Gravity.CENTER);
        seek=a.label(panel,PlayerState.STEP,108,474,123,39,15,MILK,1);
        a.label(panel,"↓ Настройки",235,474,149,39,14,MILK,1);
        options=new TextView[4];
        int[] x={388,506,673,799},w={109,158,117,118};
        String[] names={"Звук","Субтитры","Видео","1×"};
        for(int i=0;i<4;i++){
            int n=i;
            options[n]=a.action(panel,names[n],glyphs[n],names[n],x[n],474,w[n],39,true,false,()->open(n));
            options[n].setOnFocusChangeListener((v,on)->paintOption(n,on));
        }
        quality=options[2];speed=options[3];
        speed.setContentDescription("Скорость 1×");
        quality.setContentDescription("Качество видео");
        Stage.key(play,this::toggle);
        play.setOnFocusChangeListener((v,on)->paintPlay());
    }
    boolean playing(){return web!=null?web.playing:player.getPlayWhenReady();}
    long position(){return target>=0?target:web!=null?web.position:player.getCurrentPosition();}
    long duration(){return web!=null?web.duration:player.getDuration();}
    float rate(){return web!=null?web.speed:player.getPlaybackParameters().speed;}
    void setPlaying(boolean yes){if(web!=null)web.running(yes);else player.setPlayWhenReady(yes);}
    boolean visible(){return panel.getVisibility()==View.VISIBLE;}
    void paintOption(int n,boolean on){
        TextView t=options[n];
        String text=t.getText().toString();
        int pad=Math.max(a.u(5),(t.getLayoutParams().width-a.u(24)-(int)t.getPaint().measureText(text))/2);
        t.setPadding(pad,0,Math.max(1,pad-a.u(3)),0);
        a.style(t,text,glyphs[n],false,on,true,false);
        if(!on)t.setTextColor(PAPER);
    }
    void paintPlay(){
        boolean playing=playing(),on=play.hasFocus();
        play.setContentDescription(playing?"Пауза":"Продолжить");
        a.style(play,"",playing?PAUSE:PLAY,false,on,false,false);
        updateStatus();
    }
    void updateStatus(){
        if(disposed)return;
        boolean waiting=web!=null?web.waiting:player.getPlaybackState()==Player.STATE_BUFFERING;
        String text=!playing()?"На паузе":waiting?"Загрузка…":
                web!=null||player.isPlaying()?"Сейчас идёт":"Ожидание…";
        if(a.direct())text+=" · "+a.getIntent().getStringExtra("videoLabel");
        if(!text.contentEquals(state.getText()))state.setText(text);
    }
    void update(){
        updateStatus();
        long pos=position(),dur=duration();
        if(pos/1000!=lastTime||timeline.duration!=dur){
            elapsed.setText("Прошло "+Luch.time(pos));
            remaining.setText(dur>0?"Осталось "+Luch.time(dur-pos):
                    player!=null&&player.isCurrentMediaItemLive()?"Эфир":"Нет длительности");
            lastTime=pos/1000;
        }
        timeline.duration=dur;timeline.position=pos;timeline.loaded=web==null?player.getBufferedPosition():web.buffered;timeline.invalidate();
        Format fmt=web==null?player.getVideoFormat():null;
        int height=web!=null?web.height:fmt==null?0:fmt.height;
        String q=a.direct()?"Источник":height>0?height+"p":"Видео";
        if(!q.contentEquals(quality.getText())){
            quality.setText(q);
            quality.setContentDescription(a.direct()?"Источник и качество":"Качество "+q);
            paintOption(2,quality.hasFocus());
        }
        String rate=speedLabel(rate());
        if(!rate.contentEquals(speed.getText())){speed.setText(rate);speed.setContentDescription("Скорость "+rate);paintOption(3,speed.hasFocus());}
    }
    String speedLabel(float v){return Float.toString(v).replace(".0","").replace('.',',')+"×";}
    void schedule(){
        panel.removeCallbacks(hideTask);
        if(playing()&&menu==null)panel.postDelayed(hideTask,3800);
    }
    void show(){
        if(!visible()){
            panel.setVisibility(View.VISIBLE);panel.setAlpha(.2f);panel.animate().alpha(1).setDuration(125).start();
            a.focus(play);panel.removeCallbacks(tick);tick.run();
        }
        paintPlay();schedule();
    }
    void hide(){
        panel.removeCallbacks(hideTask);panel.removeCallbacks(tick);
        panel.setVisibility(View.GONE);if(web==null)a.focus(a.surface);
    }
    void dispose(){
        panel.removeCallbacks(commit);
        disposed=true;panel.removeCallbacks(hideTask);panel.removeCallbacks(tick);
        if(menu!=null)a.root.removeView(menu);
        a.root.removeView(panel);
    }
    boolean back(){
        if(menu!=null){close();return true;}
        if(visible()){hide();return true;}
        return false;
    }
    void toggle(){
        setPlaying(!playing());
        a.record(false);show();
    }
    void jump(int sign,int repeats){
        if(web==null?!player.isCurrentMediaItemSeekable():web.duration<=0)return;
        if(repeats>0&&repeats%3!=0)return;
        long ms=sign*(repeats>=15?30000L:10000L);
        long end=duration();
        if(target<0)origin=position();
        long next=Math.max(0,position()+ms);
        target=end>0?Math.min(next,Math.max(0,end-500)):next;
        PlaybackRail.feedback(seek,target-origin,false);
        panel.removeCallbacks(commit);
        panel.postDelayed(commit,300);
        update();show();
    }
    void flushSeek(){
        if(target<0||disposed)return;
        panel.removeCallbacks(commit);
        long to=target;
        target=-1;
        if(to!=origin){
            if(web!=null)web.seek(to);else player.seekTo(to);
        }
        update();
    }
    boolean key(KeyEvent e){
        int k=e.getKeyCode();
        if(menu!=null)return false;
        boolean ok=k==23||k==66||k==160;
        boolean media=k==85||k==126||k==127||k==89||k==90;
        if(!ok&&!media&&!Stage.arrow(k))return false;
        if(e.getAction()!=KeyEvent.ACTION_DOWN)return true;
        if(e.getRepeatCount()>0&&(ok||k==85))return true;
        boolean hidden=!visible();
        int pos=-1;for(int n=0;n<options.length;n++)if(options[n].hasFocus())pos=n;
        if(k==126||k==127){setPlaying(k==126);show();return true;}
        if(k==85){toggle();return true;}
        if(k==89||k==90||pos<0&&(k==21||k==22)){
            show();jump(k==21||k==89?-1:1,e.getRepeatCount());return true;
        }
        if(ok){if(pos<0)toggle();else open(pos);return true;}
        show();
        if(k==19)a.focus(play);
        else if(k==20)a.focus(options[pos>=0?pos:a.direct()?2:0]);
        else if(!hidden&&pos>=0){
            int next=pos+(k==21?-1:1);a.focus(next<0?play:options[Math.min(3,next)]);
        }
        return true;
    }

    final List<String> labels=new ArrayList<>();
    final List<Runnable> actions=new ArrayList<>();
    int chosen;
    String emptyReason;
    static final View.AccessibilityDelegate CHOICE=new View.AccessibilityDelegate(){
        @Override public void onInitializeAccessibilityNodeInfo(View host,android.view.accessibility.AccessibilityNodeInfo info){
            super.onInitializeAccessibilityNodeInfo(host,info);
            info.setClassName(RadioButton.class.getName());
            info.setCheckable(true);
            info.setChecked(host.isSelected());
        }
    };
    void option(String name,boolean select,Runnable change){
        if(select)chosen=labels.size();labels.add(name);actions.add(change);
    }
    private boolean available(Tracks.Group group,int i){
        if(a.russianAudioOnly()&&group.getType()==C.TRACK_TYPE_AUDIO)
            return RussianAudio.allowed(group.getType(),group.getTrackSupport(i),group.getTrackFormat(i));
        return group.isTrackSupported(i);
    }
    // Keep TalkBack informed even when the drawer is closed. Track changes are
    // infrequent and do not belong on the progress refresh timer.
    void describeTracks(Tracks current){
        if(current.getGroups().isEmpty())return;
        int[] types={C.TRACK_TYPE_AUDIO,C.TRACK_TYPE_TEXT};
        for(int i=0;i<types.length;i++){
            String state=null;
            int n=0;
            for(Tracks.Group group:current.getGroups())if(group.getType()==types[i]){
                for(int j=0;j<group.length;j++)if(available(group,j)){
                    ++n;
                    if(group.isTrackSelected(j))state=trackTitle(group.getTrackFormat(j),types[i],n);
                }
            }
            if(state==null)state=n==0?"нет доступных дорожек":i==0?"выключен":"выключены";
            options[i].setContentDescription(options[i].getText()+", "+state);
        }
    }
    private static String trackTitle(Format fmt,int type,int ordinal){
        String lang=fmt.language==null||"und".equals(fmt.language)?"":Locale.forLanguageTag(fmt.language).getDisplayLanguage(new Locale("ru"));
        String title=type==C.TRACK_TYPE_VIDEO&&fmt.height>0?fmt.height+"p":fmt.label!=null&&!fmt.label.trim().isEmpty()?fmt.label:
                !lang.isEmpty()?CinemaWeb.cap(lang):"Дорожка "+ordinal;
        if(type==C.TRACK_TYPE_AUDIO&&fmt.channelCount>0)title+=fmt.channelCount==2?"\u2003Стерео":"\u2003"+fmt.channelCount+" кан.";
        return title;
    }
    void tracks(int type){
        boolean text=type==C.TRACK_TYPE_TEXT,video=type==C.TRACK_TYPE_VIDEO;
        emptyReason=text?"В этом видео нет доступных субтитров.":video?"Других вариантов качества нет.":"Других звуковых дорожек нет.";
        if(web!=null){
            org.json.JSONArray list=text?web.subs:web.sound;
            if(video){
                if(web.height>0)emptyReason="Доступно только исходное качество "+web.height+"p.";
                return;
            }
            if(list==null||list.length()==0)return;
            if(text)option("Выключены",true,()->web.track(true,-1));
            for(int i=0;i<list.length();i++){
                org.json.JSONArray line=list.optJSONArray(i);int n=i;
                if(line!=null)option(line.optString(0),line.optBoolean(1),()->web.track(text,n));
            }
            return;
        }
        Tracks current=player.getCurrentTracks();
        TrackSelectionParameters params=player.getTrackSelectionParameters();
        int supported=0;
        boolean manual=false;
        for(Tracks.Group g:current.getGroups())if(g.getType()==type){
            TrackSelectionOverride override=params.overrides.get(g.getMediaTrackGroup());
            for(int i=0;i<g.length;i++)if(available(g,i)){
                supported++;
                if(override!=null&&override.trackIndices.contains(i))manual=true;
            }
        }
        if(supported==0)return;
        if(text)
            option("Выключены",!current.isTypeSelected(type),()->player.setTrackSelectionParameters(player.getTrackSelectionParameters().buildUpon()
                .clearOverridesOfType(type).setTrackTypeDisabled(type,true).build()));
        if(video){
            Format fmt=player.getVideoFormat();
            String height=fmt!=null&&fmt.height>0?fmt.height+"p":"";
            if(supported==1){
                if(!height.isEmpty())emptyReason="В этом потоке доступно только "+height+".";
                return;
            }
            String label=!manual&&!height.isEmpty()?"Авто, сейчас "+height:"Автоматически";
            option(label,!manual,()->player.setTrackSelectionParameters(player.getTrackSelectionParameters().buildUpon()
                .setTrackTypeDisabled(type,false).clearOverridesOfType(type).build()));
        }
        int ordinal=0;
        for(Tracks.Group g:current.getGroups()){
            if(g.getType()!=type)continue;
            TrackSelectionOverride override=params.overrides.get(g.getMediaTrackGroup());
            for(int i=0;i<g.length&&ordinal<48;i++){
                if(!available(g,i))continue;
                int idx=i;Format fmt=g.getTrackFormat(idx);ordinal++;
                String title=trackTitle(fmt,type,ordinal);
                if(type==C.TRACK_TYPE_AUDIO&&a.russianAudioOnly()&&supported>1)title=ordinal+". "+title;
                boolean selected=video?override!=null&&override.trackIndices.contains(idx):g.isTrackSelected(idx);
                option(title,selected,()->{
                    if(type==C.TRACK_TYPE_AUDIO&&a.russianAudioOnly()&&AnimeCatalog.owns(a.app.byId.get(a.film))){
                        String label=fmt.label==null?"":fmt.label;
                        if(label.length()>72||label.contains("://")||label.contains("magnet:"))label="";
                        a.getIntent().putExtra("studio",label);
                    }
                    player.setTrackSelectionParameters(player.getTrackSelectionParameters().buildUpon()
                      .setTrackTypeDisabled(type,false).setOverrideForType(new TrackSelectionOverride(g.getMediaTrackGroup(),idx)).build());
                });
            }
        }
    }
    void qualityOptions(){
        if(a.direct()){
            VideoSearchSession session=a.app.video;
            if(session!=null&&!session.cancelled&&session.target.key.equals(a.id)){
                for(DirectVideo.Option item:session.options)
                    option(item.label(),item.identity().equals(a.getIntent().getStringExtra("videoKey")),()->a.chooseVideo(item));
            }
            option("Обновить список",false,a::refreshVideos);
            return;
        }
        Film film=a.app.byId.get(a.film);
        if(player!=null&&film!=null&&!a.source.uri.isEmpty()&&!a.source.torrent()){
            for(Source alternative:a.animeSources.isEmpty()?film.media:a.animeSources)if(!alternative.torrent()&&alternative.height>0){
                option(alternative.label,alternative.uri.equals(a.source.uri),()->{
                    if(a.source.uri.equals(alternative.uri))return;
                    long at=position();
                    a.source=alternative;
                    if(a.animeSources.isEmpty())a.getIntent().putExtra("source",alternative.uri);
                    else{
                        a.getIntent().putExtra("animeHeight",alternative.height);
                        a.app.prefs.edit().putInt("animeQuality",alternative.height)
                            .putInt("animeHeight:"+a.id,alternative.height).apply();
                    }
                    a.setVideo(MediaItem.fromUri(alternative.uri),at);player.prepare();
                });
            }
        }
        if(labels.size()==1&&chosen==0){
            emptyReason="У этого фильма доступно только "+labels.get(0)+".";
            labels.clear();actions.clear();
        }else if(labels.isEmpty())tracks(C.TRACK_TYPE_VIDEO);
    }
    void open(int index){
        if(menu!=null)return;
        flushSeek();
        which=index;chosen=-1;emptyReason="";labels.clear();actions.clear();
        if(index==0)tracks(C.TRACK_TYPE_AUDIO);
        if(index==1)tracks(C.TRACK_TYPE_TEXT);
        if(index==2)qualityOptions();
        if(index==3)for(float rate:new float[]{.75f,1f,1.25f,1.5f,1.75f,2f})
            option(speedLabel(rate)+(rate==1?"     Обычная":""),rate()==rate,()->{if(web!=null)web.rate(rate);else player.setPlaybackSpeed(rate);});
        hide();
        menu=a.put(a.root,a.frame(),0,0,960,540);
        a.wash(menu,960,540,false,0x00000000,0x13000000,0x80000000,0xc5000000);
        FrameLayout drawer=a.put(menu,a.frame(),572,0,388,540);
        drawer.setBackgroundColor(alpha(DRAWER,245));
        String[] title={"Звук","Субтитры",a.direct()?"Источник и качество":"Качество","Скорость"};
        a.label(drawer,title[index],30,32,325,55,22,PAPER,2);
        if(labels.isEmpty()){
            a.paragraph(drawer,emptyReason,31,104,315,92,16,3);
            TextView back=a.btn(drawer,"Назад",BACK,emptyReason+" Назад",31,214,180,this::close);
            back.setOnKeyListener((v,k,e)->{
                if(!Stage.arrow(k))return false;
                if(k==KeyEvent.KEYCODE_DPAD_LEFT&&e.getAction()==KeyEvent.ACTION_DOWN)close();
                return true;
            });
            a.focus(back);return;
        }
        ScrollView scroll=a.put(drawer,new ScrollView(a),22,103,333,410);
        scroll.setVerticalScrollBarEnabled(false);
        LinearLayout rows=new LinearLayout(a);rows.setOrientation(LinearLayout.VERTICAL);scroll.addView(rows);
        List<TextView> buttons=new ArrayList<>();
        for(int i=0;i<labels.size();i++){
            int n=i;FrameLayout row=a.frame();rows.addView(row,-1,a.u(55));
            TextView button=a.btn(row,labels.get(i),n==chosen?CHECK:null,null,9,6,315,()->{
                actions.get(n).run();close();
            });
            button.setSelected(n==chosen);
            if(a.direct()&&index==2)a.fitLabel(button,chosen==n?260:285);
            button.setAccessibilityDelegate(CHOICE);
            buttons.add(button);
            button.setOnKeyListener((v,k,e)->{
                if(!Stage.arrow(k)||e.getAction()!=KeyEvent.ACTION_DOWN)return false;
                if(k==21)close();
                if(k==19&&n>0)a.focus(buttons.get(n-1));
                if(k==20&&n<buttons.size()-1)a.focus(buttons.get(n+1));
                return true;
            });
        }
        a.focus(buttons.get(Math.max(0,chosen)));
    }
    void close(){
        if(menu==null)return;
        a.root.removeView(menu);menu=null;show();a.focus(options[which]);update();
    }
}
