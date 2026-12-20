package tv.luch.cinema;

import java.util.*;
import org.json.*;
import org.junit.Test;
import static org.junit.Assert.*;

public class CatalogCoreTest {
    @Test public void querySeparatesOnlyAValidReleaseYear(){
        assertEquals("Бегущий по лезвию 2049",new CatalogCore.Query("Бегущий по лезвию 2049",false).title);
        assertEquals("1917",new CatalogCore.Query("1917 2019",false).title);
        assertEquals(2021,new CatalogCore.Query("Дюна ( 2021 )",false).year);
        assertEquals(1917,new CatalogCore.Query("1917",true).year);
    }
    private static Film film(String id,String title,int year,double rating)throws JSONException{
        return new Film(new JSONObject().put("id",id).put("name",title)
                .put("year",year).put("imdbRating",rating));
    }

    @Test public void stableSortAndFilterPreserveNativeObjects()throws Exception{
        Film a=film("a","Буква",2012,7),b=film("b","Аист",2013,7),c=film("c","Дом",2010,9);
        List<Film> source=Arrays.asList(a,b,c);
        Film.Filter filter=new Film.Filter();
        assertEquals(Arrays.asList(b,a,c),CatalogCore.filter(source,filter,1,false,f->false,f->false));
        assertEquals(Arrays.asList(c,a,b),CatalogCore.filter(source,filter,2,false,f->false,f->false));
        filter.start=2011;
        filter.fresh=true;
        Film.Filter copy=filter.snapshot();
        filter.start=2014;
        assertEquals(Arrays.asList(b,a),CatalogCore.filter(source,copy,3,false,f->false,f->false));
        assertEquals(Collections.singletonList(b),CatalogCore.filter(source,copy,3,false,f->f==a,f->false));
    }

    @Test public void animePagesUseIdsOnly()throws Exception{
        Film a=film("anime-12","Лес",2021,7),b=film("anime-13","Лес",2021,7);
        assertEquals(Arrays.asList(a,b),CombinedCatalog.unique(Arrays.asList(a,b,a)));
    }

    @Test public void failedPageCanBeRetriedWithoutLosingTheFocusedSlot()throws Exception{
        List<Film> releases=new ArrayList<>();
        for(int i=0;i<20;i++)releases.add(film("f"+i,"Лес "+i,2021,7));
        CombinedCatalog shown=new CombinedCatalog();
        shown.supplement(releases);
        shown.appendExtras(false);
        Film primary=film("web","Лес 3",2021,9);
        CombinedCatalog abandoned=new CombinedCatalog(shown);
        assertTrue(abandoned.primaryPage(Collections.singletonList(primary)));
        abandoned.appendExtras(true);
        assertEquals(releases.subList(0,7),shown.items());
        CombinedCatalog retry=new CombinedCatalog(shown);
        assertTrue(retry.primaryPage(Collections.singletonList(primary)));
        retry.appendExtras(false);
        assertSame(primary,retry.items().get(3));
        assertEquals(releases.subList(7,14),retry.items().subList(7,14));
    }

    @Test public void serverGenreFilterStillAppliesToSupplementaryReleases()throws Exception{
        Film web=film("web","Лес",2021,7),extra=film("num-movie-22","Небо",2021,9);
        Film.Filter filter=new Film.Filter();
        filter.include.add("Драма");
        List<Film> rows=CatalogCore.filter(Arrays.asList(web,extra),filter,0,true,f->false,f->false);
        assertEquals(Collections.singletonList(web),rows);
    }

    @Test public void malformedPositionsCannotSelectAnotherFilm()throws Exception{
        List<Film> source=Arrays.asList(film("test","Лес",2021,7),film("web","Лес",2021,7));
        for(String invalid:new String[]{"[-1]","[2]","[0,0]","[4294967296]","[0.4]","[\"0\"]"}){
            JSONObject reply=new JSONObject().put("indices",new JSONArray(invalid));
            assertThrows(JSONException.class,()->CatalogCore.select(source,reply));
        }
    }
}
