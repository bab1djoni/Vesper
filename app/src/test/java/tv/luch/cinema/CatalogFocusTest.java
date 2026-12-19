package tv.luch.cinema;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import org.json.JSONObject;
import org.junit.Test;
import static org.junit.Assert.*;

public class CatalogFocusTest {
    @Test public void threeScreensAheadAndOnlyWhileMovingForward(){
        assertFalse(Main.nearEnd(20,17,60,14));
        assertTrue(Main.nearEnd(20,18,60,14));
        assertTrue(Main.nearEnd(22,2,20,14));
        assertFalse(Main.nearEnd(19,55,60,14));
        assertFalse(Main.nearEnd(21,59,60,14));
        assertFalse(Main.nearEnd(20,0,0,14));
    }
    @Test public void openCatalogIsNotAnExactTotal(){
        assertEquals("1–14  ·  Загружено 60",Main.pageCount(1,14,30,60,true));
        assertEquals("15–18 из 18",Main.pageCount(15,4,18,60,false));
        assertEquals("",Main.pageCount(1,0,0,60,true));
    }
    private Film film(String id,String title,boolean series) throws Exception {
        return new Film(new JSONObject().put("id",id).put("name",title)
            .put("type",series?"series":"movie"));
    }

    @Test public void exactMatchWinsRegardlessOfResponseOrder() throws Exception {
        Film film=film("f","Interstellar",false), series=film("s","Interstellar Ella",true);
        Film documentary=film("d","The Science of Interstellar",false);
        for(boolean seriesFirst:new boolean[]{true,false}){
            ArrayList<Film> hits=new ArrayList<>(Arrays.asList(documentary,film));
            hits.add(seriesFirst?0:2,series);
            List<Film> ranked=CombinedCatalog.search(Collections.emptyList(),hits," INTERSTELLAR ");
            assertEquals(Arrays.asList(film,documentary,series),ranked);
        }
    }

    @Test public void exactSeriesAndFoldedRussianTitles() throws Exception {
        Film series=film("s","Мёд",true), movie=film("f","Медовый месяц",false);
        List<Film> hits=Arrays.asList(movie,series);
        assertSame(series,CombinedCatalog.search(Collections.emptyList(),hits,"мед").get(0));
    }

    @Test public void stableSelectionSurvivesReorderAndDistinguishesNamesakes() throws Exception {
        Film first=film("01","Одиссея",false), second=film("02","Одиссея",false);
        List<Film> hits=new ArrayList<>(Arrays.asList(first,second));
        assertEquals(1,Main.indexOf(hits,second.id));
        Collections.reverse(hits);
        assertEquals(0,Main.indexOf(hits,second.id));
        hits.remove(second);
        assertEquals(-1,Main.indexOf(hits,second.id));
    }

    @Test public void resettingSelectionIsLocalAndRetainsSortAndFilters(){
        Main.Section films=new Main.Section(), search=new Main.Section();
        search.id="query-selection";search.slot=8;
        films.id="last";films.onCover=true;films.action="sort";films.slot=6;films.page=4;
        films.filter.rating=7;films.sort=2;
        films.resetPosition();
        assertEquals("",films.id);assertEquals("",films.action);assertFalse(films.onCover);
        assertEquals(0,films.page);assertEquals(0,films.slot);
        assertEquals(2,films.sort);assertEquals(7,films.filter.rating);
        assertEquals("query-selection",search.id);assertEquals(8,search.slot);
    }
}
