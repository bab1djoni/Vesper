package tv.luch.cinema;

import java.util.*;
import org.json.*;
import org.junit.Test;
import static org.junit.Assert.*;

public class VideoSearchTest {
    private static JSONObject row()throws Exception{
        return new JSONObject("{'id':9651,'year':2005,'shikimori':{'id':477},'type':{'value':'TV'},"+
            "'name':{'main':'Ария','english':'Aria the Animation'},'is_blocked_by_geo':false,'is_blocked_by_copyrights':false}");
    }
    private static JSONObject release(int... episodes)throws Exception{
        JSONObject data=new JSONObject("{'id':9651,'members':[{'role':{'value':'voicing'}}]}");
        JSONArray items=new JSONArray();
        for(int n:episodes)items.put(new JSONObject().put("release_id",9651).put("ordinal",n)
            .put("hls_720","https://cdn.libria.fun/test.m3u8"));
        return data.put("episodes",items);
    }
    private static int episodes(JSONObject release)throws JSONException{
        return CatalogCore.call("anime.episodes",new JSONObject()
            .put("tv",true).put("body",release)).getInt("episodes");
    }
    private static JSONArray searchRows(JSONArray data,String query,int year)throws JSONException{
        JSONArray groups=VideoSearch.batches(data,query,year,false);
        if(groups.length()==0)return new JSONArray();
        assertEquals(1,groups.length());
        return VideoSearch.candidates(data,groups.getJSONObject(0));
    }
    @Test public void excludesUnrelatedTitlesOtherYearsAndBlockedReleases()throws Exception{
        JSONObject first=row();
        JSONArray data=new JSONArray().put(first).put(row().put("id",9).put("year",2006));
        assertEquals(1,searchRows(data,"Ария",2005).length());
        assertEquals(2,searchRows(data,"Aria",0).length());
        assertTrue(searchRows(data,"Тетрадь смерти",0).length()==0);
        assertTrue(searchRows(data,"",2007).length()==0);
        first.put("is_blocked_by_geo",true);
        assertTrue(searchRows(data,"",2005).length()==0);
        first.put("is_blocked_by_geo",false).put("is_blocked_by_copyrights",true);
        assertTrue(searchRows(data,"",2005).length()==0);
    }
    @Test public void checksEachEpisodeAndRequiresVoicing()throws Exception{
        assertEquals(2,episodes(release(2,1)));
        assertEquals(0,episodes(release(1,3)));
        assertEquals(0,episodes(release(1,1)));
        assertEquals(0,episodes(release(1).put("members",new JSONArray())));
        JSONObject data=release(1,2);
        JSONObject second=data.getJSONArray("episodes").getJSONObject(1);
        second.put("release_id",5);
        assertEquals(0,episodes(data));
        second.put("release_id",9651).put("hls_720","https://libria.fun.example.org/v.m3u8");
        assertEquals(0,episodes(data));
        second.put("hls_720","http://cdn.libria.fun/v.m3u8");
        assertEquals(0,episodes(data));
        second.put("hls_1080","https://cdn.libria.fun/v.m3u8").put("ordinal",2.5);
        assertEquals(0,episodes(data));
    }
    @Test public void mergesByIdAndNeverPersistsPlaybackLinks()throws Exception{
        JSONObject source=row();
        JSONArray rows=searchRows(new JSONArray().put(source),"Ария",2005);
        JSONArray batch=new JSONArray().put(release(1).put("id",500)).put(release(1,2));
        Film f=VideoSearch.films(rows,batch,false).get(0);
        assertEquals("anime-477",f.id);
        assertEquals(9651,AnimeCatalog.value(f,"liberty"));
        assertEquals(477,AnimeCatalog.value(f,"shiki"));
        assertEquals(2,AnimeCatalog.value(f,"episodes"));
        assertFalse(f.json.contains("m3u8"));
        source.getJSONObject("type").put("value","MOVIE");
        source.remove("shikimori");
        assertTrue(VideoSearch.films(rows,batch,false).isEmpty());
        Film movie=VideoSearch.films(rows,new JSONArray().put(release(1)),false).get(0);
        assertEquals("anime-lib-9651",movie.id);
        assertFalse(movie.series);
        assertEquals(0,AnimeCatalog.value(movie,"shiki"));
    }
    @Test public void searchFilterAndResolveNextEpisodeWithoutPlayback()throws Exception{
        String binary=System.getenv("VESPER_TEST_ENGINE");
        org.junit.Assume.assumeTrue("1".equals(System.getenv("VESPER_LIVE"))&&binary!=null&&!binary.isEmpty());
        List<Film> hits=VideoSearch.search(new CatalogCore.Query("Магическая битва 2020",true));
        Film.Filter filter=new Film.Filter();
        filter.start=filter.end=2020;
        List<Film> results=CatalogCore.filter(hits,filter,0,false,f->false,f->false);
        Film card=results.stream().filter(f->f.id.equals("anime-40748")).findFirst().orElseThrow();
        assertTrue(card.series);
        assertFalse(card.json.contains(".m3u8"));
        StreamTarget first=StreamTarget.of(card,card.id+":1:1");
        StreamTarget next=StreamTarget.of(card,AnimeRoute.nextEpisode(first));
        assertEquals(2,next.episode);
        AniLiberty online=new AniLiberty(new ProviderSession.Pool(()->new ProcessBuilder(binary,"session-v1").start()));
        Source selected=Source.best(online.resolve(next),1080);
        assertNotNull(selected);
        assertTrue(AniLiberty.video(selected.uri));
    }

    // Explicit, optional live smoke test. Unit tests above never access the network.
    public static void main(String[] args)throws Exception{
        for(String term:args){
            long start=System.nanoTime();
            List<Film> films=VideoSearch.search(new CatalogCore.Query(term,true));
            System.out.println(term+" "+(System.nanoTime()-start)/1000000+" ms, "+films.size());
            for(Film f:films)System.out.println(f.id+" "+f.name+" "+f.year+" "+AnimeCatalog.value(f,"episodes"));
        }
    }
}
