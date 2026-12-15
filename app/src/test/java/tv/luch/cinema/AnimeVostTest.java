package tv.luch.cinema;

import java.io.IOException;
import java.util.*;
import java.util.concurrent.*;
import org.json.*;
import org.junit.Test;
import static org.junit.Assert.*;

public class AnimeVostTest {
    // Shortened live responses captured 2026-12-15 from api.animevost.org/v1.
    private static final String SERIES_SEARCH="{\"state\":{\"status\":\"ok\",\"rek\":1,\"page\":0,\"count\":0},\"data\":[{"
        +"\"id\":154,\"title\":\"Тетрадь Смерти / Death Note [1-37 из 37]\",\"description\":\"Тетрадь смерти - культовая сага.\","
        +"\"genre\":\"мистика, триллер, детектив\",\"year\":\"2006\",\"urlImagePreview\":\"https://static.openni.ru/uploads/posts/2013-08/1375459718_1.jpg\","
        +"\"screenImage\":[\"/uploads/posts/2013-08/1375459663_2.jpg\"],\"isFavorite\":0,\"isLikes\":0,\"rating\":50401,\"votes\":10506,"
        +"\"timer\":0,\"type\":\"ТВ\",\"director\":\"Араки Тэцуро\","
        +"\"series\":\"{'1 серия':'2147383621','2 серия':'2147383622','37 серия':'2147383659'}\"}]}";
    private static final String MOVIE_SEARCH="{\"state\":{\"status\":\"ok\",\"rek\":1,\"page\":0,\"count\":0},\"data\":[{"
        +"\"id\":2667,\"title\":\"Ведьмак: Кошмар волка / The Witcher: Nightmare of the Wolf [1 из 1]\","
        +"\"description\":\"Ведьмак Геральт берётся за заказ.\",\"genre\":\"приключения, фэнтези\",\"year\":\"2021\","
        +"\"urlImagePreview\":\"https://static.openni.ru/uploads/posts/2021-08/1628500000_1.jpg\",\"screenImage\":[\"\"],"
        +"\"isFavorite\":0,\"isLikes\":0,\"rating\":8812,\"votes\":1894,\"timer\":0,\"type\":\"полнометражный фильм\","
        +"\"director\":\"Хан Гван-иль\",\"series\":\"{'Фильм':'2147419118'}\"}]}";
    private static final String SERIES_PLAYLIST="["
        +"{\"name\":\"1 серия\",\"hd\":\"http://video.animetop.info/720/2147383621.mp4\",\"std\":\"http://video.animetop.info/2147383621.mp4\",\"preview\":\"http://media.animetop.info/img/2147383621.jpg\"},"
        +"{\"name\":\"2 серия\",\"hd\":\"http://video.animetop.info/720/2147383622.mp4\",\"std\":\"http://video.animetop.info/2147383622.mp4\",\"preview\":\"http://media.animetop.info/img/2147383622.jpg\"},"
        +"{\"name\":\"37 серия\",\"hd\":\"http://video.animetop.info/720/2147383659.mp4\",\"std\":\"http://video.animetop.info/2147383659.mp4\",\"preview\":\"http://media.animetop.info/img/2147383659.jpg\"}]";
    private static final String MOVIE_PLAYLIST="["
        +"{\"name\":\"Фильм\",\"hd\":\"http://video.animetop.info/720/2147419118.mp4\",\"std\":\"http://video.animetop.info/2147419118.mp4\",\"preview\":\"http://media.animetop.info/img/2147419118.jpg\"}]";

    private static final class Api implements AnimeVost.Reader {
        final List<String> calls=new ArrayList<>();
        final String search,playlist;
        Api(String search,String playlist){this.search=search;this.playlist=playlist;}
        @Override public String post(String path,String form)throws IOException{
            calls.add(path+" "+form);
            if("/search".equals(path))return search;
            if("/playlist".equals(path))return playlist;
            throw new IOException("Лишний адрес");
        }
    }

