package tv.luch.cinema;

import java.io.IOException;
import java.util.*;
import java.util.concurrent.*;
import java.util.concurrent.atomic.AtomicInteger;
import org.json.*;
import org.junit.Test;
import static org.junit.Assert.*;

public class StudioMirTest {
    // Shortened live responses captured 2026-12-15 from studiomir.club and api.studiomir.club.
    private static final String CARD_107 =
        "<div class='ani-bl'><span class='prev-ep-bl'>9 из ??</span><span class='prev-status-bl w'>В работе</span>"+
        "<a href='/anime/107-hotaru-no-yomeiri' class='m-ani-ti'><h2>Свадьба светлячков</h2></a><p>Романтика</p></div>";
    private static final String CARD_102 =
        "<div class='ani-bl'><span class='prev-ep-bl'>13 из 13</span><span class='prev-status-bl e'>Завершено</span>"+
        "<a href='/anime/102-nijusseiki-denki-mokuroku-eureka-evrika' class='m-ani-ti'><h2>История электричества в двадцатом веке</h2></a><p>Драма</p></div>";
    private static final String PAGE_107 = """
        <!DOCTYPE html>
        <html lang="ru">
        <head><title>Творческая студия МИР - Свадьба светлячков</title></head>
        <body>
        <div class="content-ani-full">
          <div class="ani-full-info">
            <h2 class="ani-full-name-ru">Свадьба светлячков</h2>
            <span class="ani-full-name-alt">Firefly Wedding<br>ホタルの嫁入り</span>
            <span class="ani-full-info-con"><b>Год: </b>2026</span>
            <span class="ani-full-info-con"><b>Статус: </b>В работе</span>
            <span class="ani-full-info-con"><b>Серии: </b>9 из ?</span>
            <span class="ani-full-info-con"><b>Жанры: </b>Романтика</span>
            <span class="ani-full-info-con"><b>Студия: </b>David Production</span>
          </div>
          <div id="tsmp" class="ani-full-pl-var" style="display: block;"></div>
          <script>
            plInst = new Playerjs({
              id: "tsmp",
              file: [
                {"title":"Трейлер 1","file":"[720p]https://nero.studiomir.club/animes/vids/encoded/107/30001/hls/720/88db96c5fff0dc2e1ace900e1f84b582_720.m3u8,[1080p]https://nero.studiomir.club/animes/vids/encoded/107/30001/hls/1080/88db96c5fff0dc2e1ace900e1f84b582_1080.m3u8","poster":"https://nero.studiomir.club/animes/posters/107/30001/cover_6aab18a69a5b8.webp"},
                {"title":"Серия 1","file":"[720p]https://nero.studiomir.club/animes/vids/encoded/107/1/hls/720/5a5f39420a561bb06589089f62bc57ac_720.m3u8,[1080p]https://nero.studiomir.club/animes/vids/encoded/107/1/hls/1080/5a5f39420a561bb06589089f62bc57ac_1080.m3u8","poster":"https://nero.studiomir.club/animes/posters/107/1/cover_6aca4bc8cdbe5.webp"},
                {"title":"Серия 2","file":"[720p]https://nero.studiomir.club/animes/vids/encoded/107/2/hls/720/070cb4c10efb65ceff705ba370d3d0be_720.m3u8,[1080p]https://nero.studiomir.club/animes/vids/encoded/107/2/hls/1080/070cb4c10efb65ceff705ba370d3d0be_1080.m3u8","poster":"https://nero.studiomir.club/animes/posters/107/2/cover_6ad28f789bcde.webp"}
              ]
            });
          </script>
        </div>
        </body>
        </html>
        """;
    private static final String PAGE_102 = """
        <!DOCTYPE html>
        <html lang="ru">
        <body>
        <h2 class="ani-full-name-ru">История электричества в двадцатом веке</h2>
        <span class="ani-full-name-alt">Sparks of Tomorrow<br>二十世紀電氣目録-ユーレカ・エヴリカ-</span>
        <span class="ani-full-info-con"><b>Год: </b>2026</span>
        <span class="ani-full-info-con"><b>Серии: </b>13 из 13</span>
        <div id="tsmp"></div>
        <script>
        new Playerjs({id: "tsmp", file: [
          {"title":"Серия 1","file":"[720p]https://nero.studiomir.club/animes/vids/encoded/102/1/hls/720/4941d20942302d2cec04f96ccab6e698_720.m3u8,[1080p]https://nero.studiomir.club/animes/vids/encoded/102/1/hls/1080/4941d20942302d2cec04f96ccab6e698_1080.m3u8,[2160p]https://nero.studiomir.club/animes/vids/encoded/102/1/hls/4k/489e21d7bacb676ff1f290cbe4c3809a_4k.m3u8"}
        ]});
        </script>
        </body>
        </html>
        """;
    private static final String PATH_107="/anime/107-hotaru-no-yomeiri";
    private static final String PATH_102="/anime/102-nijusseiki-denki-mokuroku-eureka-evrika";
    private static final String HLS_107_2_720="https://nero.studiomir.club/animes/vids/encoded/107/2/hls/720/070cb4c10efb65ceff705ba370d3d0be_720.m3u8";
    private static final String HLS_107_2_1080="https://nero.studiomir.club/animes/vids/encoded/107/2/hls/1080/070cb4c10efb65ceff705ba370d3d0be_1080.m3u8";

