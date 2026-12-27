package tv.luch.cinema;

import android.content.Context;
import android.content.ContextWrapper;
import android.content.SharedPreferences;
import java.io.*;
import java.lang.reflect.Proxy;
import java.net.SocketTimeoutException;
import java.util.*;
import java.util.concurrent.*;
import org.json.*;
import org.junit.*;
import static java.nio.charset.StandardCharsets.UTF_8;
import static org.junit.Assert.*;

/** In-memory child process only. No test starts the native engine or contacts any peer. */
public class EmbeddedStreamsTest {
    private static final String ORIGIN="https://jac.red";
    private static final String ID="local_"+"a".repeat(43);
    private static final String OTHER="local_"+"b".repeat(43);
    private static final long LENGTH=20L*1024*1024*1024;
    private static final String PLAY="{\"length\":"+LENGTH+"}\n";
    private static final RemoteStreams.Query QUERY=new RemoteStreams.Query("Тест","Example",2026,1,3,true);

    @After public void clear(){EmbeddedStreams.clearSelection();}

    @Test public void httpIsExplicitAndConfinedToTheLocalCatalog(){
        assertEquals(ORIGIN,RemoteStreams.normalizeLocalOrigin(" HTTPS://JAC.red:443/ "));
        assertEquals("http://catalog.example",RemoteStreams.normalizeLocalOrigin("http://catalog.example:80/"));
        assertEquals("http://catalog.example:8443",RemoteStreams.normalizeLocalOrigin("http://CATALOG.example:8443"));
        for(String bad:new String[]{"","jac.red","file:///tmp/engine","http://user@catalog.example",
                "http://catalog.example/path","https://catalog.example?k=token","https://catalog.example#fragment"})
            assertThrows(IllegalArgumentException.class,()->RemoteStreams.normalizeLocalOrigin(bad));
        assertThrows(IllegalArgumentException.class,()->RemoteStreams.normalizeOrigin("http://catalog.example"));
    }

    @Test public void requiresExplicitOptInAndBlocksOldSelectionsBeforeAnyNetworkOrProcess()throws Exception{
        Map<String,Object> settings=new HashMap<>();
        Context context=new ContextWrapper(null){
            @Override public Context getApplicationContext(){return this;}
            @Override public SharedPreferences getSharedPreferences(String name,int mode){
                ClassLoader cl=getClass().getClassLoader();
                return (SharedPreferences)Proxy.newProxyInstance(cl,new Class[]{SharedPreferences.class},(p,m,a)->{
                    if(m.getName().startsWith("get"))return settings.getOrDefault(a[0],a[1]);
                    return Proxy.newProxyInstance(cl,new Class[]{SharedPreferences.Editor.class},(e,op,args)->{
                        if(op.getName().equals("commit"))return true;
                        if(op.getName().equals("clear"))settings.clear();
                        else settings.put((String)args[0],args[1]);
                        return e;
                    });
                });
            }
        };
        assertNull(RemoteStreams.load(context));
        RemoteStreams.save(context,RemoteStreams.Config.local(context,ORIGIN));
        RemoteStreams.Config local=RemoteStreams.load(context);
        assertTrue(local.local());
        assertEquals(ORIGIN,local.origin);
        assertFalse(settings.containsKey("token"));
        assertTrue(RemoteStreams.isLocalId(ID));
        assertFalse(RemoteStreams.isLocalId(ID+"b"));
        assertFalse(RemoteStreams.isLocalId(ID.substring(6)));
        RemoteStreams remote=new RemoteStreams(new RemoteStreams.Config("https://gateway.example","x".repeat(32)),
                url->{throw new AssertionError("Unexpected gateway request");});
        IOException remoteError=assertThrows(IOException.class,()->remote.play(QUERY,ID));
        IOException localError=assertThrows(IOException.class,()->new RemoteStreams(local).play(QUERY,ID.substring(6)));
        assertEquals("Режим просмотра изменился. Выберите раздачу ещё раз",remoteError.getMessage());
        assertEquals(remoteError.getMessage(),localError.getMessage());
        settings.remove("local_enabled");
        assertNull(RemoteStreams.load(context));
        RemoteStreams.save(context,null);
        assertTrue(settings.isEmpty());
    }