    private static Film series()throws Exception{
        return new Film("{'id':'anime-1535','name':'Тетрадь Смерти','original':'Death Note','type':'series','year':2006,'season':1,'episodes':37,'shiki':1535}");
    }
    private static Film movie()throws Exception{
        return new Film("{'id':'anime-2667','name':'Ведьмак: Кошмар волка','original':'The Witcher: Nightmare of the Wolf','type':'movie','year':2021}");
    }
    private static StreamTarget seriesTarget(int episode)throws Exception{
        Film f=series();
        return StreamTarget.of(f,"anime-1535:1:"+episode);
    }
    private static StreamTarget movieTarget()throws Exception{
        Film f=movie();
        return StreamTarget.of(f,"anime-2667");
    }
    private static String row(String name,String hd,String std)throws Exception{
        JSONObject row=new JSONObject().put("name",name);
        if(hd!=null)row.put("hd",hd);
        if(std!=null)row.put("std",std);
        return new JSONArray().put(row).toString();
    }
    private static String longPlaylist(int count)throws Exception{
        JSONArray rows=new JSONArray();
        for(int episode=1;episode<=count;episode++)rows.put(new JSONObject().put("name",episode+" серия")
            .put("hd","http://video.animetop.info/720/2147383622.mp4")
            .put("std","http://video.animetop.info/2147383622.mp4"));
        return rows.toString();
    }

    @Test public void resolvesRealEpisodeCachesAndClears()throws Exception{
        Api api=new Api(SERIES_SEARCH,SERIES_PLAYLIST);
        AnimeVost vost=new AnimeVost(api);
        List<Source> found=vost.resolve(seriesTarget(2));
        assertEquals(2,found.size());
        assertEquals("https://video.animetop.info/720/2147383622.mp4",found.get(0).uri);
        assertEquals("720p",found.get(0).label);
        assertEquals(720,found.get(0).height);
        assertEquals("https://video.animetop.info/2147383622.mp4",found.get(1).uri);
        assertEquals("480p",found.get(1).label);
        assertEquals(480,found.get(1).height);
        for(Source source:found){assertTrue(AnimeVost.video(source.uri));assertTrue(source.uri.startsWith("https://"));assertFalse(source.uri.startsWith("http://"));}
        assertEquals(2,api.calls.size());
        assertTrue(api.calls.get(0).startsWith("/search name="));
        assertEquals("/playlist id=154",api.calls.get(1));
        assertFalse(api.calls.get(0).contains("Тетрадь"));

        assertEquals(2,vost.resolve(seriesTarget(2)).size());
        assertEquals(2,api.calls.size());
        vost.clear();
        assertEquals(2,vost.resolve(seriesTarget(2)).size());
        assertEquals(4,api.calls.size());
    }

    @Test public void resolvesRealFilmOnlyFromFilmMarker()throws Exception{
        Api api=new Api(MOVIE_SEARCH,MOVIE_PLAYLIST);
        AnimeVost vost=new AnimeVost(api);
        List<Source> found=vost.resolve(movieTarget());
        assertEquals(2,found.size());
        assertEquals("https://video.animetop.info/720/2147419118.mp4",found.get(0).uri);
        assertEquals(720,found.get(0).height);
        assertEquals(480,found.get(1).height);
        assertEquals("/playlist id=2667",api.calls.get(1));
        assertTrue(vost.resolve(seriesTarget(2)).isEmpty());
        assertEquals(3,api.calls.size());
    }

    @Test public void missingSearchIdNeverRequestsPlaylist()throws Exception{
        Api api=new Api("{\"state\":{\"status\":\"ok\"},\"data\":[]}",SERIES_PLAYLIST);
        AnimeVost vost=new AnimeVost(api);
        assertTrue(vost.resolve(seriesTarget(2)).isEmpty());
        assertEquals(1,api.calls.size());
        assertTrue(api.calls.get(0).startsWith("/search "));
    }

