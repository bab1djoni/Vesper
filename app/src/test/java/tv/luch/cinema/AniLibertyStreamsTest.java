package tv.luch.cinema;

import java.io.*;
import java.util.*;
import java.util.concurrent.*;
import org.json.*;
import org.junit.*;
import static java.nio.charset.StandardCharsets.UTF_8;
import static org.junit.Assert.*;

public class AniLibertyStreamsTest {
    private static final String ID="local_"+"a".repeat(43);
    private static final String VIDEO="https://cache.libria.fun/a.m3u8?temporary=yes";
    private static final String STREAMS="{\"streams\":[{\"height\":1080,\"url\":\""+VIDEO+
            "\"},{\"height\":480,\"url\":\"https://cache.libria.fun/b.m3u8\"}]}";

    @Test public void liveEngineResolvesEpisodeAndReusesCache()throws Exception{
        String binary=System.getenv("VESPER_TEST_ENGINE");
        Assume.assumeTrue("1".equals(System.getenv("VESPER_LIVE"))&&binary!=null&&!binary.isEmpty());
        Film film=new Film("{'id':'anime-40748','type':'series','name':'Магическая битва','year':2020,'shiki':40748,'liberty':8789}");
        StreamTarget target=StreamTarget.of(film,"anime-40748:1:2");
        List<Process> children=new ArrayList<>();
        AniLiberty online=new AniLiberty(new ProviderSession.Pool(()->{
            Process child=new ProcessBuilder(binary,"session-v1").start();
            children.add(child);
            return child;
        }));
        List<Source> streams=online.resolve(target);
        assertFalse(streams.isEmpty());
        assertSame(streams,online.resolve(target));
        assertEquals(1,children.size());
        children.get(0).destroy();
    }

    @Test public void onlineRequestUsesOneLineAndCachesOnlyTheSelectedEpisode()throws Exception{
        Film film=new Film("{'id':'anime-40','name':'Тест','type':'series','year':2023,'shiki':40,'liberty':73}");
        StreamTarget episode=StreamTarget.of(film,"anime-40:2:7");
        List<Reply> starts=new ArrayList<>();
        AniLiberty online=ProviderStub.liberty(()->{
            Reply reply=new Reply(STREAMS);
            starts.add(reply);
            return reply;
        });
        List<Source> rows=online.resolve(episode);
        assertEquals(2,rows.size());
        assertEquals(1080,rows.get(0).height);
        assertEquals(VIDEO,rows.get(0).uri);
        assertEquals("480p",rows.get(1).label);
        assertEquals(VIDEO,online.resolve(episode).get(0).uri);
        assertEquals(1,starts.size());
        String sent=starts.get(0).sent.toString("UTF-8");
        assertEquals(sent.length()-1,sent.indexOf('\n'));
        JSONObject command=new JSONObject(sent);
        assertEquals(2,command.length());
        assertEquals("aniliberty",command.getString("op"));
        JSONObject query=command.getJSONObject("query");
        assertEquals(7,query.length());
        assertEquals("Тест",query.get("title"));
        assertEquals(true,query.get("anime"));
        assertEquals(2023,query.get("year"));
        assertEquals(2,query.get("season"));
        assertEquals(7,query.get("episode"));
        assertEquals(40,query.get("shiki"));
        assertEquals(73,query.get("liberty"));
        online.resolve(StreamTarget.of(film,"anime-40:2:8"));
        assertEquals(2,starts.size());
        online.clear();
        online.resolve(StreamTarget.of(film,"anime-40:2:8"));
        assertEquals(3,starts.size());
    }