    @Test public void localSourcesRequireRussianSoundAndNeverPassThroughRemoteMode()throws Exception{
        JSONArray rows=new JSONArray();
        for(String provider:new String[]{"Кинозал","NNM-Club","The Pirate Bay","JacRed · anidub","JacRed · https://other.example","Unknown"}){
            String id="local_"+String.valueOf((char)('a'+rows.length())).repeat(43);
            rows.put(new JSONObject().put("id",id).put("provider",provider).put("title","Круг").put("audio","Русская озвучка"));
        }
        rows.put(new JSONObject(rows.getJSONObject(0).toString()).put("audio","Русские субтитры").put("id","local_"+"g".repeat(43)));
        JSONObject response=new JSONObject().put("results",rows)
                .put("sources",new JSONObject().put("total",4).put("completed",3));
        Stub process=new Stub(response+"\n");
        EmbeddedStreams local=client(process);
        assertEquals(4,local.search(QUERY).size());
        assertEquals("Ответили 3 из 4 источников. ",local.sourceSummary());
        assertTrue(RemoteStreams.results(response,null).isEmpty());
        process.assertStopped();
    }

    @Test public void noResidualProcessAfterHealthSearchOrFailedPlay()throws Exception{
        Stub health=new Stub("{\"ok\":true}\n");
        client(health).health();
        assertEquals("health",health.request().getString("op"));
        health.assertStopped();
        Stub empty=new Stub("{\"results\":[]}\n");
        assertTrue(client(empty).search(QUERY).isEmpty());
        empty.assertStopped();
        for(String code:new String[]{"network","unavailable","noPeers","metadata","episode","storage","https://secret.test/abc"}){
            Stub failed=new Stub("{\"error\":\""+code+"\"}\n");
            IOException error=assertThrows(IOException.class,()->client(failed).play(QUERY,ID));
            assertFalse(error.getMessage().contains(code));
            assertEquals(code.startsWith("https"),error.getMessage().equals("Ошибка встроенного движка"));
            if(code.equals("noPeers"))assertTrue(error.getMessage().contains("12 секунд"));
            assertNull(error.getCause());
            failed.assertStopped();
        }
    }

    private static Stub searchForProbes(String hash)throws Exception{
        JSONArray rows=new JSONArray();
        for(int i=0;i<10;i++){
            String id="local_"+String.valueOf((char)('a'+i)).repeat(43);
            rows.put(new JSONObject().put("id",id).put("provider","RuTor").put("title","Тест")
                    .put("audio","Русский дубляж").put("height",i==1?720:1080).put("seeds",i==2?0:894)
                    .put("key",hash));
        }
        return new Stub(new JSONObject().put("results",rows)+"\n");
    }

    @Test public void probesUseFirstSixDistinctLocalRowsAfterFiltering()throws Exception{
        List<RemoteStreams.Result> rows=client(searchForProbes("1".repeat(40))).search(QUERY);
        List<RemoteStreams.Result> visible=StreamMenu.filterResults(rows,true,1080);
        visible.add(1,visible.get(0));
        assertEquals(Arrays.asList(rows.get(0),rows.get(3),rows.get(4),rows.get(5),rows.get(6),rows.get(7)),
                StreamMenu.probeCandidates(visible));
    }

    @Test public void missingSnapshotAndRemoteRowsCannotStartProbes()throws Exception{
        for(String hash:new String[]{null,"bad","z".repeat(40)}){
            Stub search=searchForProbes(hash);
            List<RemoteStreams.Result> rows=client(search).search(QUERY);
            assertFalse(rows.isEmpty());
            assertTrue(StreamMenu.probeCandidates(rows).isEmpty());
            assertFalse(rows.get(0).probe());
        }
        JSONObject remote=new JSONObject().put("id","r".repeat(43)).put("provider","RuTor")
                .put("title","Тест").put("audio","Русский дубляж").put("key","1".repeat(40));
        List<RemoteStreams.Result> rows=RemoteStreams.results(new JSONObject().put("results",new JSONArray().put(remote)),null);
        assertTrue(StreamMenu.probeCandidates(rows).isEmpty());
        assertFalse(rows.get(0).probe());
    }

