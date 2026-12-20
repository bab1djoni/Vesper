package tv.luch.cinema;

import java.util.Arrays;
import java.util.List;
import org.junit.Test;
import static org.junit.Assert.*;

public class HistoryKeysTest {
    @Test public void streamCheckpointPreservesTheExistingPreferenceKeys()throws Exception{
        var update=PlaybackLibrary.torrentCheckpoint(true,true,false,7000,0,false,"file","studio",2);
        var plan=PlaybackCore.call("library.tv","kind","remote","id","a","item","a:1:2","release","x:y",
            "duration",60000,"stamp",1234567890123L,"update",update);
        var remote=plan.getJSONObject("remote");
        assertEquals(1234567890123L,remote.getLong("stamp:a"));
        assertEquals(7000,remote.getLong("pos:a:1:2:x:y"));
        assertEquals(2,remote.getInt("track:a:1:2:x:y"));
        assertTrue(plan.getJSONObject("local").has("hidden:a"));
    }
    @Test public void resetIncludesAllEpisodesAndFiles(){
        List<String> keys=Arrays.asList("last:film","ep:film","webPos:film","route:film","pos:film:2:5",
            "done:film:2:1:file:abc:0","dur:film:1:3","fileKey:film:2:1","hidden:film");
        assertEquals(keys,HistoryKeys.matching(keys,"film",false));
    }
    @Test public void resetPreservesOtherFilmsLinksAndFavorites(){
        List<String> keys=Arrays.asList("last:film2","pos:film2:1:2","fav:film","matched:film","item:film","link:film:1:3","provider");
        assertTrue(HistoryKeys.matching(keys,"film",false).isEmpty());
    }
    @Test public void resetIncludesOnlyMatchingRemoteClocks(){
        List<String> keys=Arrays.asList("active:show:2","pick:show:2:1","pos:show:2:1:release","pos:show:20:1:release");
        assertEquals(keys.subList(0,3),HistoryKeys.matching(keys,"show:2",true));
    }
    @Test public void preservesAndroidThresholdAndSiteClock(){
        assertFalse(PlaybackLibrary.progress(1199,60000,false,false).optBoolean("save"));
        assertTrue(PlaybackLibrary.progress(1200,60000,false,false).optBoolean("save"));
        assertTrue(PlaybackLibrary.progress(-1,0,false,true).optBoolean("save"));
        assertEquals(0,PlaybackLibrary.progress(100,0,true,false).optLong("resume",-1));
        assertTrue(PlaybackLibrary.toggleFavorite("фильм",false));
        assertFalse(PlaybackLibrary.toggleFavorite("фильм",true));
    }
    @Test public void onlyResumeTheSameFileAndDoNotSaveAFailedSwitch(){
        String original="2|180000|серия 2.mkv";
        String changed="2|190000|серия 3.mkv";
        assertEquals(85000,PlaybackLibrary.torrentPosition(original,original,85000));
        assertEquals(0,PlaybackLibrary.torrentPosition(original,changed,85000));
        assertEquals(85000,PlaybackLibrary.torrentPosition("","",85000));
        var failed=PlaybackLibrary.torrentCheckpoint(false,false,true,0,5000,false,changed,"Другая",2);
        assertFalse(failed.optBoolean("save"));
        assertFalse(failed.has("file"));
    }
    @Test public void closingDuringSeekKeepsFileVoiceAndTargetTogether(){
        String file="5|180000|сезон 2.mkv";
        var update=PlaybackLibrary.torrentCheckpoint(true,false,true,32000,52000,false,file,"Дубляж",2);
        assertTrue(update.optBoolean("save"));
        assertEquals(52000,update.optLong("resume"));
        assertEquals(file,update.optString("file"));
        assertEquals("Дубляж",update.optString("studio"));
        assertEquals(2,update.optInt("track"));
        assertFalse(PlaybackLibrary.torrentCheckpoint(true,false,true,32000,-1,false,file,"",0).optBoolean("save"));
    }
    @Test public void pausedDirectSwitchOnlyCommitsWhenTheNewSourceIsReady(){
        assertFalse(PlaybackLibrary.directProgress(false,false,35000,120000,false).optBoolean("save"));
        assertFalse(PlaybackLibrary.directProgress(true,true,35000,120000,false).optBoolean("save"));
        var ready=PlaybackLibrary.directProgress(true,false,35000,120000,false);
        assertTrue(ready.optBoolean("save"));
        assertEquals(35000,ready.optLong("resume"));
    }
    @Test public void invalidHttpsDoesNotPassInput(){
        assertFalse(Source.accepts("https://?nohost"));
        assertFalse(Source.accepts("https://two words"));
        assertTrue(Source.accepts("https://example.org/film.mp4"));
    }
}
