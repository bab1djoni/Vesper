package tv.luch.cinema;

import org.json.JSONException;
import org.json.JSONObject;

/** Only display state can cross from the embedded frame. No actions or URLs. */
final class PlayerState {
    final boolean playing, started, waiting, menu, quality, cover, ended, recovering, stalled;
    final boolean seeking, looking, metadata, starting, retry;
    final long position, duration, buffered, resume, displayPosition, seekDelta;
    final boolean preview;
    final int width,height;

    static PlayerState parse(String json){
        if(json==null||json.length()>512)return null;
        try{
            JSONObject o=new JSONObject(json);
            if(!Integer.valueOf(1).equals(o.opt("version"))||!(o.opt("playing") instanceof Boolean))return null;
            return new PlayerState(o);
        }catch(JSONException bad){return null;}
    }
    static PlayerState basic(boolean playing,boolean started,boolean menu,boolean ended){
        return new PlayerState(playing,started,menu,ended);
    }
    private PlayerState(boolean playing,boolean started,boolean menu,boolean ended){
        this.playing=playing;this.started=started;this.menu=menu;
        quality=true;cover=false;this.ended=ended;waiting=recovering=stalled=false;
        seeking=looking=metadata=starting=retry=false;
        position=displayPosition=duration=buffered=resume=0;width=height=0;
        preview=false;seekDelta=0;
    }
    private static long time(JSONObject o,String key){
        return Math.max(0,Math.min(604800000L,o.optLong(key,0)));
    }
    private PlayerState(JSONObject o){
        playing=o.optBoolean("playing");
        started=o.optBoolean("started");
        waiting=o.optBoolean("waiting");
        recovering=o.optBoolean("recovering");
        ended=o.optBoolean("ended");
        stalled=playing&&started&&waiting&&!ended&&!recovering&&o.optBoolean("stalled");
        seeking=o.optBoolean("seeking");
        looking=stalled&&o.optBoolean("looking");
        metadata=o.optBoolean("metadata");
        starting=!started&&o.optBoolean("starting");
        retry=!started&&!starting&&o.optBoolean("retry");
        menu=o.optBoolean("menu");
        quality=o.optBoolean("quality");
        cover=o.optBoolean("cover");
        duration=time(o,"duration");
        position=clamped(time(o,"position"));
        preview=o.has("preview");
        displayPosition=preview?clamped(time(o,"preview")):position;
        seekDelta=preview?displayPosition-clamped(o.has("origin")?time(o,"origin"):position):0;
        buffered=clamped(time(o,"buffered"));
        resume=clamped(time(o,"resume"));
        width=Math.min(16384,Math.max(0,o.optInt("width")));
        height=Math.min(8192,Math.max(0,o.optInt("height")));
    }
    private long clamped(long value){return duration>0?Math.min(value,duration):value;}

    static final String STEP="←   10 с   →";
    boolean opening(){
        return !ended&&!started&&!recovering&&(starting||retry||playing||(!metadata&&resume==0&&duration==0));
    }
    // An unpaused video can still be waiting for its first frame. A toggle would pause it.
    boolean reloadOnRetry(int delay){return delay>=2&&opening()&&(!retry||playing);}
    // The site may replace its iframe several times before the first usable player.
    static final class Opening {
        private long since=-1;
        int delay;
        boolean active(){return since>=0;}
        void end(){since=-1;delay=0;}
        long update(long now){
            if(!active())since=now;
            long elapsed=now-since;
            if(delay==2||elapsed>=20000){delay=2;return 0;}
            if(elapsed>=8000){delay=1;return 20000-elapsed;}
            return 8000-elapsed;
        }
    }
    static String seekLabel(long millis,boolean command){
        if(millis==0)return STEP;
        long seconds=Math.round(Math.abs(millis)/1000d);
        return (command?"Запрос ":"")+(millis<0?"−":"+")+(seconds==0?"<1":seconds)+" с";
    }

    /** A player_ready notification or the site's resume prompt is not a view. */
    static final class History {
        private PlayerState last, saved;
        private boolean timed;
        void observe(PlayerState state,boolean basic) {
            JSONObject plan=PlaybackCore.call("transport.observe","started",state.started,"basic",basic,
                "timed",timed,"ended",state.ended,"position",state.position,"waiting",state.waiting,
                "seeking",state.seeking,"recovering",state.recovering,"playing",state.playing);
            if(!plan.optBoolean("accepted"))return;
            timed=plan.optBoolean("timed");
            last=state;
        }
        PlayerState checkpoint(boolean leaving){
            if(last==null||last==saved)return null;
            if(saved!=null&&!PlaybackCore.call("transport.checkpoint","leaving",leaving,
                "position",last.position,"duration",last.duration,"playing",last.playing,
                "ended",last.ended,"saved",saved.position,"savedDuration",saved.duration,
                "savedEnded",saved.ended).optBoolean("save"))return null;
            return saved=last;
        }
    }
}
