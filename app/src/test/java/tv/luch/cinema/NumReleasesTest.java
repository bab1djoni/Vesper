package tv.luch.cinema;

import org.junit.Test;
import java.io.ByteArrayOutputStream;
import java.util.zip.GZIPOutputStream;
import java.nio.charset.StandardCharsets;
import java.util.*;
import static org.junit.Assert.*;

public class NumReleasesTest {
    private final String movie="{\"id\":42,\"media_type\":\"movie\",\"countries\":[\"RU\"],\"release_date\":\"10.09.2014\","+
        "\"genre_ids\":[878,18],\"vote_average\":8.4,\"torrent\":[{\"name\":\"Интерстеллар\",\"magnet\":\"secret\",\"link\":\"ignored\"}]}";
    private byte[] feed(){
        return ("{\"items\":["+movie+","+movie+","+movie.replace("\"movie\"","\"tv\"")+",null,{}]}").getBytes(StandardCharsets.UTF_8);
    }
    @Test public void separatesMoviesAndSeriesAndDiscardsTorrentUrls()throws Exception{
        List<Film> movies=NumReleases.parse(feed(),false);
        assertEquals(1,movies.size());
        Film film=movies.get(0);
        assertEquals("num-movie-42",film.id);
        assertEquals(2014,film.year);
        assertEquals("Россия",film.country);
        assertEquals("Фантастика",film.genre());
        assertTrue(film.facts().contains("TMDB"));
        assertFalse(film.json.contains("secret"));
        assertFalse(film.json.contains("ignored"));
        assertEquals("num-tv-42",NumReleases.parse(feed(),true).get(0).id);
    }
    @Test public void readsGzipAndRussianYearSearch()throws Exception{
        ByteArrayOutputStream bytes=new ByteArrayOutputStream();
        try(GZIPOutputStream zip=new GZIPOutputStream(bytes)){zip.write(feed());}
        List<Film> rows=NumReleases.parse(bytes.toByteArray(),false);
        assertEquals(1,NumReleases.matches(rows,"ИнТерстеллар (2014)").size());
        assertTrue(NumReleases.matches(rows,"Интерстеллар 2015").isEmpty());
        assertEquals(0,NumReleases.queryYear("1917"));
        assertEquals(2014,NumReleases.queryYear("Интерстеллар 2014"));
        assertTrue(NumReleases.url(false,2014).endsWith("movies_id_2014.json"));
        assertTrue(NumReleases.url(true,2014).endsWith("tv_id.json"));
        assertTrue(NumReleases.url(false,0).endsWith("movies_id.json"));
    }
    @Test public void oldBookmarksKeepTitleButNoRetiredArt()throws Exception{
        Film f=new Film("{'id':'tt1234567','name':'Старое','poster':'https://example.com/p','background':'https://example.com/b'}");
        assertEquals("Старое",f.name);
        assertEquals("",f.poster);
        assertEquals("",f.backdrop());
    }
}
