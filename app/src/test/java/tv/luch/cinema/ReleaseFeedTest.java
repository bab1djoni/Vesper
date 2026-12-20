package tv.luch.cinema;

import org.junit.*;
import tv.luch.cinema.EmbeddedStreamsTest.Stub;
import java.io.*;
import java.util.zip.GZIPOutputStream;
import java.nio.charset.StandardCharsets;
import java.util.*;
import static org.junit.Assert.*;

public class ReleaseFeedTest {
    private static List<Film> parse(byte[] bytes, EmbeddedStreams.Launcher launcher)throws Exception{
        return ReleaseFeed.parse(bytes,raw->new EmbeddedStreams.Channel(launcher).exchange(raw,4*1024*1024,10000));
    }
    private final String movie="{\"id\":42,\"media_type\":\"movie\",\"countries\":[\"RU\"],\"release_date\":\"10.09.2014\","+
        "\"genre_ids\":[878,18],\"vote_average\":8.4,\"torrent\":[{\"name\":\"Интерстеллар\",\"magnet\":\"secret\",\"link\":\"ignored\"}]}";
    private byte[] feed(){
        return ("{\"items\":["+movie+","+movie+","+movie.replace("\"movie\"","\"tv\"")+",null,{}]}").getBytes(StandardCharsets.UTF_8);
    }
    private static final String REPLY="""
        [{"id":42,"series":false,"title":"Интерстеллар","year":2014,"rating":8.4,
          "freshTicks":0,"genreIds":[878,18],"countries":["RU"]}]
        """;
    @Test public void convertsEngineMetadataToLocalCards()throws Exception{
        Stub child=new Stub(REPLY);
        List<Film> movies=parse(feed(),()->child);
        child.assertStopped();
        assertArrayEquals(feed(),child.sent.toByteArray());
        assertEquals(1,movies.size());
        Film film=movies.get(0);
        assertEquals(CatalogContract.FEED+"-movie-42",film.id);
        assertEquals(2014,film.year);
        assertEquals("Россия",film.country);
        assertEquals("Фантастика",film.genre());
        assertTrue(film.facts().contains("TMDB"));
        assertFalse(film.json.contains("secret"));
        assertFalse(film.json.contains("ignored"));
        assertEquals(CatalogContract.FEED+"-tv-42",parse(feed(),()->new Stub(REPLY.replace("false","true"))).get(0).id);
    }
    @Test public void readsGzipAndRussianYearSearch()throws Exception{
        ByteArrayOutputStream bytes=new ByteArrayOutputStream();
        try(GZIPOutputStream zip=new GZIPOutputStream(bytes)){zip.write(feed());}
        Stub child=new Stub(REPLY);
        List<Film> rows=parse(bytes.toByteArray(),()->child);
        assertArrayEquals(feed(),child.sent.toByteArray());
        assertEquals(1,ReleaseFeed.matches(rows,new CatalogCore.Query("ИнТерстеллар (2014)",false)).size());
        assertTrue(ReleaseFeed.matches(rows,new CatalogCore.Query("Интерстеллар 2015",false)).isEmpty());
        assertEquals(0,new CatalogCore.Query("1917",false).year);
        assertEquals(2014,new CatalogCore.Query("Интерстеллар 2014",false).year);
        assertTrue(ReleaseFeed.url(false,2014).endsWith("movies_id_2014.json"));
        assertTrue(ReleaseFeed.url(true,2014).endsWith("tv_id.json"));
        assertTrue(ReleaseFeed.url(false,0).endsWith("movies_id.json"));
    }
    @Test public void rejectsFailedAndOversizedReplies()throws Exception{
        Stub failed=new Stub(REPLY){@Override public int waitFor(){return 1;}};
        assertThrows(IOException.class,()->parse(feed(),()->failed));
        failed.assertStopped();
        Stub huge=new Stub(" ".repeat(4*1024*1024)+"[]");
        assertThrows(IOException.class,()->parse(feed(),()->huge));
        huge.assertStopped();
        assertThrows(IOException.class,()->parse(feed(),()->new Stub(REPLY.replace("Интерстеллар","MAGNET:secret"))));
        assertTrue(parse(feed(),()->new Stub("[]")).isEmpty());
    }
    @Test public void inflatedFeedCannotExceedFourMiB()throws Exception{
        ByteArrayOutputStream bytes=new ByteArrayOutputStream();
        try(GZIPOutputStream zip=new GZIPOutputStream(bytes)){
            byte[] chunk=new byte[64*1024];
            for(int i=0;i<65;i++)zip.write(chunk);
        }
        assertThrows(IOException.class,()->parse(bytes.toByteArray(),()->new Stub("[]")));
    }
    private List<Film> parseWithEngine(byte[] raw,Boolean series)throws Exception{
        return ReleaseFeed.parse(raw,data->CatalogCore.feed(series,data,4*1024*1024));
    }
    @Test public void oneProcessForCatalogAndBothFeeds()throws Exception{
        String binary=System.getProperty("vesper.catalog.engine",System.getenv("VESPER_TEST_ENGINE"));
        int[] starts={0};
        try(CatalogCore.Session session=new CatalogCore.Session(()->{
            starts[0]++;
            return new ProcessBuilder(binary,"catalog-v1").start();
        })){
            for(int op:new int[]{'M','T','A'}){
                assertTrue(session.exchange(op,feed(),4<<20).length>2);
                byte[] request="{\"op\":\"tvUnique\",\"items\":[]}".getBytes(StandardCharsets.UTF_8);
                assertEquals("{\"indices\":[]}",new String(session.exchange('B',request,1024),StandardCharsets.UTF_8));
            }
            assertEquals(1,starts[0]);
            try {
                session.exchange('?',new byte[0],1024);
                fail("Invalid operation should close the channel");
            } catch(IOException expected) {}
            assertTrue(session.exchange('M',feed(),4<<20).length>2);
            assertEquals(2,starts[0]);
        }
    }

    @Test public void engineSeparatesMoviesAndSeriesWithoutDiscardingEqualIds()throws Exception{
        List<Film> movies=parseWithEngine(feed(),false),series=parseWithEngine(feed(),true);
        assertEquals(1,movies.size());
        assertFalse(movies.get(0).series);
        assertEquals(1,series.size());
        assertTrue(series.get(0).series);
        List<Film> both=parseWithEngine(feed(),null);
        assertEquals(2,both.size());
        assertNotEquals(both.get(0).id,both.get(1).id);
        for(Film row:both){
            assertEquals("Интерстеллар",row.name);
            assertFalse(row.json.contains("secret"));
            assertFalse(row.json.contains("ignored"));
        }
    }
    @Test public void engineReadsToEofAndReturnsMoreThanOneProtocolLineLimit()throws Exception{
        StringJoiner rows=new StringJoiner(",","{\"items\":[","]}");
        for(int i=1;i<=2400;i++)rows.add(movie.replace("\"id\":42","\"id\":"+i));
        List<Film> cards=parseWithEngine(rows.toString().getBytes(StandardCharsets.UTF_8),false);
        assertEquals(2400,cards.size());
        assertEquals(CatalogContract.FEED+"-movie-2400",cards.get(2399).id);
    }
    @Test public void oldBookmarksKeepTitleButNoRetiredArt()throws Exception{
        Film f=new Film("{'id':'tt1234567','name':'Старое','poster':'https://example.com/p','background':'https://example.com/b'}");
        assertEquals("Старое",f.name);
        assertEquals("",f.poster);
        assertEquals("",f.backdrop());
    }
}
