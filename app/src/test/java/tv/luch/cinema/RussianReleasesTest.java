package tv.luch.cinema;

import org.junit.Test;
import org.json.*;
import java.util.*;
import static org.junit.Assert.*;

public class RussianReleasesTest {
    private JSONObject title()throws Exception{
        return new JSONObject("{'id':1535,'name':'Death Note','kind':'tv','status':'ongoing','aired_on':'2006-10-04','episodes':37,'episodes_aired':2}");
    }
    private JSONObject audio(int n)throws Exception{
        return new JSONObject("{'seriesId':2872,'type':'voiceRu','typeLang':'ru','typeKind':'voice','isActive':1,"+
            "'series':{'id':2872,'myAnimeListId':1535,'year':2006,'type':'tv','isActive':1,'isHentai':0},"+
            "'episode':{'seriesId':2872,'episodeType':'tv','isActive':1}}")
            .put("episodeId",100+n).put("episode",new JSONObject().put("seriesId",2872)
                .put("episodeType","tv").put("isActive",1).put("id",100+n).put("episodeInt",n));
    }
    @Test public void airedNotPlanned()throws Exception{
        for(String status:new String[]{"anons","unknown",""})
            assertNull(AnimeCatalog.parseTitle(title().put("status",status)));
        assertNull(AnimeCatalog.parseTitle(title().put("episodes_aired",1)));
        assertNotNull(AnimeCatalog.parseTitle(title()));
        assertNotNull(AnimeCatalog.parseTitle(title().put("status","released")));
        assertNull(AnimeCatalog.parseTitle(title().put("kind","movie")));
    }
    @Test public void separateActiveEpisodesOnly()throws Exception{
        Film f=AnimeCatalog.parseTitle(title());
        assertTrue(RussianReleases.confirmed(f,2872,new JSONArray().put(audio(2)).put(audio(1))));
        JSONObject trailer=audio(2),fraction=audio(2),other=audio(2);
        trailer.getJSONObject("episode").put("episodeType","preview");
        fraction.getJSONObject("episode").put("episodeInt",1.5);
        other.getJSONObject("series").put("myAnimeListId",1);
        for(JSONObject bad:new JSONObject[]{audio(1),audio(3),audio(2).put("isActive",0),audio(2).put("type","subRu"),
            audio(2).put("typeLang","uk"),audio(2).put("episodeId",57),trailer,fraction,other})
            assertFalse(RussianReleases.confirmed(f,2872,new JSONArray().put(audio(1)).put(bad)));
    }
    @Test public void singleFilmAndCache()throws Exception{
        Film f=AnimeCatalog.parseTitle(title().put("status","released").put("kind","movie"));
        JSONObject voice=audio(1);
        voice.getJSONObject("series").put("type","movie");
        voice.getJSONObject("episode").put("episodeType","movie");
        int[] requests={0};
        RussianReleases data=new RussianReleases(path->{
            requests[0]++;
            return new JSONArray().put(path.startsWith("series?")?voice.getJSONObject("series"):voice);
        });
        assertTrue(data.verify(f));assertTrue(data.verify(f));assertEquals(2,requests[0]);
    }
    @Test public void oneEpisodeWithHlsStillExcluded()throws Exception{
        JSONObject row=new JSONObject("{'id':7,'type':{'value':'TV'},'year':2026,'name':{'main':'Title'},'is_blocked_by_geo':false,'is_blocked_by_copyrights':false}");
        JSONObject episode=new JSONObject("{'release_id':7,'ordinal':1,'hls_480':'https://cdn.libria.fun/test.m3u8'}");
        assertNull(AniLiberty.latest(row.put("latest_episode",episode)));
        JSONObject release=new JSONObject("{'id':7,'members':[{'role':{'value':'voicing'}}]}").put("episodes",new JSONArray().put(episode));
        assertTrue(VideoSearch.films(Collections.singletonMap(7,row),new JSONArray().put(release)).isEmpty());
    }
    public static void main(String[] args)throws Exception{
        RussianReleases filter=new RussianReleases();
        for(String term:args){
            String url=AnimeBackup.url(false,0,0,new CatalogCore.Query(term,true),0,2026);
            String raw=new String(Luch.get(url,3*1024*1024),"UTF-8");
            List<Film> rows=AnimeBackup.parse(raw,AnimeCatalog.queryYear(term),"");
            int checked=0;
            for(Film f:rows){
                if(checked++>=3)break;
                System.out.println(f.name+" "+f.year+" RU="+filter.verify(f));
            }
        }
    }
}