package tv.luch.cinema;

import org.junit.Test;
import static org.junit.Assert.*;

public class PlayerStateTest {
    @Test public void replacingFramesCannotPostponeTheOpeningActions(){
        PlayerState.Opening opening=new PlayerState.Opening();
        assertEquals(8000,opening.update(1000));
        assertEquals(1000,opening.update(8000));
        assertEquals(12000,opening.update(9000));
        assertEquals(1,opening.delay);
        assertEquals(1,opening.update(20999));
        assertEquals(0,opening.update(21000));
        assertEquals(2,opening.delay);
        assertEquals(0,opening.update(34000));
        opening.end();
        assertEquals(0,opening.delay);
        assertEquals(8000,opening.update(35000));
    }

    @Test public void delayedStartsDoNotTreatTheResumePromptAsAStall(){
        assertTrue(PlayerState.parse(PAUSED).opening());
        assertTrue(PlayerState.basic(false,false,false,false).opening());
        for(String field:new String[]{"\"metadata\":true","\"resume\":2300","\"duration\":5000","\"started\":true","\"ended\":true"}){
            assertFalse(PlayerState.parse(PAUSED.replace("}",","+field+"}")).opening());
        }
        assertTrue(PlayerState.parse("""
            {"version":1,"playing":false,"resume":326000,"starting":true}
            """).opening());
        assertTrue(PlayerState.parse("""
            {"version":1,"playing":true,"duration":600000,"waiting":true}
            """).opening());
    }
    @Test public void retryBeforeTheFirstFrameDoesNotPauseAStuckVideo(){
        PlayerState stuck=PlayerState.parse("""
            {"version":1,"playing":true,"waiting":true,"retry":true}
            """);
        assertFalse(stuck.reloadOnRetry(1));
        assertTrue(stuck.reloadOnRetry(2));
        assertFalse(PlayerState.parse("""
            {"version":1,"playing":false,"retry":true}
            """).reloadOnRetry(2));
        assertFalse(PlayerState.parse("""
            {"version":1,"playing":true,"started":true,"waiting":true}
            """).reloadOnRetry(2));
    }
    @Test public void pauseDuringSeekDoesNotOverwriteLastConfirmedFrame(){
        PlayerState.History h=new PlayerState.History();
        h.observe(PlayerState.parse("""
            {"version":1,"started":true,"position":400000,"playing":true}
            """),false);
        assertEquals(400000,h.checkpoint(false).position);
        for(String flag:new String[]{"waiting","seeking","recovering"}){
            h.observe(PlayerState.parse("""
                {"version":1,"started":true,"position":410000,"playing":false,"%s":true}
                """.formatted(flag)),false);
            assertNull(h.checkpoint(true));
        }
        h.observe(PlayerState.parse("""
            {"version":1,"started":true,"position":410000,"playing":false,"seeking":false}
            """),false);
        assertEquals(410000,h.checkpoint(false).position);
    }
    @Test public void lookupIsOnlyShownDuringAStalledSeek(){
        assertTrue(PlayerState.parse("""
            {"version":1,"playing":true,"started":true,"waiting":true,"stalled":true,"looking":true}
            """).looking);
        assertFalse(PlayerState.parse("""
            {"version":1,"playing":false,"started":true,"looking":true}
            """).looking);
    }
    @Test public void restoreOnlyForAnActiveStalledSeek(){
        String waiting="""
            {"version":1,"started":true,"playing":true,"waiting":true,"stalled":true}
            """;
        assertTrue(PlayerState.parse(waiting).stalled);
        for(String flag:new String[]{"started","playing","waiting","stalled"})
            assertFalse(PlayerState.parse(waiting.replace(flag+"\":true",flag+"\":false")).stalled);
        assertFalse(PlayerState.parse(waiting.replace("}",",\"recovering\":true}")).stalled);
    }
    @Test public void burstLabelsUseTheRemoteOriginAndRespectBoundaries(){
        PlayerState s=PlayerState.parse("""
            {"version":1,"playing":true,"position":402500,"origin":400000,"preview":450000,"duration":800000}
            """);
        assertEquals("+50 с",PlayerState.seekLabel(s.seekDelta,false));
        assertEquals("Запрос +50 с",PlayerState.seekLabel(s.seekDelta,true));
        assertEquals(PlayerState.STEP,PlayerState.seekLabel(0,true));
        s=PlayerState.parse("""
            {"version":1,"playing":false,"position":4100,"origin":4000,"preview":0,"duration":800000}
            """);
        assertEquals("−4 с",PlayerState.seekLabel(s.seekDelta,false));
    }
    private static final String PAUSED = "{\"version\":1,\"playing\":false}";

    @Test public void previewChangesTheRailButNotTheSavedClock() {
        PlayerState s=PlayerState.parse("""
            {"version":1,"playing":true,"started":true,"position":400000,"preview":450000,"duration":800000}
            """);
        PlayerState.History history=new PlayerState.History();
        history.observe(s,false);
        assertEquals(450000,s.displayPosition);
        assertEquals(400000,history.checkpoint(true).position);
    }

    @Test public void rejectsMalformedOrUnsupportedMessages() {
        String[] invalid = {
            null, "", "[1]", "{", "{}", "{\"playing\":true}",
            "{\"version\":2,\"playing\":true}", "{\"version\":1}",
            "{\"version\":\"1\",\"playing\":true}", "{\"version\":1.5,\"playing\":true}",
            "{\"version\":1,\"playing\":null}", "{\"version\":1,\"playing\":1}",
            "{\"version\":1,\"playing\":\"false\"}"
        };
        for (String message : invalid) assertNull(message, PlayerState.parse(message));
    }