    @Test public void selectsOnlyTheRequestedEpisode()throws Exception{
        assertEquals(2,AnimeVost.options(2,SERIES_PLAYLIST).size());
        assertEquals(2,AnimeVost.options(37,SERIES_PLAYLIST).size());
        assertTrue(AnimeVost.options(3,SERIES_PLAYLIST).isEmpty());
        assertTrue(AnimeVost.options(0,SERIES_PLAYLIST).isEmpty());
        assertTrue(AnimeVost.options(-2,SERIES_PLAYLIST).isEmpty());
        String two=row("2 серия","http://video.animetop.info/720/2147383622.mp4","http://video.animetop.info/2147383622.mp4");
        String again=row("02 серия","http://video.animetop.info/720/2147383622.mp4","http://video.animetop.info/2147383622.mp4");
        assertTrue(AnimeVost.options(2,new JSONArray(two).put(new JSONArray(again).getJSONObject(0)).toString()).isEmpty());
        for(String name:new String[]{"2 серия (спешл)","12 серия","2 серия 1","Фильм","ОВА","2 серия.","серия 2",""})
            assertTrue(name,AnimeVost.options(2,row(name,"http://video.animetop.info/720/2147383622.mp4",null)).isEmpty());
        assertEquals(2,AnimeVost.options(2,row(" 2  серия ","http://video.animetop.info/720/2147383622.mp4","http://video.animetop.info/2147383622.mp4")).size());
    }

    @Test public void movieNeedsExactlyOneFilmEntry()throws Exception{
        assertEquals(2,AnimeVost.options(false,0,MOVIE_PLAYLIST).size());
        assertTrue(AnimeVost.options(false,0,MOVIE_PLAYLIST.replace("Фильм","1 серия")).isEmpty());
        assertTrue(AnimeVost.options(false,0,MOVIE_PLAYLIST.replace("Фильм","ОВА")).isEmpty());
        assertTrue(AnimeVost.options(false,0,SERIES_PLAYLIST).isEmpty());
        assertTrue(AnimeVost.options(true,1,MOVIE_PLAYLIST).isEmpty());
        assertTrue(AnimeVost.options(false,1,MOVIE_PLAYLIST).isEmpty());
        JSONArray twice=new JSONArray(MOVIE_PLAYLIST).put(new JSONArray(MOVIE_PLAYLIST).getJSONObject(0));
        assertTrue(AnimeVost.options(false,0,twice.toString()).isEmpty());
        String upper=row("фильм","http://video.animetop.info/720/2147419118.mp4","http://video.animetop.info/2147419118.mp4");
        assertEquals(2,AnimeVost.options(false,0,upper).size());
    }

    @Test public void acceptsOnlyCanonicalHttpsMp4OnTheKnownCdn(){
        assertTrue(AnimeVost.video("https://video.animetop.info/720/2147383622.mp4"));
        assertTrue(AnimeVost.video("https://video.animetop.info/2147383622.mp4"));
        for(String bad:new String[]{
            null,"","http://video.animetop.info/720/2147383622.mp4","http://video.animetop.info/2147383622.mp4",
            "https://video.animetop.info/720/2147383622.mp4?token=1","https://video.animetop.info/720/2147383622.mp4#fragment",
            "https://video.animetop.info:443/720/2147383622.mp4","https://video.animetop.info:8443/720/2147383622.mp4",
            "https://evil.invalid/720/2147383622.mp4","https://video.animetop.info.evil.invalid/720/2147383622.mp4",
            "https://sub.video.animetop.info/720/2147383622.mp4","https://video.animetop.info@evil.invalid/720/2147383622.mp4",
            "https://user@video.animetop.info/720/2147383622.mp4","https://5.9.24.202/720/2147383622.mp4",
            "https://video.animetop.info./720/2147383622.mp4","https://VIDEO.ANIMETOP.INFO/720/2147383622.mp4",
            "https://video.animetop.info/720/../2147383622.mp4","https://video.animetop.info/720/%2e%2e/2147383622.mp4",
            "https://video.animetop.info/720//2147383622.mp4","https://video.animetop.info/480/2147383622.mp4",
            "https://video.animetop.info/720/2147383622.m3u8","https://video.animetop.info/720/abc.mp4",
            "https://video.animetop.info/720/0.mp4","https://video.animetop.info/720/1234567890123.mp4",
            "https://video.animetop.info/720/2147383622.mp4/","https://video.animetop.info/720/2147383622.MP4",
            "https://video.animetop.info/720/2147383622.mp4 ","https://video.animetop.info/720/2147383622.mp4\n",
            " https://video.animetop.info/720/2147383622.mp4","https://video.animetop.info\\@evil.invalid/720/2147383622.mp4",
            "file:///video.animetop.info/720/2147383622.mp4","https://video.animetop.info/720/2147383622.mp4?"
        })assertFalse(String.valueOf(bad),AnimeVost.video(bad));
        assertFalse(AnimeVost.video("https://video.animetop.info/720/"+"1".repeat(300)+".mp4"));
    }

