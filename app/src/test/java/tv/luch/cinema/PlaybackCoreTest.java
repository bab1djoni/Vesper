package tv.luch.cinema;

import static org.junit.Assert.*;
import org.json.JSONArray;
import org.junit.Test;

public class PlaybackCoreTest {
    @Test public void utf8AndNulSurviveTheJniRoundTrip(){
        String name="Русская дорожка 🎬\u0000 №2";
        String result=PlaybackCore.call("library.reset","id",name,"remote",true,
            "keys",new JSONArray().put("active:"+name)).optJSONArray("remove").optString(0);
        assertEquals("active:"+name,result);
    }

    @Test public void remoteSeekUsesPreviewPositionAndKeepsTheLastHalfSecond(){
        assertFalse(PlaybackCore.call("transport.seek","repeat",2,"delta",1).optBoolean("accepted"));
        var result=PlaybackCore.call("transport.seek","position",13000,"origin",3000,
            "delta",1,"repeat",15,"duration",40000);
        assertEquals(39500,result.optLong("target"));
        assertEquals(36500,result.optLong("accumulated"));
    }

    @Test public void tvBufferRespectsHeapAndDiskBudget(){
        var result=PlaybackCore.call("downloads.cache","tv",true,"free",1024L<<20,
            "lowRam",false,"heapMiB",192);
        assertEquals(128L<<20,result.optLong("capacity"));
        assertEquals(10000,result.optInt("backMs"));
        assertEquals(32<<20,result.optInt("buffer"));
    }
}