    @Test public void acceptsAtMost512Characters() {
        String limit = PAUSED + " ".repeat(512 - PAUSED.length());
        assertNotNull(PlayerState.parse(limit));
        assertNull(PlayerState.parse(limit + " "));
    }

    @Test public void optionalFieldsDefaultToInactiveOrZero() {
        PlayerState s = PlayerState.parse(PAUSED);
        assertNotNull(s);
        assertFalse(s.playing || s.started || s.waiting || s.ended);
        assertFalse(s.menu || s.quality || s.cover);
        assertEquals(0, s.position);
        assertEquals(0, s.duration);
        assertEquals(0, s.buffered);
        assertEquals(0, s.resume);
        assertEquals(0, s.height);
    }

    @Test public void preservesPlaybackTimesAndDisplayOptions() {
        PlayerState s = PlayerState.parse("""
            {"version":1,"playing":true,"started":true,"duration":10355000,
             "position":26120,"buffered":49000,"resume":15000,"width":1920,"height":1080,
             "menu":true,"quality":true,"cover":true}
            """);
        assertNotNull(s);
        assertTrue(s.playing && s.started);
        assertFalse(s.waiting || s.ended);
        assertTrue(s.menu && s.quality && s.cover);
        assertEquals(26120, s.position);
        assertEquals(10355000, s.duration);
        assertEquals(49000, s.buffered);
        assertEquals(15000, s.resume);
        assertEquals(1920, s.width);
        assertEquals(1080, s.height);
    }

    @Test public void capsProgressAtTheKnownDuration() {
        PlayerState s = PlayerState.parse("""
            {"version":1,"playing":false,"ended":true,
             "duration":30000,"position":30100,"buffered":55000,"resume":40000}
            """);
        assertNotNull(s);
        assertTrue(s.ended);
        assertEquals(30000, s.position);
        assertEquals(30000, s.buffered);
        assertEquals(30000, s.resume);
    }

    @Test public void unknownDurationKeepsProgressAndRejectsNegativeValues() {
        PlayerState s = PlayerState.parse("""
            {"version":1,"playing":false,"waiting":true,"duration":-1,
             "position":1800,"buffered":2500,"resume":-100,"height":-1}
            """);
        assertNotNull(s);
        assertTrue(s.waiting);
        assertEquals(0, s.duration);
        assertEquals(1800, s.position);
        assertEquals(2500, s.buffered);
        assertEquals(0, s.resume);
        assertEquals(0, s.height);
    }

    @Test public void boundsTimesToOneWeekAndHeightTo8192() {
        PlayerState s = PlayerState.parse("""
            {"version":1,"playing":false,"duration":9999999999,
             "position":-3,"buffered":-4,"resume":9999999999,"height":10000}
            """);
        assertNotNull(s);
        assertEquals(604800000L, s.duration);
        assertEquals(604800000L, s.resume);
        assertEquals(0, s.position);
        assertEquals(0, s.buffered);
        assertEquals(8192, s.height);
    }

    @Test public void loadingAndResumeScreensNeverCreateHistory() {
        PlayerState.History h=new PlayerState.History();
        h.observe(PlayerState.basic(false,false,false,false),true);
        h.observe(PlayerState.parse("""
            {"version":1,"playing":false,"position":72000,"resume":72000}
            """),false);
        h.observe(PlayerState.parse("""
            {"version":1,"playing":true,"started":true,"waiting":true,"position":72000}
            """),false);
        h.observe(PlayerState.parse("""
            {"version":1,"playing":true,"started":true,"position":900}
            """),false);
        assertNull(h.checkpoint(true));
    }

    @Test public void legacyStartAndEndDoNotInventAPosition() {
        PlayerState.History h=new PlayerState.History();
        h.observe(PlayerState.basic(true,true,false,false),true);
        PlayerState first=h.checkpoint(false);
        assertNotNull(first);
        assertFalse(first.ended);
        assertEquals(0,first.position);
        assertEquals(0,first.duration);
        h.observe(PlayerState.basic(false,true,true,false),true);
        assertNull(h.checkpoint(false));
        h.observe(PlayerState.basic(false,true,false,true),true);
        assertTrue(h.checkpoint(false).ended);
        assertNull(h.checkpoint(true));
    }

    @Test public void liveClockSupersedesLegacyEventsAndFlushesWhenLeaving() {
        PlayerState.History h=new PlayerState.History();
        h.observe(PlayerState.basic(true,true,false,false),true);
        assertNotNull(h.checkpoint(false));
        h.observe(PlayerState.parse("""
            {"version":1,"playing":true,"started":true,"position":1400,"duration":60000}
            """),false);
        assertEquals(1400,h.checkpoint(false).position);
        h.observe(PlayerState.parse("""
            {"version":1,"playing":true,"started":true,"position":5200,"duration":60000}
            """),false);
        h.observe(PlayerState.basic(true,true,false,false),true);
        assertNull(h.checkpoint(false));
        assertEquals(5200,h.checkpoint(true).position);
        assertNull(h.checkpoint(true));
    }

    @Test public void pauseAndFinishSaveEvenWhenCheckpointsAreClose() {
        PlayerState.History h=new PlayerState.History();
        h.observe(PlayerState.parse("""
            {"version":1,"playing":true,"started":true,"position":14000,"duration":16000}
            """),false);
        assertNotNull(h.checkpoint(false));
        h.observe(PlayerState.parse("""
            {"version":1,"playing":false,"started":true,"position":15000,"duration":16000}
            """),false);
        assertEquals(15000,h.checkpoint(false).position);
        h.observe(PlayerState.parse("""
            {"version":1,"playing":false,"started":true,"ended":true,"position":16000,"duration":16000}
            """),false);
        assertTrue(h.checkpoint(false).ended);
    }
}
