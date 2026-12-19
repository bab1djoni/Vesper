package tv.luch.cinema;

import java.util.*;
import org.json.*;
import org.jsoup.Jsoup;
import org.junit.*;
import static org.junit.Assert.*;
import static tv.luch.cinema.DirectVideo.*;

public class TvFeaturesTest {
    private static StreamTarget target(String title,boolean series,int season,int episode)throws Exception{
        Film film=new Film(new JSONObject().put("id","anime-9").put("name",title).put("year",2026)
            .put("type",series?"series":"movie").put("season",season));
        return StreamTarget.of(film,series?film.id+":"+season+":"+episode:film.id);
    }
    private static final String HLS="#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=2000000,RESOLUTION=1280x720\n";
    // Optional integration checks only fetch playlists. No decoder or audio device is opened.
    @Test public void liveAniMedia()throws Exception{
        Assume.assumeTrue("1".equals(System.getenv("VESPER_TV_SITES")));
        live(false,target("Свадьба светлячков",true,1,1));
    }
    @Test public void liveAniDub()throws Exception{
        Assume.assumeTrue("1".equals(System.getenv("VESPER_TV_SITES")));
        live(true,target("Ледяная стена",true,2,1));
    }
    private void live(boolean dub,StreamTarget target)throws Exception{
        List<Source> rows=new AnimeSite(dub).resolve(target);
        assertFalse("No variants",rows.isEmpty());
        String stream=new VideoHttp(10).get(rows.get(0).uri);
        assertTrue(stream.startsWith("#EXTM3U")&&stream.contains("#EXTINF:"));
    }
    @Test public void studiosAndMovieSupport()throws Exception{
        Film movie=target("Звезда",false,0,0).film;
        assertTrue(AnimeRoute.of("anidub").available(movie));
        assertFalse(AnimeRoute.of("animedia").available(movie));
        assertTrue(AnimeRoute.ANIMEDIA.available(target("Звезда",true,1,1).film));
    }
    @Test public void aniMediaChecksYearEpisodeAndVariantHost()throws Exception{
        VideoHttp http=new VideoHttp(1){
            @Override String get(String url){
                if(url.startsWith("https://amd.online/index.php?"))return "<a href='/anime/1-star.html' class=poster__link><h3>Звезда</h3></a>";
                if(url.equals("https://amd.online/anime/1-star.html"))return "<title>Звезда (1 сезон)</title><h1>Звезда</h1>"+
                    "<div class=amd-meta><a href='https://amd.online/anime/god/2026/'>2026</a></div>"+
                    "<a data-vid=2 data-vlnk='https://aser.pro/vod/991'></a>";
                if(url.equals("https://aser.pro/vod/991"))return "\"https://a1.aser.pro/content/stream/ABC/02_991/hls/index.m3u8\"";
                if(url.equals("https://a1.aser.pro/content/stream/ABC/02_991/hls/index.m3u8"))
                    return HLS+"./720/index.m3u8\n#EXT-X-STREAM-INF:RESOLUTION=1920x1080\nhttps://other.invalid/index.m3u8";
                throw new AssertionError(url);
            }
        };
        AnimeSite site=new AnimeSite(false);
        List<Source> rows=site.find(target("Звезда",true,1,2),http);
        assertEquals(1,rows.size());
        assertEquals("https://a1.aser.pro/content/stream/ABC/02_991/hls/720/index.m3u8",rows.get(0).uri);
        assertTrue(site.find(target("Звезда",true,1,3),http).isEmpty());
        assertTrue(site.find(target("Звезда",true,2,2),http).isEmpty());
    }
    @Test public void aniDubRequiresMatchingSeasonAndPlaylist()throws Exception{
        String path="/s11/"+"a".repeat(32);
        String host="https://player.ladonyvesna2005.info";
        VideoHttp http=new VideoHttp(1){
            @Override String get(String url){
                if(url.startsWith("https://anidub.com/index.php?"))return "<div class=th-item><a class=th-in href='/2-star.html'><div class=th-title>Звезда</div>"+
                    "<div class=th-subtitle>2 сезон</div><div class=th-subtitle><span><a href='/year/2026/'>2026</a> • Аниме</span></div></a></div>";
                if(url.equals("https://anidub.com/2-star.html"))return "<h1>Звезда</h1><h4>Сезон 2, серии 2 из 2</h4>"+
                    "<div class=fmeta><a href='https://anidub.com/xfsearch/year/2026/'>2026</a> Аниме</div>"+
                    "<iframe id=playeriframe src='"+host+"/index.php?v="+path+"&playlist'></iframe>";
                if(url.equals(host+"/index.php?v="+path+"&playlist"))return "<option value='"+path+"'>2 серия</option>";
                if(url.equals(host+"/vid.php?v=%2Fs11%2F"+"a".repeat(32)))
                    return HLS+"https://cdn1.anivids.link/vod2"+path+"/fhd.mp4/chunk.m3u8?temporary";
                throw new AssertionError(url);
            }
        };
        AnimeSite site=new AnimeSite(true);
        assertEquals(720,site.find(target("Звезда",true,2,2),http).get(0).height);
        assertTrue(site.find(target("Звезда",true,1,2),http).isEmpty());
        assertTrue(site.find(target("Звезда",true,2,1),http).isEmpty());
        assertTrue(AnimeSite.variants(HLS+"https://cdn1.anivids.link/vod2/s11/"+"b".repeat(32)+"/fhd.mp4/chunk.m3u8","",path).isEmpty());
    }
    @Test public void chooseSameRecordingBeforeNearestResolution()throws Exception{
        VideoSearchSession session=new VideoSearchSession(target("Звезда",false,0,0));
        Option exact=new Option(Provider.OK,"a","Студия",1080,"a");
        Option fallback=new Option(Provider.OK,"b","Студия",720,"b");
        Option wrong=new Option(Provider.OK,"c","Другая",1080,"c");
        session.pending=2;
        session.complete(Arrays.asList(fallback,wrong));
        assertNull(session.resume(exact.identity(),exact.preference()));
        session.complete(Collections.singletonList(exact));
        assertSame(exact,session.resume(exact.identity(),exact.preference()));
        session.options=Arrays.asList(wrong,fallback);
        assertSame(fallback,session.resume(exact.identity(),exact.preference()));
        assertNull(session.resume("","OK|720|Нет"));
        assertNull(session.resume("",""));
    }
    @Test public void hideOnlyKnownEmptyReleases()throws Exception{
        JSONArray raw=new JSONArray();
        for(int i=0;i<3;i++)raw.put(new JSONObject().put("id","a".repeat(20)+i).put("title","Фильм")
            .put("audio","Русская озвучка").put("provider","RuTor").put("height",i==2?720:1080).put("seeds",i-1));
        List<RemoteStreams.Result> rows=RemoteStreams.results(new JSONObject().put("results",raw),null);
        assertEquals(3,rows.size());
        assertEquals(Arrays.asList(rows.get(0),rows.get(2)),StreamMenu.filterResults(rows,true,0));
        assertEquals(Collections.singletonList(rows.get(0)),StreamMenu.filterResults(rows,true,1080));
        assertEquals(2,StreamMenu.filterResults(rows,false,1080).size());
    }
    @Test public void ignorePromoAndUnrelatedImages()throws Exception{
        JSONArray frames=StillGallery.cinema(Jsoup.parse("<div class='entity-player promo' data-id=1111></div>"+
            "<div class=entity-player data-id=123456></div><i class=entity-episode-img style='background:url(https://other.invalid/x)'></i>"));
        assertEquals(8,frames.length());
        assertTrue(frames.getString(0).endsWith("/123/123456/frame00001.jpg"));
        assertEquals(0,StillGallery.cinema(Jsoup.parse("<img src='https://other.invalid/poster'>")).length());
    }
    @Test public void downPreservesColumnOrSelectsLastTile(){
        assertEquals(14,Main.gridTarget(7,20,18));
        assertEquals(17,Main.gridTarget(13,20,18));
        assertEquals(10,Main.gridTarget(17,19,18));
        assertEquals(13,Main.gridTarget(14,21,18));
        assertTrue(Main.gridTarget(0,19,18)<0);
    }
}
