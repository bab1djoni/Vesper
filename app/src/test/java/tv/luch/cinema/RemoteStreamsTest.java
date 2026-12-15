package tv.luch.cinema;

import java.io.*;
import java.net.*;
import java.security.cert.Certificate;
import java.util.*;
import java.util.concurrent.*;
import javax.net.ssl.HttpsURLConnection;
import org.json.*;
import org.junit.Test;
import static java.nio.charset.StandardCharsets.UTF_8;
import static org.junit.Assert.*;

public class RemoteStreamsTest {
    private static final String ORIGIN="https://video.example:9443";
    private static final String TOKEN="0123456789abcdefgh_ABCDEFGHIJKL-";
    private static final String ID="movie-0123456789abcdef";
    private static final String SESSION="temporary-session-id";
    private final RemoteStreams.Config config=new RemoteStreams.Config(ORIGIN,TOKEN);
    private final RemoteStreams.Query query=new RemoteStreams.Query("Тест","Example",2025,2,6,true);

    @Test public void restrictsCredentialsToOneHttpsOrigin(){
        assertEquals(ORIGIN,RemoteStreams.normalizeOrigin(" HTTPS://ViDeO.example:9443/ "));
        assertEquals("https://video.example",RemoteStreams.normalizeOrigin("https://video.example:443/"));
        assertEquals("https://[::1]:9443",RemoteStreams.normalizeOrigin("https://[::1]:9443"));
        for(String address:new String[]{null,"","https:video.example","http://video.example","file:///tmp/x",
                "https://a.example:0","https://a.example:65536","https://a.example:","https://user@a.example",
                "https://video.example@evil.example","https://a.example\\@evil.example",
                "https://video.example/#a","https://video.example/path","https://video.example/?access="+TOKEN}){
            Exception error=assertThrows(IllegalArgumentException.class,()->new RemoteStreams.Config(address,TOKEN));
            assertFalse(error.toString().contains(TOKEN));
        }
        for(String token:new String[]{null,"short",TOKEN+"\r\nX-Header: bad",TOKEN+"+",TOKEN.repeat(5)})
            assertThrows(IllegalArgumentException.class,()->new RemoteStreams.Config(ORIGIN,token));
        assertFalse(config.toString().contains(TOKEN));
    }

    @Test public void searchForOneEpisodeDoesNotStartStreamsOrTrustInjectedUrls()throws Exception{
        JSONObject valid=new JSONObject().put("id",ID).put("provider","RuTor")
                .put("audio","Русский дубляж").put("title","Тест 1080p").put("height",1080)
                .put("codec","H.264").put("bytes",21474836480L).put("seeds",37);
        JSONArray items=new JSONArray().put(valid).put(valid)
                .put(new JSONObject(valid.toString()).put("id",ID+"1").put("audio","Русские субтитры"))
                .put(new JSONObject(valid.toString()).put("id",ID+"2").put("provider","Other"))
                .put(new JSONObject(valid.toString()).put("id","https://tracker.example/123"))
                .put(new JSONObject(valid.toString()).put("id",ID+"3").put("title","magnet:?xt=secret"))
                .put(new JSONObject(valid.toString()).put("id",ID+"4").put("provider","RuTracker.RU")
                        .put("audio","Русская озвучка").put("seeds",JSONObject.NULL));
        List<Response> sent=new ArrayList<>();
        String reply=new JSONObject().put("results",items).toString();
        RemoteStreams client=new RemoteStreams(config,url->{
            Response resp=new Response(url,200,reply);sent.add(resp);return resp;
        });
        List<RemoteStreams.Result> results=client.search(query);
        assertEquals(1,sent.size());
        Response resp=sent.get(0);
        assertEquals(ORIGIN+"/v1/search",resp.getURL().toString());
        assertEquals("POST",resp.getRequestMethod());
        assertEquals("Bearer "+TOKEN,resp.getRequestProperty("Authorization"));
        assertFalse(resp.getInstanceFollowRedirects());
        assertEquals(20000,resp.getReadTimeout());
        JSONObject body=new JSONObject(resp.body.toString("UTF-8"));
        assertEquals("Тест",body.getString("title"));
        assertEquals("Example",body.getString("original"));
        assertEquals(2025,body.getInt("year"));
        assertEquals(2,body.getInt("season"));
        assertEquals(6,body.getInt("episode"));
        assertTrue(body.getBoolean("chiq"));
        assertFalse(body.has("id"));
        assertEquals(2,results.size());
        assertEquals(21474836480L,results.get(0).bytes);
        assertEquals("H.264",results.get(0).codec);
        assertEquals(37,results.get(0).seeds);
        assertEquals(-1,results.get(1).seeds);
    }

    @Test public void senuProviderIsAllowedOnlyForLocalCatalog()throws Exception{
        String localId="local_"+"s".repeat(43);
        JSONObject item=new JSONObject().put("id",localId).put("provider","SENU")
            .put("audio","Русская озвучка").put("title","Тест").put("height",1080)
            .put("studios",new JSONArray().put("SENU"));
        Map<String,JSONObject> localRows=new HashMap<>();
        List<RemoteStreams.Result> local=RemoteStreams.results(new JSONObject().put("results",new JSONArray().put(item)),localRows);
        assertEquals(1,local.size());
        assertEquals("SENU",local.get(0).provider);
        assertTrue(localRows.containsKey(localId));
        assertTrue(RemoteStreams.results(new JSONObject().put("results",new JSONArray().put(item)),null).isEmpty());
        JSONObject remoteId=new JSONObject(item.toString()).put("id",ID);
        assertTrue(RemoteStreams.results(new JSONObject().put("results",new JSONArray().put(remoteId)),null).isEmpty());
        assertTrue(RemoteStreams.results(new JSONObject().put("results",new JSONArray().put(remoteId)),new HashMap<>()).isEmpty());
        JSONObject badAudio=new JSONObject(item.toString()).put("audio","Русские субтитры");
        assertTrue(RemoteStreams.results(new JSONObject().put("results",new JSONArray().put(badAudio)),new HashMap<>()).isEmpty());
    }

