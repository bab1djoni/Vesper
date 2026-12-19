package tv.luch.cinema;

import org.junit.*;
import org.json.*;
import java.util.*;
import static org.junit.Assert.*;

public class FilmTest {
    @Test public void keepSavedFieldsAndRejectSmallBackdrops()throws Exception{
        JSONObject data=new JSONObject().put("id","sample").put("name","Film").put("poster","tiny")
                .put("custom",123).put("runtime","112 min");
        for(String image:new String[]{"tiny","https://example.invalid/images/film_240/4.jpg","/poster/small/a.jpg",""}){
            String saved=data.put("bg",image).toString(2);
            Film film=new Film(saved);
            assertEquals(saved,film.json);assertEquals(112,film.minutes);
            assertEquals("",film.backdrop());
        }
        assertEquals("wide",new Film(data.put("bg","wide")).backdrop());
    }
    @Test public void simultaneousRequestsShareSuccessAndAllowImmediateRetry(){
        Luch.Requests<String> requests=new Luch.Requests<>();
        List<String> events=new ArrayList<>();
        assertTrue(requests.first("film",value->{
            events.add(value);
            assertTrue(requests.first("film",events::add));
        }));
        assertFalse(requests.first("film",value->events.add(value==null?"fallback":value)));
        assertTrue(requests.first("other",events::add));
        requests.finish("film",null);
        assertFalse(requests.first("film",events::add));
        requests.finish("other","separate");
        requests.finish("film","received");
        assertEquals(Arrays.asList(null,"fallback","separate","received","received"),events);
    }
    Film sample()throws Exception{
        return new Film(new JSONObject("{\"id\":\"tt01\",\"type\":\"movie\",\"name\":\"Мёд\",\"country\":\"Japan, United States\",\"genres\":[\"Animation\",\"Fantasy\"],\"year\":2009,\"imdbRating\":\"8.1\",\"runtime\":\"136 min\"}"));
    }
    @Test public void metadata()throws Exception{
        Film f=sample();assertEquals("Аниме",f.genres.get(0));
        assertEquals(136,f.minutes);assertEquals("мед",Film.fold(f.name));
        assertTrue(f.facts().contains("2 ч 16 мин"));
    }
    @Test public void homeFactsKeepOnlyGenreYearAndDuration()throws Exception{
        Film film=new Film(new JSONObject().put("id","spring").put("name","Весна")
            .put("genres",new JSONArray().put("Fantasy")).put("year",2019)
            .put("minutes",8).put("country","Netherlands"));
        assertEquals("Фэнтези\u20032019\u20038 мин",film.shortFacts());
        assertEquals(film.shortFacts()+"\u2003Нидерланды",film.facts());
        assertTrue(sample().facts().startsWith("IMDb 8,1\u2003"));
    }
    @Test public void missingFactsLeaveNoStraySeparators()throws Exception{
        JSONObject data=new JSONObject().put("id","x").put("name","X");
        assertEquals("",new Film(data).facts());
        assertEquals("2026",new Film(data.put("year",2026)).shortFacts());
        assertEquals("2026\u2003Сериал",new Film(data.put("type","series")).shortFacts());
    }
    @Test public void yearsShowOnlyChosenLimits(){
        Film.Filter filter=new Film.Filter();
        assertEquals("любой",filter.years());
        filter.start=2010;assertEquals("с 2010",filter.years());
        filter.end=2020;assertEquals("2010–2020",filter.years());
        filter.start=2020;assertEquals("2020",filter.years());
        filter.start=0;assertEquals("до 2020 включительно",filter.years());
    }
    private static boolean accepts(Film.Filter q,Film f,boolean watched,boolean available)throws JSONException{
        return !CatalogCore.filter(Collections.singletonList(f),q,0,false,x->watched,x->available).isEmpty();
    }
    @Test public void filterBoundaries()throws Exception{
        Film f=sample();Film.Filter q=new Film.Filter();
        q.start=2009;q.end=2009;q.rating=8;q.include.add("Фэнтези");q.yes.add("США");
        assertTrue(accepts(q,f,false,true));q.no.add("Япония");assertFalse(accepts(q,f,false,true));
        q.no.clear();q.start=2010;assertFalse(accepts(q,f,false,true));q.start=0;
        q.exclude.add("Мультфильм");assertFalse(accepts(q,f,false,true));
        q.exclude.clear();q.rating=9;assertFalse(accepts(q,f,false,true));
    }
    @Test public void libraryFilters()throws Exception{
        Film f=sample();Film.Filter q=new Film.Filter();q.ready=true;q.fresh=true;
        assertTrue(accepts(q,f,false,true));assertFalse(accepts(q,f,true,true));assertFalse(accepts(q,f,false,false));
    }
    @Test public void streamOrder(){
        Source p=new Source("https://example.com/film.mp4","1080p",1080,0);
        Source l=new Source("https://example.com/film.mp4","720p",720,0);
        Source t=new Source("https://example.com/film.torrent?palette=light","720p",720,0);
        assertTrue(t.torrent());assertEquals(l,Source.best(Arrays.asList(t,l,p),720));
        assertEquals(p,Source.best(Arrays.asList(t,l,p),2160));
        assertFalse(Source.accepts("http://a.example/film"));assertFalse(Source.accepts("file:///data/abc"));
    }
    @Test public void addon()throws Exception{
        List<Source> s=Source.unpack(new JSONObject("{\"streams\":[{\"url\":\"javascript:bad\"},{\"url\":\"https://example.org/a.m3u8\",\"name\":\"1080p\"},{\"infoHash\":\"0123456789012345678901234567890123456789\",\"fileIdx\":3}]}"));
        assertEquals(1,s.size());assertEquals(1080,s.get(0).height);
        assertFalse(Source.accepts("magnet:?xt=urn:btih:0123456789012345678901234567890123456789"));
        assertFalse(Source.accepts("https://example.org/a%2ETORRENT?token=123"));
        assertFalse(Source.accepts("torrent+content://docs/a"));
        assertFalse(Source.accepts("http://127.0.0.1:8090/stream/video.mp4"));
    }
    @Test public void times(){
        assertEquals("0:00",Luch.time(0));assertEquals("1:01:03",Luch.time(3663000));
    }
}
