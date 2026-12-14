package tv.luch.cinema;

import java.util.*;
import java.io.IOException;
import org.json.*;
import org.junit.Test;
import static org.junit.Assert.*;

public class SameBandTest {
    private static final String PAGE="/anime/7-example.html";
    private static final String FRAME="/v/play/Example.html";
    private static final String LIST="/v/list/Example_list.txt";
    private static final String SEARCH="<a class='info' href='"+SameBand.SITE+PAGE+"'><div class='info-title'>Остров: очень далеко отсюда</div>"
            +"<div>Аниме, 2023 г.</div></a>";
    private static final String SHOW="<h1>Остров: очень далеко отсюда</h1><small class='infocontent'>Example</small>"
            +"<div class='first-info'><span>2023</span><span>Аниме</span></div>"
            +"<div><strong>Озвучка:</strong></div><div>Дубляж</div>"
            +"<div id='player'><iframe src='"+FRAME+"'></iframe></div>";
    private static final String STREAM="[720p]/v/anime/Example/Example - 02 RUS_720p/Example - 02 RUS_r720p.m3u8";
    private static final String HD="[1080p]/v/anime/Example/Example - 02_RUS_0/index.m3u8";
    private static StreamTarget target()throws Exception{
        Film f=new Film("{'id':'anime-7','name':'Очень далеко отсюда остров','original':'Example','type':'series','year':2023}");
        return StreamTarget.of(f,"anime-7:1:2");
    }
    private static JSONObject row(String file)throws Exception{
        return new JSONObject().put("title","<div>24:00</div>Серия 02").put("file",file);
    }
    @Test public void searchVerifiesCardAndReturnsPlayableQualityInDescendingOrder()throws Exception{
        String rows=new JSONArray().put(row(STREAM+","+HD)).toString();
        List<String> calls=new ArrayList<>();
        SameBand band=new SameBand(path->{
            calls.add(path);
            if(path.startsWith("/index.php?do=search&"))return SEARCH;
            if(PAGE.equals(path))return SHOW;
            if(FRAME.equals(path))return "file: \""+LIST+"\"";
            if(LIST.equals(path))return rows;
            throw new IOException();
        });
        List<Source> found=band.resolve(target());
        assertEquals(2,found.size());
        assertEquals(1080,found.get(0).height);
        assertEquals(720,found.get(1).height);
        for(Source s:found){assertTrue(SameBand.video(s.uri));assertFalse(s.uri.contains(" "));}
        assertEquals(2,band.resolve(target()).size());
        assertEquals(4,calls.size());
        band.clear();
        assertEquals(2,band.resolve(target()).size());
        assertEquals(8,calls.size());
    }
    @Test public void mismatchedAmbiguousAndExternalCardsAreIgnored()throws Exception{
        Film f=target().film;
        assertEquals("",SameBand.page(f,SEARCH.replace("2023","2024")));
        assertEquals("",SameBand.page(f,SEARCH.replace("Остров","Остров 2")));
        assertEquals("",SameBand.page(f,SEARCH.replace(SameBand.SITE,"https://outside.invalid")));
        assertEquals("",SameBand.page(f,SEARCH+SEARCH.replace("7-example","8-example")));
        assertEquals("",SameBand.frame(f,SHOW.replace("2023","2024")));
        assertEquals("",SameBand.frame(f,SHOW.replace(">Example<",">Example 2<")));
        assertEquals("",SameBand.frame(f,SHOW.replace("Дубляж","Субтитры")));
        assertEquals("",SameBand.frame(f,SHOW.replace(FRAME,"//outside.invalid"+FRAME)));
    }
    @Test public void neverMixesEpisodesVoicesOrOrigins()throws Exception{
        String rows=new JSONArray().put(row(HD)).toString();
        assertEquals(1,SameBand.options(2,rows.replace("02_RUS","02  RUS")).size());
        assertTrue(SameBand.options(1,rows).isEmpty());
        assertTrue(SameBand.options(2,new JSONArray().put(row(HD)).put(row(STREAM)).toString()).isEmpty());
        for(String bad:new String[]{"02_JPN","03_RUS","02_RUS/..","02_RUS%2f"})
            assertTrue(SameBand.options(2,rows.replace("02_RUS",bad)).isEmpty());
        for(String bad:new String[]{"https://outside.invalid/v/anime/a.m3u8",SameBand.SITE+"/v/anime/../file.m3u8",
                SameBand.SITE+"/v/anime/%2e%2e/file.m3u8",SameBand.SITE+"/v/anime/a?file.m3u8"})
            assertFalse(SameBand.video(bad));
    }
}