    @Test public void probesUseOriginalSnapshotAfterCacheExpiryAndAnotherSearch()throws Exception{
        Stub first=new Stub("{\"verified\":true}\n"),second=new Stub("{\"verified\":true}\n");
        Queue<Stub> children=new ArrayDeque<>(Arrays.asList(searchForProbes("1".repeat(40)),
                searchForProbes("2".repeat(40)),first,second));
        EmbeddedStreams client=new EmbeddedStreams(ORIGIN,children::remove);
        RemoteStreams.Result original=client.search(QUERY).get(0);
        RemoteStreams.Query next=new RemoteStreams.Query("Тест","Example",2026,1,4,true);
        RemoteStreams.Result replacement=client.search(next).get(0);
        assertEquals(original.id,replacement.id);
        EmbeddedStreams.clearSelection();
        assertTrue(original.probe());
        assertTrue(replacement.probe());
        assertEquals(3,first.request().getJSONObject("query").getInt("episode"));
        assertEquals("1".repeat(40),first.request().getJSONObject("selection").getString("key"));
        assertEquals(4,second.request().getJSONObject("query").getInt("episode"));
        assertEquals("2".repeat(40),second.request().getJSONObject("selection").getString("key"));
        assertFalse(playRequest(ORIGIN,QUERY,ID).has("selection"));
    }

    @Test public void probesRequirePositiveBooleanWithoutReplacingPlaybackSelection()throws Exception{
        Queue<Stub> children=new ArrayDeque<>();
        children.add(searchForProbes("1".repeat(40)));
        RemoteStreams.Result row=new EmbeddedStreams(ORIGIN,children::remove).search(QUERY).get(0);
        for(String reply:new String[]{"","bad\n","{}\n","{\"verified\":false}\n","{\"verified\":\"true\"}\n",
                "{\"error\":\"noPeers\",\"verified\":true}\n","{\"length\":123}\n"}){
            Stub child=new Stub(reply);
            children.add(child);
            assertFalse(row.probe());
            child.assertStopped();
        }
        Stub ok=new Stub("{\"verified\":true}\n");
        children.add(ok);
        assertTrue(row.probe());
        ok.assertStopped();
        JSONObject command=ok.request();
        assertEquals("probe",command.getString("op"));
        assertEquals(ID,command.getString("id"));
        assertEquals(3,command.getJSONObject("query").getInt("episode"));
        assertEquals(ID,command.getJSONObject("selection").getString("id"));
        assertEquals(OTHER,playRequest(ORIGIN,QUERY,OTHER).getJSONObject("selection").getString("id"));
    }

    @Test public void cancellingProbeStopsItsChildWithoutCancellingAnotherProbe()throws Exception{
        Gate gate=new Gate(bytes("{\"verified\":true}\n"));
        Stub blocked=new Stub(gate),other=new Stub("{\"verified\":true}\n");
        Queue<Stub> children=new ConcurrentLinkedQueue<>(Arrays.asList(searchForProbes("1".repeat(40)),blocked,other));
        EmbeddedStreams client=new EmbeddedStreams(ORIGIN,children::remove);
        List<RemoteStreams.Result> rows=client.search(QUERY);
        FutureTask<Boolean> first=new FutureTask<>(rows.get(0)::probe);
        new Thread(first).start();
        try{
            assertTrue(gate.waiting.await(2,TimeUnit.SECONDS));
            assertTrue(rows.get(1).probe());
            other.assertStopped();
            assertTrue(first.cancel(true));
            blocked.assertStopped();
        }finally{gate.open.countDown();first.cancel(true);}
    }

