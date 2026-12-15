package tv.luch.cinema;

import java.io.IOException;
import java.net.URLEncoder;
import java.util.*;
import org.json.*;
import org.junit.Test;
import static org.junit.Assert.*;

public class AnimeVostSearchTest {
    // Shortened live rows captured 2026-12-15 from POST https://api.animevost.org/v1/search.
    private static final String TV_SERIES="{'1 серия':'2147383621','2 серия':'2147383622'}";
    private static final String MOVIE_SERIES="{'Фильм':'2147418217'}";
    private static final String NOT_FOUND="{\"error\":\"Ничего не найдено\"}";
    private static final String EMPTY="{\"state\":{\"status\":\"ok\"},\"data\":[]}";

    private interface Route {String answer(String path,String form)throws IOException;}

    private static AnimeVost.Reader reader(final List<String> calls,final Route route){
        return (path,form)->{
            calls.add(path+" "+form);
            if(!"/search".equals(path))throw new IOException("Лишний адрес");
            return route.answer(path,form);
        };
    }

    private static String form(String query)throws Exception{
        return "name="+URLEncoder.encode(query,"UTF-8");
    }

    private static String row(int id,String title,String year,String type,String series)throws Exception{
        return new JSONObject().put("id",id).put("title",title).put("description","Краткое описание.")
            .put("genre","приключения, фэнтези").put("year",year)
            .put("urlImagePreview","https://static.openni.ru/uploads/posts/example.jpg")
            .put("screenImage",new JSONArray().put("")).put("isFavorite",0).put("isLikes",0)
            .put("rating",100).put("votes",10).put("timer",0).put("type",type).put("director","")
            .put("series",series).toString();
    }

    private static String tv(int id,String title,String year)throws Exception{
        return row(id,title,year,"ТВ",TV_SERIES);
    }

    private static String film(int id,String title,String year)throws Exception{
        return row(id,title,year,"полнометражный фильм",MOVIE_SERIES);
    }

    private static String ok(String... rows){
        StringBuilder data=new StringBuilder();
        for(String item:rows){
            if(data.length()>0)data.append(',');
            data.append(item);
        }
        return "{\"state\":{\"status\":\"ok\",\"rek\":1,\"page\":0,\"count\":0},\"data\":["+data+"]}";
    }

    private static String magicBattleAll()throws Exception{
        return ok(tv(2497,"Магическая битва / Jujutsu Kaisen [1-24 из 24]","2020"),
            film(2879,"Магическая битва (фильм) / Gekijouban Jujutsu Kaisen 0 [1 из 1]","2021"),
            tv(3014,"Магическая битва (второй сезон) / Jujutsu Kaisen 2nd Season [1-23 из 23]","2023"),
            tv(3774,"Магическая битва (третий сезон) / Jujutsu Kaisen: Shimetsu Kaiyuu - Zenpen [1-12 из 12]","2026"));
    }

    private static Film magicBattle2()throws Exception{
        return new Film("{'id':'anime-51009','shiki':51009,'animeKind':'tv','name':'Магическая битва 2',"
            +"'original':'Jujutsu Kaisen 2nd Season','type':'series','year':2023,'season':2,'episodes':23}");
    }

    private static Film deathNote()throws Exception{
        return new Film("{'id':'anime-1535','shiki':1535,'animeKind':'tv','name':'Тетрадь смерти',"
            +"'original':'Death Note','type':'series','year':2006,'season':1,'episodes':37}");
    }

    @Test public void findsExactSeriesAndMovieCardsFromShikimori()throws Exception{
        List<String> calls=new ArrayList<>();
        String death=ok(tv(154,"Тетрадь Смерти / Death Note [1-37 из 37]","2006"));
        assertEquals(154,AnimeVostSearch.find(deathNote(),reader(calls,(path,body)->death)));
        assertEquals(1,calls.size());
        assertEquals("/search name=%D0%A2%D0%B5%D1%82%D1%80%D0%B0%D0%B4%D1%8C+%D1%81%D0%BC%D0%B5%D1%80%D1%82%D0%B8",calls.get(0));

        calls.clear();
        String yourName=ok(film(1742,"Твоё имя / Kimi no Na wa. [1 из 1]","2016"));
        Film movie=new Film("{'id':'anime-32281','shiki':32281,'animeKind':'movie','name':'Твоё имя',"
            +"'original':'Kimi no Na wa.','type':'movie','year':2016,'season':0}");
        assertEquals(1742,AnimeVostSearch.find(movie,reader(calls,(path,body)->yourName)));
        assertEquals(1,calls.size());
        calls.clear();
        Film folded=new Film("{'id':'anime-32281','shiki':32281,'animeKind':'movie','name':'Твое имя',"
            +"'original':'Kimi no Na wa.','type':'movie','year':2016,'season':0}");
        assertEquals(1742,AnimeVostSearch.find(folded,reader(calls,(path,body)->yourName)));
        assertTrue(calls.get(0).contains("name=%D0%A2%D0%B2%D0%BE%D0%B5+%D0%B8%D0%BC%D1%8F"));
    }