    private static final class Fake implements StudioMir.Reader {
        final List<String> calls=new ArrayList<>();
        final Map<String,String> pages=new LinkedHashMap<>();
        String search="";
        Fake search(String body){search=body;return this;}
        Fake page(String path,String html){pages.put(path,html);return this;}
        @Override public String post(String form)throws IOException{
            calls.add("POST "+form);
            if(search==null)throw new IOException("offline");
            return search;
        }
        @Override public String get(String path)throws IOException{
            calls.add("GET "+path);
            String html=pages.get(path);
            if(html==null)throw new IOException("missing page");
            return html;
        }
    }

    private static String search(String... cards){
        try{
            return new JSONObject().put("content",String.join("",cards)).put("pagination","").toString();
        }catch(JSONException bad){
            throw new IllegalStateException(bad);
        }
    }
    private static Film film(int shiki,String name,String original,int year,int season)throws Exception{
        return new Film(new JSONObject().put("id","anime-"+shiki).put("name",name).put("original",original)
            .put("type","series").put("year",year).put("season",season).put("shiki",shiki).toString());
    }
    private static Film film107()throws Exception{
        return film(63293,"Свадьба светлячков","Hotaru no Yomeiri",2026,1);
    }
    private static Film film102()throws Exception{
        return film(62856,"История электричества в двадцатом веке","Sparks of Tomorrow",2026,1);
    }
    private static StreamTarget target(Film film,int season,int episode){
        StreamTarget target=StreamTarget.of(film,film.id+":"+season+":"+episode);
        assertNotNull(target);
        return target;
    }
    private static Fake live107()throws Exception{
        return new Fake().search(search(CARD_107)).page(PATH_107,PAGE_107);
    }

    @Test public void resolvesRealEpisodeCachesAndClears()throws Exception{
        Fake fake=live107();
        StudioMir mir=new StudioMir(fake);
        List<Source> found=mir.resolve(target(film107(),1,2));
        assertEquals(2,found.size());
        assertEquals(1080,found.get(0).height);
        assertEquals("1080p",found.get(0).label);
        assertEquals(HLS_107_2_1080,found.get(0).uri);
        assertEquals(720,found.get(1).height);
        assertEquals("720p",found.get(1).label);
        assertEquals(HLS_107_2_720,found.get(1).uri);
        for(Source source:found){
            assertTrue(StudioMir.video(source.uri));
            assertFalse(source.torrent());
            assertTrue(source.uri.startsWith("https://nero.studiomir.club/"));
            assertTrue(source.uri.endsWith(".m3u8"));
        }
        assertEquals(2,fake.calls.size());
        assertEquals("POST "+StudioMir.form("Свадьба светлячков"),fake.calls.get(0));
        assertTrue(fake.calls.get(0).contains("aniSeName="));
        assertTrue(fake.calls.get(0).endsWith("&filters=&page=1&scrWdt=1920"));
        assertFalse(fake.calls.get(0).contains("UsrATkn"));
        assertEquals("GET "+PATH_107,fake.calls.get(1));

        assertEquals(2,mir.resolve(target(film107(),1,2)).size());
        assertEquals(2,fake.calls.size());
        mir.clear();
        assertEquals(2,mir.resolve(target(film107(),1,2)).size());
        assertEquals(4,fake.calls.size());
    }

