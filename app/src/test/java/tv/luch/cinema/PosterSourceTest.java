package tv.luch.cinema;

import org.junit.Test;
import java.io.IOException;
import java.net.*;
import java.util.*;
import java.util.concurrent.TimeUnit;
import static org.junit.Assert.*;

public class PosterSourceTest {
    private static final String TMDB="https://image.tmdb.org/t/p/w342/poster-1_2.jpg";
    private static final String CACHE="https://wsrv.nl/?url="+TMDB+"&output=jpg";

    @Test public void onlyPublicTMDBArtMayLeaveTheOriginalHost()throws Exception{
        assertEquals(CACHE,PosterSource.backup(TMDB));
        for(String bad:new String[]{"",null,TMDB+"?secret=1",TMDB+"#x",TMDB+"/../poster.jpg",
                TMDB.replace("w342",".."),TMDB.replace(".org/",".org.other/"),TMDB.replace("https:","http:"),
                "https://image.tmdb.org@localhost/t/p/w342/a.jpg","https://img3."+CatalogContract.WEB+"pic.com/images/film_240/1/1.jpg"}){
            assertEquals("",PosterSource.backup(bad));
        }
    }

    @Test public void skipLocalDNSResponses()throws Exception{
        for(String ip:new String[]{"127.0.0.1","::1","0.0.0.0","192.168.1.1","169.254.1.1"}){
            assertFalse(PosterSource.external(new InetAddress[]{InetAddress.getByName(ip)}));
        }
        assertTrue(PosterSource.external(new InetAddress[]{InetAddress.getByName("203.0.113.1")}));
    }

    @Test public void failedDnsIsRetriedLaterAndDoesNotBlockOtherHosts()throws Exception{
        PosterSource source=new PosterSource();
        List<String> calls=new ArrayList<>();
        PosterSource.Fetch<String> fetch=url->{
            calls.add(url);
            if(url.equals(TMDB))throw new UnknownHostException();
            return url;
        };
        assertEquals(CACHE,source.fetch(TMDB,1,fetch));
        assertEquals(CACHE,source.fetch(TMDB,2,fetch));
        String other="https://shikimori.io/system/animes/original/1535.jpg";
        assertEquals(other,source.fetch(other,3,fetch));
        assertEquals(Arrays.asList(TMDB,CACHE,CACHE,other),calls);
        assertEquals(TMDB,source.fetch(TMDB,TimeUnit.MINUTES.toNanos(11),url->url));
    }

    @Test public void savedLibertyPosterUsesCurrentHostOnCacheMiss()throws Exception{
        PosterSource source=new PosterSource();
        List<String> calls=new ArrayList<>();
        String old="https://aniliberty.top/storage/releases/posters/7/a.jpg";
        String current="https://api.anilibria.app/storage/releases/posters/7/a.jpg";
        PosterSource.Fetch<String> fetch=url->{calls.add(url);return url;};
        assertEquals(current,source.fetch(old,1,fetch));
        assertNull(source.fetch(old+"?secret=no",2,fetch));
        assertNull(source.fetch(old.replace(".top/",".top.example/"),3,fetch));
        assertEquals(Collections.singletonList(current),calls);
    }

    @Test public void noRepeatOrThirdPartyRequestAfterSuccess()throws Exception{
        List<String> calls=new ArrayList<>();
        PosterSource source=new PosterSource();
        assertEquals(TMDB,source.fetch(TMDB,1,url->{calls.add(url);return url;}));
        assertEquals(Collections.singletonList(TMDB),calls);
        assertEquals(CACHE,source.fetch(TMDB,2,url->url.equals(TMDB)?null:url));
        calls.clear();
        assertThrows(IOException.class,()->source.fetch(TMDB,3,url->{calls.add(url);throw new IOException();}));
        assertEquals(Arrays.asList(TMDB,CACHE),calls);
    }

    private static Film film(String name,int year,boolean series,String slug)throws Exception{
        String path=(series?"tvseries/":"movies/")+slug;
        return new Film(new org.json.JSONObject().put("id",CatalogContract.WEB+"/"+path).put("name",name)
            .put("year",year).put("type",series?"series":"movie")
            .put("web","https://w140."+CatalogContract.WEB+".plus/"+path)
            .put("poster","https://img3."+CatalogContract.WEB+"pic.com/images/film_240/10355/10355286.jpg"));
    }
    @Test public void festivalYearProvidesArtWithoutChangingMovieOrStream()throws Exception{
        Film f=new Film("{'id':'"+CatalogContract.FEED+"-movie-1339713','name':'Обсессия','year':2026}");
        Film early=film("Обсессия",2025,false,"obsessiya");
        List<Film> page=Collections.singletonList(early);
        assertNull(ReleaseFeed.match(f,page));
        assertEquals(early.poster,ReleaseFeed.adjacentPoster(f,page));
        assertEquals(2026,f.year);
        assertEquals("",f.web);
        assertEquals("",f.poster);
        assertEquals(early.poster,ReleaseFeed.adjacentPoster(f,Arrays.asList(early,early)));
    }
    @Test public void noGuessBetweenRemakesOrEpisodes()throws Exception{
        Film f=new Film("{'id':'"+CatalogContract.FEED+"-movie-1339713','name':'Обсессия','year':2026}");
        Film a=film("Обсессия",2025,false,"a");
        for(Film other:Arrays.asList(film("Обсессия",2027,false,"b"),film("Обсессия",2025,false,"c"),film("Обсессия",2026,false,"d"))){
            assertEquals("",ReleaseFeed.adjacentPoster(f,Arrays.asList(a,other)));
        }
        for(Film other:Arrays.asList(film("Обсессия 2",2025,false,"b"),film("Обсессия",2025,true,"c"),film("Обсессия",2023,false,"d"))){
            assertEquals("",ReleaseFeed.adjacentPoster(f,Collections.singletonList(other)));
        }
    }
}