    @Test public void reusesOnlyTheValidatedRowForSameCatalogEpisodeAndRelease()throws Exception{
        JSONArray rows=new JSONArray();
        for(String provider:new String[]{"RuTor","RuTracker","RuTracker.RU","MegaPeer","Other"}){
            String id="local_"+String.valueOf((char)('a'+rows.length())).repeat(43);
            rows.put(new JSONObject().put("id",id).put("provider",provider).put("title","Тест")
                    .put("audio","Русский дубляж").put("internal","local-only"));
        }
        rows.put(new JSONObject(rows.getJSONObject(0).toString()).put("audio","Русские субтитры")
                .put("id","local_"+"f".repeat(43)));
        Stub search=new Stub(new JSONObject().put("results",rows)+"\n");
        List<RemoteStreams.Result> results=client(search).search(QUERY);
        assertEquals(4,results.size());
        assertEquals("MegaPeer",results.get(3).provider);
        assertEquals("search",search.request().getString("op"));
        assertEquals(ORIGIN,search.request().getString("origin"));
        assertEquals(3,search.request().getJSONObject("query").getInt("episode"));
        assertFalse(search.request().has("selection"));
        search.assertStopped();
        JSONObject play=playRequest(ORIGIN,QUERY,ID);
        assertEquals("play",play.getString("op"));
        assertEquals(ID,play.getString("id"));
        assertEquals("local-only",play.getJSONObject("selection").getString("internal"));
        assertEquals(OTHER,playRequest(ORIGIN,QUERY,OTHER).getJSONObject("selection").getString("id"));
        RemoteStreams.Query next=new RemoteStreams.Query("Тест","Example",2026,1,4,true);
        assertFalse(playRequest(ORIGIN,next,ID).has("selection"));
        assertFalse(playRequest("http://jac.red",QUERY,ID).has("selection"));
        assertFalse(playRequest(ORIGIN,QUERY,"local_"+"e".repeat(43)).has("selection"));
        EmbeddedStreams.clearSelection();
        assertFalse(playRequest(ORIGIN,QUERY,ID).has("selection"));
    }

    private static JSONObject playRequest(String origin,RemoteStreams.Query query,String id)throws Exception{
        Stub play=new Stub(PLAY);
        EmbeddedStreams client=new EmbeddedStreams(origin,()->play);
        String sid=client.play(query,id);
        client.closeSession(sid);
        play.assertStopped();
        return play.request();
    }

    @Test public void bufferedRandomAccessUses64BitOffsetsAndStopsOnlyOnSessionExit()throws Exception{
        Stub child=new Stub(new SequenceInputStream(bytes(PLAY),frames("abcd","ef","gh")));
        EmbeddedStreams client=client(child);
        String sid=client.play(QUERY,ID);
        try{
            EmbeddedStreams.Channel ch=client.playback(sid);
            assertThrows(IllegalArgumentException.class,()->client.playback(OTHER));
            byte[] out=new byte[8];
            assertEquals(2,ch.read(0,out,0,2));
            assertEquals(2,ch.read(2,out,2,2));
            assertEquals(2,ch.read(LENGTH-2,out,4,2));
            assertEquals(-1,ch.read(LENGTH,out,6,2));
            assertThrows(IOException.class,()->ch.read(LENGTH+1,out,6,2));
            client.closeSession(OTHER);
            assertEquals(2,ch.read(500,out,6,2));
            assertEquals("abcdefgh",new String(out,UTF_8));
            assertEquals("0 131072\n21474836478 2\n500 131072\n",child.readCommands());
            client.closeSession(sid);
            child.assertStopped();
            assertThrows(InterruptedIOException.class,()->ch.read(0,out,0,1));
        }finally{client.cancel();}
    }

    @Test public void interruptedSeekDrainsTheAbandonedFrameWithoutChangingTheCallersBuffer()throws Exception{
        Gate gate=new Gate(frames("stale","new"));
        Stub child=new Stub(new SequenceInputStream(bytes(PLAY),gate));
        EmbeddedStreams client=client(child);
        ExecutorService caller=Executors.newSingleThreadExecutor();
        try{
            EmbeddedStreams.Channel ch=client.playback(client.play(QUERY,ID));
            byte[] abandoned=new byte[5],out=new byte[3];
            CountDownLatch returned=new CountDownLatch(1);
            Future<Integer> earlier=caller.submit(()->{
                try{return ch.read(0,abandoned,0,5);}
                finally{returned.countDown();}
            });
            assertTrue(gate.waiting.await(2,TimeUnit.SECONDS));
            earlier.cancel(true);
            assertTrue(returned.await(2,TimeUnit.SECONDS));
            Future<Integer> fresh=caller.submit(()->ch.read(500,out,0,3));
            gate.open.countDown();
            assertEquals(3,(int)fresh.get(2,TimeUnit.SECONDS));
            assertEquals("new",new String(out,UTF_8));
            assertArrayEquals(new byte[5],abandoned);
            assertEquals("0 131072\n500 131072\n",child.readCommands());
        }finally{gate.open.countDown();caller.shutdownNow();client.cancel();}
        child.assertStopped();
    }