    @Test public void cancelledWaiterDoesNotStartOrStopTheSharedLookup()throws Exception{
        CountDownLatch started=new CountDownLatch(1),resume=new CountDownLatch(1);
        EpisodeCache cache=new EpisodeCache("aniliberty");
        ExecutorService worker=Executors.newSingleThreadExecutor();
        EpisodeCache.Loader unexpected=()->{throw new AssertionError("Unexpected second lookup");};
        try{
            Future<List<Source>> first=worker.submit(()->cache.resolve("a",()->{
                started.countDown();
                try{if(!resume.await(3,TimeUnit.SECONDS))throw new IOException();}
                catch(InterruptedException e){Thread.currentThread().interrupt();throw new InterruptedIOException();}
                return Collections.singletonList(new Source(VIDEO,"1080p",1080,-1));
            }));
            assertTrue(started.await(3,TimeUnit.SECONDS));
            try{
                Thread.currentThread().interrupt();
                assertThrows(InterruptedIOException.class,()->cache.resolve("a",unexpected));
                assertTrue(Thread.currentThread().isInterrupted());
            }finally{Thread.interrupted();}
            resume.countDown();
            assertSame(first.get(3,TimeUnit.SECONDS),cache.resolve("a",unexpected));
        }finally{resume.countDown();worker.shutdownNow();}
    }

    @Test public void cancellingFirstCallerKeepsJoinedLookupAlive()throws Exception{
        EpisodeCache cache=new EpisodeCache("aniliberty");
        CountDownLatch started=new CountDownLatch(1),resume=new CountDownLatch(1);
        FutureTask<List<Source>> first=new FutureTask<>(()->cache.resolve("a",()->{
            started.countDown();
            try{if(!resume.await(5,TimeUnit.SECONDS))throw new IOException();}
            catch(InterruptedException stopped){throw new InterruptedIOException();}
            return Collections.singletonList(new Source(VIDEO,"1080p",1080,-1));
        }));
        EpisodeCache.Loader unexpected=()->{throw new AssertionError("Unexpected second lookup");};
        FutureTask<List<Source>> second=new FutureTask<>(()->cache.resolve("a",unexpected));
        Thread owner=new Thread(first),waiter=new Thread(second);
        try{
            owner.start();
            assertTrue(started.await(3,TimeUnit.SECONDS));
            waiter.start();
            long until=System.nanoTime()+TimeUnit.SECONDS.toNanos(3);
            while(waiter.getState()!=Thread.State.WAITING && System.nanoTime()<until)Thread.sleep(1);
            assertEquals(Thread.State.WAITING,waiter.getState());
            owner.interrupt();
            assertTrue(assertThrows(ExecutionException.class,()->first.get(3,TimeUnit.SECONDS))
                    .getCause() instanceof InterruptedIOException);
            resume.countDown();
            assertSame(second.get(3,TimeUnit.SECONDS),cache.resolve("a",unexpected));
        }finally{resume.countDown();owner.interrupt();waiter.interrupt();}
    }

    @Test public void cancellingLastCallerInterruptsLoaderAndAllowsRetry()throws Exception{
        EpisodeCache cache=new EpisodeCache("aniliberty");
        CountDownLatch started=new CountDownLatch(1),stopped=new CountDownLatch(1);
        ExecutorService callers=Executors.newSingleThreadExecutor();
        try{
            Future<List<Source>> first=callers.submit(()->cache.resolve("a",()->{
                started.countDown();
                try{Thread.sleep(5000);throw new AssertionError("Load was not cancelled");}
                catch(InterruptedException e){stopped.countDown();throw new InterruptedIOException();}
            }));
            assertTrue(started.await(3,TimeUnit.SECONDS));
            first.cancel(true);
            assertTrue(stopped.await(3,TimeUnit.SECONDS));
            assertEquals(1,cache.resolve("a",()->Collections.singletonList(new Source(VIDEO,"1080p",1080,-1))).size());
        }finally{callers.shutdownNow();}
    }

