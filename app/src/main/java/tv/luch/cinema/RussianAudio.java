package tv.luch.cinema;

import android.content.Context;
import android.util.Pair;
import androidx.media3.common.*;
import androidx.media3.exoplayer.source.TrackGroupArray;
import androidx.media3.exoplayer.trackselection.DefaultTrackSelector;
import androidx.media3.exoplayer.trackselection.ExoTrackSelection.Definition;
import java.util.Locale;
import java.util.regex.Pattern;

/** Torrent audio is opt-in. Media3's preferred language alone allows a foreign fallback. */
@androidx.annotation.OptIn(markerClass=androidx.media3.common.util.UnstableApi.class)
final class RussianAudio {
    private static final Pattern TAG=Pattern.compile("rus|ru(?:-[a-z0-9]{1,8})*");

    private static final Pattern OTHER=Pattern.compile(
        "(?:^| )(?:ukr?|ua|ukrainian|украинск\\p{L}*|українськ\\p{L}*|eng?|english|английск\\p{L}*|jpn|ja|japanese|японск\\p{L}*|"+
        "bel|belarusian|белорусск\\p{L}*|deu|german|немецк\\p{L}*|fra|french|французск\\p{L}*|spa|spanish|испанск\\p{L}*|"+
        "commentary|комментар\\p{L}*|subtitles?|субтитр\\p{L}*)(?: |$)");

    static boolean allowed(int type,int support,Format format){
        if(type!=C.TRACK_TYPE_AUDIO||support!=C.FORMAT_HANDLED||
                (format.roleFlags&(C.ROLE_FLAG_SUBTITLE|C.ROLE_FLAG_CAPTION))!=0)return false;
        if(format.label!=null&&OTHER.matcher(ReleaseFeed.normalized(format.label)).find())return false;
        String language=format.language==null?"":format.language.trim().toLowerCase(Locale.ROOT);
        if(!language.isEmpty()&&!language.equals("und"))return TAG.matcher(language).matches();
        if(format.label==null)return false;
        return switch(format.label.trim().toLowerCase(Locale.ROOT)){
            case "русский","русский язык","русская","русская озвучка","russian","ru","rus" -> true;
            default -> false;
        };
    }

    // Choose a single supported track on the playback thread, before a decoder can start.
    // The old override is only a preference until the new renderer confirms support.
    static boolean sameStudio(String choice,String label){
        if(choice==null||choice.isEmpty()||label==null||label.isEmpty())return false;
        if(choice.equalsIgnoreCase(label))return true;
        String key=AnimeVoices.key(choice);
        return !key.isEmpty()&&key.equals(AnimeVoices.key(label));
    }
    static final class Selector extends DefaultTrackSelector {
        private final TrackSelectionParameters saved;
        private final String studio;
        Selector(Context context,TrackSelectionParameters saved){this(context,saved,null);}
        Selector(Context context,TrackSelectionParameters saved,String studio){
            super(context);
            this.studio=studio;
            this.saved=saved;
        }
        @Override protected Pair<Definition,Integer> selectAudioTrack(MappedTrackInfo info,
                int[][][] supports,int[] mixedMimeSupport,Parameters params){
            Pair<Definition,Integer> first=null,match=null;
            int russianTracks=0;
            boolean unnamed=false;
            for(int r=0;r<info.getRendererCount();r++){
                if(info.getRendererType(r)!=C.TRACK_TYPE_AUDIO)continue;
                TrackGroupArray groups=info.getTrackGroups(r);
                for(int g=0;g<groups.length;g++){
                    TrackGroup group=groups.get(g);
                    TrackSelectionOverride previous=saved==null?null:saved.overrides.get(group);
                    for(int i=0;i<group.length;i++){
                        if(!allowed(group.type,info.getTrackSupport(r,g,i),group.getFormat(i)))continue;
                        if(previous!=null&&previous.trackIndices.contains(i))
                            return Pair.create(new Definition(group,i),r);
                        if(sameStudio(studio,group.getFormat(i).label))match=Pair.create(new Definition(group,i),r);
                        russianTracks++;
                        String label=group.getFormat(i).label;
                        unnamed=label==null||AnimeVoices.key(label).isEmpty();
                        if(first==null)first=Pair.create(new Definition(group,i),r);
                    }
                }
            }
            // Release-level credits can describe the only, unnamed Russian track.
            if(studio==null||studio.isEmpty()||russianTracks==1&&unnamed)return first;
            return match;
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
