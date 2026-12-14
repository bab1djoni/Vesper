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
            if(!state.started)return;
            // Once the live clock has taken over, a late legacy event must not
            // erase the real position. A paused preview can already have a time.
            if(basic&&timed)return;
            if(!basic){
                if(!state.ended&&(state.position<1200||state.waiting||state.seeking||state.recovering))return;
                if(!timed&&!state.playing&&!state.ended)return;
                timed=true;
            }
            last=state;
        }
        PlayerState checkpoint(boolean leaving){
            if(last==null||last==saved)return null;
            if(saved!=null&&saved.ended==last.ended){
                if(last.position==saved.position&&last.duration==saved.duration)return null;
                if(!leaving&&saved.position>0&&last.playing&&Math.abs(last.position-saved.position)<10000)return null;
            }
            return saved=last;
        }
    }
}