    @Test public void upgradesApiHttpLinksAndSkipsUnsafeFields()throws Exception{
        String hd="http://video.animetop.info/720/2147383622.mp4",sd="http://video.animetop.info/2147383622.mp4";
        List<Source> good=AnimeVost.options(2,row("2 серия",hd,sd));
        assertEquals(2,good.size());
        assertEquals("https://video.animetop.info/720/2147383622.mp4",good.get(0).uri);
        assertEquals("https://video.animetop.info/2147383622.mp4",good.get(1).uri);
        for(Source source:good)assertTrue(AnimeVost.video(source.uri));

        List<Source> onlySd=AnimeVost.options(2,row("2 серия","http://outside.invalid/720/2147383622.mp4",sd));
        assertEquals(1,onlySd.size());
        assertEquals(480,onlySd.get(0).height);
        List<Source> onlyHd=AnimeVost.options(2,row("2 серия",hd,"http://video.animetop.info.evil.invalid/2147383622.mp4"));
        assertEquals(1,onlyHd.size());
        assertEquals(720,onlyHd.get(0).height);
        List<Source> dedup=AnimeVost.options(2,row("2 серия",hd,hd));
        assertEquals(1,dedup.size());
        assertEquals(720,dedup.get(0).height);

        for(String bad:new String[]{
            "http://outside.invalid/720/2147383622.mp4","https://outside.invalid/720/2147383622.mp4",
            "http://video.animetop.info@outside.invalid/720/2147383622.mp4",
            "http://outside.invalid@video.animetop.info/720/2147383622.mp4",
            "http://video.animetop.info:80/720/2147383622.mp4","http://video.animetop.info/720/2147383622.mp4?x=1",
            "http://video.animetop.info/720/../2147383622.mp4","http://video.animetop.info/720/2147383622.m3u8",
            "http://video.animetop.info/720/2147383622.MP4","http://video.animetop.info/720//2147383622.mp4",
            "http://video.animetop.info/720/0.mp4","ftp://video.animetop.info/720/2147383622.mp4",
            "//video.animetop.info/720/2147383622.mp4"
        })assertTrue(bad,AnimeVost.options(2,row("2 серия",bad,bad)).isEmpty());
        assertTrue(AnimeVost.options(2,row("2 серия",null,null)).isEmpty());
    }

    @Test public void rejectsMalformedErrorAndOversizedPlaylists()throws Exception{
        for(String bad:new String[]{
            "","not json","{","null","[]","{}","{\"status\":\"fail\",\"error\":\"Тайтл с таким id не найден\"}",
            "[null,1,\"x\",[]]","[{\"name\":2,\"hd\":\"http://video.animetop.info/720/2147383622.mp4\"}]",
            "[{\"hd\":\"http://video.animetop.info/720/2147383622.mp4\"}]",
            "[{\"name\":\"2 серия\",\"hd\":{\"url\":\"http://video.animetop.info/720/2147383622.mp4\"}}]"
        })assertTrue(bad,AnimeVost.options(2,bad).isEmpty());

        JSONArray many=new JSONArray();
        for(int i=0;i<2501;i++)many.put(new JSONObject().put("name","2 серия")
            .put("hd","http://video.animetop.info/720/2147383622.mp4"));
        assertTrue(AnimeVost.options(2,many.toString()).isEmpty());
        assertTrue(AnimeVost.options(2,"x".repeat(512*1024+1)).isEmpty());

        Api api=new Api(SERIES_SEARCH,"{\"status\":\"fail\",\"error\":\"Тайтл с таким id не найден\"}");
        AnimeVost vost=new AnimeVost(api);
        assertTrue(vost.resolve(seriesTarget(2)).isEmpty());
        assertEquals(2,api.calls.size());
        assertTrue(vost.resolve(seriesTarget(2)).isEmpty());
        assertEquals(4,api.calls.size());
    }

