package tv.luch.cinema;

import android.content.*;
import android.net.Uri;
import android.os.*;
import android.view.*;
import android.widget.*;
import androidx.media3.common.*;
import androidx.media3.exoplayer.*;
import androidx.media3.exoplayer.source.*;
import androidx.media3.ui.PlayerView;
import java.util.*;
import java.io.*;

@androidx.annotation.OptIn(markerClass=androidx.media3.common.util.UnstableApi.class)
public final class Watch extends Stage {
    static final String PARENT="parent";
    PlayerView surface;
    ExoPlayer player;
    private final String playbackSession=UUID.randomUUID().toString();
    private EmbeddedStreams.Channel buffer;
    private MediaItem original;
    private long diskAt,diskEnd;
    String torrentStatus="";
    private double torrentCoverage;

    private void stopBuffer(){
        if(buffer!=null)buffer.stop();
        buffer=null;
        original=null;
        diskAt=diskEnd=0;
    }
    long bufferedEnd(long position){
        if(remote!=null&&player!=null&&player.getDuration()>0)
            return Math.max(position,(long)(torrentCoverage*player.getDuration()));
        return position>=diskAt&&position<=diskEnd?diskEnd:position;
    }
    private void pollBuffer(EmbeddedStreams.Channel channel){
        if(buffer!=channel||player==null)return;
        long at=player.getCurrentPosition(),duration=player.getDuration();
        if(at<0||duration<=at){
            timer.postDelayed(()->pollBuffer(channel),800);
            return;
        }
        app.io.execute(()->{
            try{
                long end=channel.buffered(at,duration);
                app.ui.post(()->{
                    if(channel!=buffer)return;
                    diskAt=at;
                    diskEnd=Math.min(duration,end);
                    timer.postDelayed(()->pollBuffer(channel),800);
                });
            }catch(IOException ignored){
                app.ui.post(()->fallbackBuffer(channel));
            }
        });
    }
    private void fallbackBuffer(EmbeddedStreams.Channel channel){
        if(buffer!=channel||player==null||original==null)return;
        MediaItem item=original;
        long at=Math.max(0,player.getCurrentPosition());
        stopBuffer();
        attachVideo(item,at);
    }
    void setVideo(MediaItem item,long at){
        stopBuffer();
        Uri uri=Objects.requireNonNull(item.localConfiguration).uri;
        AnimeRoute route=animeRoute();
        if(Build.VERSION.SDK_INT<24||!"https".equalsIgnoreCase(uri.getScheme())||route!=null&&route.masterPlaylist()){
            attachVideo(item,at);
            return;
        }
        player.stop();
        EmbeddedStreams.Channel channel=new EmbeddedStreams.Channel(EmbeddedStreams.launcher(app));
        buffer=channel;
        app.playback.execute(()->{
            Uri local=null;
            try{
                long budget=app.rewind.capacity();
                if(budget>0){
                    org.json.JSONObject request=new org.json.JSONObject().put("op","rewind")
                        .put("origin",uri.toString()).put("budget",budget);
                    Uri reply=Uri.parse(channel.start(request,2800).getString("url"));
                    if("http".equals(reply.getScheme())&&"127.0.0.1".equals(reply.getHost())&&reply.getPort()>0)
                        local=reply;
                }
            }catch(Exception ignored){}
            Uri ready=local;
            app.ui.post(()->{
                if(channel!=buffer||player==null){channel.stop();return;}
                if(ready==null){
                    stopBuffer();
                    attachVideo(item,at);
                    return;
                }
                original=item;
                attachVideo(item.buildUpon().setUri(ready).build(),at);
                timer.postDelayed(()->pollBuffer(channel),800);
            });
        });
    }
    private void attachVideo(MediaItem item,long at){
        player.setMediaSource(app.rewind.source(item,direct()||animeRoute()==AnimeRoute.ANIDUB||animeRoute()==AnimeRoute.ANIMEDIA,playbackSession),at);
        player.prepare();
    }
    FrameLayout overlay;
    TextView status;
    Transport controls;
    CinemaWebMedia resolver;
    int saves;
    final Handler timer=new Handler(Looper.getMainLooper());
    String id,film,name;
    Source source;
    List<Source> animeSources=Collections.emptyList();
    private String release,remoteSession;
    private String animeFallbackSource;
    private RemoteStreams remote;
    private boolean remoteStarted,checkingAudio;
    private long pendingTorrentSeek=-1;
    private static final String NO_AUDIO="Нет доступной русской озвучки. Выберите другую раздачу или источник.";
    boolean russianAudioOnly(){return release!=null;}
    boolean direct(){return "direct".equals(getIntent().getStringExtra("route"));}
    MediaItem videoItem(){
        MediaItem.Builder item=new MediaItem.Builder().setUri(Uri.parse(source.uri));
        if(direct()&&getIntent().getBooleanExtra("hls",false))item.setMimeType(MimeTypes.APPLICATION_M3U8);
        else if(direct()&&!Uri.parse(source.uri).getPath().endsWith(".webm")
            ||animeRoute()!=null&&animeRoute().progressive())item.setMimeType(MimeTypes.VIDEO_MP4);
        return item.build();
    }
    private int switchId;
    private Intent previousVideo;
    private boolean directReady;
    private long previousPosition;
    void chooseVideo(DirectVideo.Option item){
        int token=++switchId;
        if(discovery!=null)discovery.cancel(true);
        if(item.identity().equals(getIntent().getStringExtra("videoKey")))return;
        VideoSearchSession session=app.video;
        if(session==null||!session.target.key.equals(id)){refreshVideos();return;}
        if(session.fresh(id)){switchVideo(item);return;}
        int run=gen;
        message("Проверяем "+item.label()+"…");
        discovery=app.playback.submit(()->{
            DirectVideo.Option updated=null;
            try{updated=item.refresh(session.target,app.videos);}catch(Exception ignored){}
            DirectVideo.Option result=updated;
            app.ui.post(()->{
                if(!valid(run)||token!=switchId||player==null||finished)return;
                if(result==null)message("Вариант недоступен. Выберите другой источник.");
                else switchVideo(result);
            });
        });
    }
    void chooseAnime(Source option){
        int token=++switchId,run=gen;
        if(discovery!=null)discovery.cancel(true);
        if(currentAnimeOption(option))return;
        if(option.master.isEmpty()){switchAnime(option);return;}
        message("Проверяем "+option.label+"…");
        discovery=app.playback.submit(()->{
            Source fresh=null;
            try{fresh=app.videos.prepare(option);}catch(Exception ignored){}
            Source selected=fresh;
            app.ui.post(()->{
                if(!valid(run)||token!=switchId||player==null||finished)return;
                if(selected==null){message("Качество недоступно. Выберите другой вариант.");return;}
                switchAnime(selected);
            });
        });
    }
    boolean currentAnimeOption(Source option){
        return source.uri.equals(option.uri)||!option.master.isEmpty()&&option.master.equals(source.master)&&option.height==source.height;
    }
    private void switchAnime(Source selected){
        source=selected;
        if(animeRoute()==AnimeRoute.ANIMEGO)app.prefs.edit().putString("animeVoice:"+film,selected.voice).apply();
        getIntent().putExtra("animeHeight",selected.height).putExtra("selectedVoice",selected.voice);
        app.prefs.edit().putInt("animeQuality",selected.height).putInt("animeHeight:"+id,selected.height).apply();
        setVideo(videoItem(),player.getCurrentPosition());
    }
    private void switchVideo(DirectVideo.Option item){
        long position=player.getCurrentPosition();
        if(previousVideo==null){
            previousVideo=new Intent(getIntent());
            previousPosition=position;
        }
        source=new Source(item.url,item.label(),item.height,-1);
        directReady=false;
        getIntent().putExtra("source",item.url).putExtra("videoPreference",item.preference())
            .putExtra("videoKey",item.identity()).putExtra("videoLabel",item.label()).putExtra("hls",
            item.provider==DirectVideo.Provider.RUTUBE||item.provider==DirectVideo.Provider.MOSFILM);
        setVideo(videoItem(),position);
    }
    private void restoreVideo(){
        directReady=false;
        setIntent(previousVideo);
        previousVideo=null;
        source=new Source(getIntent().getStringExtra("source"),getIntent().getStringExtra("videoLabel"),0,-1);
        setVideo(videoItem(),previousPosition);
        message("Вариант недоступен. Возвращаемся к предыдущему видео.");
    }
    void refreshVideos(){
        setResult(RESULT_OK,new Intent().putExtra("film",film).putExtra("key",id).putExtra("providers",true).putExtra("reuse",!direct()));
        finish();
    }
    private List<Source> published=Collections.emptyList();
    private int variant;
    private String formatErrors;
    private java.util.concurrent.Future<?> discovery;
    ArrayList<String> queue;
    boolean active,start,finished,broken;
    int gen;
    // Keep these with this playback session only. A different film still starts
    // with its own defaults, even if the previous one was paused or accelerated.
    static final class Session {
        long position=-1;
        boolean playWhenReady=true;
        float speed=1f;
        TrackSelectionParameters selection;
        String torrentFile="",studio="";
        int track;
        Session(Bundle state){
            if(state==null)return;
            position=state.getLong("resume",-1);
            torrentFile=state.getString("torrentFile","");
            studio=state.getString("studio","");
            track=state.getInt("track",0);
            playWhenReady=state.getBoolean("continuePlaying",true);
            speed=state.getFloat("speed",1f);
            Bundle saved=state.getBundle("selection");
            if(saved!=null)selection=TrackSelectionParameters.fromBundle(saved);
        }
        void save(Bundle state){
            state.putLong("resume",position);
            state.putString("torrentFile",torrentFile);
            state.putString("studio",studio);
            state.putInt("track",track);
            state.putBoolean("continuePlaying",playWhenReady);
            state.putFloat("speed",speed);
            if(selection!=null)state.putBundle("selection",selection.toBundle());
        }
        long startAt(boolean fromStart,long bookmark){
            return PlaybackCore.call("transport.resume","position",position,"restart",fromStart,
                    "bookmark",bookmark).optLong("target");
        }
    }
    private Session session;
    final Runnable tick=new Runnable(){
        public void run(){
            if(!active)return;
            if((player!=null&&player.isPlaying()||resolver!=null&&resolver.playing)&&++saves%5==0)record(false);
            timer.postDelayed(this,1800);
        }
    };
    @Override public void onCreate(Bundle b){
        super.onCreate(b);
        Intent data=getIntent();
        film=data.getStringExtra(PARENT);id=data.getStringExtra("key");name=data.getStringExtra("name");
        if("remote".equals(data.getStringExtra("route"))){
            release=data.getStringExtra("release");
            if(release==null||!release.matches("[A-Za-z0-9_-]{16,128}")){finish();return;}
        }
        source=new Source(release==null?data.getStringExtra("source"):"","",0,data.getIntExtra("file",-1));
        queue=data.getStringArrayListExtra("queue");start=data.getBooleanExtra("start",false);
        session=new Session(b);
        if(release!=null&&b==null){
            session.studio=data.getStringExtra("studio");
            if(data.getBooleanExtra("resumeFile",false)){
                session.torrentFile=savedTorrentFile();
                session.track=app.streamsHistory.getInt("track:"+id+":"+release,0);
            }
        }
        if(b!=null){
            Film current=app.byId.get(film);
            int height=b.getInt("mediaHeight",0);
            if(!direct()&&current!=null&&height>0)for(Source item:current.media){
                if(!item.torrent()&&item.height==height){source=item;break;}
            }
        }
        root.setBackgroundColor(0xff000000);
    }
    @Override public void onStart(){
        super.onStart();active=true;
        if(gone())return;
        if(!broken){
            // onStop invalidates the pending response, but the next episode
            // stays in the queue until its source has actually been resolved.
            if(finished)next();else begin();
        }
        timer.post(tick);
    }
    @Override public void onSaveInstanceState(Bundle b){
        super.onSaveInstanceState(b);
        if(controls!=null)controls.flushSeek();
        rememberSession();
        if(resolver!=null&&resolver.ready)session.position=resolver.position;
        if(session==null)return;
        session.save(b);
        if(!source.torrent()&&source.height>0)b.putInt("mediaHeight",source.height);
    }
    private void rememberSession(){
        if(player==null||finished||player.getCurrentMediaItem()==null)return;
        session.position=pendingTorrentSeek>=0?pendingTorrentSeek:player.getCurrentPosition();
        // A temporary pause for audio verification must not become the user's pause.
        if(!checkingAudio){
            session.playWhenReady=player.getPlayWhenReady();
            session.selection=player.getTrackSelectionParameters();
        }
        session.speed=player.getPlaybackParameters().speed;
    }
    @Override protected void onPause(){
        // The catalog can resume before Android calls onStop, including after a paused seek.
        if(!finished&&!broken&&controls!=null)controls.flushSeek();
        if(!finished&&!broken)record(false);
        super.onPause();
    }
    @Override public void onStop(){
        active=false;timer.removeCallbacksAndMessages(null);stop();super.onStop();
    }
    void stop(){
        stopBuffer();
        torrentStatus="";torrentCoverage=0;
        closePicker();
        playbackScreen(false,false);
        gen++;
        if(remote!=null){
            RemoteStreams client=remote;
            String sid=remoteSession;
            remote=null;remoteSession=null;
            client.cancel();
            if(sid!=null)app.io.execute(()->client.closeSession(sid));
        }
        if(discovery!=null){discovery.cancel(true);discovery=null;}
        published=Collections.emptyList();animeSources=Collections.emptyList();
        if(resolver!=null){
            if(!finished&&resolver.ready){record(false);session.position=resolver.position;}
            resolver.dispose();resolver=null;
        }
        if(controls!=null){controls.dispose();controls=null;}
        if(player!=null){
            if(!finished)record(false);
            rememberSession();
            surface.setPlayer(null);player.release();player=null;
        }
    }
    void begin(){
        stop();
        broken=finished=false;
        root.removeAllViews();
        if(!source.uri.startsWith(CinemaWebMedia.PREFIX)){
            surface=put(root,new PlayerView(this),0,0,960,540);
            surface.setUseController(false);surface.setShowBuffering(PlayerView.SHOW_BUFFERING_WHEN_PLAYING);
            // A tap should toggle the panel even when its play button has focus.
            surface.setFocusable(true);surface.setFocusableInTouchMode(false);focus(surface);
            surface.setOnClickListener(v->{
                if(controls==null||overlay.getVisibility()!=View.GONE||controls.menu!=null)return;
                if(controls.visible())controls.hide();else controls.show();
            });
        }
        overlay=put(root,frame(),0,0,960,540);
        wash(overlay,960,540,true,alpha(INK,236),INK);
        logo(overlay,43,20);
        label(overlay,name,47,190,850,66,28,PAPER,2);
        status=label(overlay,"Открываем видео…",49,266,846,44,17,FOCUS_COLOR,1);
        focus(btn(overlay,"Назад",BACK,null,49,342,132,this::finish));
        if(release!=null){
            remoteStarted=false;
            pendingTorrentSeek=-1;
            openRemote();
        }else if(animeRoute()!=null){
            AnimeRoute route=animeRoute();
            String studio=route.title;
            int run=gen;
            StreamTarget target=StreamTarget.of(app.byId.get(film),id);
            if(target==null){error("Откройте карточку ещё раз.");return;}
            status.setText("Открываем "+studio+"…");
            int wanted=getIntent().getIntExtra("animeHeight",app.quality());
            String selectedVoice=getIntent().getStringExtra("selectedVoice");
            discovery=app.playback.submit(()->{
                try{
                    List<Source> options=route.resolve(app.anime,target);
                    Source pick=selectedVoice==null?Source.best(options,wanted):AnimeRoute.exact(options,selectedVoice,wanted);
                    if(route==AnimeRoute.ANIMEGO&&selectedVoice==null){
                        String saved=app.prefs.getString("animeVoice:"+film,"");
                        for(Source item:options)if(item.voice.equals(saved)){pick=item;break;}
                    }
                    Source chosen=pick==null?null:app.videos.prepare(pick);
                    app.ui.post(()->{
                        if(!valid(run))return;
                        if(chosen==null){route.clear(app.anime);error("Этот выпуск сейчас недоступен в "+studio+".");return;}
                        animeSources=options;
                        source=chosen;
                        setup();
                    });
                }catch(Exception e){app.ui.post(()->{if(valid(run))error(studio+" не отвечает.");});}
            });
        }else if(source.uri.startsWith(CinemaWebMedia.PREFIX)){
            int run=gen;
            status.setText("Получаем видео со страницы Кино…");
            resolver=new CinemaWebMedia(this,source.uri,session.startAt(start,app.pos(id)),error->{
                if(!valid(run))return;
                if(error!=null){error(error);return;}
                overlay.setVisibility(View.GONE);
                controls=new Transport(this);
                if(!resolver.playing)controls.show();
            });
            resolver.open();
        }else if(source.uri.startsWith(PublishedVideo.PREFIX)){
            final int run=gen;
            final String card=source.uri.substring(PublishedVideo.PREFIX.length());
            status.setText("Получаем варианты видео у Кино…");
            variant=0;formatErrors="";
            discovery=app.playback.submit(()->{
                try{
                    List<Source> found=app.videos.published(card);
                    app.ui.post(()->{
                        if(!valid(run))return;
                        if(found.isEmpty()){publishedFailed("Нет доступных вариантов фильма");return;}
                        published=found;
                        setup();
                    });
                }catch(Exception e){
                    boolean denied=e instanceof IOException&&"Сервер ответил HTTP 403".equals(e.getMessage());
                    app.ui.post(()->{
                        if(!valid(run))return;
                        publishedFailed(denied?"Сайт отклонил запрос (HTTP 403)":"Не удалось получить список видео");
                    });
                }
            });
        }else if(source.torrent())error("Нажмите «Смотреть» и выберите «Торренты».");
        else setup();
    }
    private AnimeRoute animeRoute(){return AnimeRoute.of(getIntent().getStringExtra("route"));}
    boolean valid(int run){return gen==run&&active&&!gone();}
    private FrameLayout filePicker;
    private void closePicker(){
        if(filePicker!=null){root.removeView(filePicker);filePicker=null;}
    }
    private String savedTorrentFile(){
        return app.streamsHistory.getString("torrentFile:"+id+":"+release,"");
    }
    private static String fileKey(EmbeddedStreams.VideoFile file){
        return file.index+"|"+file.size+"|"+file.name;
    }
    private int chooseTorrentFile(int run,List<EmbeddedStreams.VideoFile> files)throws InterruptedException{
        java.util.concurrent.ArrayBlockingQueue<Integer> answer=new java.util.concurrent.ArrayBlockingQueue<>(1);
        app.ui.post(()->{
            if(!valid(run)){answer.offer(-1);return;}
            if(!session.torrentFile.isEmpty()){
                for(int i=0;i<files.size();i++){
                    if(session.torrentFile.equals(fileKey(files.get(i)))){answer.offer(i);return;}
                }
            }
            filePicker=put(root,frame(),0,0,960,540);
            filePicker.setBackgroundColor(INK);
            label(filePicker,"Выберите файл раздачи",52,26,855,45,24,PAPER,2);
            label(filePicker,name,52,75,855,32,15,MUTED,0);
            ListView list=put(filePicker,new ListView(this),52,120,856,390);
            list.setDividerHeight(u(4));
            list.setSelector(android.R.color.transparent);
            list.setAdapter(new BaseAdapter(){
                public int getCount(){return files.size();}
                public long getItemId(int i){return files.get(i).index;}
                public EmbeddedStreams.VideoFile getItem(int i){return files.get(i);}
                public View getView(int i,View recycled,ViewGroup parent){
                    TextView text=recycled==null?new TextView(Watch.this): (TextView)recycled;
                    text.setPadding(u(16),u(10),u(16),u(10));
                    text.setTypeface(app.bold);size(text,15);
                    text.setMaxLines(3);text.setEllipsize(android.text.TextUtils.TruncateAt.END);
                    text.setText(StreamTarget.size(getItem(i).size)+"   "+getItem(i).name);
                    android.graphics.drawable.StateListDrawable bg=new android.graphics.drawable.StateListDrawable();
                    int[][] states={{android.R.attr.state_selected},{}};
                    bg.addState(states[0],new android.graphics.drawable.ColorDrawable(BEAM));
                    bg.addState(states[1],new android.graphics.drawable.ColorDrawable(TILE));
                    text.setBackground(bg);
                    text.setTextColor(new android.content.res.ColorStateList(states,new int[]{INK,PAPER}));
                    return text;
                }
            });
            list.setOnItemClickListener((parent,view,i,key)->{
                if(!valid(run)){answer.offer(-1);return;}
                // Keep a tentative choice in this session until playback actually starts.
                if(!session.torrentFile.isEmpty()){
                    session.position=-1;
                    session.selection=null;
                    session.studio="";
                    session.track=0;
                }
                session.torrentFile=fileKey(files.get(i));
                closePicker();status.setText("Открываем файл…");answer.offer(i);
            });
            focus(list);
        });
        return answer.take();
    }
    private void openRemote(){
        final int run=gen;
        StreamTarget target=StreamTarget.of(app.byId.get(film),id);
        if(target==null){error("Откройте карточку ещё раз.");return;}
        status.setText("Открываем раздачу…");
        app.io.execute(()->{
            RemoteStreams.Config cfg=RemoteStreams.load(getApplicationContext());
            app.ui.post(()->{
                if(!valid(run))return;
                if(cfg==null){error("Сначала настройте торренты в Vesper.");return;}
                RemoteStreams client=RemoteStreams.monitored(cfg,app,Math.max(32L<<20,app.rewind.capacity()-(128L<<20)),(message,fraction)->
                    app.ui.post(()->{
                        if(!valid(run)||remote==null||finished)return;
                        torrentStatus=message;
                        torrentCoverage=fraction;
                        if(player==null||player.getPlaybackState()==Player.STATE_BUFFERING)status.setText(message);
                        if(player!=null)remote.duration(player.getDuration());
                    }));
                remote=client;
                status.setText(cfg.local()?"Ищем раздающих…":"Сервер готовит видео…");
                app.io.execute(()->{
                    try{
                        String sessionId=client.play(target.query(),release,files->chooseTorrentFile(run,files));
                        app.ui.post(()->{
                            if(!valid(run)){
                                app.io.execute(()->client.closeSession(sessionId));
                                return;
                            }
                            remoteSession=sessionId;
                            status.setText(cfg.local()?"Получаем первые части видео…":"Буферизация видео…");
                            setup();
                        });
                    }catch(IOException e){app.ui.post(()->{if(valid(run)){closePicker();error(e.getMessage());}});}
                });
            });
        });
    }
    private void publishedFailed(String report){
        error(report);
    }
    private void selectPublished(long at){
        Source item=published.get(variant);
        status.setText("Открываем фильм\u2003"+item.label);
        MediaItem media=new MediaItem.Builder().setUri(item.uri)
            .setMimeType(item.label.endsWith("HLS")?MimeTypes.APPLICATION_M3U8:MimeTypes.VIDEO_MP4).build();
        setVideo(media,Math.max(0,at));
    }
    private static int httpCode(PlaybackException ex){
        for(Throwable cause=ex;cause!=null;cause=cause.getCause()){
            if(cause instanceof androidx.media3.datasource.HttpDataSource.InvalidResponseCodeException http)
                return http.responseCode;
        }
        return 0;
    }
    private boolean tryAnimeVostFallback(PlaybackException ex){
        AnimeRoute online=animeRoute();
        if(online==null||animeSources.isEmpty()||!online.fallbackOn(httpCode(ex)))return false;
        String failed=source.uri;
        if(failed.isEmpty())return false;
        animeSources=AnimeRoute.withoutFailed(animeSources,failed);
        // A source reached by an automatic switch must not trigger another switch.
        // A quality picked manually in Transport has a different URI and gets one attempt.
        if(failed.equals(animeFallbackSource))return false;
        int wanted=getIntent().getIntExtra("animeHeight",app.quality());
        Source alternative=Source.best(animeSources,wanted);
        if(alternative==null||alternative.uri.equals(failed)||alternative.torrent())return false;
        animeFallbackSource=alternative.uri;
        source=alternative;
        long at=Math.max(0,player.getCurrentPosition());
        boolean play=player.getPlayWhenReady();
        MediaItem.Builder item=new MediaItem.Builder().setUri(Uri.parse(alternative.uri));
        if(online.progressive())item.setMimeType(MimeTypes.VIDEO_MP4);
        setVideo(item.build(),at);
        player.setPlayWhenReady(play);
        session.position=at;
        session.playWhenReady=play;
        return true;
    }
    private void tryNextFormat(PlaybackException ex,int run){
        int code=httpCode(ex);
        String what=code>0?"HTTP "+code:ex.errorCode>=4000&&ex.errorCode<5000?"кодек":"нет ответа";
        String format=published.get(variant).label.endsWith("HLS")?"HLS":"MP4";
        formatErrors+=(formatErrors.isEmpty()?"":"\u2003")+format+" "+what;
        final long at=PlaybackCore.call("transport.resume","recover",true,
            "position",player.getCurrentPosition(),"bookmark",session.position).optLong("target");
        if(++variant>=published.size()){publishedFailed(formatErrors);return;}
        overlay.setVisibility(View.VISIBLE);
        timer.post(()->{if(valid(run))selectPublished(at);});
    }
    void setup(){
        directReady=false;
        animeFallbackSource=null;
        try {
            ExoPlayer.Builder builder=new ExoPlayer.Builder(this);
            checkingAudio=russianAudioOnly();
            if(checkingAudio)builder.setTrackSelector(new RussianAudio.Selector(this,session.selection,session.studio,session.track));
            builder.setSeekBackIncrementMs(10000).setSeekForwardIncrementMs(10000);
            builder.setLoadControl(app.rewind.buffers());
            player=builder.build();surface.setPlayer(player);
            player.addAnalyticsListener(new androidx.media3.exoplayer.analytics.PlaybackStatsListener(false,
                (event,stats)->android.util.Log.i("VesperPlayback","native joinMs="+stats.totalValidJoinTimeMs+
                    " rebuffers="+stats.totalRebufferCount+" longestMs="+stats.maxRebufferTimeMs)));
            controls=new Transport(this);overlay.bringToFront();
            player.setAudioAttributes(AudioAttributes.DEFAULT,true);
            player.setHandleAudioBecomingNoisy(true);
            TrackSelectionParameters selection=session.selection!=null?session.selection:player.getTrackSelectionParameters().buildUpon()
                    .setPreferredAudioLanguage("ru").setPreferredTextLanguage("ru")
                    .setMaxVideoSize(Integer.MAX_VALUE,app.quality()).build();
            // Media3 applies overrides after the selector. Recheck saved audio against this stream first.
            if(checkingAudio)selection=selection.buildUpon().clearOverridesOfType(C.TRACK_TYPE_AUDIO)
                    .setTrackTypeDisabled(C.TRACK_TYPE_AUDIO,false).build();
            player.setTrackSelectionParameters(selection);
            player.setPlaybackSpeed(session.speed);
            player.setPlayWhenReady(!checkingAudio&&session.playWhenReady);
            int run=gen;
            player.addListener(new Player.Listener(){
                @Override public void onEvents(Player current,Player.Events events){
                    if(!valid(run))return;
                    boolean buffering=current.getPlaybackState()==Player.STATE_BUFFERING&&current.getPlayWhenReady();
                    playbackScreen(current.isPlaying()||buffering,buffering);
                }
                @Override public void onTracksChanged(Tracks tracks){
                    if(!valid(run)||tracks.isEmpty())return;
                    if(russianAudioOnly()&&!verifyAudio(tracks))return;
                    if(controls!=null)controls.describeTracks(tracks);
                }
                @Override public void onIsPlayingChanged(boolean playing){
                    if(valid(run)&&playing&&release!=null)remoteStarted=true;
                    if(valid(run)&&controls!=null)controls.updateStatus();
                }
                @Override public void onPlaybackStateChanged(int state){
                    if(!valid(run))return;
                    if(checkingAudio&&(state==Player.STATE_READY||state==Player.STATE_ENDED)
                            &&!verifyAudio(player.getCurrentTracks()))return;
                    if(controls!=null)controls.updateStatus();
                    if(state==Player.STATE_READY){
                        pendingTorrentSeek=-1;
                        previousVideo=null;
                        // Switching while paused reaches READY without an isPlaying event.
                        if(direct()&&!directReady){
                            directReady=true;
                            String preference=getIntent().getStringExtra("videoPreference");
                            if(preference!=null){
                                if(app.video!=null&&app.video.target.key.equals(id))app.video.saved=preference;
                                app.prefs.edit().putString("lastDirect",preference).apply();
                            }
                            record(false);
                        }
                        if(overlay.getVisibility()!=View.GONE){
                            overlay.setVisibility(View.GONE);focus(surface);
                            if(!player.getPlayWhenReady())controls.show();
                        }
                    }else if(state==Player.STATE_ENDED){
                        finished=true;record(true);next();
                    }
                }
                @Override public void onPlayerError(PlaybackException ex){
                    if(!valid(run))return;
                    if(original!=null){
                        EmbeddedStreams.Channel failed=buffer;
                        timer.post(()->fallbackBuffer(failed));
                        return;
                    }
                    if(previousVideo!=null){
                        timer.post(()->{if(valid(run)&&previousVideo!=null)restoreVideo();});
                        return;
                    }
                    if(direct()&&httpCode(ex)>0){
                        error("Источник ответил HTTP "+httpCode(ex)+". Обновите список или выберите другой вариант.");
                        return;
                    }
                    if(!published.isEmpty()){tryNextFormat(ex,run);return;}
                    boolean hadAnimeSources=!animeSources.isEmpty();
                    if(tryAnimeVostFallback(ex))return;
                    if(hadAnimeSources){
                        AnimeRoute online=animeRoute();
                        if(online!=null)online.clear(app.anime);
                    }
                    String why=ex.errorCode>=4000&&ex.errorCode<5000?"Этот телевизор не поддерживает кодек.":ex.errorCode>=3000&&ex.errorCode<4000?"Плеер не распознал формат видео.":"Проверьте подключение и повторите попытку.";
                    if(source.uri.startsWith("content:")&&ex.errorCode>=2000&&ex.errorCode<3000)
                        why="Файл недоступен. Проверьте подключение накопителя или выберите видео заново.";
                    error(why);
                }
            });
            if(release!=null){
                if(remote==null||remoteSession==null){error("Не удалось открыть раздачу.");return;}
                player.setMediaSource(new ProgressiveMediaSource.Factory(app.rewind.wrap(remote.factory(),playbackSession))
                    .createMediaSource(MediaItem.fromUri(remote.uri(remoteSession))));
            }else if(!published.isEmpty()){
                long at=session.startAt(start,app.pos(id));
                selectPublished(at);
                return;
            }
            long bookmark=release==null?app.pos(id):PlaybackLibrary.torrentPosition(
                savedTorrentFile(),session.torrentFile,app.streamPos(id,release));
            long pos=session.startAt(start,bookmark);
            if(release==null){setVideo(videoItem(),pos);return;}
            if(pos>0)player.seekTo(pos);
            player.prepare();
        }catch(Exception e){error("Не удалось запустить плеер");}
    }
    private boolean verifyAudio(Tracks tracks){
        TrackSelectionOverride audio=RussianAudio.selected(tracks);
        if(audio==null){error(NO_AUDIO);return false;}
        TrackSelectionParameters params=player.getTrackSelectionParameters();
        if(!audio.equals(params.overrides.get(audio.mediaTrackGroup)))
            player.setTrackSelectionParameters(params.buildUpon().setOverrideForType(audio).build());
        if(checkingAudio){
            checkingAudio=false;
            player.setPlayWhenReady(session.playWhenReady);
        }
        return true;
    }
    void rememberAudio(String label,int number){
        // Keep oversized or URL-like metadata out of the system's saved instance state.
        session.studio=label==null||label.length()>72||label.contains("://")||label.contains("magnet:")?"":label;
        session.track=number;
    }
    void seekTo(long target){
        // A restored paused session has no new isPlaying event. An explicit
        // seek after track verification is a real action in that session.
        if(release!=null&&!checkingAudio&&player.getPlaybackState()==Player.STATE_READY)remoteStarted=true;
        player.seekTo(target);
        if(release!=null)pendingTorrentSeek=player.getPlaybackState()==Player.STATE_BUFFERING?target:-1;
    }
    void record(boolean ended){
        if(resolver!=null){
            if(resolver.duration>0)app.played(id,film,resolver.position,resolver.duration,ended,getIntent().getStringExtra("route"));
            return;
        }
        if(player==null)return;
        long duration=player.getDuration(),current=player.getCurrentPosition();
        if(release!=null){
            int state=player.getPlaybackState();
            app.saveStream(film,id,release,duration==C.TIME_UNSET?0:duration,
                PlaybackLibrary.torrentCheckpoint(remoteStarted,state==Player.STATE_READY,
                    state==Player.STATE_BUFFERING,current,pendingTorrentSeek,ended,
                    session.torrentFile,session.studio,session.track));
            return;
        }
        if(duration<=0||duration==C.TIME_UNSET)return;
        if(direct())app.saveLocal(id,film,duration,"direct",
            PlaybackLibrary.directProgress(directReady,broken,current,duration,ended),
            getIntent().getStringExtra("videoPreference"),getIntent().getStringExtra("videoKey"));
        else app.played(id,film,current,duration,ended,getIntent().getStringExtra("route"));
    }
    void error(String reason){
        broken=true;stop();root.removeAllViews();
        wash(root,960,540,true,PANEL,INK);
        logo(root,44,21);
        label(root,"Видео недоступно",47,171,853,55,30,PAPER,2);
        paragraph(root,reason,49,241,810,68,17,3);
        if(release!=null){
            View retry=btn(root,"Повторить",AGAIN,null,49,333,148,this::begin);
            View change=btn(root,"Сменить источник",TUNE,null,209,333,210,()->remoteMenu(false));
            focus(NO_AUDIO.equals(reason)?change:retry);
            btn(root,"Настройки торрентов",GEAR,null,431,333,227,()->remoteMenu(true));
            btn(root,"Назад",BACK,null,670,333,135,this::finish);
        }else if(direct()){
            focus(btn(root,"Сменить источник",TUNE,null,49,333,220,this::refreshVideos));
            btn(root,"Повторить",AGAIN,null,281,333,153,this::begin);
            btn(root,"Назад",BACK,null,446,333,130,this::finish);
        }else if("legacy".equals(getIntent().getStringExtra("route"))||"published".equals(getIntent().getStringExtra("route"))){
            focus(btn(root,"Другие источники",TUNE,null,49,333,220,this::refreshVideos));
            btn(root,"Повторить",AGAIN,null,281,333,153,this::begin);
            btn(root,"Назад",BACK,null,446,333,130,this::finish);
        }else if(source.uri.startsWith("content:")){
            focus(btn(root,"Выбрать другой файл",FOLDER,null,49,333,248,()->{
                setResult(RESULT_OK,new Intent().putExtra("chooseFile",true)
                    .putExtra("film",film).putExtra("key",id).putExtra("name",name));
                finish();
            }));
            btn(root,"Повторить",AGAIN,null,309,333,153,this::begin);
            btn(root,"Назад",BACK,null,474,333,128,this::finish);
        }else{
            focus(btn(root,"Повторить",AGAIN,null,49,333,153,this::begin));
            btn(root,"Назад",BACK,null,213,333,130,this::finish);
        }
    }
    private void remoteMenu(boolean configure){
        setResult(RESULT_OK,new Intent().putExtra("film",film).putExtra("key",id).putExtra("configure",configure));
        finish();
    }
    void next(){
        AnimeRoute online=animeRoute();
        if(online!=null){
            if(!app.prefs.getBoolean("auto",true)){finish();return;}
            StreamTarget current=StreamTarget.of(app.byId.get(film),id);
            String key=AnimeRoute.nextEpisode(current);
            StreamTarget target=StreamTarget.of(app.byId.get(film),key);
            if(target==null){finish();return;}
            id=key;name=target.title();queue=null;
            source=new Source("","",0,-1);start=true;
            Intent intent=getIntent();
            intent.putExtra("source","").putExtra("key",id).putExtra("name",name).putExtra("start",true);
            intent.removeExtra("queue");
            intent.removeExtra("selectedVoice");
            session=new Session(null);
            begin();
            return;
        }
        if(queue==null||queue.isEmpty()||!app.prefs.getBoolean("auto",true)){finish();return;}
        if(overlay!=null&&status!=null){
            status.setText("Открываем следующую серию…");
            overlay.setVisibility(View.VISIBLE);
            overlay.bringToFront();
            overlay.requestFocus();
        }
        String key=queue.get(0);int n=gen;
        app.streams(key,true,list->{
            if(!valid(n))return;
            if(list==null||list.isEmpty()){finish();return;}
            Source best=Source.best(list,app.quality());
            if(best.torrent()){finish();return;}
            String[] parts=key.split(":");Film parent=app.byId.get(film);
            if(parts.length!=3||parent==null){finish();return;}
            id=key;queue.remove(0);name=parent.name+"\u2003Сезон "+parts[1]+", серия "+parts[2];
            String route=best.uri.equals(app.prefs.getString("link:"+key,""))?"link":"service";
            source=best;start=true;
            getIntent().putExtra("source",best.uri).putExtra("key",id).putExtra("name",name)
                    .putExtra("route",route).putExtra("file",best.file);
            session=new Session(null);
            getIntent().putExtra("start",true).putStringArrayListExtra("queue",queue);begin();
        });
    }
    @Override public void onBackPressed(){
        if(controls==null||!controls.back())finish();
    }
    @Override public boolean dispatchKeyEvent(KeyEvent e){
        if(controls!=null&&overlay.getVisibility()==View.GONE&&controls.key(e))return true;
        return super.dispatchKeyEvent(e);
    }
}
