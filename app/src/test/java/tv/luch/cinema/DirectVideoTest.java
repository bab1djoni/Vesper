package tv.luch.cinema;

import org.json.*;
import org.junit.Test;
import java.util.*;
import static org.junit.Assert.*;
import static tv.luch.cinema.DirectVideo.*;

public class DirectVideoTest {
    private StreamTarget target(boolean episode)throws Exception{
        Film f=new Film(new JSONObject().put("name","Кино").put("id","test").put("year",2020)
            .put("type",episode?"series":"movie"));
        return StreamTarget.of(f,episode?"test:2:3":"test");
    }
    private static final String ID="0123456789abcdef0123456789abcdef";
    @Test public void onlyKnownProvidersForEpisodes()throws Exception{
        for(Provider provider:Provider.values()){
            assertTrue(provider.supports(target(false)));
            assertEquals(provider==Provider.RUTUBE||provider==Provider.OK||provider==Provider.MOBILE,provider.supports(target(true)));
        }
    }
    @Test public void preferredProviderAndCatalogStartBeforeOtherSearches()throws Exception{
        assertEquals(Arrays.asList(Provider.COMMONS,Provider.MOBILE,Provider.RUTUBE,Provider.OK,Provider.MOSFILM,Provider.ARCHIVE),
            VideoSearchSession.providers(target(false),"COMMONS|720|Голос|1"));
        assertEquals(Arrays.asList(Provider.OK,Provider.MOBILE,Provider.RUTUBE),
            VideoSearchSession.providers(target(true),"OK|1080|"));
        for(String saved:new String[]{"","UNKNOWN|1080|","MOSFILM|720|","MOBILE|480|"})
            assertEquals(Arrays.asList(Provider.MOBILE,Provider.RUTUBE,Provider.OK),
                VideoSearchSession.providers(target(true),saved));
    }
    @Test public void signedDuplicatesAndFailuresDoNotDisplaceAvailableQuality()throws Exception{
        VideoSearchSession s=new VideoSearchSession(target(false));
        Option high=new Option(Provider.RUTUBE,ID,"",1080,"url1");
        Option low=new Option(Provider.OK,"22","Дубляж",480,"url2");
        s.pending=3;
        s.complete(Arrays.asList(high,low,new Option(Provider.MOSFILM,ID,"",1080,"url3")));
        s.complete(null);
        assertEquals(2,s.options.size());
        assertSame(high,s.preferred(1080,null));
        assertSame(low,s.preferred(720,null));
        assertSame(low,s.preferred(1080,Provider.OK));
        assertFalse(s.fresh("test:1:1"));
        s.cancel();
        s.complete(Collections.singletonList(new Option(Provider.OK,"11","",720,"url4")));
        assertEquals(2,s.options.size());
        assertFalse(s.fresh("test"));
    }
    @Test public void runtimeBeforeResolutionAndLastWorkingChoice()throws Exception{
        Film f=new Film("{'id':'m','name':'Кино','runtime':'PT106M'}");
        VideoSearchSession s=new VideoSearchSession(StreamTarget.of(f,"m"));
        Option pack=new Option(Provider.OK,"1","",1080,"pack",208*60);
        Option film=new Option(Provider.RUTUBE,"2","",1072,"film",106*60);
        Option other=new Option(Provider.RUTUBE,"2","",720,"other",106*60);
        s.pending=1;s.complete(Arrays.asList(pack,film,other));
        assertEquals(1080,film.tier());
        assertTrue(pack.display(s.target).contains("208 мин"));
        s.saved=pack.preference();
        assertSame(film,s.preferred(1080,null));
        s.saved=other.preference();
        assertSame(other,s.preferred(1080,null));
        assertSame(pack,s.preferred(1080,Provider.OK));
        assertEquals(0,runtimeRank(target(true),12000));
    }
    @Test public void themeNamesRoundTripAndFallback(){
        for(TvTheme t:TvTheme.values())assertSame(t,TvTheme.from(t.name()));
        assertSame(TvTheme.GRAPHITE,TvTheme.from("old"));
    }
}