    @Test public void refusesRedirectsAndRedactsNetworkErrors()throws Exception{
        for(int code:new int[]{301,302,307,308,401,403,429,503}){
            List<URL> contacted=new ArrayList<>();
            RemoteStreams client=new RemoteStreams(config,url->{
                contacted.add(url);
                return new Response(url,code,TOKEN);
            });
            IOException error=assertThrows(IOException.class,client::health);
            assertTrue(error.getMessage().contains(String.valueOf(code)));
            assertFalse(error.toString().contains(TOKEN));
            assertEquals(1,contacted.size());
            assertEquals(ORIGIN+"/v1/health",contacted.get(0).toString());
        }
        RemoteStreams down=new RemoteStreams(config,url->{throw new IOException(ORIGIN+TOKEN);});
        IOException error=assertThrows(IOException.class,()->down.search(query));
        assertFalse(error.toString().contains(TOKEN));
        assertNull(error.getCause());
    }

    @Test public void acceptsOnlyOpaqueIdsAndDeletesEvenAfterCancellation()throws Exception{
        List<Response> sent=new ArrayList<>();
        RemoteStreams client=new RemoteStreams(config,url->{
            Response reply=new Response(url,200,"{\"session\":\""+SESSION+"\"}");
            sent.add(reply);return reply;
        });
        assertThrows(IOException.class,()->client.play(query,"https://other.example"));
        assertTrue(sent.isEmpty());
        assertEquals(SESSION,client.play(query,ID));
        assertEquals(75000,sent.get(0).getReadTimeout());
        assertEquals(ID,new JSONObject(sent.get(0).body.toString("UTF-8")).getString("id"));
        client.cancel();
        assertThrows(InterruptedIOException.class,()->client.search(query));
        client.closeSession("../v1/health");
        client.closeSession(SESSION);
        assertEquals(2,sent.size());
        assertEquals("DELETE",sent.get(1).getRequestMethod());
        assertEquals(ORIGIN+"/v1/stream/"+SESSION,sent.get(1).getURL().toString());
        assertFalse(sent.get(1).getInstanceFollowRedirects());
    }

    @Test public void cancellationInterruptsConcurrentRequests()throws Exception{
        CountDownLatch started=new CountDownLatch(2),stopped=new CountDownLatch(2);
        RemoteStreams client=new RemoteStreams(config,url->new Response(url,200,"{}"){
            @Override public int getResponseCode()throws IOException{
                started.countDown();
                try{stopped.await(4,TimeUnit.SECONDS);}catch(InterruptedException ignored){}
                throw new IOException("closed");
            }
            @Override public void disconnect(){stopped.countDown();}
        });
        ExecutorService workers=Executors.newFixedThreadPool(2);
        try{
            Callable<Void> probe=()->{client.health();return null;};
            Future<Void> one=workers.submit(probe),two=workers.submit(probe);
            assertTrue(started.await(2,TimeUnit.SECONDS));
            client.cancel();
            assertTrue(stopped.await(2,TimeUnit.SECONDS));
            for(Future<Void> work:Arrays.asList(one,two)){
                ExecutionException error=assertThrows(ExecutionException.class,work::get);
                assertTrue(error.getCause() instanceof InterruptedIOException);
            }
        }finally{workers.shutdownNow();}
    }

    @Test public void seeksOver20GiBWithoutSkippingFromZero()throws Exception{
        long length=20L*1024*1024*1024;
        assertEquals("bytes=21474836450-",RemoteStreams.range(length-30,-1));
        assertEquals("bytes=21474836450-21474836459",RemoteStreams.range(length-30,10));
        assertEquals(30,RemoteStreams.rangeLength(206,"bytes 21474836450-21474836479/21474836480",length-30,-1));
        assertEquals(10,RemoteStreams.rangeLength(206,"bytes 21474836450-21474836459/21474836480",length-30,10));
        assertEquals(0,RemoteStreams.rangeLength(416,"bytes */"+length,length,-1));
        assertThrows(IOException.class,()->RemoteStreams.rangeLength(200,null,length-30,-1));
        assertThrows(IOException.class,()->RemoteStreams.rangeLength(206,"bytes 0-29/21474836480",length-30,-1));
        assertThrows(IOException.class,()->RemoteStreams.range(Long.MAX_VALUE-1,4));
    }

    private static class Response extends HttpsURLConnection {
        final ByteArrayOutputStream body=new ByteArrayOutputStream();
        final int code;
        final String reply;
        Response(URL url,int code,String reply){super(url);this.code=code;this.reply=reply;}
        @Override public OutputStream getOutputStream(){return body;}
        @Override public InputStream getInputStream(){return new ByteArrayInputStream(reply.getBytes(UTF_8));}
        @Override public int getResponseCode()throws IOException{return code;}
        @Override public String getHeaderField(String key){return "Location".equals(key)?"https://other.example":null;}
        @Override public void connect(){}
        @Override public void disconnect(){}
        @Override public boolean usingProxy(){return false;}
        @Override public String getCipherSuite(){return "test";}
        @Override public Certificate[] getLocalCertificates(){return null;}
        @Override public Certificate[] getServerCertificates(){return null;}
    }
}