    @Test public void resetDuringLookupDoesNotRestoreTheOldStream()throws Exception{
        Film film=new Film("{'id':'anime-40','name':'Тест','year':2024,'shiki':40,'liberty':73}");
        StreamTarget target=StreamTarget.of(film,film.id);
        int[] calls={0};
        AniLiberty[] online=new AniLiberty[1];
        online[0]=new AniLiberty((request,timeout)->{
            if(++calls[0]==1)online[0].clear();
            try{return new JSONObject(STREAMS);}
            catch(JSONException e){throw new IOException(e);}
        });
        assertEquals(2,online[0].resolve(target).size());
        assertEquals(2,online[0].resolve(target).size());
        assertEquals(2,calls[0]);
    }

    @Test public void correctedReleaseDoesNotReuseStreamsFromTheOldId()throws Exception{
        Queue<Reply> replies=new ArrayDeque<>(Arrays.asList(new Reply(STREAMS),new Reply("{\"streams\":[]}")));
        AniLiberty online=ProviderStub.liberty(replies::remove);
        Film before=new Film("{'id':'anime-40','name':'Тест','year':2024,'shiki':40,'liberty':73}");
        Film after=new Film("{'id':'anime-40','name':'Тест','year':2024,'shiki':40,'liberty':74}");
        assertFalse(online.resolve(StreamTarget.of(before,before.id)).isEmpty());
        assertTrue(online.resolve(StreamTarget.of(after,after.id)).isEmpty());
    }

    @Test public void movieSendsZeroesAndRetriesAfterMissingOrOffline()throws Exception{
        Film film=new Film("{'id':'anime-lib-73','name':'Фильм','year':2024,'liberty':73}");
        StreamTarget movie=StreamTarget.of(film,film.id);
        Reply empty=new Reply("{\"streams\":[]}");
        Queue<Reply> replies=new ArrayDeque<>(Arrays.asList(empty,new Reply("{\"error\":\"network\"}"),new Reply(STREAMS)));
        AniLiberty online=ProviderStub.liberty(replies::remove);
        assertTrue(online.resolve(movie).isEmpty());
        JSONObject query=new JSONObject(empty.sent.toString("UTF-8")).getJSONObject("query");
        for(String key:new String[]{"season","episode","shiki"})assertEquals(0,query.getInt(key));
        assertEquals(73,query.getInt("liberty"));
        assertThrows(IOException.class,()->online.resolve(movie));
        assertEquals(VIDEO,online.resolve(movie).get(0).uri);
    }

    @Test public void rejectsMalformedStreamsWithoutExposingPlaybackUrls()throws Exception{
        Film film=new Film("{'id':'anime-40','name':'Тест','year':2023,'shiki':40}");
        StreamTarget target=StreamTarget.of(film,film.id);
        for(String bad:new String[]{"{}","{\"streams\":[null]}",STREAMS.replace("1080","\"1080\""),
                STREAMS.replace("1080","360"),STREAMS.replace("480","1080"),STREAMS.replace("1080","720.5"),
                STREAMS.replace("480","720").replace("1080","480"),STREAMS.replace(VIDEO,"https://cache.libria.fun.example.com/x.m3u8"),
                STREAMS.replace(VIDEO,"http://cache.libria.fun/x.m3u8"),STREAMS.replace(VIDEO,"https://other.net/x.m3u8"),
                STREAMS.replace(VIDEO,"https://cache.libria.fun@other.net/x.m3u8"),STREAMS.replace(VIDEO,"https://cache.libria.fun/x.mp4")}){
            AniLiberty online=ProviderStub.liberty(()->new Reply(bad));
            IOException error=assertThrows(IOException.class,()->online.resolve(target));
            assertFalse(error.getMessage().contains("://"));
            assertNull(error.getCause());
        }
    }

