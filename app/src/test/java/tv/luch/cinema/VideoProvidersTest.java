package tv.luch.cinema;

import java.io.*;
import java.util.*;
import java.util.concurrent.*;
import org.junit.Assume;
import org.json.*;
import org.junit.Test;
import static java.nio.charset.StandardCharsets.UTF_8;
import static org.junit.Assert.*;
import static tv.luch.cinema.DirectVideo.*;

public class VideoProvidersTest {
    static final class Reply extends Process {
        private final ByteArrayOutputStream sent=new ByteArrayOutputStream();
        private final String result;
        Reply(String result){this.result=result;}
        @Override public OutputStream getOutputStream(){return sent;}
        @Override public InputStream getInputStream(){return new ByteArrayInputStream((result+"\n").getBytes(UTF_8));}
        @Override public InputStream getErrorStream(){return new ByteArrayInputStream(new byte[0]);}
        @Override public void destroy(){}
        @Override public int waitFor(){return 0;}
        @Override public int exitValue(){return 0;}
        JSONObject request(String provider,String mode)throws Exception{
            String line=sent.toString("UTF-8");
            assertEquals(line.length()-1,line.indexOf('\n'));
            JSONObject request=new JSONObject(line);
            assertEquals("provider",request.getString("op"));
            assertEquals(provider,request.getString("provider"));
            assertEquals(mode,request.getString("mode"));
            assertEquals(VideoHttp.AGENT,request.getString("userAgent"));
            assertFalse(request.has("origin"));
            assertFalse(request.has("token"));
            return request;
        }
    }

    private static StreamTarget target(String id,int episode)throws Exception{
        Film film=new Film(new JSONObject().put("name","Звезда").put("original","Star").put("id",id)
            .put("year",2026).put("type","series").put("season",2).put("episodes",12)
            .put("minutes",23).put("shiki",53).put("liberty",85).put("poster","https://example.org/star.jpg"));
        return StreamTarget.of(film,id+":2:"+episode);
    }

    private static final String PATH="/s1/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static final String DUB="https://cdn1.anivids.link/vod2"+PATH+"/fhd.mp4/chunk.m3u8?temporary";
    private static final String OK="{'streams':[{'provider':'ok','key':'23','height':720,'voice':'Дубляж',"+
        "'seconds':1430,'channel':'Канал','url':'https://video.okcdn.ru/a.mp4?temporary'}]}";
    private static String anime(String provider,String url){
        return "{'streams':[{'provider':'"+provider+"','url':'"+url+"','height':720"+
            ("anidub".equals(provider)?",'master':'"+PATH+"'":"")+"}]}";
    }

    @Test public void selectedStudioCanStartWhileBackgroundQueueIsFullAndTheQueuedCheckReusesIt()throws Exception{
        Luch app=new Luch();
        CountDownLatch busy=new CountDownLatch(4),release=new CountDownLatch(1);
        StreamTarget episode=target("anime-53",3);
        Reply reply=new Reply(anime("animevost","https://video.animetop.info/720/245.mp4"));
        VideoProviders videos=ProviderStub.videos(new ArrayDeque<>(Collections.singletonList(reply))::remove);
        try{
            for(int i=0;i<4;i++)app.io.submit(()->{busy.countDown();release.await();return null;});
            assertTrue(busy.await(3,TimeUnit.SECONDS));
            Callable<List<Source>> resolve=()->videos.anime(AnimeRoute.ANIMEVOST,episode);
            Future<List<Source>> queued=app.io.submit(resolve);
            List<Source> selected=app.playback.submit(resolve).get(3,TimeUnit.SECONDS);
            assertEquals(720,selected.get(0).height);
            assertFalse(queued.isDone());
            release.countDown();
            assertSame(selected,queued.get(3,TimeUnit.SECONDS));
            reply.request("animevost","resolve");
        }finally{
            release.countDown();
            app.io.shutdownNow();
            app.playback.shutdownNow();
        }
    }