    @Test public void matchesSeasonsAcrossShikimoriAnime365AndAniLibertyShapes()throws Exception{
        String magic=magicBattleAll();
        assertEquals(3014,AnimeVostSearch.find(magicBattle2(),reader(new ArrayList<>(),(path,body)->magic)));
        Film liberty=new Film("{'id':'anime-lib-9470','liberty':9470,'shiki':51009,'name':'Магическая битва 2',"
            +"'original':'JUJUTSU KAISEN Season 2','type':'series','year':2023,'season':2,'episodes':23}");
        assertEquals(3014,AnimeVostSearch.find(liberty,reader(new ArrayList<>(),(path,body)->magic)));

        String frieren=ok(
            tv(3044,"Провожающая в последний путь Фрирен / Sousou no Frieren [1-28 из 28]","2023"),
            tv(3706,"Провожающая в последний путь Фрирен (второй сезон) / Sousou no Frieren 2nd Season [1-10 из 10]","2026"));
        Film backup=new Film("{'id':'anime-59978','shiki':59978,'anime365':59978,'animeKind':'tv',"
            +"'name':'Провожающая в последний путь Фрирен 2','original':'Sousou no Frieren 2nd Season',"
            +"'type':'series','year':2026,'season':2,'episodes':10}");
        assertEquals(3706,AnimeVostSearch.find(backup,reader(new ArrayList<>(),(path,body)->frieren)));

        String date=ok(
            tv(74,"Рандеву с Жизнью / Date a Live [1-12 из 12]","2013"),
            tv(833,"Рандеву с жизнью (второй сезон) / Date a Live II [1-10 из 10]","2014"),
            tv(2215,"Рандеву с жизнью (третий сезон) / Date A Live 3rd Season [1-12 из 12]","2019"),
            tv(2800,"Рандеву с жизнью (четвёртый сезон) / Date A Live IV [1-12 из 12]","2022"),
            tv(3172,"Рандеву с жизнью (пятый сезон) / Date A Live V [1-12 из 12]","2024"));
        Film second=new Film("{'id':'anime-19163','shiki':19163,'animeKind':'tv','name':'Рандеву с жизнью 2',"
            +"'original':'Date A Live II','type':'series','year':2014,'season':1,'episodes':10}");
        assertEquals(833,AnimeVostSearch.find(second,reader(new ArrayList<>(),(path,body)->date)));
        Film libertyFourth=new Film("{'id':'anime-lib-9061','liberty':9061,'name':'Рандеву с Жизнью 4',"
            +"'original':'Date A Live 4','type':'series','year':2022,'season':1,'episodes':12}");
        assertEquals(2800,AnimeVostSearch.find(libertyFourth,reader(new ArrayList<>(),(path,body)->date)));
        Film fifth=new Film("{'id':'anime-52196','shiki':52196,'animeKind':'tv','name':'Рандеву с жизнью 5',"
            +"'original':'Date A Live V','type':'series','year':2024,'season':1,'episodes':12}");
        assertEquals(3172,AnimeVostSearch.find(fifth,reader(new ArrayList<>(),(path,body)->date)));

        String voyage=ok(tv(2491,"Путешествие к Бессмертию / FanRen Xiu Xian Chuan [1-200 из 220+] [ОВА 1-4 из 4]","2020"));
        Film ona=new Film("{'id':'anime-41219','shiki':41219,'animeKind':'ona','name':'Путешествие к бессмертию',"
            +"'original':'Fanren Xiu Xian Zhuan','type':'series','year':2020,'season':1,'episodes':17}");
        assertEquals(2491,AnimeVostSearch.find(ona,reader(new ArrayList<>(),(path,body)->voyage)));
        Film libertyOna=new Film("{'id':'anime-lib-9308','liberty':9308,'name':'Путешествие к бессмертию',"
            +"'original':'Fan ren xiu xian chuan','type':'series','year':2020,'season':1,'episodes':17}");
        assertEquals(2491,AnimeVostSearch.find(libertyOna,reader(new ArrayList<>(),(path,body)->voyage)));

        String monogatari=ok(tv(3229,"Цикл историй: Межсезонье и сезон монстров / Monogatari Series: Off &amp; Monster Season [1-14 из 14]","2024"));
        Film offSeason=new Film("{'id':'anime-1','name':'Цикл историй: Межсезонье и сезон монстров',"
            +"'original':'Monogatari Series: Off & Monster Season','type':'series','year':2024,'season':1}");
        assertEquals(3229,AnimeVostSearch.find(offSeason,reader(new ArrayList<>(),(path,body)->monogatari)));
    }

