package tv.luch.cinema;

import android.content.Context;
import android.content.SharedPreferences;
import android.net.Uri;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.Base64;
import androidx.media3.common.C;
import androidx.media3.common.PlaybackException;
import androidx.media3.datasource.BaseDataSource;
import androidx.media3.datasource.DataSource;
import androidx.media3.datasource.DataSourceException;
import androidx.media3.datasource.DataSpec;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;
import java.io.*;
import java.net.*;
import java.security.*;
import java.util.*;
import java.util.regex.*;
import javax.crypto.*;
import javax.crypto.spec.GCMParameterSpec;
import javax.net.ssl.HttpsURLConnection;
import javax.net.ssl.SSLException;
import static java.nio.charset.StandardCharsets.UTF_8;

/** One explicitly configured transport per operation. No tracker or media URL crosses this API. */
@androidx.annotation.OptIn(markerClass=androidx.media3.common.util.UnstableApi.class)
final class RemoteStreams {
    private static final String STORE="vesper.remote.v1", KEYSTORE="AndroidKeyStore";
    private static final Pattern ID=Pattern.compile("[A-Za-z0-9_-]{16,128}");
    private static final String STREAM="/v1/stream/", MEDIA_URI="vesper://private/video";
    private static final String INVALID="Некорректный ответ сервера";

    static final class Config {
        final String origin;
        private final String token;
        private final EmbeddedStreams.Launcher engine;
        Config(String origin,String token){
            this.origin=normalizeOrigin(origin);
            if(token==null||!token.matches("[A-Za-z0-9_-]{32,128}"))
                throw new IllegalArgumentException("Проверьте ключ сервера");
            this.token=token;
            engine=null;
        }
        static Config local(Context context,String origin){
            return new Config(EmbeddedStreams.launcher(context.getApplicationContext()),origin);
        }
        private Config(EmbeddedStreams.Launcher launcher,String origin){
            this.origin=normalizeLocalOrigin(origin);
            engine=Objects.requireNonNull(launcher);
            token=null;
        }
        boolean local(){return engine!=null;}
    }
    static String normalizeOrigin(String origin){
        return normalizeOrigin(origin,false);
    }
    static String normalizeLocalOrigin(String origin){
        return normalizeOrigin(origin,true);
    }
    private static String normalizeOrigin(String origin,boolean catalog){
        if(origin!=null&&origin.length()<=320)try{
            URI u=new URI(origin.trim()).parseServerAuthority();
            String host=u.getHost();
            int port=u.getPort();
            boolean http=catalog&&"http".equalsIgnoreCase(u.getScheme());
            if((http||"https".equalsIgnoreCase(u.getScheme()))&&host!=null&&u.getRawUserInfo()==null&&
                    !u.getRawAuthority().endsWith(":")&&!host.contains("%")&&port!=0&&port<=65535&&
                    (u.getRawPath().isEmpty()||"/".equals(u.getRawPath()))&&
                    u.getRawQuery()==null&&u.getRawFragment()==null)
                return (http?"http://":"https://")+host.toLowerCase(Locale.ROOT)+(port<0||port==(http?80:443)?"":":"+port);
        }catch(URISyntaxException ignored){}
        if(catalog)throw new IllegalArgumentException("Укажите адрес каталога с https:// или http:// без пути и параметров");
        throw new IllegalArgumentException("Введите HTTPS-адрес без пути и параметров");
    }