    @Test public void allStudiosUseTheSameEpisodeContractAndCacheOnlyTheirOwnResult()throws Exception{
        Queue<Reply> replies=new ArrayDeque<>();
        VideoProviders videos=ProviderStub.videos(replies::remove);
        StreamTarget episode=target("anime-53",3);
        for(AnimeRoute route:AnimeRoute.values()){
            String url=switch(route){
                case ANIMEGO -> "https://test.ya-low1.site/ab/Abc12345678/master.m3u8";
                case SAMEBAND -> "https://sameband.studio/v/anime/a/index.m3u8";
                case ANIMEVOST -> "https://video.animetop.info/720/245.mp4";
                case TSM -> "https://nero.studiomir.club/animes/vids/encoded/1/2/hls/720/0123456789abcdef0123456789abcdef_720.m3u8";
                case ANIMEDIA -> "https://a1.aser.pro/content/stream/abc/1_2/hls/720/index.m3u8";
                case ANIDUB -> DUB;
                default -> "";
            };
            if(url.isEmpty())continue;
            String response=anime(route.route,url);
            if(route==AnimeRoute.ANIMEGO)response=response.replace("'height':720","'height':720,'voice':'JAM CLUB'");
            Reply reply=new Reply(response);
            replies.add(reply);
            List<Source> options=videos.anime(route,episode);
            assertEquals(url,options.get(0).uri);
            assertEquals(route==AnimeRoute.ANIMEGO?"JAM CLUB · Авто до 720p":"720p",options.get(0).label);
            assertSame(options,videos.anime(route,episode));
            JSONObject q=reply.request(route.route,"resolve").getJSONObject("query");
            assertEquals("anime-53",q.getString("filmId"));
            assertEquals("Звезда",q.getString("title"));
            assertEquals("Star",q.getString("original"));
            assertEquals(2026,q.getInt("year"));
            assertEquals(2,q.getInt("season"));
            if(route==AnimeRoute.TSM)assertEquals(2,q.getInt("declaredSeason"));
            assertEquals(3,q.getInt("episode"));
            assertEquals(12,q.getInt("episodes"));
            assertEquals(23,q.getInt("minutes"));
            assertEquals(53,q.getInt("shiki"));
            assertEquals(85,q.getInt("liberty"));
            assertEquals("https://example.org/star.jpg",q.getString("poster"));
            videos.clear(route);
            replies.add(new Reply(response));
            assertNotSame(options,videos.anime(route,episode));
            replies.add(new Reply("{'streams':[]}"));
            assertTrue(videos.anime(route,target("anime-53",4)).isEmpty());
            assertTrue(replies.isEmpty());
        }
    }

    @Test public void dubRefreshSendsOnlyTheSelectedMasterAndHeight()throws Exception{
        Source selected=new Source(DUB,"720p",720,-1,PATH);
        Reply reply=new Reply(anime("anidub",DUB.replace("cdn1","cdn2")));
        Source fresh=ProviderStub.videos(()->reply).prepare(selected);
        assertEquals(DUB.replace("cdn1","cdn2"),fresh.uri);
        JSONObject request=reply.request("anidub","refresh");
        assertEquals(PATH,request.getString("master"));
        assertEquals(720,request.getInt("height"));
        assertFalse(request.toString().contains("temporary"));
        for(String bad:new String[]{anime("anidub",DUB).replace("720","480"),anime("anidub",DUB).replace("/s1/","/s2/")}){
            assertThrows(IOException.class,()->ProviderStub.videos(()->new Reply(bad)).prepare(selected));
        }
    }

