package tv.luch.cinema;

import android.os.Bundle;
import android.os.Parcel;
import androidx.media3.common.*;

/** Offline round-trip through the same Android state boundary as a paused Watch. */
@androidx.annotation.OptIn(markerClass=androidx.media3.common.util.UnstableApi.class)
final class MediaSessionCheck {
    String run(){
        TrackGroup audio=new TrackGroup("audio",
            new Format.Builder().setId("1").setLanguage("ru").setSampleMimeType(MimeTypes.AUDIO_AAC).build(),
            new Format.Builder().setId("2").setLanguage("ru").setSampleMimeType(MimeTypes.AUDIO_AAC).build());
        Watch.Session old=new Watch.Session(null);
        old.position=17000;old.playWhenReady=false;old.speed=1.5f;
        old.selection=new TrackSelectionParameters.Builder()
                .setTrackTypeDisabled(C.TRACK_TYPE_TEXT,true)
                .setOverrideForType(new TrackSelectionOverride(audio,1)).build();
        Bundle state=new Bundle();
        old.save(state);
        Parcel parcel=Parcel.obtain();
        try{
            parcel.writeBundle(state);
            parcel.setDataPosition(0);
            Watch.Session current=new Watch.Session(parcel.readBundle(Watch.class.getClassLoader()));
            if(current.playWhenReady||current.speed!=1.5f||current.startAt(true,3000)!=17000)
                throw new AssertionError("Pause, speed or position changed");
            if(current.selection==null||!current.selection.disabledTrackTypes.contains(C.TRACK_TYPE_TEXT))
                throw new AssertionError("Subtitles were enabled again");
            TrackSelectionOverride track=current.selection.overrides.get(audio);
            if(track==null||!track.trackIndices.contains(1))
                throw new AssertionError("The chosen audio track was lost");
            return "PASS: offline saved state, pause, speed, position, audio and subtitles.";
        }finally{parcel.recycle();}
    }
}
