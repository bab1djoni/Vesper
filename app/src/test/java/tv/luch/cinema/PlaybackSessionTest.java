package tv.luch.cinema;

import static org.junit.Assert.*;
import org.junit.Test;

public class PlaybackSessionTest {
    @Test public void resumePointWinsOverStaleBookmarkAndLaunchFlag(){
        Watch.Session active=new Watch.Session(null);
        assertEquals(42000L,active.startAt(false,42000));
        assertEquals(0L,active.startAt(true,42000));
        active.position=11000;
        assertEquals(11000L,active.startAt(false,42000));
        assertEquals(11000L,active.startAt(true,42000));
        active.position=0;
        assertEquals(0L,active.startAt(false,42000));
    }

    @Test public void changingEpisodeDoesNotInheritThePreviousPause(){
        Watch.Session first=new Watch.Session(null);
        first.position=98000;first.playWhenReady=false;first.speed=1.5f;
        Watch.Session next=new Watch.Session(null);
        assertTrue(next.playWhenReady);
        assertEquals(1f,next.speed,0f);
        assertNull(next.selection);
        assertEquals(0L,next.startAt(true,6000));
    }
}
