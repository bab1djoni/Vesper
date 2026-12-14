package tv.luch.cinema;

import org.junit.*;
import java.util.*;
import static org.junit.Assert.*;

public class ZonaTest {
    @Test public void synopsisUsesOnlyDistinctVisibleBlocks(){
        String teaser="<div class='entity-desc-description'>Наступила ночь.</div>";
        String story="<div class='entity-desc-description'>Наступила ночь. Город спит.</div>";
        String end="<div class='entity-desc-description'>Рассвет.</div>";
        for(String body:new String[]{teaser+story,story+teaser,story+story,story}){
            assertEquals("Наступила ночь. Город спит.\n\nРассвет.",Zona.synopsis(
                org.jsoup.Jsoup.parse("<meta name='description' content='Наступила ночь.'>"+body+end)));
        }
        assertEquals("",Zona.synopsis(org.jsoup.Jsoup.parse("<meta name='description' content='Текст'>")));
    }
    String doc="<form class=filters><select name=country><option value=country-ssha>США</option></select>"+
        "<select name=genre><option value=genre-drama>драма</option></select></form>"+
        "<ul class=results><li class=results-item-wrap><meta itemprop=image content='https://img.example.org/image.jpg'>"+
        "<a class=results-item href='/movies/sample'><div class=results-item-title>Фильм</div>"+
        "<span class=results-item-rating>7.5</span><span class=results-item-year>1985</span></a></li></ul>";
    @Test public void releasesOnlyMatchExactTitleYearAndType()throws Exception{
        List<Film> page=Zona.parse(doc,new HashMap<>(),new HashMap<>());
        Film movie=new Film("{'id':'num-movie-1','year':1985,'name':'Фильм'}");
        Film merged=NumReleases.match(movie,page);
        assertEquals(movie.id,merged.id);
        assertEquals(page.get(0).poster,merged.poster);
        assertNull(NumReleases.match(new Film("{'id':'other','name':'Фильм','year':1986}"),page));
        assertNull(NumReleases.match(new Film("{'id':'other','name':'Фильм','year':1985,'type':'series'}"),page));
        assertNull(NumReleases.match(new Film("{'id':'other','name':'Фильм 2','year':1985}"),page));
    }
    @Test public void websiteOrder()throws Exception{
        String a=doc.substring(doc.indexOf("<li"),doc.indexOf("</ul>"));
        String b=a.replace("/movies/sample","/tvseries/second").replace("Фильм","Актёр");
        List<Film> page=Zona.parse("<ul class=results>"+a+b+"</ul>",new HashMap<>(),new HashMap<>());
        assertEquals(2,page.size());
        assertEquals("Фильм",page.get(0).name);
        assertEquals("Актёр",page.get(1).name);
        assertTrue(page.get(1).series);
    }
    @Test public void noResultsIsNotANetworkFailure()throws Exception{
        String page="<main><div class='results-not-found'>По запросу «327» ничего не найдено</div></main>";
        assertTrue(Zona.parse(page,new HashMap<>(),new HashMap<>()).isEmpty());
        assertThrows(java.io.IOException.class,()->Zona.parse("<h1>Сервис недоступен</h1>",new HashMap<>(),new HashMap<>()));
    }
    @Test public void appOnlyGetsPublicTitle(){
        assertEquals(Zona.BASE+"/movies/odin-doma",Zona.titlePage(Zona.BASE+"/movies/odin-doma?test=1#video"));
        assertEquals(Zona.BASE+"/tvseries/sample",Zona.titlePage(Zona.BASE+"/tvseries/sample/season-3"));
        assertEquals("",Zona.titlePage("https://e1.zona.plus/movies/embed/example"));
        assertEquals("",Zona.titlePage("https://w1.zona.plus.evil.example/movies/film"));
        assertEquals("",Zona.titlePage("file:///data/local/tmp/test.mp4"));
        assertEquals("",Zona.titlePage(null));
    }
    @Test public void publicPage(){
        assertEquals("https://w1.zona.im/movies/odin-doma",Zona.modern(Zona.BASE+"/movies/odin-doma?test=1#video"));
        assertEquals("https://w1.zona.im/tvseries/sample",Zona.modern(Zona.BASE+"/tvseries/sample/season-2"));
        assertEquals("",Zona.modern(Zona.BASE+"/movies/embed/a"));
        assertEquals("",Zona.modern("https://w1.zona.im.example.org/movies/film"));
    }
    @Test public void keepEpisodeWithService(){
        String film="zona/tvseries/example";
        assertEquals("tt1234567:3:8",Zona.serviceId("tt1234567",film,film+":3:8",true));
        assertEquals("",Zona.serviceId("tt1234567",film,film,true));
        assertEquals("",Zona.serviceId("tt1234567",film,"other:3:8",true));
        assertEquals("",Zona.serviceId("tt1234567",film,film+":0:8",true));
        assertEquals("",Zona.serviceId("../movies",film,film,false));
        assertEquals("tt1234567",Zona.serviceId("tt1234567",film,film,false));
    }
    @Test public void originalTitle() throws Exception{
        Film f=Zona.parse(doc,new HashMap<>(),new HashMap<>()).get(0);
        assertEquals(f.name,Zona.original(f));
        Film info=Zona.parseDetail(f,"<div itemprop='alternateName'>English Title</div>");
        assertEquals("English Title",Zona.original(info));
    }
    @Test public void domain(){
        assertTrue(Zona.allowed("https://w140.zona.plus/tvseries/sample/season-2"));
        assertTrue(Zona.allowed("https://e1.zona.plus/movies/embed/example"));
        assertFalse(Zona.allowed("javascript:alert()"));assertFalse(Zona.allowed("http://w140.zona.plus/movies/x"));
        assertFalse(Zona.allowed("https://w140.zona.plus.example.org/movies/etc"));
        assertFalse(Zona.allowed("https://w140.zona.plus@x.com/movies/a"));
        assertFalse(Zona.allowed("https://w140.zona.plus/movies/%2f.."));
        assertFalse(Zona.mediaUrl("content://anything"));assertFalse(Zona.mediaUrl("https://127.0.0.1/test"));
        assertFalse(Zona.mediaUrl("https://localhost/test"));
        assertFalse(Zona.mediaUrl("https://name:password@example.org/video"));
        assertTrue(Zona.mediaUrl("https://cdn.example.org/public/movie.mp4?a=b&c=d"));
    }
    @Test public void listingAndFilters()throws Exception{
        Map<String,String> g=new HashMap<>(),c=new HashMap<>();
        List<Film> list=Zona.parse(doc,g,c);
        Film f=list.get(0);assertEquals(1,list.size());assertEquals(1985,f.year);
        assertEquals(7.5,f.rating,.001);assertTrue(f.facts().startsWith("Zona"));
        Film.Filter filter=new Film.Filter();
        filter.include.add("Драма");filter.yes.add("США");filter.rating=7;
        assertEquals("/filter/genre-drama/country-ssha/rating-7",Zona.filters(filter,g,c));
        assertTrue(filter.test(f,false,false,true));filter.start=2000;assertFalse(filter.test(f,false,false,true));
        assertTrue(Zona.parse(doc.replace("/movies/sample","//invalid.example/"),g,c).isEmpty());
    }
    @Test public void detail()throws Exception{
        Film f=Zona.parse(doc,new HashMap<>(),new HashMap<>()).get(0);
        Film item=Zona.parseDetail(f,"<div class=entity-desc-description>Сюжет</div><span itemprop=genre>драма</span>"+
        "<meta itemprop=duration content='PT112M'><a href='/movies/filter/country-ssha'>США</a>"+
        "<video poster='https://img.example.org/a.jpg'></video><link itemprop=embedUrl href='https://other.example/'>");
        assertEquals("Сюжет",item.desc);assertEquals(112,item.minutes);assertEquals("США",item.country);
        assertEquals("Драма",item.genres.get(0));assertEquals("",item.embed);
    }
    @Test public void series()throws Exception{
        Film f=Zona.parse(doc.replace("/movies/","/tvseries/"),new HashMap<>(),new HashMap<>()).get(0);
        assertTrue(f.series);
        String body="<a class=entity-season href='/tvseries/sample/season-1'>1</a><a class=entity-season href='/movies/x'>2</a>";
        Film season=Zona.parseDetail(f,body);
        assertEquals(1,new org.json.JSONObject(season.json).getJSONArray("seasons").length());
    }
}