    @Test public void acceptsLongPlaylistsUpToTheEntryLimit()throws Exception{
        String onePiece=longPlaylist(1177);
        List<Source> found=AnimeVost.options(1177,onePiece);
        assertEquals(2,found.size());
        assertEquals("https://video.animetop.info/720/2147383622.mp4",found.get(0).uri);
        assertEquals(2,AnimeVost.options(1,onePiece).size());
        List<Source> boundary=AnimeVost.options(2500,longPlaylist(2500));
        assertEquals(2,boundary.size());
        assertEquals("https://video.animetop.info/720/2147383622.mp4",boundary.get(0).uri);
    }

    @Test public void rejectsConflictingTargetSeasonBeforeRequest()throws Exception{
        Api api=new Api(SERIES_SEARCH,SERIES_PLAYLIST);
        AnimeVost vost=new AnimeVost(api);
        assertTrue(vost.resolve(StreamTarget.of(series(),"anime-1535:2:2")).isEmpty());
        assertEquals(0,api.calls.size());
        assertEquals(2,vost.resolve(seriesTarget(2)).size());
        assertEquals(2,api.calls.size());
    }

    @Test public void clearDoesNotWaitForNetworkResolve()throws Exception{
        CountDownLatch entered=new CountDownLatch(1),release=new CountDownLatch(1);
        AnimeVost.Reader slow=(path,form)->{
            if("/search".equals(path)){
                entered.countDown();
                try{
                    if(!release.await(5,TimeUnit.SECONDS))throw new IOException("timeout");
                }catch(InterruptedException interrupted){
                    Thread.currentThread().interrupt();
                    throw new IOException("interrupted");
                }
                return SERIES_SEARCH;
            }
            return SERIES_PLAYLIST;
        };
        AnimeVost vost=new AnimeVost(slow);
        ExecutorService worker=Executors.newSingleThreadExecutor(),caller=Executors.newSingleThreadExecutor();
        try{
            Future<List<Source>> resolving=worker.submit(()->vost.resolve(seriesTarget(2)));
            assertTrue(entered.await(5,TimeUnit.SECONDS));
            caller.submit(vost::clear).get(1,TimeUnit.SECONDS);
            release.countDown();
            assertEquals(2,resolving.get(5,TimeUnit.SECONDS).size());
        }finally{
            release.countDown();
            caller.shutdownNow();
            worker.shutdownNow();
        }
    }

    @Test public void ignoresForeignInvalidAndBrokenTargets()throws Exception{
        Api api=new Api(SERIES_SEARCH,SERIES_PLAYLIST);
        AnimeVost vost=new AnimeVost(api);
        assertTrue(vost.resolve(null).isEmpty());
        Film foreign=new Film("{'id':'film-1','name':'Тетрадь смерти','original':'Death Note','type':'series','year':2006}");
        assertTrue(vost.resolve(StreamTarget.of(foreign,"film-1:1:2")).isEmpty());
        Film nameless=new Film("{'id':'anime-1','name':'','type':'series','year':2020}");
        assertTrue(vost.resolve(StreamTarget.of(nameless,"anime-1:1:1")).isEmpty());
        Film undated=new Film("{'id':'anime-1','name':'Тетрадь смерти','type':'series','year':0}");
        assertTrue(vost.resolve(StreamTarget.of(undated,"anime-1:1:1")).isEmpty());
        assertEquals(0,api.calls.size());

        AnimeVost.Reader offline=(path,form)->{
            if("/playlist".equals(path))throw new IOException("offline");
            return SERIES_SEARCH;
        };
        assertThrows(IOException.class,()->new AnimeVost(offline).resolve(seriesTarget(2)));
    }
}
