package tv.luch.cinema;

import org.junit.Test;
import java.io.ByteArrayOutputStream;
import java.util.zip.GZIPOutputStream;
import java.nio.charset.StandardCharsets;
import java.util.*;
import static org.junit.Assert.*;

public class ReleaseFeedTest {
    private final String movie="{\"id\":42,\"media_type\":\"movie\",\"countries\":[\"RU\"],\"release_date\":\"10.09.2014\","+
        "\"genre_ids\":[878,18],\"vote_average\":8.4,\"torrent\":[{\"name\":\"Интерстеллар\",\"magnet\":\"secret\",\"link\":\"ignored\"}]}";
    private byte[] feed(){
        return ("{\"items\":["+movie+","+movie+","+movie.replace("\"movie\"","\"tv\"")+",null,{}]}").getBytes(StandardCharsets.UTF_8);
    }
    @Test public void separatesMoviesAndSeriesAndDiscardsTorrentUrls()throws Exception{
        List<Film> movies=ReleaseFeed.parse(feed(),false);
        assertEquals(1,movies.size());
        Film film=movies.get(0);
        assertEquals(CatalogContract.FEED+"-movie-42",film.id);
        assertEquals(2014,film.year);
        assertEquals("Россия",film.country);
        assertEquals("Фантастика",film.genre());
        assertTrue(film.facts().contains("TMDB"));
        assertFalse(film.json.contains("secret"));
        assertFalse(film.json.contains("ignored"));
        assertEquals(CatalogContract.FEED+"-tv-42",ReleaseFeed.parse(feed(),true).get(0).id);
    }
    @Test public void readsGzipAndRussianYearSearch()throws Exception{
        ByteArrayOutputStream bytes=new ByteArrayOutputStream();
        try(GZIPOutputStream zip=new GZIPOutputStream(bytes)){zip.write(feed());}
        List<Film> rows=ReleaseFeed.parse(bytes.toByteArray(),false);
        assertEquals(1,ReleaseFeed.matches(rows,"ИнТерстеллар (2014)").size());
        assertTrue(ReleaseFeed.matches(rows,"Интерстеллар 2015").isEmpty());
        assertEquals(0,ReleaseFeed.queryYear("1917"));
        assertEquals(2014,ReleaseFeed.queryYear("Интерстеллар 2014"));
        assertTrue(ReleaseFeed.url(false,2014).endsWith("movies_id_2014.json"));
        assertTrue(ReleaseFeed.url(true,2014).endsWith("tv_id.json"));
        assertTrue(ReleaseFeed.url(false,0).endsWith("movies_id.json"));
    }
    @Test public void oldBookmarksKeepTitleButNoRetiredArt()throws Exception{
        Film f=new Film("{'id':'tt1234567','name':'Старое','poster':'https://example.com/p','background':'https://example.com/b'}");
        assertEquals("Старое",f.name);
        assertEquals("",f.poster);
        assertEquals("",f.backdrop());
    }
}
