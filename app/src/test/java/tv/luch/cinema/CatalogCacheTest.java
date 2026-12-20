package tv.luch.cinema;

import org.junit.Test;
import static org.junit.Assert.*;

public class CatalogCacheTest {
    @Test public void freshnessAndFallbackAreBoundToTheSameWrite(){
        long[] time={20};
        CatalogCache<String> cache=new CatalogCache<>(2,10,100,()->time[0]);
        cache.put("a","A");
        time[0]=29;
        assertEquals("A",cache.get("a"));
        time[0]=30;
        assertNull(cache.get("a"));
        assertTrue(cache.values().isEmpty());
        assertEquals("A",cache.offline("a"));
        time[0]=120;
        assertNull(cache.offline("a"));
        time[0]=1;
        assertNull(cache.get("a"));
    }

    @Test public void negativeArtworkIsBoundedAndExpires(){
        long[] time={1};
        CatalogCache<String> cache=new CatalogCache<>(2,10,100,()->time[0]);
        cache.put("missing",null);
        cache.put("b","B");
        assertTrue(cache.containsKey("missing"));
        cache.put("c","C");
        assertNull(cache.get("b"));
        time[0]=11;
        assertFalse(cache.containsKey("missing"));
        cache.clear();
        assertNull(cache.offline("c"));
    }
}
