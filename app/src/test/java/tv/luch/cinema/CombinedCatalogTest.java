package tv.luch.cinema;

import java.util.*;
import org.json.JSONObject;
import org.junit.Test;
import static org.junit.Assert.*;

public class CombinedCatalogTest {
    private Film film(String id,String name,int year,boolean series) throws Exception {
        return new Film(new JSONObject().put("id",id).put("name",name).put("year",year)
            .put("type",series?"series":"movie"));
    }

    @Test public void searchKeepsPrimaryAndPreservesRemakesAndSeries() throws Exception {
        Film main=film("a","Ёлки — 2",2011,false),extra=film("b","ЕЛКИ: 2",2011,false);
        Film remake=film("c","Елки 2",2025,false),series=film("d","Елки 2",2011,true);
        List<Film> result=CombinedCatalog.search(Arrays.asList(main,main),
            Arrays.asList(series,extra,remake,remake),"Елки 2");
        assertEquals(Arrays.asList(main,remake,series),result);
        assertEquals(0,CombinedCatalog.indexByKey(result,CombinedCatalog.key(extra)));
    }

    @Test public void missingYearOnlyDeduplicatesById() throws Exception {
        Film a=film("a","Остров",0,false),b=film("b","Остров",0,false);
        assertEquals(Arrays.asList(a,b),CombinedCatalog.search(Collections.singletonList(a),
            Arrays.asList(a,b),"Остров"));
    }

    @Test public void laterPageUpgradesInPlaceAndRepeatEndsPaging() throws Exception {
        CombinedCatalog c=new CombinedCatalog();
        Film a=film("a","А",2002,false),b=film("b","Б",2002,false),main=film("web","Б",2002,false);
        c.supplement(Arrays.asList(a,b));
        c.appendExtras(false);
        assertTrue(c.primaryPage(Collections.singletonList(main)));
        assertFalse(c.primaryPage(Collections.singletonList(main)));
        assertEquals(Arrays.asList(a,main),c.items());
    }

    @Test public void quotaCountsOnlyNewTitlesAndFallbackDrainsFeed() throws Exception {
        List<Film> feed=new ArrayList<>();
        for(int i=0;i<12;i++)feed.add(film("f"+i,"Фильм "+i,2000,false));
        CombinedCatalog c=new CombinedCatalog();
        c.primaryPage(feed.subList(0,1));
        c.supplement(feed);
        c.appendExtras(false);
        assertEquals(feed.subList(0,8),c.items());
        c.appendExtras(true);
        assertEquals(feed,c.items());
        assertEquals(feed,CombinedCatalog.search(Collections.emptyList(),feed,"Фильм"));
    }
}