    @Test public void keepsTrailersOutAndResolves4kDirectHls()throws Exception{
        Fake fake=new Fake().search(search(CARD_102)).page(PATH_102,PAGE_102);
        List<Source> found=new StudioMir(fake).resolve(target(film102(),1,1));
        assertEquals(3,found.size());
        assertEquals(2160,found.get(0).height);
        assertEquals("2160p",found.get(0).label);
        assertEquals("https://nero.studiomir.club/animes/vids/encoded/102/1/hls/4k/489e21d7bacb676ff1f290cbe4c3809a_4k.m3u8",found.get(0).uri);
        assertEquals(1080,found.get(1).height);
        assertEquals(720,found.get(2).height);
        for(Source source:found)assertTrue(StudioMir.video(source.uri));

        Fake live=live107();
        StudioMir mir=new StudioMir(live);
        List<Source> episode1=mir.resolve(target(film107(),1,1));
        assertEquals(2,episode1.size());
        for(Source source:episode1){
            assertTrue(source.uri.contains("/encoded/107/1/hls/"));
            assertFalse(source.uri.contains("/30001/"));
        }
        assertTrue(mir.resolve(target(film107(),1,9)).isEmpty());

        String onlyTrailer=PAGE_107.replace("\"title\":\"Серия 1\"","\"title\":\"Трейлер 2\"")
            .replace("\"title\":\"Серия 2\"","\"title\":\"Трейлер 3\"");
        Fake trailers=new Fake().search(search(CARD_107)).page(PATH_107,onlyTrailer);
        assertTrue(new StudioMir(trailers).resolve(target(film107(),1,1)).isEmpty());
    }

    @Test public void strictlyMatchesTitleYearSeasonTypeAndRussianDub()throws Exception{
        StudioMir titleMismatch=new StudioMir(live107());
        assertTrue(titleMismatch.resolve(target(film(63293,"Свадьба светлячков 2","Firefly Wedding Season 2",2026,2),2,2)).isEmpty());

        Fake yearFake=live107();
        assertTrue(new StudioMir(yearFake).resolve(target(film(63293,"Свадьба светлячков","Hotaru no Yomeiri",2025,1),1,2)).isEmpty());
        assertEquals(4,yearFake.calls.size());

        Fake seasonFake=new Fake().search(search(CARD_107)).page(PATH_107,PAGE_107);
        assertTrue(new StudioMir(seasonFake).resolve(target(film107(),2,2)).isEmpty());
        assertTrue(seasonFake.calls.isEmpty());
        Film second=film(63293,"Свадьба светлячков","Hotaru no Yomeiri Season 2",2026,2);
        assertTrue(new StudioMir(live107()).resolve(target(second,2,2)).isEmpty());

        Fake originalFake=live107();
        Film english=film(63293,"Firefly Wedding","Firefly Wedding",2026,1);
        assertEquals(2,new StudioMir(originalFake).resolve(target(english,1,2)).size());

        Film movie=new Film(new JSONObject().put("id","anime-107").put("name","Свадьба светлячков")
            .put("original","Hotaru no Yomeiri").put("type","movie").put("year",2026).toString());
        StreamTarget filmTarget=StreamTarget.of(movie,"anime-107");
        assertNotNull(filmTarget);
        Fake movieFake=live107();
        assertTrue(new StudioMir(movieFake).resolve(filmTarget).isEmpty());
        assertTrue(movieFake.calls.isEmpty());

        String subtitles=PAGE_107.replace("<div id=\"tsmp\"",
            "<span class=\"ani-full-info-con\"><b>Озвучка: </b>Субтитры</span><div id=\"tsmp\"");
        Fake subFake=new Fake().search(search(CARD_107)).page(PATH_107,subtitles);
        assertTrue(new StudioMir(subFake).resolve(target(film107(),1,2)).isEmpty());

        String strongSubtitles=PAGE_107.replace("<div id=\"tsmp\"",
            "<div><strong>Озвучка:</strong></div><div>Субтитры</div><div id=\"tsmp\"");
        Fake strongFake=new Fake().search(search(CARD_107)).page(PATH_107,strongSubtitles);
        assertTrue(new StudioMir(strongFake).resolve(target(film107(),1,2)).isEmpty());

        String loginWall="<html lang=\"ru\"><body><h1 class=\"ani-title\">Просматривать данную страницу могут только авторизованные пользователи.</h1></body></html>";
        Fake wallFake=new Fake().search(search(CARD_107)).page(PATH_107,loginWall);
        assertTrue(new StudioMir(wallFake).resolve(target(film107(),1,2)).isEmpty());

        String otherCard="<div class='ani-bl'><a href='/anime/108-cyberpunk-edgerunners-2' class='m-ani-ti'><h2>Свадьба светлячков</h2></a></div>";
        Fake ambiguous=new Fake().search(search(CARD_107,otherCard)).page(PATH_107,PAGE_107)
            .page("/anime/108-cyberpunk-edgerunners-2",PAGE_107);
        assertTrue(new StudioMir(ambiguous).resolve(target(film107(),1,2)).isEmpty());
    }

