package tv.luch.cinema;

import org.junit.Test;
import org.json.*;
import java.util.*;
import static org.junit.Assert.*;

public class AnimeCatalogTest {
    private JSONObject death()throws Exception{
        return new JSONObject("{'id':1535,'name':'Death Note','russian':'Тетрадь смерти','kind':'tv','status':'released','aired_on':'2006-10-04','episodes':37,'image':{'original':'/system/animes/original/1535.jpg?1711947446'}}");
    }
    private JSONObject release()throws Exception{
        return new JSONObject("{'id':99,'year':2006,'name':{'main':'Тетрадь смерти','english':'Death Note'},'shikimori':{'id':1535},'type':{'value':'TV'},'is_blocked_by_geo':false,'is_blocked_by_copyrights':false}");
    }
    private JSONObject ep(int n)throws Exception{
        return new JSONObject().put("ordinal",n).put("release_id",99)
            .put("hls_480","https://cache.libria.fun/a.m3u8?temporary=yes")
            .put("hls_1080","https://cache.libria.fun/b.m3u8?temporary=yes")
            .put("hls_720","https://cache.libria.fun.example.com/c.m3u8");
    }
    @Test public void searchAndCollections()throws Exception{
        assertTrue(AnimeCatalog.page(true,0,1).contains("kind=tv&page=2"));
        assertTrue(AnimeCatalog.page(false,1,0).contains("kind=movie&status=released"));
        assertTrue(AnimeCatalog.page(true,1,0).contains("status=ongoing"));
        assertTrue(AnimeCatalog.page(true,3,0).contains("/latest?limit=28&page=1"));
        assertTrue(AnimeCatalog.searchUrl("Death Note 2006").contains("Death%20Note&"));
        assertTrue(AnimeCatalog.searchUrl("Тетрадь смерти").contains("%D0%A2"));
        assertTrue(AnimeCatalog.searchUrl("A&B").contains("A%26B"));
    }
    @Test public void archiveYearSearchIsNotATitle()throws Exception{
        assertEquals(2005,AnimeCatalog.queryYear(" 2005 "));
        assertEquals(2005,AnimeCatalog.queryYear("Ария 2005"));
        assertTrue(AnimeCatalog.searchUrl("2005").contains("season=2005&order=popularity"));
        assertFalse(AnimeCatalog.searchUrl("2005").contains("search="));
        assertTrue(AnimeCatalog.searchUrl("86").contains("search=86"));
        JSONArray rows=new JSONArray().put(death()).put(death().put("id",477)
            .put("russian","Ария").put("aired_on","2005-10-06"));
        List<Film> old=AnimeCatalog.parse(rows.toString(),false,2005);
        assertEquals(1,old.size());assertEquals("Ария",old.get(0).name);
    }
    @Test public void seriesRunsAndArt()throws Exception{
        Film f=AnimeCatalog.parseTitle(death());
        assertTrue(f.series);assertEquals(2006,f.year);assertEquals(37,AnimeCatalog.value(f,"episodes"));
        assertEquals(1,AnimeCatalog.value(f,"season"));
        assertEquals("Death Note",CinemaWeb.original(f));
        assertEquals("https://shikimori.io/system/animes/original/1535.jpg",f.poster);
        assertTrue(CoverCache.publicImage(f.poster));
        String path="/uploads/poster/animes/1535/main_alt-5e0687e9cc73c52696a235efdb7cb75e.jpeg";
        JSONObject updated=death().put("image",new JSONObject().put("original",path));
        assertTrue(CoverCache.publicImage(AnimeCatalog.parseTitle(updated).poster));
        assertEquals("",AnimeCatalog.parseTitle(updated.put("id",999)).poster);
        assertEquals("",AnimeCatalog.parseTitle(death().put("image",new JSONObject().put("original","https://other.invalid/img.jpg"))).poster);
        assertNull(AnimeCatalog.parseTitle(death().put("status","anons")));
        assertNull(AnimeCatalog.parseTitle(death().put("rating","rx")));
        Film next=AnimeCatalog.parseTitle(death().put("status","ongoing").put("episodes_aired",3));
        assertEquals(3,AnimeCatalog.value(next,"episodes"));
        assertEquals(2,AnimeCatalog.season("Example 2nd Season"));
        assertEquals(3,AnimeCatalog.season("Аниме 3 сезон"));
    }
    @Test public void sameIdIsNotEnoughForLiveActionFilm()throws Exception{
        Film f=AnimeCatalog.parseTitle(death());
        assertTrue(AniLiberty.same(f,release()));
        assertFalse(AniLiberty.same(f,release().put("type",new JSONObject().put("value","MOVIE")).put("year",2017)));
        assertFalse(AniLiberty.same(f,release().put("year",2017)));
        assertFalse(AniLiberty.same(f,release().put("is_blocked_by_copyrights",true)));
        assertFalse(AniLiberty.same(f,release().put("is_blocked_by_geo",true)));
        assertFalse(AniLiberty.same(f,release().put("shikimori",new JSONObject().put("id",1))));
    }
    @Test public void onlyExactEpisodeAndTrustedVideo()throws Exception{
        Film f=AnimeCatalog.parseTitle(death());
        StreamTarget target=StreamTarget.of(f,f.id+":1:2");
        assertTrue(AniLiberty.episode(target,release().put("episodes",new JSONArray().put(ep(1)))).isEmpty());
        List<Source> rows=AniLiberty.episode(target,release().put("episodes",new JSONArray().put(ep(1)).put(ep(2))));
        assertEquals(2,rows.size());assertEquals(1080,rows.get(0).height);assertEquals(480,rows.get(1).height);
        assertTrue(AniLiberty.episode(target,release().put("episodes",new JSONArray().put(ep(2)).put(ep(2)))).isEmpty());
        for(String url:new String[]{"http://cache.libria.fun/x.m3u8","https://example.net/x.m3u8","https://cache.libria.fun@other.net/x.m3u8","https://cache.libria.fun/x.mp4"})
            assertFalse(AniLiberty.video(url));
    }
    @Test public void latestHasNoStreamLinksInHistory()throws Exception{
        JSONObject row=release().put("latest_episode",ep(9));
        Film f=AniLiberty.latest(row);
        assertNotNull(f);assertEquals(9,AnimeCatalog.value(f,"episodes"));
        assertFalse(f.json.contains("temporary"));assertFalse(f.json.contains("m3u8"));
        assertNull(AniLiberty.latest(row.put("is_blocked_by_geo",true)));
    }
    @Test public void mergedGroupsAndOriginalLabel()throws Exception{
        JSONArray rows=new JSONArray();
        for(String studio:new String[]{"Mega-Anime","МегаАниме","Russian (Mega-Anime)","СВ-Дубль",""}){
            String id="local_"+String.valueOf((char)('a'+rows.length())).repeat(43);
            rows.put(new JSONObject().put("id",id).put("provider","RuTor").put("title","Название").put("height",1080)
                .put("audio","Русская озвучка").put("studios",new JSONArray().put(studio).put(studio).put("https://invalid")));
        }
        List<RemoteStreams.Result> results=RemoteStreams.results(new JSONObject().put("results",rows),new HashMap<>());
        List<AnimeVoices.Group> groups=AnimeVoices.groups(results);
        assertEquals(5,results.size());assertEquals(2,groups.size());
        assertEquals(3,groups.get(0).releases.size());
        assertEquals("МегаАниме",AnimeVoices.track(results.get(1),"Mega-Anime"));
        assertTrue(RussianAudio.sameStudio("Mega-Anime","МегаАниме, AAC 150"));
        assertTrue(RussianAudio.sameStudio("Mega-Anime","2x2 / Mega-Anime"));
        assertTrue(RussianAudio.sameStudio("2x2 Mega-Anime","2x2 / Mega-Anime"));
        assertFalse(RussianAudio.sameStudio("Mega-Anime","QTV / Kharkiv"));
        assertFalse(RussianAudio.sameStudio("СВ-Дубль","Mega-Anime"));
        assertEquals("",AnimeVoices.key("Russian audio 2.0"));
        assertEquals("",AnimeVoices.key("Аудио 5.1"));
        assertEquals("2x2",AnimeVoices.key("2x2"));
        assertTrue(groups.get(0).hint().contains("1080p"));
    }
    @Test public void studioMirSenuAndActorLabelsAreRecognizedWithoutBareMir()throws Exception{
        assertEquals(AnimeVoices.key("TSM"),AnimeVoices.key("Студия МИР"));
        assertEquals(AnimeVoices.key("TSM"),AnimeVoices.key("Творческая студия МИР"));
        assertEquals("Студия МИР",AnimeVoices.display("Творческая студия МИР"));
        assertNotEquals(AnimeVoices.key("Студия МИР"),AnimeVoices.key("Мир"));
        assertNotEquals(AnimeVoices.key("Студия МИР"),AnimeVoices.key("Мирный"));
        assertEquals("Мир",AnimeVoices.display("Мир"));
        assertEquals(AnimeVoices.key("SENU"),AnimeVoices.key("Onibaku"));
        assertEquals(AnimeVoices.key("SENU"),AnimeVoices.key("Onibaku Group"));
        assertEquals("SENU",AnimeVoices.display("Onibaku Group"));
        assertNotEquals(AnimeVoices.key("SENU"),AnimeVoices.key("SENU 2"));
        assertTrue(RussianAudio.sameStudio("TSM","Студия МИР"));
        assertTrue(RussianAudio.sameStudio("TSM","Творческая студия МИР"));
        assertTrue(RussianAudio.sameStudio("SENU","Onibaku Group"));
        assertFalse(RussianAudio.sameStudio("SENU","Onibaku Group 2"));
        assertFalse(RussianAudio.sameStudio("Студия МИР","Мир"));

        JSONObject senu=new JSONObject().put("id","local_"+"p".repeat(43)).put("provider","SENU")
            .put("title","Название").put("height",1080).put("audio","Русская озвучка")
            .put("studios",new JSONArray().put("SENU"));
        JSONObject tsm=new JSONObject().put("id","local_"+"q".repeat(43)).put("provider","RuTor")
            .put("title","Название").put("height",1080).put("audio","Русская озвучка")
            .put("studios",new JSONArray().put("TSM"));
        JSONObject mir=new JSONObject().put("id","local_"+"r".repeat(43)).put("provider","RuTor")
            .put("title","Название").put("height",1080).put("audio","Русская озвучка")
            .put("studios",new JSONArray().put("Творческая студия МИР"));
        JSONObject plain=new JSONObject().put("id","local_"+"s".repeat(43)).put("provider","RuTor")
            .put("title","Название").put("height",1080).put("audio","Русская озвучка")
            .put("studios",new JSONArray().put("Мир"));
        JSONArray rows=new JSONArray().put(senu).put(tsm).put(mir).put(plain);
        Map<String,JSONObject> localRows=new HashMap<>();
        List<RemoteStreams.Result> results=RemoteStreams.results(new JSONObject().put("results",rows),localRows);
        assertEquals(4,results.size());
        assertEquals("SENU",results.get(0).provider);
        assertEquals("SENU",results.get(0).studios.get(0));
        assertTrue(localRows.containsKey(results.get(0).id));

        List<AnimeVoices.Group> groups=AnimeVoices.groups(results);
        Map<String,Integer> sizes=new HashMap<>();
        for(AnimeVoices.Group group:groups)sizes.put(group.name,group.releases.size());
        assertEquals(Integer.valueOf(2),sizes.get("Студия МИР"));
        assertEquals(Integer.valueOf(1),sizes.get("SENU"));
        assertEquals(Integer.valueOf(1),sizes.get("Мир"));
        // Provider SENU knows the studio from the page; its real Russian track may
        // be labelled with actor names, so no synthetic studio goes to the selector.
        assertEquals("",AnimeVoices.track(results.get(0),"SENU"));
        assertEquals("TSM",AnimeVoices.track(results.get(1),"Студия МИР"));
        assertEquals("Творческая студия МИР",AnimeVoices.track(results.get(2),"Студия МИР"));
        assertEquals("Мир",AnimeVoices.track(results.get(3),"Мир"));
    }
    @Test public void animeFlagIsLocalOnly()throws Exception{
        RemoteStreams.Query q=new RemoteStreams.Query("Тетрадь смерти","Death Note",2006,1,37,true,true);
        assertTrue(q.localJson().getBoolean("anime"));
        assertFalse(q.json().has("anime"));
        assertFalse(new RemoteStreams.Query("Фильм","Movie",2006,0,0,false).localJson().has("anime"));
    }
}