    @Test public void bulkCommandTimeoutIncludesWritingStdin()throws Exception{
        Stub blocked=new Stub("[]"){
            @Override public OutputStream getOutputStream(){
                return new OutputStream(){
                    @Override public void write(int value)throws IOException{
                        try{stopped.await(5,TimeUnit.SECONDS);}
                        catch(InterruptedException ignored){throw new InterruptedIOException();}
                    }
                };
            }
        };
        EmbeddedStreams.Channel channel=new EmbeddedStreams.Channel(()->blocked);
        assertThrows(SocketTimeoutException.class,()->channel.exchange(new byte[1],1024,500));
        blocked.assertStopped();
    }

    @Test public void cancellationAndTimeoutReleaseStalledPipes()throws Exception{
        Gate gate=new Gate(bytes(""));
        Stub child=new Stub(new SequenceInputStream(bytes(PLAY),gate));
        EmbeddedStreams client=client(child);
        ExecutorService caller=Executors.newSingleThreadExecutor();
        try{
            EmbeddedStreams.Channel ch=client.playback(client.play(QUERY,ID));
            Future<Integer> read=caller.submit(()->ch.read(0,new byte[1],0,1));
            assertTrue(gate.waiting.await(2,TimeUnit.SECONDS));
            client.cancel();
            child.assertStopped();
            ExecutionException error=assertThrows(ExecutionException.class,()->read.get(2,TimeUnit.SECONDS));
            assertTrue(error.getCause() instanceof InterruptedIOException);
            assertThrows(InterruptedIOException.class,()->client.search(QUERY));
        }finally{gate.open.countDown();caller.shutdownNow();client.cancel();}
        Gate start=new Gate(bytes(""));
        Stub stuck=new Stub(start);
        EmbeddedStreams.Channel channel=new EmbeddedStreams.Channel(()->stuck);
        try{
            assertThrows(SocketTimeoutException.class,()->channel.start(new JSONObject().put("op","health"),200));
            stuck.assertStopped();
        }finally{start.open.countDown();channel.stop();}
    }

    @Test public void closingTheAnimeMenuStopsTheProcessAndAllowsRetry()throws Exception{
        Film film=new Film("{'id':'anime-40','name':'Тест','year':2023,'shiki':40}");
        StreamTarget movie=StreamTarget.of(film,film.id);
        Gate gate=new Gate(bytes(""));
        Stub pending=new Stub(gate),retry=new Stub("{\"streams\":[]}\n");
        Queue<Stub> replies=new ArrayDeque<>(Arrays.asList(pending,retry));
        AniLiberty online=ProviderStub.liberty(replies::remove);
        FutureTask<List<Source>> check=new FutureTask<>(()->online.resolve(movie));
        new Thread(check).start();
        try{
            assertTrue(gate.waiting.await(2,TimeUnit.SECONDS));
            check.cancel(true);
            pending.assertStopped();
        }finally{gate.open.countDown();}
        assertTrue(online.resolve(movie).isEmpty());
        retry.assertStopped();
    }

    @Test public void readErrorsAndInvalidFrameSizesCannotCorruptTheNextBlock()throws Exception{
        for(int count:new int[]{0,-1,-2,131073}){
            ByteArrayOutputStream b=new ByteArrayOutputStream();
            new DataOutputStream(b).writeInt(count);
            Stub child=new Stub(new SequenceInputStream(bytes(PLAY),new ByteArrayInputStream(b.toByteArray())));
            EmbeddedStreams client=client(child);
            try{
                EmbeddedStreams.Channel ch=client.playback(client.play(QUERY,ID));
                assertThrows(IOException.class,()->ch.read(0,new byte[1],0,1));
            }finally{client.cancel();}
            child.assertStopped();
        }
    }

