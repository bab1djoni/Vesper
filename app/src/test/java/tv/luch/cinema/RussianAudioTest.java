package tv.luch.cinema;

import androidx.media3.common.*;
import java.util.Arrays;
import org.junit.Test;
import static org.junit.Assert.*;

@androidx.annotation.OptIn(markerClass=androidx.media3.common.util.UnstableApi.class)
public class RussianAudioTest {
    private static Format sound(String tag,String label){
        return new Format.Builder().setSampleMimeType(MimeTypes.AUDIO_AAC).setLanguage(tag).setLabel(label).build();
    }
    private static boolean accepted(String tag,String label){
        return RussianAudio.allowed(C.TRACK_TYPE_AUDIO,C.FORMAT_HANDLED,sound(tag,label));
    }
    private static Tracks.Group group(String id,Format format,boolean selected,int support){
        return new Tracks.Group(new TrackGroup(id,format),false,new int[]{support},new boolean[]{selected});
    }

    @Test public void acceptsRussianTagsAndOnlyExactNamesForUntaggedSound(){
        assertTrue(accepted("ru",null));
        assertTrue(accepted("rus","Дубляж"));
        assertTrue(accepted("ru-RU","Студия"));
        assertTrue(accepted(null," Русский "));
        assertTrue(accepted("und","RUSSIAN"));
        assertFalse(accepted(null,null));
        assertFalse(accepted("und","Дубляж"));
        assertFalse(accepted(null,"Русские субтитры"));
        assertFalse(accepted(null,"Russian / English"));
        assertFalse(accepted("eng","Русский"));
        assertFalse(accepted("uk","Russian"));
        assertFalse(accepted("rum",null));
        assertFalse(accepted("russian",null));
    }
    @Test public void contradictoryLabelsDoNotOverrideLanguageFilter(){
        assertFalse(accepted("ru","Ukrainian QTV"));
        assertFalse(accepted("rus","Japanese"));
        assertFalse(accepted("ru","Английская дорожка"));
        assertFalse(accepted("ru","Комментарий режиссёра"));
        assertFalse(accepted("ukr","Mega-Anime"));
        assertTrue(accepted("ru","2x2 / Mega-Anime"));
    }
    @Test public void senuActorLabelStillNeedsRussianLanguageAndAliasesMatch(){
        assertTrue(accepted("ru","Absurd & Amutyan"));
        assertFalse(accepted(null,"Absurd & Amutyan"));
        assertFalse(accepted("und","Absurd & Amutyan"));
        assertFalse(accepted("eng","Absurd & Amutyan"));
        assertTrue(RussianAudio.sameStudio("TSM","Студия МИР"));
        assertTrue(RussianAudio.sameStudio("TSM","Творческая студия МИР"));
        assertTrue(RussianAudio.sameStudio("SENU","Onibaku Group"));
        assertFalse(RussianAudio.sameStudio("Студия МИР","Мир"));
        assertFalse(RussianAudio.sameStudio("SENU","Absurd & Amutyan"));
    }
    @Test public void unsupportedAndSubtitleTracksCannotUnlockPlayback(){
        Format russian=sound("ru",null);
        assertFalse(RussianAudio.allowed(C.TRACK_TYPE_AUDIO,C.FORMAT_EXCEEDS_CAPABILITIES,russian));
        assertFalse(RussianAudio.allowed(C.TRACK_TYPE_TEXT,C.FORMAT_HANDLED,russian));
        assertFalse(RussianAudio.allowed(C.TRACK_TYPE_AUDIO,C.FORMAT_HANDLED,
                russian.buildUpon().setRoleFlags(C.ROLE_FLAG_SUBTITLE).build()));
        Format sub=new Format.Builder().setSampleMimeType(MimeTypes.TEXT_VTT).setLanguage("ru").build();
        Tracks tracks=new Tracks(Arrays.asList(group("sub",sub,true,C.FORMAT_HANDLED),
                group("ru",russian,true,C.FORMAT_UNSUPPORTED_SUBTYPE)));
        assertNull(RussianAudio.selected(tracks));
    }
    @Test public void checksActualSelectionOnEveryChangeAndPinsJustOneTrack(){
        Tracks.Group english=group("en",sound("en",null),true,C.FORMAT_HANDLED);
        Tracks.Group first=group("ru1",sound("ru","Первый"),false,C.FORMAT_HANDLED);
        Tracks.Group second=group("ru2",sound("ru","Второй"),true,C.FORMAT_HANDLED);
        assertNull(RussianAudio.selected(new Tracks(Arrays.asList(english,first))));
        assertNull(RussianAudio.selected(new Tracks(Arrays.asList(english,second))));
        assertNull(RussianAudio.selected(new Tracks(Arrays.asList(first))));
        assertEquals(new TrackSelectionOverride(second.getMediaTrackGroup(),0),
                RussianAudio.selected(new Tracks(Arrays.asList(first,second))));
    }
}
