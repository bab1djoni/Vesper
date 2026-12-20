package tv.luch.cinema;

import java.io.IOException;
import java.util.Arrays;
import java.util.List;
import org.junit.Test;
import static org.junit.Assert.*;

public class PublishedVideoTest {
    private static final String PAGE=CinemaWeb.BASE+"/movies/sample-2";
    private static final String MP4="https://video.vibio.tv/example.mp4?quality=hd";
    private static final String HLS="https://cdn.vibio.tv/example.m3u8?quality=sd";

    @Test public void restrictToCanonicalMoviePages()throws Exception{
        assertTrue(PublishedVideo.validPage(PAGE));
        for(String url:Arrays.asList(null,"",PAGE+"?x=1",PAGE+"#preview",PAGE+"/season-1",
            CinemaWeb.BASE+"/tvseries/sample",CinemaWeb.BASE+"/movies/embed/sample",
            "https://w1."+CatalogContract.WEB+".im/movies/sample","http://w140."+CatalogContract.WEB+".plus/movies/sample",
            "https://w140."+CatalogContract.WEB+".plus.example.org/movies/sample",CinemaWeb.BASE+"/movies/..%2fother")){
            assertFalse(PublishedVideo.validPage(url));
            assertTrue(ProviderStub.videos(()->{throw new AssertionError();}).published(url).isEmpty());
        }
    }

    private static String row(String kind,String url){
        return "{'provider':'published','height':0,'voice':'"+kind+"','url':'"+url+"'}";
    }

    @Test public void hlsBeforeMp4()throws Exception{
        VideoProvidersTest.Reply reply=new VideoProvidersTest.Reply("{'streams':["+row("HLS",HLS)+","+row("MP4",MP4)+"]}");
        List<Source> sources=ProviderStub.videos(()->reply).published(PAGE);
        assertEquals(2,sources.size());
        assertEquals(HLS,sources.get(0).uri);
        assertEquals("Кино\u2003HLS",sources.get(0).label);
        assertEquals(MP4,sources.get(1).uri);
        assertFalse(sources.get(0).torrent());
        assertEquals(PAGE,reply.request("published","resolve").getJSONObject("query").getString("filmId"));
    }

    @Test public void discardUntrustedLocations(){
        for(String bad:Arrays.asList("file:///data/example.mp4","https://127.0.0.1/example.mp4",
            "https://abc.local/example.mp4","https://abc.INTERNAL/example.mp4",
            "https://fakevibio.tv/example.mp4","https://vibio.tv.example.org/example.mp4",
            "https://user:pass@cdn.vibio.tv/example.mp4","https://cdn.vibio.tv:8080/a.mp4",
            "https://cdn.vibio.tv/torrent?name=.mp4",MP4+"#preview","http://cdn.vibio.tv/a.mp4",HLS)){
            VideoProviders video=ProviderStub.videos(()->new VideoProvidersTest.Reply("{'streams':["+row("MP4",bad)+"]}"));
            IOException error=assertThrows(IOException.class,()->video.published(PAGE));
            assertFalse(error.getMessage().contains(bad));
        }
    }

    @Test public void denialIsVisibleWithoutUrls(){
        VideoProviders video=ProviderStub.videos(()->new VideoProvidersTest.Reply("{'error':'denied'}"));
        IOException error=assertThrows(IOException.class,()->video.published(PAGE));
        assertEquals("Сервер ответил HTTP 403",error.getMessage());
    }
}
