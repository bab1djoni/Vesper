package tv.luch.cinema;

import java.io.IOException;
import java.util.Arrays;
import java.util.List;
import org.json.JSONObject;
import org.junit.Test;
import static org.junit.Assert.*;

public class PublishedVideoTest {
    private static final String PAGE=CinemaWeb.BASE+"/movies/sample-2";
    private static final String PLAYER="<div class='entity-player' data-id='123'></div>";
    private static final String PLAY="<button class='entity-play-btn' data-id='123'>Смотреть фильм</button>";
    private static final String MP4="https://video.vibio.tv/example.mp4?quality=hd";
    private static final String HLS="https://cdn.vibio.tv/example.m3u8?quality=sd";

    @Test public void restrictToCanonicalMoviePages()throws Exception{
        assertTrue(PublishedVideo.validPage(PAGE));
        for(String url:Arrays.asList(null,"",PAGE+"?x=1",PAGE+"#preview",PAGE+"/season-1",
            CinemaWeb.BASE+"/tvseries/sample",CinemaWeb.BASE+"/movies/embed/sample",
            "https://w1."+CatalogContract.WEB+".im/movies/sample","http://w140."+CatalogContract.WEB+".plus/movies/sample",
            "https://w140."+CatalogContract.WEB+".plus.example.org/movies/sample",CinemaWeb.BASE+"/movies/..%2fother")){
            assertFalse(PublishedVideo.validPage(url));
            assertTrue(PublishedVideo.resolve(url).isEmpty());
        }
    }

    @Test public void requireMovieAction(){
        assertEquals("123",PublishedVideo.movieId(PLAYER+PLAY));
        assertEquals("123",PublishedVideo.movieId(PLAYER+PLAY+"<button class='js-trailer'>Трейлер</button>"));
        for(String html:Arrays.asList("",PLAYER,PLAY,PLAYER+PLAYER+PLAY,
            PLAYER+PLAY.replace("123","456"),PLAYER+PLAY.replace("Смотреть фильм","Смотреть трейлер"),
            PLAYER+PLAY.replace("entity-play-btn","entity-play-btn js-trailer"),
            PLAYER.replace("</div>","<video class='js-trailer'></video></div>")+PLAY,
            PLAYER+PLAY.replace("<button","<button disabled"),
            PLAYER.replace("123","../456")+PLAY,PLAYER.replace("123","0")+PLAY)){
            assertEquals("",PublishedVideo.movieId(html));
        }
    }

    @Test public void hlsBeforeMp4()throws Exception{
        JSONObject data=new JSONObject().put("url",MP4).put("lqHlsUrl",HLS).put("other",MP4);
        List<Source> sources=PublishedVideo.sources(data.toString());
        assertEquals(2,sources.size());
        assertEquals(HLS,sources.get(0).uri);
        assertEquals(MP4,sources.get(1).uri);
        assertFalse(sources.get(0).torrent());
        assertTrue(PublishedVideo.sources(new JSONObject().put("other",MP4).toString()).isEmpty());
        assertEquals(1,PublishedVideo.sources(new JSONObject().put("url",MP4).toString()).size());
    }

    @Test public void discardUntrustedLocations()throws Exception{
        for(String bad:Arrays.asList("file:///data/example.mp4","https://127.0.0.1/example.mp4",
            "https://abc.local/example.mp4","https://abc.INTERNAL/example.mp4",
            "https://fakevibio.tv/example.mp4","https://vibio.tv.example.org/example.mp4",
            "https://user:pass@cdn.vibio.tv/example.mp4","https://cdn.vibio.tv:8080/a.mp4",
            "https://cdn.vibio.tv/torrent?name=.mp4",MP4+"#preview","http://cdn.vibio.tv/a.mp4",HLS)){
            assertTrue(PublishedVideo.sources(new JSONObject().put("url",bad).toString()).isEmpty());
        }
        assertTrue(PublishedVideo.sources(new JSONObject().put("lqHlsUrl",MP4).toString()).isEmpty());
    }

    @Test public void doNotPlayOnFailure()throws Exception{
        for(String json:Arrays.asList("{}","{\"success\":false}","{\"status\":403}","{\"code\":401}",
            "{\"error\":\"denied\"}","{\"isTrailer\":true}")){
            JSONObject data=new JSONObject(json);
            if(data.length()!=0)data.put("url",MP4);
            assertTrue(PublishedVideo.sources(data.toString()).isEmpty());
        }
        IOException error=assertThrows(IOException.class,()->PublishedVideo.sources("<html>"+MP4));
        assertFalse(error.getMessage().contains(MP4));
    }
}
