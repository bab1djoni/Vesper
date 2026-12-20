package tv.luch.cinema;

import java.nio.file.Files;
import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;
import static org.junit.Assert.*;

public class CoverCacheTest {
    @Rule public TemporaryFolder cache=new TemporaryFolder();

    @Test public void jniWritesOriginalPosterBytesOnlyForPublicUrls()throws Exception{
        String root=cache.getRoot().getAbsolutePath();
        String url="https://smotret-anime.org/posters/2872.314.jpg";
        var lookup=PlaybackCore.call("poster.lookup","directory",root,"url",url);
        assertFalse(lookup.getBoolean("fresh"));
        byte[] image={0,-1,10};
        new CoverCache.Entry(lookup,root,url).save(image);
        var hit=PlaybackCore.call("poster.lookup","directory",root,"url",url);
        assertTrue(hit.getBoolean("fresh"));
        var file=cache.getRoot().toPath().resolve("covers-v1/smotret-anime.org_posters_2872.314.jpg");
        assertArrayEquals(image,Files.readAllBytes(file));
        assertFalse(PlaybackCore.call("poster.lookup","directory",root,"url",url+"?token=1").has("path"));
    }
}
