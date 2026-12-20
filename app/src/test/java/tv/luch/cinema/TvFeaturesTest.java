package tv.luch.cinema;

import java.util.*;
import org.json.*;
import org.junit.*;
import static org.junit.Assert.*;
import static tv.luch.cinema.DirectVideo.*;

public class TvFeaturesTest {
    @Test public void backupDoesNotDelayPrimaryRecoveryOrReplaceLatest()throws Exception{
        CatalogPlan page=CatalogPlan.anime(true,0,0,null,0,2026);
        JSONObject failure=page.route(123,0,true);
        long retry=failure.getLong("retryAt");
        assertEquals(600123,retry);
        assertEquals(page.backup,failure.getString("url"));
        assertEquals(page.backup,page.route(retry-1,retry,false).getString("url"));
        assertEquals(page.primary,page.route(retry,retry,false).getString("url"));
        assertNotEquals(page.primary,page.backup);
        CatalogPlan latest=CatalogPlan.anime(true,3,0,null,0,2026);
        assertEquals("latest",latest.route(124,retry,false).getString("source"));
    }

    private static StreamTarget target(String title,boolean series,int season,int episode)throws Exception{
        Film film=new Film(new JSONObject().put("id","anime-9").put("name",title).put("year",2026)
            .put("type",series?"series":"movie").put("season",season));
        return StreamTarget.of(film,series?film.id+":"+season+":"+episode:film.id);
    }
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
        String binary=System.getenv("VESPER_TEST_ENGINE");
        Assume.assumeTrue(binary!=null&&!binary.isEmpty());
        VideoProviders video=new VideoProviders(new ProviderSession.Pool(()->new ProcessBuilder(binary,"session-v1").start()));
        List<Source> rows=video.anime(dub?AnimeRoute.ANIDUB:AnimeRoute.ANIMEDIA,target);
        assertFalse("No variants",rows.isEmpty());
        Source selected=video.prepare(rows.get(0));
        assertNotNull(selected);
        assertEquals(rows.get(0).height,selected.height);
        String stream=new VideoHttp(10).get(selected.uri);
        assertTrue(stream.startsWith("#EXTM3U")&&stream.contains("#EXTINF:"));
    }
    @Test public void studiosAndMovieSupport()throws Exception{
        Film movie=target("Звезда",false,0,0).film;
        assertTrue(AnimeRoute.of("anidub").available(movie));
        assertFalse(AnimeRoute.of("animedia").available(movie));
        assertTrue(AnimeRoute.ANIMEDIA.available(target("Звезда",true,1,1).film));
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
        Option lower=new Option(Provider.OK,"a","Студия",480,"lower");
        session.options=Arrays.asList(fallback,lower);
        assertSame(lower,session.resume(exact.identity(),exact.preference()));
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
    private static JSONArray stills(String html)throws Exception{
        return CatalogCore.call("zona.detail",new org.json.JSONObject().put("profile","tv").put("html",html))
            .getJSONArray("stills");
    }
    @Test public void ignorePromoAndUnrelatedImages()throws Exception{
        JSONArray frames=stills("<div class='entity-player promo' data-id=1111></div>"+
            "<div class=entity-player data-id=123456></div><i class=entity-episode-img style='background:url(https://other.invalid/x)'></i>");
        assertEquals(8,frames.length());
        assertTrue(frames.getString(0).endsWith("/123/123456/frame00001.jpg"));
        assertEquals(0,stills("<img src='https://other.invalid/poster'>").length());
    }
    @Test public void animeGalleryBindsImagesToReleaseAndEpisode()throws Exception{
        String path="/storage/releases/episodes/previews/7/2/example.jpg";
        String body="{\"data\":[{\"id\":7,\"episodes\":["+
            "{\"ordinal\":2,\"release_id\":7,\"preview\":{\"src\":\""+path+"\"}},"+
            "{\"ordinal\":1,\"release_id\":7,\"preview\":{\"src\":\""+path+"\"}}]}]}";
        org.json.JSONObject request=new org.json.JSONObject().put("provider","aniliberty").put("id",7).put("body",body);
        JSONArray images=CatalogCore.call("anime.gallery",request).getJSONArray("images");
        assertEquals(1,images.length());
        assertEquals("https://api.anilibria.app"+path,images.getString(0));
        assertEquals(0,CatalogCore.call("anime.gallery",request.put("id",9)).getJSONArray("images").length());
    }
    @Test public void downPreservesColumnOrSelectsLastTile(){
        assertEquals(14,Main.gridTarget(7,20,18));
        assertEquals(17,Main.gridTarget(13,20,18));
        assertEquals(10,Main.gridTarget(17,19,18));
        assertEquals(13,Main.gridTarget(14,21,18));
        assertTrue(Main.gridTarget(0,19,18)<0);
    }
}
