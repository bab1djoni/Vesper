package tv.luch.cinema;

import java.util.*;
import org.junit.Test;
import static org.junit.Assert.*;

public class AnimeRouteTest {
    private static Film film(String id,boolean series,int season,int episodes)throws Exception{
        return new Film("{'id':'"+id+"','name':'Тест','type':'"+(series?"series":"movie")+"','year':2020,'season':"+season+",'episodes':"+episodes+"}");
    }
    @Test public void oldRoutesStayStableAndAnimeVostIsAdded(){
        assertEquals("anime",AnimeRoute.ANILIBERTY.route);
        assertEquals("sameband",AnimeRoute.SAMEBAND.route);
        assertEquals("animevost",AnimeRoute.ANIMEVOST.route);
        assertEquals("tsm",AnimeRoute.TSM.route);
        assertSame(AnimeRoute.ANILIBERTY,AnimeRoute.of("anime"));
        assertSame(AnimeRoute.SAMEBAND,AnimeRoute.of("sameband"));
        assertSame(AnimeRoute.ANIMEVOST,AnimeRoute.of("animevost"));
        assertSame(AnimeRoute.TSM,AnimeRoute.of("tsm"));
        assertNull(AnimeRoute.of(null));
        assertNull(AnimeRoute.of(""));
        assertNull(AnimeRoute.of("remote"));
        assertNull(AnimeRoute.of("animevost2"));
        assertNull(AnimeRoute.of("tsm2"));
    }
    @Test public void routesAreDistinctAndOnlyAnimeVostIsProgressive(){
        assertEquals(7,AnimeRoute.values().length);
        assertSame(AnimeRoute.ANIMEGO,AnimeRoute.of("animego"));
        assertEquals("Плеер сайта",AnimeRoute.ANIMEGO.menu);
        assertFalse(AnimeRoute.ANIMEGO.progressive());
        for(AnimeRoute route:AnimeRoute.values()){
            assertFalse(route.title.isEmpty());assertFalse(route.menu.isEmpty());
            for(AnimeRoute other:AnimeRoute.values())
                if(route!=other)assertNotEquals(route.route,other.route);
        }
        assertTrue(AnimeRoute.ANIMEVOST.progressive());
        assertFalse(AnimeRoute.ANILIBERTY.progressive());
        assertFalse(AnimeRoute.SAMEBAND.progressive());
        assertFalse(AnimeRoute.TSM.progressive());
    }
    @Test public void keepExplicitVoiceAndResolutionIfTheEpisodeIsResolvedAgain(){
        Source a=new Source("https://a.example/one","A",1080,-1,"","A");
        Source b=new Source("https://a.example/two","B",1080,-1,"","B");
        Source lower=new Source("https://a.example/low","B",720,-1,"","B");
        List<Source> rows=Arrays.asList(a,lower,b);
        assertSame(b,AnimeRoute.exact(rows,"B",1080));
        assertNull(AnimeRoute.exact(rows,"C",1080));
        assertNull(AnimeRoute.exact(rows,"A",720));
        assertNull(AnimeRoute.exact(rows,"B",480));
        Source silent=new Source("https://a.example/one","480p",480,-1);
        assertSame(silent,AnimeRoute.exact(Collections.singletonList(silent),"",480));
    }
    @Test public void onlyAnimeGoRequiresTheOriginalMasterPlaylist(){
        for(AnimeRoute route:AnimeRoute.values())assertEquals(route==AnimeRoute.ANIMEGO,route.masterPlaylist());
    }
    @Test public void tsmIsStudioMirWithExplicitLabelAndFallbackOrder()throws Exception{
        assertEquals("Студия МИР",AnimeRoute.TSM.title);
        assertEquals("Студия МИР · TSM",AnimeRoute.TSM.menu);
        assertTrue(AnimeRoute.TSM.ordinal()>AnimeRoute.ANIMEVOST.ordinal());
        assertEquals("Студия МИР",AnimeVoices.display("TSM"));
        assertEquals(AnimeVoices.key("TSM"),AnimeVoices.key("Студия МИР"));
        assertEquals(AnimeVoices.key("TSM"),AnimeVoices.key("Творческая студия МИР"));
        assertEquals(AnimeVoices.key("SENU"),AnimeVoices.key("Onibaku Group"));
        assertNotEquals(AnimeVoices.key("Студия МИР"),AnimeVoices.key("Мир"));
    }
    @Test public void animeVostIsAvailableForFilmsAndSeriesWhileSameBandIsSeriesOnly()throws Exception{
        Film movie=film("anime-1",false,0,1),series=film("anime-2",true,1,3);
        for(AnimeRoute route:AnimeRoute.values())assertFalse(route.available(null));
        assertTrue(AnimeRoute.ANILIBERTY.available(movie));
        assertTrue(AnimeRoute.ANILIBERTY.available(series));
        assertFalse(AnimeRoute.SAMEBAND.available(movie));
        assertTrue(AnimeRoute.SAMEBAND.available(series));
        assertTrue(AnimeRoute.ANIMEVOST.available(movie));
        assertTrue(AnimeRoute.ANIMEVOST.available(series));
        assertFalse(AnimeRoute.TSM.available(movie));
        assertTrue(AnimeRoute.TSM.available(series));
        assertFalse(AnimeRoute.ANIMEVOST.available(film("film-1",true,1,3)));
        assertFalse(AnimeRoute.TSM.available(film("film-1",true,1,3)));
    }
    @Test public void nextEpisodeStaysInsideTheKnownSeason()throws Exception{
        Film series=film("anime-7",true,2,3),movie=film("anime-8",false,0,1);
        assertEquals("anime-7:2:3",AnimeRoute.nextEpisode(StreamTarget.of(series,"anime-7:2:2")));
        assertEquals("",AnimeRoute.nextEpisode(StreamTarget.of(series,"anime-7:2:3")));
        assertEquals("",AnimeRoute.nextEpisode(StreamTarget.of(movie,"anime-8")));
        assertEquals("",AnimeRoute.nextEpisode(null));
        Film unknown=film("anime-9",true,1,0);
        assertEquals("",AnimeRoute.nextEpisode(StreamTarget.of(unknown,"anime-9:1:1")));
    }
    @Test public void nextEpisodeDoesNotCrossExplicitFilmSeason()throws Exception{
        Film series=film("anime-10",true,2,4);
        assertEquals("",AnimeRoute.nextEpisode(StreamTarget.of(series,"anime-10:1:2")));
        assertEquals("anime-10:2:3",AnimeRoute.nextEpisode(StreamTarget.of(series,"anime-10:2:2")));
    }
    @Test public void animeVostFallbackDropsFailedLinkAndKeepsPreference(){
        Source hd=new Source("https://video.animetop.info/720/2147383622.mp4","720p",720,-1);
        Source sd=new Source("https://video.animetop.info/2147383622.mp4","480p",480,-1);
        List<Source> sources=Collections.unmodifiableList(Arrays.asList(hd,sd));
        List<Source> left=AnimeRoute.withoutFailed(sources,hd.uri);
        assertEquals(1,left.size());
        assertEquals(sd.uri,left.get(0).uri);
        assertEquals(2,sources.size());
        assertEquals(sd.uri,Source.best(left,720).uri);
        assertEquals(hd.uri,Source.best(AnimeRoute.withoutFailed(sources,sd.uri),720).uri);
        assertTrue(AnimeRoute.withoutFailed(Collections.singletonList(hd),hd.uri).isEmpty());
        assertTrue(AnimeRoute.withoutFailed(null,hd.uri).isEmpty());
        assertTrue(AnimeRoute.ANIMEVOST.fallbackOn(404));
        assertTrue(AnimeRoute.ANIMEVOST.fallbackOn(410));
        assertFalse(AnimeRoute.ANIMEVOST.fallbackOn(403));
        assertFalse(AnimeRoute.ANIMEVOST.fallbackOn(500));
        assertFalse(AnimeRoute.ANILIBERTY.fallbackOn(404));
        assertFalse(AnimeRoute.SAMEBAND.fallbackOn(410));
        assertFalse(AnimeRoute.TSM.fallbackOn(404));
        assertFalse(AnimeRoute.TSM.fallbackOn(410));
    }
}