    @Test public void onlyLocalAnimeQueriesIncludeTheTwoCatalogIds()throws Exception{
        Film series=new Film("{'id':'anime-40','name':'Тест','type':'series','shiki':40,'liberty':73}");
        RemoteStreams.Query query=StreamTarget.of(series,"anime-40:2:7").query();
        JSONObject data=query.localJson();
        assertTrue(data.getBoolean("anime"));
        assertEquals(40,data.getInt("shiki"));
        assertEquals(73,data.getInt("liberty"));
        assertEquals(2,data.getInt("season"));
        assertEquals(7,data.getInt("episode"));
        Film movie=new Film("{'id':'film','name':'Тест','shiki':40,'liberty':73}");
        JSONObject ordinary=StreamTarget.of(movie,"film").query().localJson();
        for(String key:new String[]{"anime","shiki","liberty"}){
            assertFalse(ordinary.has(key));
            assertFalse(query.json().has(key));
        }
    }

    private static JSONObject response()throws JSONException{
        JSONObject item=new JSONObject().put("id",ID).put("title","Тест").put("audio","Русская озвучка")
                .put("provider","AniLiberty").put("studios",new JSONArray().put("AniLiberty"));
        return new JSONObject().put("results",new JSONArray().put(item));
    }

    @Test public void studioAndProviderAreLocalOnlyEvenWithAnOrdinaryRemoteId()throws Exception{
        JSONObject data=response();
        List<RemoteStreams.Result> local=RemoteStreams.results(data,new HashMap<>());
        assertEquals(1,local.size());
        assertEquals("AniLiberty",local.get(0).provider);
        assertEquals(Collections.singletonList("AniLiberty"),local.get(0).studios);
        assertTrue(RemoteStreams.results(data,null).isEmpty());
        data.getJSONArray("results").getJSONObject(0).put("id",ID.substring(6));
        assertTrue(RemoteStreams.results(data,null).isEmpty());
    }

    @Test public void cachedSelectionCannotCrossEitherCatalogId()throws Exception{
        try{
            RemoteStreams.Query query=anime(40,73);
            String results=response().toString();
            new EmbeddedStreams("https://example.test",()->new Reply(results)).search(query);
            assertTrue(hasSelection(anime(40,73)));
            assertFalse(hasSelection(anime(41,73)));
            assertFalse(hasSelection(anime(40,74)));
        }finally{EmbeddedStreams.clearSelection();}
    }
    private static RemoteStreams.Query anime(int shiki,int liberty){
        return new RemoteStreams.Query("Тест","Test",2025,1,1,false,true,shiki,liberty);
    }
    private static boolean hasSelection(RemoteStreams.Query query)throws Exception{
        Reply reply=new Reply("{\"length\":42}");
        EmbeddedStreams client=new EmbeddedStreams("https://example.test",()->reply);
        try{
            client.play(query,ID);
            return new JSONObject(reply.sent.toString("UTF-8")).has("selection");
        }finally{client.cancel();}
    }
    private static final class Reply extends Process {
        final ByteArrayOutputStream sent=new ByteArrayOutputStream();
        final String text;
        Reply(String text){this.text=text;}
        @Override public OutputStream getOutputStream(){return sent;}
        @Override public InputStream getInputStream(){return new ByteArrayInputStream((text+"\n").getBytes(UTF_8));}
        @Override public InputStream getErrorStream(){return new ByteArrayInputStream(new byte[0]);}
        @Override public void destroy(){}
        @Override public int waitFor(){return 0;}
        @Override public int exitValue(){return 0;}
    }

    @Test public void partialStatusFormsACompleteSentenceBeforeTheTitle()throws Exception{
        JSONObject status=new JSONObject().put("total",5).put("completed",1);
        assertEquals("Ответил 1 из 5 источников. Тест",EmbeddedStreams.sourceSummary(status)+"Тест");
        assertEquals("Ответили 4 из 5 источников. ",EmbeddedStreams.sourceSummary(status.put("completed",4)));
        assertEquals("Источники не ответили. ",EmbeddedStreams.sourceSummary(status.put("completed",0)));
        assertEquals("",EmbeddedStreams.sourceSummary(status.put("completed",7)));
        assertEquals("",EmbeddedStreams.sourceSummary(null));
    }
}
