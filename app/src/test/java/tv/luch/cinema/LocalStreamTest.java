package tv.luch.cinema;

import static org.junit.Assert.*;
import org.junit.Test;

public class LocalStreamTest {
    @Test public void decodesOlderHistoryWithoutOpeningTheTransfer(){
        assertEquals("series:2:5",LocalStream.itemBase("series:2:5:file:uuid:1"));
        assertEquals("series:2:5",LocalStream.itemBase("series:2:5"));
        assertNull(LocalStream.itemBase(null));
    }
}