    @Test public void manualChoiceSendsNativeIndexAndKeepsSession()throws Exception{
        Stub child=new Stub("{'error':'episode','files':[{'index':8,'name':'B.mkv','size':80},{'index':32,'name':'A.mkv','size':90}]}\n"+PLAY);
        EmbeddedStreams client=client(child);
        try{
            String id=client.play(QUERY,ID,files->{
                assertEquals(2,files.size());assertEquals("A.mkv",files.get(1).name);
                return 1;
            });
            assertTrue(child.request().getBoolean("allowFileChoice"));
            assertEquals(32,new JSONObject(child.readCommands()).getInt("fileIndex"));
            assertNotNull(client.playback(id));
        }finally{client.cancel();}
        child.assertStopped();
    }
    @Test public void invalidChoiceNeverSendsFileCommand()throws Exception{
        Stub child=new Stub("{'error':'episode','files':[{'index':4,'name':'B.mkv','size':80}]}\n"+PLAY);
        assertThrows(IOException.class,()->client(child).play(QUERY,ID,files->9));
        assertEquals("",child.readCommands());
        child.assertStopped();
    }
    @Test public void backInterruptsPendingFileChoice()throws Exception{
        Stub child=new Stub("{'error':'episode','files':[{'index':4,'name':'B.mkv','size':80}]}\n");
        EmbeddedStreams client=client(child);
        CountDownLatch waiting=new CountDownLatch(1);
        FutureTask<String> play=new FutureTask<>(()->client.play(QUERY,ID,files->{
            waiting.countDown();new CountDownLatch(1).await();return 0;
        }));
        new Thread(play).start();
        try{
            assertTrue(waiting.await(2,TimeUnit.SECONDS));
            client.cancel();
            assertTrue(assertThrows(ExecutionException.class,()->play.get(2,TimeUnit.SECONDS)).getCause() instanceof IOException);
            child.assertStopped();
        }finally{client.cancel();}
    }

    private static EmbeddedStreams client(Stub child){return new EmbeddedStreams(ORIGIN,()->child);}
    private static InputStream bytes(String value){return new ByteArrayInputStream(value.getBytes(UTF_8));}
    private static InputStream frames(String... blocks)throws IOException{
        ByteArrayOutputStream b=new ByteArrayOutputStream();
        DataOutputStream data=new DataOutputStream(b);
        for(String value:blocks){
            byte[] block=value.getBytes(UTF_8);
            data.writeInt(block.length);
            data.write(block);
        }
        return new ByteArrayInputStream(b.toByteArray());
    }
    private static final class Gate extends FilterInputStream {
        final CountDownLatch waiting=new CountDownLatch(1),open=new CountDownLatch(1);
        Gate(InputStream input){super(input);}
        @Override public int read(byte[] out,int pos,int size)throws IOException{
            waiting.countDown();
            try{if(!open.await(5,TimeUnit.SECONDS))throw new IOException();}
            catch(InterruptedException ignored){throw new InterruptedIOException();}
            return super.read(out,pos,size);
        }
    }
    static class Stub extends Process {
        final ByteArrayOutputStream sent=new ByteArrayOutputStream();
        final CountDownLatch stopped=new CountDownLatch(1);
        final InputStream input;
        Stub(String reply){this(bytes(reply));}
        Stub(InputStream input){this.input=input;}
        JSONObject request()throws JSONException{return new JSONObject(new String(sent.toByteArray(),UTF_8).split("\n")[0]);}
        String readCommands(){return new String(sent.toByteArray(),UTF_8).split("\n",2)[1];}
        void assertStopped()throws InterruptedException{assertTrue(stopped.await(2,TimeUnit.SECONDS));}
        @Override public OutputStream getOutputStream(){return sent;}
        @Override public InputStream getInputStream(){return input;}
        @Override public InputStream getErrorStream(){return bytes("");}
        @Override public void destroy(){stopped.countDown();}
        @Override public int waitFor(){return 0;}
        @Override public int exitValue(){return 0;}
    }
}