    @Test public void searchFallsBackToOriginalButStopsOnAValidPage()throws Exception{
        final List<String> calls=new ArrayList<>();
        StudioMir.Reader reader=new StudioMir.Reader(){
            @Override public String post(String form)throws IOException{
                calls.add(form);
                return form.equals(StudioMir.form("Неизвестное название"))?search():search(CARD_107);
            }
            @Override public String get(String path)throws IOException{
                calls.add(path);
                return PAGE_107;
            }
        };
        Film film=film(63293,"Неизвестное название","Firefly Wedding",2026,1);
        List<Source> found=new StudioMir(reader).resolve(target(film,1,2));
        assertEquals(2,found.size());
        assertEquals(3,calls.size());
        assertEquals(StudioMir.form("Неизвестное название"),calls.get(0));
        assertEquals(StudioMir.form("Firefly Wedding"),calls.get(1));
        assertEquals(PATH_107,calls.get(2));
        assertEquals("aniSeName=Firefly%20Wedding&filters=&page=1&scrWdt=1920",StudioMir.form("Firefly Wedding"));

        Fake fake=live107();
        StudioMir mir=new StudioMir(fake);
        Film old=film(63293,"Свадьба светлячков","Another Original",2026,1);
        assertTrue(mir.resolve(target(old,1,9)).isEmpty());
        assertEquals(2,fake.calls.size());
        assertTrue(mir.resolve(target(old,1,9)).isEmpty());
        assertEquals(4,fake.calls.size());
    }

