package tv.luch.cinema;

import org.json.JSONObject;
import org.junit.Test;
import java.util.*;
import static org.junit.Assert.*;
import static tv.luch.cinema.ReleaseIndex.*;

public class ReleaseIndexTest {
    private static Film film(String name,int year,boolean series)throws Exception{
        return new Film(new JSONObject().put("id","test").put("name",name)
            .put("year",year).put("type",series?"series":"movie"));
    }

    @Test public void originalBeforeRemakeAndSequel()throws Exception{
        Hit remake=parse("movie","654974","Один дома","2021","4,8 · 2021 · Комедия, Семейный");
        Hit original=parse("movie","771","Один дома","1990","7,5 · 1990 · Комедия, Семейный");
        Hit sequel=parse("movie","772","Один дома 2","1992",null);
        List<Hit> results=rank(Arrays.asList(remake,sequel,original),film("ОДИН ДОМА",1990,false));
        assertEquals(Arrays.asList(original,remake,sequel),results);
        assertEquals("https://www.themoviedb.org/movie/771",original.url);
        assertEquals("Один дома\u20031990\u2003Комедия",original.caption());
    }
    @Test public void typesDoNotCross()throws Exception{
        Hit movie=parse("movie","42","Название","2014",null);
        Hit show=parse("tv","42","Название","2014",null);
        List<Hit> rows=Arrays.asList(movie,show);
        assertEquals(Collections.singletonList(movie),rank(rows,film("Название",2014,false)));
        assertEquals(Collections.singletonList(show),rank(rows,film("Название",2014,true)));
        assertEquals("https://www.themoviedb.org/tv/42",show.url);
    }
    @Test public void missingYearAndDuplicate()throws Exception{
        Hit partial=parse("movie","12","Елки!",null,null);
        Hit duplicate=parse("movie","12","Ёлки!","0","7,0 · 2010 · Комедия");
        Hit old=parse("movie","34","Елки","1999",null);
        List<Hit> results=rank(Arrays.asList(partial,old,duplicate),film("Елки",2010,false));
        assertEquals(Arrays.asList(duplicate,old),results);
        assertEquals(2010,results.get(0).year);
    }
    @Test public void rejectUntrustedLinksAndUnknownTypes(){
        for(String id:Arrays.asList(null,"","0","-4","1/../../2","123?x","123#1","https://example.com/"))
            assertNull(parse("movie",id,"Test","1990",null));
        assertNull(parse("movie","4","  ",null,null));
        assertNull(parse(null,"4","Test",null,null));
        assertNull(parse("video/mp4","4","Test",null,null));
    }
    @Test public void searchCardsMatchFeedIdsAndUseTrustedArtwork()throws Exception{
        String picture="https://image.tmdb.org/t/p/w342/cover_2.jpg";
        Film tv=toFilm(parse("tv","42","Название","2014","7,5 · Комедия"),picture,"7,5 · Комедия");
        Film movie=toFilm(parse("movie","42","Название","2014",""),"https://other.example/x.jpg",null);
        assertEquals(CatalogContract.FEED+"-tv-42",tv.id);
        assertTrue(tv.series);
        assertEquals(2014,tv.year);
        assertEquals(picture,tv.poster);
        assertEquals(CatalogContract.FEED+"-movie-42",movie.id);
        assertTrue(movie.poster.isEmpty());
        assertEquals("",poster(picture+"?token=secret"));
        assertEquals("",poster("http://image.tmdb.org/t/p/w342/cover.jpg"));
        assertNull(parse("tv","42","MAGNET:?anything","2014",""));
    }
    @Test public void preferExactCoverEvenIfProviderReturnsUnreachableCdn()throws Exception{
        String picture="https://image.tmdb.org/t/p/w342/cover.jpg";
        Film hit=toFilm(parse("movie","12","Название","2014",""),picture,null);
        String local="https://img1."+CatalogContract.WEB+"pic.com/images/film_240/12/123.jpg";
        Film detail=new Film(new JSONObject(hit.json).put("poster",local));
        assertEquals("",ReleaseFeed.preferredCover(hit,hit,false,picture));
        assertEquals(local,ReleaseFeed.preferredCover(hit,detail,true,picture));
        assertEquals(picture,ReleaseFeed.preferredCover(hit,hit,true,picture));
    }
}