    @Test public void fallsBackToBaseAndOriginalQueriesAfterNotFound()throws Exception{
        String magic=magicBattleAll();
        String exact=form("Магическая битва 2"), base=form("Магическая битва");
        List<String> calls=new ArrayList<>();
        // The real reader returns this JSON error body for HTTP 404 on /search.
        AnimeVost.Reader notFoundBody=reader(calls,(path,posted)->{
            if(exact.equals(posted))return NOT_FOUND;
            if(base.equals(posted))return magic;
            return NOT_FOUND;
        });
        assertEquals(3014,AnimeVostSearch.find(magicBattle2(),notFoundBody));
        assertEquals(2,calls.size());
        assertEquals("/search "+exact,calls.get(0));
        assertEquals("/search "+base,calls.get(1));

        calls.clear();
        String movieRow=ok(film(2535,"Клинок, рассекающий демонов: Бесконечный поезд / Kimetsu no Yaiba Movie: Mugen Ressha-hen [1 из 1]","2020"));
        String movieName=form("Клинок, рассекающий демонов: Бесконечный поезд. Фильм");
        String movieOriginal=form("Kimetsu no Yaiba Movie: Mugen Ressha-hen");
        Film movie=new Film("{'id':'anime-40456','shiki':40456,'animeKind':'movie',"
            +"'name':'Клинок, рассекающий демонов: Бесконечный поезд. Фильм',"
            +"'original':'Kimetsu no Yaiba Movie: Mugen Ressha-hen','type':'movie','year':2020,'season':0}");
        AnimeVost.Reader movieApi=reader(calls,(path,posted)->{
            if(movieName.equals(posted))return NOT_FOUND;
            if(movieOriginal.equals(posted))return movieRow;
            return NOT_FOUND;
        });
        assertEquals(2535,AnimeVostSearch.find(movie,movieApi));
        assertEquals(2,calls.size());
        assertEquals("/search "+movieName,calls.get(0));
        assertEquals("/search "+movieOriginal,calls.get(1));
    }

    @Test public void rejectsWrongYearTypeSeasonTitleSubtitlesAndAmbiguity()throws Exception{
        String kny=ok(
            tv(2252,"Клинок, рассекающий демонов / Kimetsu no Yaiba [1-26 из 26]","2019"),
            film(2535,"Клинок, рассекающий демонов: Бесконечный поезд / Kimetsu no Yaiba Movie: Mugen Ressha-hen [1 из 1]","2020"),
            tv(2708,"Клинок, рассекающий демонов (второй сезон) / Kimetsu no Yaiba 2nd Season [1-18 из 18]","2021"),
            tv(3148,"Клинок, рассекающий демонов (четвёртый сезон) / Kimetsu no Yaiba: Hashira Geiko-hen [1-8 из 8]","2024"));
        AnimeVost.Reader any=reader(new ArrayList<>(),(path,body)->kny);
        assertEquals(0,AnimeVostSearch.find(new Film("{'id':'anime-38000','name':'Клинок, рассекающий демонов',"
            +"'original':'Kimetsu no Yaiba','type':'series','year':2020}"),any));
        assertEquals(0,AnimeVostSearch.find(new Film("{'id':'anime-38000','name':'Клинок, рассекающий демонов',"
            +"'original':'Kimetsu no Yaiba','type':'movie','year':2019}"),any));
        assertEquals(0,AnimeVostSearch.find(new Film("{'id':'anime-40456','name':'Клинок, рассекающий демонов: Бесконечный поезд',"
            +"'original':'Kimetsu no Yaiba Movie: Mugen Ressha-hen','type':'series','year':2020}"),any));
        assertEquals(0,AnimeVostSearch.find(new Film("{'id':'anime-47778','name':'Клинок, рассекающий демонов: Квартал красных фонарей',"
            +"'original':'Kimetsu no Yaiba: Yuukaku-hen','type':'series','year':2021,'season':2}"),any));

        String frieren=ok(
            tv(3044,"Провожающая в последний путь Фрирен / Sousou no Frieren [1-28 из 28]","2023"),
            tv(3706,"Провожающая в последний путь Фрирен (второй сезон) / Sousou no Frieren 2nd Season [1-10 из 10]","2026"));
        assertEquals(0,AnimeVostSearch.find(new Film("{'id':'anime-52991','name':'Провожающая в последний путь Фрирен',"
            +"'original':'Sousou no Frieren','type':'series','year':2026,'season':1}"),
            reader(new ArrayList<>(),(path,body)->frieren)));

        Film magic2=magicBattle2();
        String ambiguous=ok(
            tv(3014,"Магическая битва (второй сезон) / Jujutsu Kaisen 2nd Season [1-23 из 23]","2023"),
            tv(3301,"Магическая битва (второй сезон) / Jujutsu Kaisen 2nd Season [1-23 из 23]","2023"));
        assertEquals(0,AnimeVostSearch.find(magic2,reader(new ArrayList<>(),(path,body)->ambiguous)));
        String repeated=ok(
            tv(3014,"Магическая битва (второй сезон) / Jujutsu Kaisen 2nd Season [1-23 из 23]","2023"),
            tv(3014,"Магическая битва (второй сезон) / Jujutsu Kaisen 2nd Season [1-23 из 23]","2023"));
        assertEquals(3014,AnimeVostSearch.find(magic2,reader(new ArrayList<>(),(path,body)->repeated)));

        String subtitleType=ok(row(3014,"Магическая битва (второй сезон) / Jujutsu Kaisen 2nd Season [1-23 из 23]",
            "2023","ТВ-субтитры",TV_SERIES));
        assertEquals(0,AnimeVostSearch.find(magic2,reader(new ArrayList<>(),(path,body)->subtitleType)));
        String subtitleTitle=ok(row(3014,"Магическая битва (второй сезон) [субтитры] / Jujutsu Kaisen 2nd Season [1-23 из 23]",
            "2023","ТВ",TV_SERIES));
        assertEquals(0,AnimeVostSearch.find(magic2,reader(new ArrayList<>(),(path,body)->subtitleTitle)));
        String noEpisodes=ok(row(2353,"Дитя погоды / Tenki no Ko [1 из 1]","2019","полнометражный фильм",""));
        assertEquals(0,AnimeVostSearch.find(new Film("{'id':'anime-38826','name':'Дитя погоды',"
            +"'original':'Tenki no Ko','type':'movie','year':2019}"),
            reader(new ArrayList<>(),(path,body)->noEpisodes)));
    }