    @Test public void allowlistAcceptsOnlyOwnDirectHlsAndRejectsUnsafeShapes()throws Exception{
        String hash="070cb4c10efb65ceff705ba370d3d0be";
        String prefix="https://nero.studiomir.club/animes/vids/encoded/107/2/hls/";
        String h720=HLS_107_2_720,h1080=HLS_107_2_1080;
        String h4k="https://nero.studiomir.club/animes/vids/encoded/102/1/hls/4k/489e21d7bacb676ff1f290cbe4c3809a_4k.m3u8";
        assertTrue(StudioMir.video(h720));
        assertTrue(StudioMir.video(h1080));
        assertTrue(StudioMir.video(h4k));
        assertTrue(StudioMir.video(h720,107));
        assertFalse(StudioMir.video(h720,108));
        assertFalse(StudioMir.video(h720,0));
        for(String bad:new String[]{
            null,"",h720+"\n"," "+h720,"http://nero.studiomir.club/animes/vids/encoded/107/2/hls/720/"+hash+"_720.m3u8",
            "https://outside.invalid/animes/vids/encoded/107/2/hls/720/"+hash+"_720.m3u8",
            "https://nero.studiomir.club.evil.invalid/animes/vids/encoded/107/2/hls/720/"+hash+"_720.m3u8",
            "https://nero.studiomir.club@evil.invalid/animes/vids/encoded/107/2/hls/720/"+hash+"_720.m3u8",
            "https://user@nero.studiomir.club/animes/vids/encoded/107/2/hls/720/"+hash+"_720.m3u8",
            "https://nero.studiomir.club:443/animes/vids/encoded/107/2/hls/720/"+hash+"_720.m3u8",
            "https://NERO.studiomir.club/animes/vids/encoded/107/2/hls/720/"+hash+"_720.m3u8",
            h720+"?token=1",h720+"#fragment",h720+"/",h720.replace(".m3u8",".MP4"),
            prefix+"1080/"+hash+"_720.m3u8",prefix+"720/"+hash+"_1080.m3u8",
            prefix+"4k/"+hash+"_2160.m3u8",prefix+"2160/"+hash+"_2160.m3u8",
            prefix+"480/"+hash+"_480.m3u8",prefix+"720/"+hash.toUpperCase()+"_720.m3u8",
            prefix+"720/"+hash.substring(1)+"_720.m3u8",prefix+"720/"+hash+"0_720.m3u8",
            prefix+"720/"+"g".repeat(32)+"_720.m3u8",
            "https://nero.studiomir.club/animes/vids/encoded/0/2/hls/720/"+hash+"_720.m3u8",
            "https://nero.studiomir.club/animes/vids/encoded/107/0/hls/720/"+hash+"_720.m3u8",
            "https://nero.studiomir.club/animes/vids/encoded/107/2/hls/720/../"+hash+"_720.m3u8",
            "https://nero.studiomir.club/animes/vids/encoded/107/2/hls/720/%2e%2e/"+hash+"_720.m3u8",
            "https://nero.studiomir.club/animes/vids/encoded/107/2/hls/720/"+hash+"_720.m3u8 "
        })assertFalse(String.valueOf(bad),StudioMir.video(bad));

        String external=PAGE_107.replace(h1080,"https://outside.invalid/"+hash+"_1080.m3u8");
        List<Source> left=StudioMir.options(107,2,external);
        assertEquals(1,left.size());
        assertEquals(720,left.get(0).height);
        String foreignCopy=PAGE_107.replace("/encoded/107/","/encoded/108/");
        assertTrue(StudioMir.options(107,2,foreignCopy).isEmpty());
        assertEquals(2,StudioMir.options(108,2,foreignCopy).size());
        String swapped=PAGE_107.replace("[1080p]"+h1080,"[720p]"+h1080);
        assertEquals(1,StudioMir.options(107,2,swapped).size());
        String junk=PAGE_107.replace(HLS_107_2_720,HLS_107_2_720+","+"[1080p]https://outside.invalid/a.m3u8");
        assertEquals(2,StudioMir.options(107,2,junk).size());
    }

