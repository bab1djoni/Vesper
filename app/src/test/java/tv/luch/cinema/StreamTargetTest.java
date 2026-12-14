package tv.luch.cinema;

import static org.junit.Assert.*;
import org.junit.Test;

public class StreamTargetTest {
    @Test public void searchForOneEpisodeOnly() throws Exception {
        Film f=new Film("{'id':'show','type':'series','name':'Река','original':'The River','year':2024,'web':'https://w1."+CatalogContract.WEB+".im/tvseries/river/season-1'}");
        for(String invalid:new String[]{null,"show","show:0:1","show:2","show:1:0","show:1:2:file:1","show2:1:2"})
            assertNull(StreamTarget.of(f,invalid));
        StreamTarget item=StreamTarget.of(f,"show:2:7");
        assertEquals("https://w1."+CatalogContract.WEB+".im/tvseries/river/season-2",item.cinemaUrl());
        RemoteStreams.Query q=item.query();
        assertEquals(2,q.season);assertEquals(7,q.episode);
        assertEquals("The River",q.original);assertEquals("Река",q.title);assertEquals(2024,q.year);
    }
    @Test public void movieKeysAndOldCatalog() throws Exception {
        Film f=new Film("{'id':'movie','name':'Река','media':[{'url':'https://example.org/a.mp4','torrent':'https://example.org/a.torrent'},{'url':'magnet:?xt=urn:btih:1'}]}");
        assertEquals(1,f.media.size());assertEquals("https://example.org/a.mp4",f.media.get(0).uri);
        assertNull(StreamTarget.of(f,"movie:1:1"));
        assertEquals(0,StreamTarget.of(f,"movie").query().season);
        assertEquals("20,0 ГиБ",StreamTarget.size(20L<<30));
        assertEquals("",StreamTarget.size(0));
    }
}
