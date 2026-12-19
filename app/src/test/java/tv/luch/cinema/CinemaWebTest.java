package tv.luch.cinema;

import org.junit.*;
import java.util.*;
import static org.junit.Assert.*;

public class CinemaWebTest {
    @Test public void synopsisUsesOnlyDistinctVisibleBlocks()throws Exception{
        Film film=CinemaWeb.parse(doc,new HashMap<>(),new HashMap<>()).get(0);
        String teaser="<div class='entity-desc-description'>Наступила ночь.</div>";
        String story="<div class='entity-desc-description'>Наступила ночь. Город спит.</div>";
        String end="<div class='entity-desc-description'>Рассвет.</div>";
        for(String body:new String[]{teaser+story,story+teaser,story+story,story}){
            assertEquals("Наступила ночь. Город спит.\n\nРассвет.",CinemaWeb.parseDetail(film,
                "<meta name='description' content='Наступила ночь.'>"+body+end).desc);
        }
        assertEquals("",CinemaWeb.parseDetail(film,"<meta name='description' content='Текст'>").desc);
    }
    @Test public void episodeNumbersAndNames()throws Exception{
        Map<Integer,String> rows=CinemaWeb.parseEpisodes(
            "<a class=entity-episode-link data-episode=3><span class=entity-episode-name>Финал</span></a>"+
            "<a class=entity-episode-link data-episode=01></a><a class=entity-episode-link data-episode=1></a>");
        assertEquals(Arrays.asList(1,3),new ArrayList<>(rows.keySet()));
        assertEquals("Серия 1",rows.get(1));
        assertEquals("Финал",rows.get(3));
    }
    String doc="<form class=filters><select name=country><option value=country-ssha>США</option></select>"+
        "<select name=genre><option value=genre-drama>драма</option></select></form>"+
        "<ul class=results><li class=results-item-wrap><meta itemprop=image content='https://img.example.org/image.jpg'>"+
        "<a class=results-item href='/movies/sample'><div class=results-item-title>Фильм</div>"+
        "<span class=results-item-rating>7.5</span><span class=results-item-year>1985</span></a></li></ul>";
    @Test public void releasesOnlyMatchExactTitleYearAndType()throws Exception{
        List<Film> page=CinemaWeb.parse(doc,new HashMap<>(),new HashMap<>());
        Film movie=new Film("{'id':'"+CatalogContract.FEED+"-movie-1','year':1985,'name':'Фильм'}");
        Film merged=ReleaseFeed.match(movie,page);
        assertEquals(movie.id,merged.id);
        assertEquals(page.get(0).poster,merged.poster);
        assertNull(ReleaseFeed.match(new Film("{'id':'other','name':'Фильм','year':1986}"),page));
        assertNull(ReleaseFeed.match(new Film("{'id':'other','name':'Фильм','year':1985,'type':'series'}"),page));
        assertNull(ReleaseFeed.match(new Film("{'id':'other','name':'Фильм 2','year':1985}"),page));
    }
    @Test public void websiteOrder()throws Exception{
        String a=doc.substring(doc.indexOf("<li"),doc.indexOf("</ul>"));
        String b=a.replace("/movies/sample","/tvseries/second").replace("Фильм","Актёр");
        List<Film> page=CinemaWeb.parse("<ul class=results>"+a+b+"</ul>",new HashMap<>(),new HashMap<>());
        assertEquals(2,page.size());
        assertEquals("Фильм",page.get(0).name);
        assertEquals("Актёр",page.get(1).name);
        assertTrue(page.get(1).series);
    }
    @Test public void noResultsIsNotANetworkFailure()throws Exception{
        String page="<main><div class='results-not-found'>По запросу «327» ничего не найдено</div></main>";
        assertTrue(CinemaWeb.parse(page,new HashMap<>(),new HashMap<>()).isEmpty());
        assertThrows(java.io.IOException.class,()->CinemaWeb.parse("<h1>Сервис недоступен</h1>",new HashMap<>(),new HashMap<>()));
    }
    @Test public void appOnlyGetsPublicTitle(){
        assertEquals(CinemaWeb.BASE+"/movies/odin-doma",CinemaWeb.titlePage(CinemaWeb.BASE+"/movies/odin-doma?test=1#video"));
        assertEquals(CinemaWeb.BASE+"/tvseries/sample",CinemaWeb.titlePage(CinemaWeb.BASE+"/tvseries/sample/season-3"));
        assertEquals("",CinemaWeb.titlePage("https://e1."+CatalogContract.WEB+".plus/movies/embed/example"));
        assertEquals("",CinemaWeb.titlePage("https://w1."+CatalogContract.WEB+".plus.evil.example/movies/film"));
        assertEquals("",CinemaWeb.titlePage("file:///data/local/tmp/test.mp4"));
        assertEquals("",CinemaWeb.titlePage(null));
    }
    @Test public void publicPage(){
        assertEquals("https://w1."+CatalogContract.WEB+".im/movies/odin-doma",CinemaWeb.modern(CinemaWeb.BASE+"/movies/odin-doma?test=1#video"));
        assertEquals("https://w1."+CatalogContract.WEB+".im/tvseries/sample",CinemaWeb.modern(CinemaWeb.BASE+"/tvseries/sample/season-2"));
        assertEquals("",CinemaWeb.modern(CinemaWeb.BASE+"/movies/embed/a"));
        assertEquals("",CinemaWeb.modern("https://w1."+CatalogContract.WEB+".im.example.org/movies/film"));
    }
    @Test public void keepEpisodeWithService(){
        String film=CatalogContract.WEB+"/tvseries/example";
        assertEquals("tt1234567:3:8",CinemaWeb.serviceId("tt1234567",film,film+":3:8",true));
        assertEquals("",CinemaWeb.serviceId("tt1234567",film,film,true));
        assertEquals("",CinemaWeb.serviceId("tt1234567",film,"other:3:8",true));
        assertEquals("",CinemaWeb.serviceId("tt1234567",film,film+":0:8",true));
        assertEquals("",CinemaWeb.serviceId("../movies",film,film,false));
        assertEquals("tt1234567",CinemaWeb.serviceId("tt1234567",film,film,false));
    }
    @Test public void originalTitle() throws Exception{
        Film f=CinemaWeb.parse(doc,new HashMap<>(),new HashMap<>()).get(0);
        assertEquals(f.name,CinemaWeb.original(f));
        Film info=CinemaWeb.parseDetail(f,"<div itemprop='alternateName'>English Title</div>");
        assertEquals("English Title",CinemaWeb.original(info));
    }
    @Test public void domain(){
        assertTrue(CinemaWeb.allowed("https://w140."+CatalogContract.WEB+".plus/tvseries/sample/season-2"));
        assertTrue(CinemaWeb.allowed("https://e1."+CatalogContract.WEB+".plus/movies/embed/example"));
        assertFalse(CinemaWeb.allowed("javascript:alert()"));assertFalse(CinemaWeb.allowed("http://w140."+CatalogContract.WEB+".plus/movies/x"));
        assertFalse(CinemaWeb.allowed("https://w140."+CatalogContract.WEB+".plus.example.org/movies/etc"));
        assertFalse(CinemaWeb.allowed("https://w140."+CatalogContract.WEB+".plus@x.com/movies/a"));
        assertFalse(CinemaWeb.allowed("https://w140."+CatalogContract.WEB+".plus/movies/%2f.."));
        assertFalse(CinemaWeb.mediaUrl("content://anything"));assertFalse(CinemaWeb.mediaUrl("https://127.0.0.1/test"));
        assertFalse(CinemaWeb.mediaUrl("https://localhost/test"));
        assertFalse(CinemaWeb.mediaUrl("https://name:password@example.org/video"));
        assertTrue(CinemaWeb.mediaUrl("https://cdn.example.org/public/movie.mp4?a=b&c=d"));
    }
    @Test public void listingAndFilters()throws Exception{
        Map<String,String> g=new HashMap<>(),c=new HashMap<>();
        List<Film> list=CinemaWeb.parse(doc,g,c);
        Film f=list.get(0);assertEquals(1,list.size());assertEquals(1985,f.year);
        assertEquals(7.5,f.rating,.001);assertTrue(f.facts().startsWith("Кино"));
        Film.Filter filter=new Film.Filter();
        filter.include.add("Драма");filter.yes.add("США");filter.rating=7;
        assertEquals("/filter/genre-drama/country-ssha/rating-7",CinemaWeb.filters(filter,g,c));
        assertFalse(CatalogCore.filter(list,filter,0,true,x->false,x->false).isEmpty());
        filter.start=2000;
        assertTrue(CatalogCore.filter(list,filter,0,true,x->false,x->false).isEmpty());
        assertTrue(CinemaWeb.parse(doc.replace("/movies/sample","//invalid.example/"),g,c).isEmpty());
    }
    @Test public void detail()throws Exception{
        Film f=CinemaWeb.parse(doc,new HashMap<>(),new HashMap<>()).get(0);
        Film item=CinemaWeb.parseDetail(f,"<div class=entity-desc-description>Сюжет</div><span itemprop=genre>драма</span>"+
        "<meta itemprop=duration content='PT112M'><a href='/movies/filter/country-ssha'>США</a>"+
        "<video poster='https://img.example.org/a.jpg'></video><link itemprop=embedUrl href='https://other.example/'>");
        assertEquals("Сюжет",item.desc);assertEquals(112,item.minutes);assertEquals("США",item.country);
        assertEquals("Драма",item.genres.get(0));assertEquals("",item.embed);
    }
    @Test public void runtimeFromIsoDuration()throws Exception{
        Film f=CinemaWeb.parse(doc,new HashMap<>(),new HashMap<>()).get(0);
        Film item=CinemaWeb.parseDetail(f,"<meta itemprop=duration content='PT1H30M'>");
        assertEquals(90,item.minutes);
    }
    @Test public void series()throws Exception{
        Film f=CinemaWeb.parse(doc.replace("/movies/","/tvseries/"),new HashMap<>(),new HashMap<>()).get(0);
        assertTrue(f.series);
        String body="<a class=entity-season href='/tvseries/sample/season-1'>1</a><a class=entity-season href='/movies/x'>2</a>";
        Film season=CinemaWeb.parseDetail(f,body);
        assertEquals(1,new org.json.JSONObject(season.json).getJSONArray("seasons").length());
    }
}