    @Test public void rejectsMalformedOversizedAndForeignInputs()throws Exception{
        String path107=PATH_107;
        assertTrue(StudioMir.options(107,2,null).isEmpty());
        assertTrue(StudioMir.options(107,2,"").isEmpty());
        assertTrue(StudioMir.options(107,2,PAGE_107+" ".repeat(StudioMir.MAX_PAGE)).isEmpty());
        assertTrue(StudioMir.options(107,2,PAGE_107.replace("new Playerjs","new Something")).isEmpty());
        assertTrue(StudioMir.options(107,2,PAGE_107.replace("id: \"tsmp\"","id: \"other\"")).isEmpty());
        assertTrue(StudioMir.options(107,2,PAGE_107.replace("file: [","file: [not-json,")).isEmpty());
        assertTrue(StudioMir.options(107,2,PAGE_107+"<script>new Playerjs({id:\"tsmp\",file:[]});</script>").isEmpty());
        assertTrue(StudioMir.options(107,2,PAGE_107.replace("\"title\":\"Серия 1\"","\"title\":\"Серия 2\"")).isEmpty());
        for(String badTitle:new String[]{"Серия 2 (спешл)","Серия 2.1","Трейлер 2","Episode 2","Серия 0","Серия 10000","Спешл 2"}){
            String mutated=PAGE_107.replace("\"title\":\"Серия 2\"","\"title\":\""+badTitle+"\"");
            assertTrue(badTitle,StudioMir.options(107,2,mutated).isEmpty());
        }
        assertEquals(2,StudioMir.options(107,2,PAGE_107.replace("\"title\":\"Серия 2\"","\"title\":\"Серия 02\"")).size());

        JSONArray many=new JSONArray();
        for(int i=0;i<501;i++)many.put(new JSONObject().put("title","Трейлер 1").put("file","x"));
        String flood="<script>new Playerjs({id:\"tsmp\",file:"+many+"});</script>";
        assertTrue(StudioMir.options(107,2,flood).isEmpty());

        Fake badJson=new Fake().search("not json").page(path107,PAGE_107);
        assertTrue(new StudioMir(badJson).resolve(target(film107(),1,2)).isEmpty());
        assertEquals(1,badJson.calls.size());

        Fake tooBig=new Fake().search("x".repeat(StudioMir.MAX_SEARCH+1)).page(path107,PAGE_107);
        assertTrue(new StudioMir(tooBig).resolve(target(film107(),1,2)).isEmpty());
        assertEquals(1,tooBig.calls.size());

        Fake hugePage=new Fake().search(search(CARD_107)).page(path107,PAGE_107+" ".repeat(StudioMir.MAX_PAGE));
        assertTrue(new StudioMir(hugePage).resolve(target(film107(),1,2)).isEmpty());

        String externalCard="<a href='https://outside.invalid/anime/107-hotaru-no-yomeiri' class='m-ani-ti'><h2>Свадьба светлячков</h2></a>";
        String traversalCard="<a href='/anime/../107-hotaru-no-yomeiri' class='m-ani-ti'><h2>Свадьба светлячков</h2></a>";
        Fake external=new Fake().search(search(externalCard,traversalCard)).page(path107,PAGE_107);
        assertTrue(new StudioMir(external).resolve(target(film107(),1,2)).isEmpty());
        assertEquals(2,external.calls.size());

        Fake untouched=live107();
        StudioMir mir=new StudioMir(untouched);
        assertTrue(mir.resolve(null).isEmpty());
        Film foreign=new Film("{'id':'film-1','name':'Свадьба светлячков','original':'Hotaru no Yomeiri','type':'series','year':2026,'season':1}");
        assertTrue(mir.resolve(StreamTarget.of(foreign,"film-1:1:1")).isEmpty());
        Film nameless=film(63293,"","Hotaru no Yomeiri",2026,1);
        assertTrue(mir.resolve(target(nameless,1,2)).isEmpty());
        Film undated=film(63293,"Свадьба светлячков","Hotaru no Yomeiri",0,1);
        assertTrue(mir.resolve(target(undated,1,2)).isEmpty());
        assertTrue(untouched.calls.isEmpty());

        StudioMir.Reader offline=new StudioMir.Reader(){
            @Override public String post(String form)throws IOException{throw new IOException("offline");}
            @Override public String get(String path)throws IOException{return PAGE_107;}
        };
        assertThrows(IOException.class,()->new StudioMir(offline).resolve(target(film107(),1,2)));
    }

    @Test public void clearDoesNotWaitForNetworkResolve()throws Exception{
        final CountDownLatch entered=new CountDownLatch(1),release=new CountDownLatch(1);
        final AtomicInteger posts=new AtomicInteger();
        StudioMir.Reader slow=new StudioMir.Reader(){
            @Override public String post(String form)throws IOException{
                posts.incrementAndGet();
                entered.countDown();
                try{
                    if(!release.await(5,TimeUnit.SECONDS))throw new IOException("timeout");
                }catch(InterruptedException interrupted){
                    Thread.currentThread().interrupt();
                    throw new IOException("interrupted");
                }
                return search(CARD_107);
            }
            @Override public String get(String path)throws IOException{return PAGE_107;}
        };
        StudioMir mir=new StudioMir(slow);
        ExecutorService worker=Executors.newSingleThreadExecutor(),caller=Executors.newSingleThreadExecutor();
        try{
            Future<List<Source>> resolving=worker.submit(()->mir.resolve(target(film107(),1,2)));
            assertTrue(entered.await(5,TimeUnit.SECONDS));
            caller.submit(mir::clear).get(1,TimeUnit.SECONDS);
            release.countDown();
            assertEquals(2,resolving.get(5,TimeUnit.SECONDS).size());
            assertEquals(1,posts.get());
            release.countDown();
            assertEquals(2,mir.resolve(target(film107(),1,2)).size());
            assertEquals(2,posts.get());
        }finally{
            release.countDown();
            caller.shutdownNow();
            worker.shutdownNow();
        }
    }
}