    @Test public void excludesRussianSubtitlesCategoryCardsByApiId()throws Exception{
        String death=ok(tv(154,"Тетрадь Смерти / Death Note [1-37 из 37]","2006"));
        assertEquals(154,AnimeVostSearch.find(deathNote(),reader(new ArrayList<>(),(path,body)->death)));
        for(int id:new int[]{3071,598,809}){
            String card=ok(tv(id,"Тетрадь Смерти / Death Note [1-37 из 37]","2006"));
            assertEquals(0,AnimeVostSearch.find(deathNote(),reader(new ArrayList<>(),(path,body)->card)));
        }
    }

    @Test public void ignoresInvalidInputsStopsOnEmptyAndReportsMalformedJson()throws Exception{
        List<String> calls=new ArrayList<>();
        String deathRow=ok(tv(154,"Тетрадь Смерти / Death Note [1-37 из 37]","2006"));
        AnimeVost.Reader any=reader(calls,(path,body)->deathRow);
        Film death=deathNote();
        assertEquals(0,AnimeVostSearch.find(null,any));
        assertEquals(0,AnimeVostSearch.find(death,null));
        assertEquals(0,AnimeVostSearch.find(new Film("{'id':'film-1','name':'Тетрадь смерти',"
            +"'original':'Death Note','type':'series','year':2006}"),any));
        assertEquals(0,AnimeVostSearch.find(new Film("{'id':'anime-1','name':'','original':'',"
            +"'type':'series','year':2006}"),any));
        assertEquals(0,AnimeVostSearch.find(new Film("{'id':'anime-1','name':'Тетрадь смерти',"
            +"'original':'Death Note','type':'series','year':0}"),any));
        assertEquals(0,calls.size());

        calls.clear();
        assertEquals(0,AnimeVostSearch.find(death,reader(calls,(path,body)->EMPTY)));
        assertEquals(1,calls.size());
        calls.clear();
        assertEquals(0,AnimeVostSearch.find(death,reader(calls,(path,body)->NOT_FOUND)));
        assertEquals(3,calls.size());
        calls.clear();
        IOException offline=new IOException("offline");
        try{
            AnimeVostSearch.find(death,reader(calls,(path,body)->{throw offline;}));
            fail("Ожидалась ошибка сети");
        }catch(IOException expected){
            assertSame(offline,expected);
        }
        assertEquals(1,calls.size());

        try{
            AnimeVostSearch.find(death,reader(new ArrayList<>(),(path,body)->"not json"));
            fail("Ожидалась ошибка разбора ответа");
        }catch(JSONException expected){}
    }
}
