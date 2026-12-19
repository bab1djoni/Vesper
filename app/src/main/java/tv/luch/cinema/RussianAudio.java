package tv.luch.cinema;

import android.content.Context;
import android.util.Pair;
import androidx.media3.common.*;
import androidx.media3.exoplayer.source.TrackGroupArray;
import androidx.media3.exoplayer.trackselection.DefaultTrackSelector;
import androidx.media3.exoplayer.trackselection.ExoTrackSelection.Definition;
import java.util.ArrayList;
import org.json.JSONArray;

/** Torrent audio is opt-in. Media3's preferred language alone allows a foreign fallback. */
@androidx.annotation.OptIn(markerClass=androidx.media3.common.util.UnstableApi.class)
final class RussianAudio {
    private static boolean supported(int type,int support,Format format){
        return type==C.TRACK_TYPE_AUDIO && support==C.FORMAT_HANDLED &&
                (format.roleFlags&(C.ROLE_FLAG_SUBTITLE|C.ROLE_FLAG_CAPTION))==0;
    }
    static boolean allowed(int type,int support,Format format){
        return supported(type,support,format) && PlaybackCore.call("selection.allowed",
            "language",format.language,"label",format.label).optBoolean("allowed");
    }
    static boolean sameStudio(String choice,String label){
        return PlaybackCore.call("selection.sameStudio","studio",choice,"label",label).optBoolean("match");
    }

    // Only the renderer knows which tracks are supported. Pass those to Rust
    // together, including the previous override, before a decoder can start.
    static final class Selector extends DefaultTrackSelector {
        private final TrackSelectionParameters saved;
        private final String studio;
        private final int track;
        Selector(Context context,TrackSelectionParameters saved){this(context,saved,null,0);}
        Selector(Context context,TrackSelectionParameters saved,String studio,int track){
            super(context);
            this.studio=studio;
            this.track=track;
            this.saved=saved;
        }
        @Override protected Pair<Definition,Integer> selectAudioTrack(MappedTrackInfo info,
                int[][][] supports,int[] mixedMimeSupport,Parameters params){
            ArrayList<Pair<Definition,Integer>> tracks=new ArrayList<>();
            JSONArray rows=new JSONArray();
            for(int r=0;r<info.getRendererCount();r++){
                if(info.getRendererType(r)!=C.TRACK_TYPE_AUDIO)continue;
                TrackGroupArray groups=info.getTrackGroups(r);
                for(int g=0;g<groups.length;g++){
                    TrackGroup group=groups.get(g);
                    TrackSelectionOverride previous=saved==null?null:saved.overrides.get(group);
                    for(int i=0;i<group.length;i++){
                        Format format=group.getFormat(i);
                        if(!supported(group.type,info.getTrackSupport(r,g,i),format))continue;
                        tracks.add(Pair.create(new Definition(group,i),r));
                        rows.put(PlaybackCore.fields("label",format.label,"language",format.language,
                            "previous",previous!=null&&previous.trackIndices.contains(i)));
                    }
                }
            }
            int i=PlaybackCore.call("selection.audio","rows",rows,"studio",studio,
                    "strict",true,"track",track).optInt("index",-1);
            return i<0?null:tracks.get(i);
        }
    }

    static TrackSelectionOverride selected(Tracks tracks){
        TrackSelectionOverride found=null;
        for(Tracks.Group group:tracks.getGroups()){
            if(group.getType()!=C.TRACK_TYPE_AUDIO)continue;
            for(int i=0;i<group.length;i++)if(group.isTrackSelected(i)){
                if(found!=null||!allowed(group.getType(),group.getTrackSupport(i),group.getTrackFormat(i)))return null;
                found=new TrackSelectionOverride(group.getMediaTrackGroup(),i);
            }
        }
        return found;
    }
}