    static synchronized Config load(Context context){
        try{
            SharedPreferences p=context.getSharedPreferences(STORE,Context.MODE_PRIVATE);
            if(p.getBoolean("local_enabled",false))return Config.local(context,p.getString("catalog",null));
            String origin=p.getString("origin",null);
            if(origin==null)return null;
            Cipher cipher=Cipher.getInstance("AES/GCM/NoPadding");
            byte[] iv=Base64.decode(p.getString("iv",""),Base64.NO_WRAP);
            cipher.init(Cipher.DECRYPT_MODE,key(false),new GCMParameterSpec(128,iv));
            cipher.updateAAD(origin.getBytes(UTF_8));
            byte[] token=cipher.doFinal(Base64.decode(p.getString("token",""),Base64.NO_WRAP));
            return new Config(origin,new String(token,UTF_8));
        }catch(GeneralSecurityException|IOException|RuntimeException bad){return null;}
    }
    static synchronized void save(Context context,Config cfg)throws IOException{
        try{
            SharedPreferences.Editor edit=context.getSharedPreferences(STORE,Context.MODE_PRIVATE).edit().clear();
            if(cfg!=null&&cfg.local()){
                edit.putBoolean("local_enabled",true).putString("catalog",cfg.origin);
            }else if(cfg!=null){
                Cipher cipher=Cipher.getInstance("AES/GCM/NoPadding");
                cipher.init(Cipher.ENCRYPT_MODE,key(true));
                cipher.updateAAD(cfg.origin.getBytes(UTF_8));
                byte[] encrypted=cipher.doFinal(cfg.token.getBytes(UTF_8));
                edit.putString("origin",cfg.origin).putString("iv",Base64.encodeToString(cipher.getIV(),Base64.NO_WRAP))
                        .putString("token",Base64.encodeToString(encrypted,Base64.NO_WRAP));
            }
            if(!edit.commit())throw new IOException();
            EmbeddedStreams.clearSelection();
        }catch(GeneralSecurityException|IOException|RuntimeException bad){
            throw new IOException("Не удалось сохранить настройки в защищённом хранилище ТВ");
        }
    }
    private static SecretKey key(boolean create)throws GeneralSecurityException,IOException{
        KeyStore store=KeyStore.getInstance(KEYSTORE);
        store.load(null);
        SecretKey existing=(SecretKey)store.getKey(STORE,null);
        if(existing!=null)return existing;
        if(!create)throw new KeyStoreException();
        KeyGenerator g=KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES,KEYSTORE);
        g.init(new KeyGenParameterSpec.Builder(STORE,KeyProperties.PURPOSE_ENCRYPT|KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).build());
        return g.generateKey();
    }

    static final class Query {
        final String title,original;
        final int year,season,episode,shiki,liberty;
        final boolean chiq,anime;
        Query(String title,String original,int year,int season,int episode,boolean chiq){
            this(title,original,year,season,episode,chiq,false);
        }
        Query(String title,String original,int year,int season,int episode,boolean chiq,boolean anime){
            this(title,original,year,season,episode,chiq,anime,0,0);
        }
        Query(String title,String original,int year,int season,int episode,boolean chiq,boolean anime,int shiki,int liberty){
            this.anime=anime;
            this.shiki=anime?Math.max(0,shiki):0;
            this.liberty=anime?Math.max(0,liberty):0;
            if(title==null||title.trim().isEmpty()||season<0||episode<0||(season==0)!=(episode==0))
                throw new IllegalArgumentException("Проверьте название, сезон и серию");
            this.title=title.trim();this.original=original==null?"":original.trim();this.year=year;
            this.season=season;this.episode=episode;this.chiq=chiq;
        }
        JSONObject json()throws JSONException{
            return new JSONObject().put("title",title).put("original",original).put("year",year)
                    .put("season",season).put("episode",episode).put("chiq",chiq);
        }
        JSONObject localJson()throws JSONException{
            JSONObject data=json();
            if(anime)data.put("anime",true).put("shiki",shiki).put("liberty",liberty);
            return data;
        }
        private byte[] body(String id)throws IOException{
            try{
                JSONObject o=json();
                if(id!=null)o.put("id",id);
                return o.toString().getBytes(UTF_8);
            }catch(JSONException bad){throw new IOException("Не удалось составить запрос");}
        }
    }
    interface Probe { boolean verify(JSONObject row); }
    static final class Result {
        final String id,title,audio,codec,provider;
        final List<String> studios=new ArrayList<>();
        final int height,seeds;
        final long bytes;
        // The visible list can outlive the shared playback cache or a later search.
        // Bind each probe to the original local query and its own validated row.
        private final JSONObject selection;
        private final Probe probe;
        boolean canProbe(){return selection!=null;}
        boolean probe(){return canProbe()&&probe.verify(selection);}
        private Result(JSONObject item,Probe probe){
            id=item.opt("id") instanceof String value?value:"";
            this.probe=probe;
            selection=probe!=null&&isLocalId(id)&&item.opt("key") instanceof String hash
                    &&hash.matches("[a-fA-F0-9]{40}")?item:null;
            title=label(item,"title");audio=label(item,"audio");
            codec=label(item,"codec");provider=label(item,"provider");
            JSONArray names=item.optJSONArray("studios");
            if(names!=null&&isLocalId(id))for(int i=0;i<Math.min(24,names.length());i++){
                String name=names.optString(i,"");
                if(name.matches("[\\p{L}0-9][\\p{L}0-9 _()+.×-]{0,40}")&&!studios.contains(name)&&!AnimeVoices.key(name).isEmpty())studios.add(name);
            }
            height=Math.max(0,item.optInt("height",0));
            seeds=Math.max(-1,item.optInt("seeds",-1));
            bytes=Math.max(0,item.optLong("bytes",0));
        }
        private static String label(JSONObject o,String key){
            Object value=o.opt(key);
            if(!(value instanceof String text)||text.length()>512||text.contains("://")||
                    text.toLowerCase(Locale.ROOT).contains("magnet:"))return "";
            return text.replaceAll("[\\p{Cntrl}\\p{Cf}]+"," ").trim();
        }
        private boolean valid(boolean local){
            return ID.matcher(id).matches()&&isLocalId(id)==local&&!title.isEmpty()&&
                    ("RuTor".equals(provider)||"RuTracker.RU".equals(provider)||
                            local&&("RuTracker".equals(provider)||"MegaPeer".equals(provider)||"AniLiberty".equals(provider)||
                                    "SENU".equals(provider)||
                                    "Кинозал".equals(provider)||"NNM-Club".equals(provider)||
                                    "The Pirate Bay".equals(provider)||provider.matches("JacRed · [A-Za-z0-9][A-Za-z0-9._-]{0,34}")))&&
                    audio.matches("Русский (дубляж|многоголосый|двухголосый|одноголосый)|Русская озвучка");
        }
    }

    interface Connections { HttpsURLConnection open(URL url)throws IOException; }
    private final Config config;
    private final Connections connections;
    private final EmbeddedStreams embedded;
    private final Set<HttpsURLConnection> active=new HashSet<>();
    private volatile boolean cancelled;
    private volatile String session;
    RemoteStreams(Config cfg){this(cfg,url->(HttpsURLConnection)url.openConnection());}
    RemoteStreams(Config cfg,Connections connections){
        config=Objects.requireNonNull(cfg);this.connections=connections;
        embedded=cfg.local()?new EmbeddedStreams(cfg.origin,cfg.engine):null;
    }

    void health()throws IOException{
        if(embedded!=null){embedded.health();return;}
        if(!Boolean.TRUE.equals(request("/v1/health",null,10000).opt("ok")))throw new IOException(INVALID);
    }
    String sourceSummary(){return embedded==null?"":embedded.sourceSummary();}
    List<Result> search(Query query)throws IOException{
        if(embedded!=null)return embedded.search(query);
        return results(request("/v1/search",query.body(null),20000),null);
    }
    static List<Result> results(JSONObject response,Map<String,JSONObject> localRows)throws IOException{
        return results(response,localRows,null);
    }
    static List<Result> results(JSONObject response,Map<String,JSONObject> localRows,Probe probe)throws IOException{
        JSONArray items=response.optJSONArray("results");
        if(items==null)throw new IOException(INVALID);
        List<Result> results=new ArrayList<>();
        Set<String> seen=new HashSet<>();
        for(int i=0;i<items.length()&&results.size()<100;i++){
            JSONObject o=items.optJSONObject(i);
            if(o==null)continue;
            Result result=new Result(o,localRows==null?null:probe);
            if(result.valid(localRows!=null)&&seen.add(result.id)){
                results.add(result);
                if(localRows!=null)localRows.put(result.id,o);
            }
        }
        return results;
    }
    static boolean isLocalId(String id){
        return id!=null&&id.length()==49&&id.startsWith("local_")&&ID.matcher(id).matches();
    }
    static RemoteStreams monitored(Config cfg,Context app,long budget,EmbeddedStreams.Progress progress){
        if(!cfg.local())return new RemoteStreams(cfg);
        RemoteStreams client=new RemoteStreams(new Config(EmbeddedStreams.monitored(app,progress),cfg.origin));
        client.embedded.budget=budget;
        return client;
    }
    void duration(long ms){if(embedded!=null)embedded.duration(ms);}

    String play(Query query,String id)throws IOException{return play(query,id,null);}
    String play(Query query,String id,EmbeddedStreams.FilePicker picker)throws IOException{
        if(id==null||!ID.matcher(id).matches())throw new IOException("Раздача недоступна");
        if(isLocalId(id)!=config.local())throw new IOException("Режим просмотра изменился. Выберите раздачу ещё раз");
        if(embedded!=null)return embedded.play(query,id,picker);
        Object value=request("/v1/play",query.body(id),75000).opt("session");
        if(!(value instanceof String s)||!ID.matcher(s).matches())throw new IOException(INVALID);
        session=s;
        if(cancelled){closeSession(s);throw new InterruptedIOException();}
        return s;
    }
    void closeSession(String id){
        if(id==null||!ID.matcher(id).matches())return;
        if(embedded!=null){embedded.closeSession(id);return;}
        if(id.equals(session))session=null;
        HttpsURLConnection conn=null;
        try{
            conn=connection(STREAM+id,"DELETE",5000);
            conn.getResponseCode();
        }catch(IOException|RuntimeException ignored){
            // The server expires abandoned sessions even when the TV is offline.
        }finally{release(conn);}
    }
    void cancel(){
        if(embedded!=null){embedded.cancel();return;}
        HttpsURLConnection[] pending;
        synchronized(active){
            if(cancelled)return;
            cancelled=true;
            pending=active.toArray(new HttpsURLConnection[0]);
        }
        if(pending.length>0)new Thread(()->{
            for(HttpsURLConnection conn:pending)disconnect(conn);
        },"VesperCancel").start();
    }
    private HttpsURLConnection connection(String path,String method,int timeout)throws IOException{
        if(cancelled&&!"DELETE".equals(method))throw new InterruptedIOException();
        HttpsURLConnection conn=connections.open(new URL(config.origin+path));
        conn.setInstanceFollowRedirects(false);
        conn.setUseCaches(false);
        conn.setConnectTimeout(Math.min(timeout,10000));
        conn.setReadTimeout(timeout);
        conn.setRequestMethod(method);
        conn.setRequestProperty("Accept-Encoding","identity");
        conn.setRequestProperty("Authorization","Bearer "+config.token);
        if(!"DELETE".equals(method))synchronized(active){
            if(cancelled)throw new InterruptedIOException();
            active.add(conn);
        }
        return conn;
    }
    private void release(HttpsURLConnection conn){
        if(conn!=null){
            synchronized(active){active.remove(conn);}
            disconnect(conn);
        }
    }
    private static void disconnect(HttpsURLConnection conn){
        try{conn.disconnect();}catch(RuntimeException ignored){}
    }
    private JSONObject request(String path,byte[] body,int timeout)throws IOException{
        HttpsURLConnection conn=null;
        try{
            conn=connection(path,body==null?"GET":"POST",timeout);
            if(body!=null){
                conn.setDoOutput(true);conn.setFixedLengthStreamingMode(body.length);
                conn.setRequestProperty("Content-Type","application/json; charset=utf-8");
                if(cancelled)throw new InterruptedIOException();
                try(OutputStream out=conn.getOutputStream()){out.write(body);}
            }
            if(cancelled)throw new InterruptedIOException();
            int status=conn.getResponseCode();
            if(status<200||status>=300)throw statusError(status);
            return new JSONObject(new String(Luch.read(conn.getInputStream(),256*1024),UTF_8));
        }catch(Failure known){throw known;}
        catch(JSONException bad){throw new IOException(INVALID);}
        catch(IOException|RuntimeException error){throw sanitize(error);}
        finally{release(conn);}
    }
    private static final class Failure extends IOException{
        Failure(String message){super(message);}
    }
    private static Failure statusError(int status){
        String msg=switch(status){
            case 401,403->"Проверьте ключ сервера";
            case 404,410->"Источник недоступен. Повторите поиск";
            case 429->"Слишком много запросов. Попробуйте позже";
            default->status>=300&&status<400?"Перенаправление запрещено":"Сервер не ответил на запрос";
        };
        return new Failure(msg+" (HTTP "+status+")");
    }
    private IOException sanitize(Exception error){
        if(cancelled)return new InterruptedIOException("Запрос отменён");
        if(error instanceof SocketTimeoutException)return new SocketTimeoutException("Сервер не отвечает");
        return new IOException(error instanceof SSLException?"Не удалось проверить защищённое соединение":
                "Сервер недоступен. Проверьте подключение");
    }

    // Keep both the bearer credential and the real stream address out of MediaItem and Media3 logs.
    Uri uri(String id){
        if(embedded!=null)return embedded.uri(id);
        if(id==null||!id.equals(session))throw new IllegalArgumentException("Сеанс недоступен");
        return Uri.parse(MEDIA_URI);
    }
    DataSource.Factory factory(){return embedded!=null?embedded.factory():Source::new;}
    private final class Source extends BaseDataSource {
        private HttpsURLConnection conn;
        private InputStream input;
        private Uri address;
        private long remaining;
        Source(){super(true);}
        @Override public long open(DataSpec spec)throws IOException{
            transferInitializing(spec);
            String id=session;
            if(id==null||!MEDIA_URI.equals(spec.uri.toString())||spec.httpMethod!=DataSpec.HTTP_METHOD_GET)
                throw new IOException("Сеанс недоступен");
            try{
                conn=connection(STREAM+id,"GET",45000);
                conn.setRequestProperty("Range",range(spec.position,spec.length));
                if(cancelled)throw new InterruptedIOException();
                int status=conn.getResponseCode();
                remaining=rangeLength(status,conn.getHeaderField("Content-Range"),spec.position,spec.length);
                if(remaining>0)input=conn.getInputStream();
            }catch(Failure|DataSourceException known){close();throw known;}
            catch(IOException|RuntimeException e){close();throw sanitize(e);}
            address=spec.uri;
            transferStarted(spec);
            return spec.length==C.LENGTH_UNSET?remaining:spec.length;
        }
        @Override public int read(byte[] out,int offset,int len)throws IOException{
            if(len==0)return 0;
            if(remaining<=0)return C.RESULT_END_OF_INPUT;
            if(cancelled)throw new InterruptedIOException();
            int n;
            try{n=input.read(out,offset,(int)Math.min(remaining,len));}
            catch(IOException|RuntimeException e){throw sanitize(e);}
            if(n<0)throw new EOFException("Поток прерван");
            remaining-=n;bytesTransferred(n);
            return n;
        }
        @Override public Uri getUri(){return address;}
        @Override public void close(){
            release(conn);conn=null;
            if(input!=null)try{input.close();}catch(IOException ignored){}
            input=null;remaining=0;
            if(address!=null){address=null;transferEnded();}
        }
    }
    static String range(long position,long length)throws IOException{
        if(position<0||length!=C.LENGTH_UNSET&&(length<=0||length-1>Long.MAX_VALUE-position))
            throw new Failure("Недопустимая позиция");
        return "bytes="+position+"-"+(length==C.LENGTH_UNSET?"":Long.toString(position+(length-1)));
    }
    private static final Pattern RANGE=Pattern.compile("bytes ([0-9]+)-([0-9]+)/([0-9]+)");
    static long rangeLength(int status,String header,long position,long length)throws IOException{
        if(status==416){
            if(("bytes */"+position).equals(header))return 0;
            throw new DataSourceException(PlaybackException.ERROR_CODE_IO_READ_POSITION_OUT_OF_RANGE);
        }
        if(status!=206){
            if(status>=300)throw statusError(status);
            throw new Failure("Сервер не поддерживает перемотку");
        }
        Matcher m=RANGE.matcher(header==null?"":header);
        if(m.matches())try{
            long first=Long.parseLong(m.group(1)),last=Long.parseLong(m.group(2)),total=Long.parseLong(m.group(3));
            if(first==position&&last>=first&&last<total&&
                    last-first+1==(length==C.LENGTH_UNSET?total-first:Math.min(length,total-first)))return last-first+1;
        }catch(NumberFormatException ignored){}
        throw new Failure("Сервер вернул неверную позицию");
    }
}
