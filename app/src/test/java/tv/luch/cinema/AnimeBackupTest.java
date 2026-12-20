package tv.luch.cinema;

import org.junit.Test;
import org.json.*;
import java.util.List;
import static org.junit.Assert.*;

public class AnimeBackupTest {
    private JSONObject row()throws Exception{
        return new JSONObject("{'id':2872,'myAnimeListId':1535,'type':'tv','year':2006,'titles':{'ru':'Тетрадь смерти','romaji':'Death Note'},'isActive':1,'isHentai':0,'numberOfEpisodes':37,'myAnimeListScore':8.6,'posterUrl':'https://smotret-anime.org/posters/2872.15367113274.jpg','url':'https://discard.invalid/player'}");
    }
    private List<Film> parse(int year,String kind,JSONObject... rows)throws Exception{
        JSONArray list=new JSONArray();
        for(JSONObject row:rows)list.put(row);
        return AnimeBackup.parse(new JSONObject().put("data",list).toString(),year,kind);
    }
    @Test public void backupKeepsBookmarksButNoPlayerLinks()throws Exception{
        List<Film> rows=parse(2006,"",row(),row());
        assertEquals(1,rows.size());Film f=rows.get(0);
        assertEquals("anime-1535",f.id);assertEquals("Death Note",CinemaWeb.original(f));
        assertEquals(37,AnimeCatalog.value(f,"episodes"));
        assertTrue(CoverCache.publicImage(f.poster));
        assertFalse(f.json.contains("discard"));
        assertEquals("",parse(0,"tv",row().put("posterUrl","https://smotret-anime.org/posters/21.345.jpg")).get(0).poster);
        assertFalse(CoverCache.publicImage("https://smotret-anime.org/posters/2872.314.jpg?url=1"));
    }
    @Test public void rejectsWrongYearUnknownIdentityAndAdultResults()throws Exception{
        assertTrue(parse(2005,"",row()).isEmpty());
        assertTrue(parse(0,"movie",row()).isEmpty());
        assertTrue(parse(0,"",row().put("isHentai",1),row().put("isActive",0),row().put("myAnimeListId",0)).isEmpty());
    }
    @Test public void ongoingCountsReleasedEpisodesOnly()throws Exception{
        JSONObject r=row().put("isAiring",1).put("episodes",new JSONArray("[{'seriesId':2872,'episodeType':'tv','episodeInt':3,'isActive':1},{'seriesId':2872,'episodeType':'preview','episodeInt':4,'isActive':1}]"));
        assertEquals(3,AnimeCatalog.value(parse(0,"tv",r).get(0),"episodes"));
    }
    @Test public void backupSearchAndPaging()throws Exception{
        String year=AnimeBackup.url(false,0,0,new CatalogCore.Query("2005",true),0,2026);
        assertTrue(year.contains("year=2005"));assertFalse(year.contains("query="));
        assertTrue(AnimeBackup.url(false,0,0,new CatalogCore.Query("Death Note 2006",true),0,2026).contains("query=Death%20Note&year=2006"));
        assertTrue(AnimeBackup.url(false,0,0,new CatalogCore.Query("Ария (2005)",true),0,2026).contains("&year=2005"));
        assertTrue(AnimeBackup.url(true,0,1,null,2005,2026).endsWith("type=tv&year=2005&limit=28&offset=28"));
        assertTrue(AnimeBackup.url(true,1,0,null,0,2026).contains("isAiring=1"));
        assertTrue(AnimeBackup.url(false,1,0,null,0,2026).contains("type=movie&isAiring=0&year=2026"));
    }
}
