package tv.luch.cinema;

import java.io.*;
import java.util.*;
import org.json.*;
import org.junit.*;
import static java.nio.charset.StandardCharsets.UTF_8;
import static org.junit.Assert.*;

public class AniLibertyStreamsTest {
    private static final String ID="local_"+"a".repeat(43);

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