    @Test public void mobileForwardsExactPublicationToOwningProviderForRefresh()throws Exception{
        Reply lookup=new Reply(OK),renew=new Reply(OK.replace("temporary","fresh"));
        Queue<Reply> replies=new ArrayDeque<>(Arrays.asList(lookup,renew,new Reply(OK.replace("23","24"))));
        VideoProviders videos=ProviderStub.videos(replies::remove);
        StreamTarget target=target("show",7);
        Option option=videos.direct(Provider.MOBILE,target,null).get(0);
        assertEquals(7,lookup.request("mobile","resolve").getJSONObject("query").getInt("episode"));
        assertEquals(Provider.OK,option.provider);
        assertEquals("OK:23:720",option.identity());
        assertEquals(1430,option.seconds);
        assertEquals("Дубляж",option.voice);
        assertTrue(option.refresh(target,videos).url.endsWith("fresh"));
        JSONObject request=renew.request("ok","extract");
        assertEquals(2,request.getJSONObject("query").getInt("season"));
        assertEquals(7,request.getJSONObject("query").getInt("episode"));
        assertFalse(request.toString().contains("temporary"));
        JSONObject source=request.getJSONObject("source");
        assertEquals("ok",source.getString("provider"));
        assertEquals("23",source.getString("key"));
        assertEquals("Канал",source.getString("channel"));
        assertEquals("Дубляж",source.getString("voice"));
        assertEquals(1430,source.getInt("seconds"));
        assertNull(option.refresh(target,videos));
        replies.add(new Reply(OK.replace("Дубляж","Другая озвучка")));
        replies.add(new Reply(OK.replace("720","1080")));
        assertNull(option.refresh(target,videos));
        assertNull(option.refresh(target,videos));
        assertTrue(replies.isEmpty());
    }

    @Test public void malformedAndForeignRepliesAreNotCached()throws Exception{
        for(String bad:new String[]{"{}","{'streams':[null]}",OK,anime("anidub",DUB.replace("anivids.link","anivids.link.invalid")),
            anime("anidub",DUB).replace("720","'720'"),anime("anidub",DUB.replace("https:","http:")),
            anime("anidub",DUB.replace("cdn1","info@cdn1")),anime("anidub",DUB.replace(".m3u8",".mp4"))}){
            Queue<Reply> replies=new ArrayDeque<>(Arrays.asList(new Reply(bad),new Reply(anime("anidub",DUB))));
            VideoProviders videos=ProviderStub.videos(replies::remove);
            StreamTarget t=target("anime-53",2);
            IOException error=assertThrows(IOException.class,()->videos.anime(AnimeRoute.ANIDUB,t));
            assertFalse(error.getMessage().contains("temporary"));
            assertEquals(DUB,videos.anime(AnimeRoute.ANIDUB,t).get(0).uri);
        }
    }

    @Test public void conflictingCardSeasonDoesNotLaunchTheProvider()throws Exception{
        VideoProviders video=ProviderStub.videos(()->{throw new AssertionError("Unexpected launch");});
        StreamTarget t=StreamTarget.of(target("anime-53",2).film,"anime-53:3:2");
        assertTrue(video.anime(AnimeRoute.ANIMEVOST,t).isEmpty());
        assertTrue(video.anime(AnimeRoute.TSM,t).isEmpty());
    }

    @Test public void clearWhileInFlightDoesNotRestoreAnOldResult()throws Exception{
        CountDownLatch started=new CountDownLatch(1),resume=new CountDownLatch(1);
        Queue<Reply> replies=new ArrayDeque<>(Arrays.asList(new Reply(anime("anidub",DUB)),new Reply("{'streams':[]}")));
        VideoProviders videos=ProviderStub.videos(()->{
            started.countDown();
            try{if(!resume.await(3,TimeUnit.SECONDS))throw new IOException();}
            catch(InterruptedException stopped){Thread.currentThread().interrupt();throw new InterruptedIOException();}
            return replies.remove();
        });
        StreamTarget t=target("anime-53",2);
        ExecutorService worker=Executors.newSingleThreadExecutor();
        try{
            Future<List<Source>> first=worker.submit(()->videos.anime(AnimeRoute.ANIDUB,t));
            assertTrue(started.await(3,TimeUnit.SECONDS));
            videos.clear(AnimeRoute.ANIDUB);
            resume.countDown();
            assertEquals(1,first.get(3,TimeUnit.SECONDS).size());
            assertTrue(videos.anime(AnimeRoute.ANIDUB,t).isEmpty());
        }finally{resume.countDown();worker.shutdownNow();}
    }

