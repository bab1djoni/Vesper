package tv.luch.cinema;

import org.json.*;
import org.junit.Test;
import java.io.IOException;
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
        assertTrue(OkVideo.matches(target(true),"Кино. Сезон 2. Серия 3",1200));
        assertFalse(OkVideo.matches(target(true),"Кино 2 сезон 30 серия",1200));
        assertFalse(OkVideo.matches(target(true),"Кино 2 сезон 3-4 серии",1200));
        assertFalse(OkVideo.matches(target(true),"Кино 2 сезон 3 серия обзор",1200));
        assertFalse(OkVideo.matches(target(false),"Кино 2019",7000));
        assertTrue(OkVideo.matches(target(false),"Кино (2020) Дубляж",7000));
        assertTrue(RutubeVideo.parse(ID,"Кино 2 сезон 3 серия",1200,"Сериал",true).matches(target(true)));
        assertFalse(RutubeVideo.parse(ID,"Кино 2 сезон 4 серия",1200,"Сериал",true).matches(target(true)));
        assertNull(RutubeVideo.parse(ID,"Кино (2020) трейлер",3100,"Фильм",true));
    }
    @Test public void onlyCompleteSameLengthPlaylistsFromTrustedHosts(){
        String base="https://video.rtbcdn.ru/p/index.m3u8";
        String body="#EXTM3U\n#EXTINF:3000,\npart.ts\n#EXT-X-ENDLIST";
        assertTrue(RutubeVideo.media(body,base,3000));
        assertFalse(RutubeVideo.media(body,base,3200));
        assertFalse(RutubeVideo.media(body.replace("part.ts","https://rtbcdn.ru.other.org/part.ts"),base,3000));
        assertFalse(RutubeVideo.media(body.replace("part.ts","#EXT-X-KEY:METHOD=AES-128\npart.ts"),base,3000));
        assertFalse(RutubeVideo.media(body.replace("#EXT-X-ENDLIST",""),base,3000));
        assertEquals(Integer.valueOf(476),OkVideo.heights("#EXTM3U\n#EXT-X-STREAM-INF:QUALITY=sd,RESOLUTION=860x476").get("sd"));
    }
    @Test public void queryConfirmsEpisodeAndDoesNotFollowArbitraryLinks()throws Exception{
        List<String> calls=new ArrayList<>();
        VideoHttp http=new VideoHttp(1){
            @Override String get(String url)throws IOException{
                calls.add(url);
                if(url.contains("/search?"))return "{\"data\":[{\"id\":\"7\",\"_type\":\"Serial\",\"year\":2020,\"name\":{\"ru\":\"Кино\"},"
                    +"\"movieSourceTypes\":[\"1\"],\"episodes\":[\"S02E03\"]}]}";
                if(url.contains("/getVideoSources?")){
                    assertTrue(url.contains("S02E03"));
                    String row="{\"kinopoisk_id\":7,\"video_source_type_id\":1,\"episode_key\":\"S02E03\",\"download_link_key\":\"";
                    return "{\"data\":["+row+"0\"},"+row+"https://example.com/film.mp4\"},"
                        +row.replace("S02E03","S02E04")+"https://ok.ru/video/9\"},"+row+"https://rutube.ru/video/"+ID+"/\"}]}";
                }
                if(url.equals("https://rutube.ru/api/play/options/"+ID+"/"))return "{\"is_paid\":true}";
                throw new AssertionError("Unexpected provider");
            }
        };
        assertTrue(Provider.MOBILE.resolve(target(true),http).isEmpty());
        assertEquals(3,calls.size());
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
