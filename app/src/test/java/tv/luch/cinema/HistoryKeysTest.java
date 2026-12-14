package tv.luch.cinema;

import org.junit.Test;
import static org.junit.Assert.*;

public class HistoryKeysTest {
    @Test public void resetIncludesAllEpisodesAndFiles(){
        for(String key:new String[]{"last:film","ep:film","webPos:film","route:film","pos:film:2:5",
            "done:film:2:1:file:abc:0","dur:film:1:3","fileKey:film:2:1","hidden:film"})
            assertTrue(key,HistoryKeys.belongsTo(key,"film"));
    }
    @Test public void resetPreservesOtherFilmsLinksAndFavorites(){
        for(String key:new String[]{"last:film2","pos:film2:1:2","fav:film","matched:film","item:film","link:film:1:3","provider"})
            assertFalse(key,HistoryKeys.belongsTo(key,"film"));
    }
    @Test public void invalidHttpsDoesNotPassInput(){
        assertFalse(Source.accepts("https://?nohost"));
        assertFalse(Source.accepts("https://two words"));
        assertTrue(Source.accepts("https://example.org/film.mp4"));
    }
}
