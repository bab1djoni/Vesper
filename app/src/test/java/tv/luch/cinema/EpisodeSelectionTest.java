package tv.luch.cinema;

import android.view.KeyEvent;
import org.junit.Test;
import static org.junit.Assert.*;

public class EpisodeSelectionTest {
    @Test public void activeTorrentTakesPriorityOverAnOlderLocalEpisode(){
        String local="show:1:2:file:abc:0";
        assertEquals("show:1:2",Main.lastEpisode(local,""));
        assertEquals("show:3:7",Main.lastEpisode(local,"show:3:7"));
        assertEquals("show:3:7",Main.lastEpisode("show","show:3:7"));
    }

    @Test public void unavailableGuideKeepsTheSeasonChosenOnTheRemote() throws Exception {
        Film film=new Film("{'id':'show','type':'series','name':'Река'}");
        StreamTarget previous=StreamTarget.of(film,"show:2:7");
        assertArrayEquals(new int[]{4,1},Main.episodeSelection(previous,"4"));
        assertArrayEquals(new int[]{4,1},Main.episodeSelection(null,"4"));
        assertArrayEquals(new int[]{2,7},Main.episodeSelection(previous,"2"));
        assertArrayEquals(new int[]{2,7},Main.episodeSelection(previous,""));
        assertArrayEquals(new int[]{1,1},Main.episodeSelection(null,""));
    }

    @Test public void blockedSeasonChangeKeepsTheEpisode(){
        int[] first={1,7},last={999,12};
        Main.adjustEpisode(first,0,KeyEvent.KEYCODE_DPAD_LEFT);
        Main.adjustEpisode(last,0,KeyEvent.KEYCODE_DPAD_RIGHT);
        assertArrayEquals(new int[]{1,7},first);
        assertArrayEquals(new int[]{999,12},last);
    }

    @Test public void changingSeasonStartsAtEpisodeOne(){
        int[] number={1,7};
        Main.adjustEpisode(number,0,KeyEvent.KEYCODE_DPAD_RIGHT);
        assertArrayEquals(new int[]{2,1},number);
        Main.adjustEpisode(number,1,KeyEvent.KEYCODE_DPAD_RIGHT);
        assertArrayEquals(new int[]{2,2},number);
    }
}