    @Test public void sessionReusesOneEngineAndRecoversAfterAnInvalidCommand()throws Exception{
        String binary=System.getProperty("vesper.catalog.engine");
        List<Process> children=new ArrayList<>();
        ProviderSession pool=new ProviderSession.Pool(()->{
            Process child=new ProcessBuilder(binary,"session-v1").start();
            children.add(child);
            return child;
        });
        try{
            byte[] data=java.nio.file.Files.readAllBytes(new File(System.getProperty("vesper.session.cases")).toPath());
            JSONArray cases=new JSONArray(new String(data,UTF_8));
            for(int i=0;i<cases.length();i++){
                JSONObject item=cases.getJSONObject(i);
                JSONObject expected=item.getJSONObject("reply");
                JSONObject actual=pool.exchange(item.getJSONObject("request"),5000);
                assertEquals(expected.length(),actual.length());
                for(Iterator<String> it=expected.keys();it.hasNext();){
                    String key=it.next();
                    assertEquals(expected.get(key),actual.get(key));
                }
            }
            JSONObject request=new JSONObject().put("op","health");
            assertTrue(pool.exchange(request,5000).getBoolean("ok"));
            assertTrue(pool.exchange(request,5000).getBoolean("ok"));
            assertEquals(1,children.size());
            assertThrows(IOException.class,()->pool.exchange(new JSONObject().put("op","invalid"),5000));
            assertTrue(pool.exchange(request,5000).getBoolean("ok"));
            assertEquals(2,children.size());
        }finally{for(Process child:children)child.destroy();}
    }

    @Test public void engineResolvesAnimeVostEpisodeWithoutPlayback()throws Exception{
        String binary=System.getenv("VESPER_TEST_ENGINE");
        Assume.assumeTrue("1".equals(System.getenv("VESPER_LIVE"))&&binary!=null&&!binary.isEmpty());
        Process child=new ProcessBuilder(binary,"session-v1").start();
        try{
            VideoProviders videos=new VideoProviders(new ProviderSession.Pool(()->child));
            Film film=new Film("{'id':'anime-1535','name':'Тетрадь смерти','original':'Death Note',"+
                "'year':2006,'type':'series','season':1}");
            StreamTarget target=StreamTarget.of(film,film.id+":1:2");
            List<Source> rows=videos.anime(AnimeRoute.ANIMEVOST,target);
            assertFalse(rows.isEmpty());
            assertEquals(720,rows.get(0).height);
            assertTrue(rows.get(0).uri.startsWith("https://video.animetop.info/720/"));
        }finally{child.destroy();}
    }

    @Test public void engineResolvesTwoSameBandEpisodesWithoutPlayback()throws Exception{
        String binary=System.getenv("VESPER_TEST_ENGINE");
        Assume.assumeTrue("1".equals(System.getenv("VESPER_LIVE"))&&binary!=null&&!binary.isEmpty());
        List<Process> children=new ArrayList<>();
        VideoProviders videos=new VideoProviders(new ProviderSession.Pool(()->{
            Process child=new ProcessBuilder(binary,"session-v1").start();
            children.add(child);
            return child;
        }));
        Film film=new Film("{'id':'anime-63293','name':'Свадьба светлячков','original':'Hotaru no Yomeiri',"+
            "'year':2026,'type':'series','season':1}");
        StreamTarget first=StreamTarget.of(film,film.id+":1:1");
        List<Source> rows=videos.anime(AnimeRoute.SAMEBAND,first);
        assertFalse(rows.isEmpty());
        assertSame(rows,videos.anime(AnimeRoute.SAMEBAND,first));
        StreamTarget second=StreamTarget.of(film,film.id+":1:2");
        List<Source> next=videos.anime(AnimeRoute.SAMEBAND,second);
        assertFalse(next.isEmpty());
        assertFalse(rows.get(0).uri.equals(next.get(0).uri));
        assertEquals(1,children.size());
        children.get(0).destroy();
    }

    @Test public void catalogRequestsMetadataOnly()throws Exception{
        String id="rutube-"+"aF".repeat(16);
        Reply reply=new Reply("{'films':[{'id':'"+id+"','name':'Кино','year':2020,'type':'movie',"+
            "'poster':'https://pic.rtbcdn.ru/star.jpg','imdbRating':7.4}]}");
        Film film=ProviderStub.videos(()->reply).catalog(new CatalogCore.Query("Кино (2020)",false)).get(0);
        assertEquals(id,film.id);
        assertTrue(film.media.isEmpty());
        JSONObject query=reply.request("rutube","catalog").getJSONObject("query");
        assertEquals("Кино",query.getString("title"));
        assertEquals(2020,query.getInt("year"));
    }
}
