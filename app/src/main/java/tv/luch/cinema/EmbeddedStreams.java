package tv.luch.cinema;

import android.content.Context;
import android.net.Uri;
import android.os.Build;
import androidx.media3.common.C;
import androidx.media3.common.PlaybackException;
import androidx.media3.datasource.BaseDataSource;
import androidx.media3.datasource.DataSource;
import androidx.media3.datasource.DataSourceException;
import androidx.media3.datasource.DataSpec;
import org.json.JSONException;
import org.json.JSONObject;
import java.io.*;
import java.net.SocketTimeoutException;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Timer;
import java.util.TimerTask;
import java.util.UUID;
import java.util.concurrent.*;
import static java.nio.charset.StandardCharsets.UTF_8;

/** A play command keeps its pipes for random reads until exit. */
@androidx.annotation.OptIn(markerClass=androidx.media3.common.util.UnstableApi.class)
final class EmbeddedStreams {
    private static final String MEDIA_URI="vesper://embedded/video";
    private static final String INVALID="Встроенный движок вернул неверный ответ";
    private static final int BLOCK=128*1024;
    // The menu and player use different clients. Keep only the last validated local search
    // briefly in RAM so opening a result does not repeat the search or persist tracker details.
    private static final long SELECTIONS=PlaybackCore.call("request.open").optLong("scope");
    private static Timer expiry;

    private static String context(String origin,RemoteStreams.Query query)throws JSONException{
        return PlaybackCore.call("request.context","origin",origin,"query",query.localJson()).getString("key");
    }
    static synchronized void clearSelection(){
        if(expiry!=null)expiry.cancel();
        expiry=null;
        PlaybackCore.call("request.clear","scope",SELECTIONS);
    }
    private static synchronized void remember(String origin,RemoteStreams.Query query,Map<String,JSONObject> rows)throws IOException{
        clearSelection();
        if(rows.isEmpty())return;
        try{
            JSONObject stored=PlaybackCore.call("request.put","scope",SELECTIONS,"kind","torrent","platform","tv",
                    "key",context(origin,query),"payload",new JSONObject(rows));
            Timer timer=new Timer("VesperSelection",true);
            expiry=timer;
            timer.schedule(new TimerTask(){
                @Override public void run(){
                    synchronized(EmbeddedStreams.class){if(expiry==timer)clearSelection();}
                }
            },stored.getLong("ttl"));
        }catch(JSONException bad){throw new IOException(INVALID,bad);}
    }
    private static synchronized JSONObject selection(String origin,RemoteStreams.Query query,String id)throws JSONException{
        return PlaybackCore.call("request.get","scope",SELECTIONS,"key",context(origin,query),"row",id)
                .optJSONObject("payload");
    }
    interface Launcher { Process start()throws IOException; }

    interface Progress { void update(String message,double fraction); }

    static Launcher launcher(Context app,String... arguments){
        return monitored(app,null,arguments);
    }
    static Launcher monitored(Context app,Progress progress,String... arguments){
        return ()->{
            File engine=new File(app.getApplicationInfo().nativeLibraryDir,"libvesper.so");
            ProcessBuilder builder=new ProcessBuilder(engine.getAbsolutePath()).directory(app.getCacheDir());
            builder.environment().put("VESPER_PEER_CACHE",new File(app.getCacheDir(),"peers-v1").getAbsolutePath());
            if(progress!=null)builder.environment().put("VESPER_PROGRESS","1");
            builder.command().addAll(java.util.Arrays.asList(arguments));
            if(arguments.length==1&&"session-v1".equals(arguments[0]))
                builder.environment().put("VESPER_CATALOG_CACHE",new File(app.getCacheDir(),"catalog-v3").getAbsolutePath());
            if(progress==null&&Build.VERSION.SDK_INT>=26)builder.redirectError(new File("/dev/null"));
            Process child=builder.start();
            if(progress!=null){
                new Thread(()->{
                    try(BufferedReader reader=new BufferedReader(new InputStreamReader(child.getErrorStream(),UTF_8))){
                        for(String line;(line=reader.readLine())!=null;){
                            try{
                                JSONObject row=new JSONObject(line);
                                long length=row.optLong("length");
                                progress.update(row.getString("torrent"),length>0?(double)row.optLong("end")/length:0);
                            }catch(JSONException ignored){}
                        }
                    }catch(IOException ignored){}
                },"VesperProgress").start();
            }else if(Build.VERSION.SDK_INT<26){
                // Old Android versions lack redirectError. Never merge stderr into the binary protocol.
                new Thread(()->{
                    try(InputStream errors=child.getErrorStream()){
                        byte[] discard=new byte[1024];
                        while(errors.read(discard)!=-1){}
                    }catch(IOException ignored){}
                },"VesperStderr").start();
            }
            return child;
        };
    }

    private static long lastWarm;
    static void warm(Context context){
        long now=android.os.SystemClock.elapsedRealtime();
        RemoteStreams.Config cfg=RemoteStreams.load(context);
        if(cfg==null||!cfg.local())return;
        synchronized(EmbeddedStreams.class){
            if(lastWarm!=0&&now-lastWarm<90000)return;
            lastWarm=now;
        }
        Channel worker=new Channel(launcher(context));
        try{worker.start(new JSONObject().put("op","warm"),5000);}
        catch(IOException|JSONException ignored){}
        finally{worker.stop();}
    }

    private final String origin;
    private final Launcher launcher;
    private Channel active;
    private boolean cancelled;
    long budget;
    synchronized void duration(long ms){if(active!=null&&ms>0)active.duration=ms;}

    EmbeddedStreams(String origin,Launcher launcher){this.origin=origin;this.launcher=launcher;}
    private synchronized Channel begin()throws IOException{
        if(cancelled)throw cancelled();
        if(active!=null)throw new IOException("Движок занят");
        return active=new Channel(launcher);
    }
    private synchronized void finish(Channel channel){
        if(active==channel)active=null;
        channel.stop();
    }
    synchronized void cancel(){
        cancelled=true;
        if(active!=null)finish(active);
    }
    synchronized void closeSession(String id){
        if(active!=null&&id!=null&&id.equals(active.session))finish(active);
    }
    private JSONObject request(String op,RemoteStreams.Query query,String id)throws IOException{
        try{
            JSONObject request=new JSONObject().put("op",op).put("origin",origin)
                    .put("query",query==null?new JSONObject():query.localJson()).put("id",id);
            if("play".equals(op))request.put("selection",selection(origin,query,id)).put("budget",budget);
            return request;
        }catch(JSONException bad){throw new IOException("Не удалось составить запрос");}
    }
    void health()throws IOException{
        Channel channel=begin();
        try{
            if(!Boolean.TRUE.equals(channel.start(request("health",null,""),10000).opt("ok")))throw new IOException(INVALID);
        }finally{finish(channel);}
    }
    // Each probe owns a separate pipe. Interrupting its worker stops that child only.
    private boolean probe(RemoteStreams.Query query,JSONObject row){
        if(Thread.currentThread().isInterrupted())return false;
        Channel channel=new Channel(launcher);
        try{
            JSONObject command=request("probe",query,row.getString("id")).put("selection",row);
            return Boolean.TRUE.equals(channel.start(command,9000).opt("verified"));
        }catch(IOException|JSONException ignored){
            return false;
        }finally{channel.stop();}
    }
    private String summary="";
    String sourceSummary(){return summary;}
    static String sourceSummary(JSONObject status){
        if(status==null)return "";
        int count=status.optInt("completed",-1),total=status.optInt("total");
        if(total<=1||total>32||count<0||count>total)return "";
        if(count==0)return "Источники не ответили. ";
        String verb=count%10==1&&count!=11?"Ответил ":"Ответили ";
        return verb+count+" из "+total+(total%10==1&&total!=11?" источника. ":" источников. ");
    }
    List<RemoteStreams.Result> search(RemoteStreams.Query query)throws IOException{
        Channel channel=begin();
        summary="";
        try{
            Map<String,JSONObject> rows=new HashMap<>();
            JSONObject response=channel.start(request("search",query,""),20000);
            List<RemoteStreams.Result> found=RemoteStreams.results(response,rows,row->probe(query,row));
            summary=sourceSummary(response.optJSONObject("sources"));
            synchronized(this){
                if(active!=channel)throw cancelled();
                remember(origin,query,rows);
            }
            return found;
        }
        finally{finish(channel);}
    }
    interface FilePicker { int choose(List<VideoFile> files)throws InterruptedException; }
    static final class VideoFile {
        final int index;
        final String name;
        final long size;
        VideoFile(JSONObject row)throws IOException {
            index=row.optInt("index",-1);
            name=row.optString("name","").replaceAll("[\\p{Cntrl}]+"," ").trim();
            size=row.optLong("size");
            if(index<0||name.isEmpty()||name.length()>1024||size<=0)throw new IOException(INVALID);
        }
    }
    String play(RemoteStreams.Query query,String id)throws IOException{return play(query,id,null);}
    String play(RemoteStreams.Query query,String id,FilePicker picker)throws IOException{
        Channel channel=begin();
        try{
            Object value=channel.start(request("play",query,id),75000,picker).opt("length");
            if(!(value instanceof Number n)||n.longValue()<=0)throw new IOException(INVALID);
            synchronized(this){
                if(active!=channel)throw cancelled();
                channel.length=n.longValue();
                channel.block=new byte[BLOCK];
                return channel.session=UUID.randomUUID().toString();
            }
        }catch(IOException|RuntimeException failure){
            finish(channel);
            throw failure;
        }
    }
    synchronized Channel playback(String id){
        if(id==null||active==null||!id.equals(active.session))throw new IllegalArgumentException("Сеанс недоступен");
        return active;
    }
    Uri uri(String id){
        playback(id);
        return Uri.parse(MEDIA_URI);
    }
    synchronized DataSource.Factory factory(){
        Channel channel=active;
        return ()->new Source(channel);
    }
    private static InterruptedIOException cancelled(){return new InterruptedIOException("Запрос отменён");}
    private static IOException error(String code){
        return new IOException(switch(code){
            case "denied"->"Сервер ответил HTTP 403";
            case "network"->"Каталог недоступен. Проверьте адрес и подключение";
            case "unavailable"->"Раздача недоступна. Повторите поиск";
            case "noPeers"->"За 12 секунд не нашли пиров. Попробуйте другую раздачу.";
            case "metadata"->"Не удалось получить список файлов. Попробуйте другую раздачу.";
            case "episode"->"Не удалось однозначно выбрать видео в раздаче";
            case "storage"->"Не удалось открыть кеш. Проверьте свободное место";
            default->"Ошибка встроенного движка";
        });
    }

    static final class Channel {
        private final Launcher launcher;
        private final ExecutorService pipe=Executors.newSingleThreadExecutor();
        private Future<?> pending;
        private Process child;
        private DataInputStream input;
        private OutputStream output;
        private volatile boolean stopped;
        private volatile long duration;
        private long sentDuration;
        private String session;
        private long length,blockStart;
        private byte[] block;
        private int buffered;

        Channel(Launcher launcher){this.launcher=launcher;}
        private void connect()throws IOException{
            Process process=launcher.start();
            synchronized(this){if(!stopped)child=process;}
            if(child==null){terminate(process);throw cancelled();}
            input=new DataInputStream(new BufferedInputStream(child.getInputStream()));
            output=child.getOutputStream();
        }
        byte[] catalog(int op,byte[] request,int limit)throws IOException{
            return call(()->{
                if(child==null)connect();
                DataOutputStream frame=new DataOutputStream(output);
                frame.writeByte(op);
                frame.writeInt(request.length);
                frame.write(request);
                frame.flush();
                int length=input.readInt();
                if(length<=0||length>limit)throw new IOException(INVALID);
                byte[] reply=new byte[length];
                input.readFully(reply);
                return reply;
            },10000);
        }

        // Bulk commands consume the complete request up to EOF before emitting any rows.
        byte[] exchange(byte[] request,int limit,int timeoutMs)throws IOException{
            try{
                return call(()->{
                    connect();
                    output.write(request);
                    output.close();
                    byte[] reply=Luch.read(input,limit);
                    if(child.waitFor()!=0)throw new IOException(INVALID);
                    return reply;
                },timeoutMs);
            }finally{stop();}
        }
        synchronized boolean alive(){
            if(child==null||stopped)return false;
            try{child.exitValue();return false;}
            catch(IllegalThreadStateException running){return true;}
        }
        JSONObject command(JSONObject request,int timeoutMs)throws IOException{
            JSONObject reply=call(()->{
                if(child==null)connect();
                byte[] body=request.toString().getBytes(UTF_8);
                if(body.length>65536)throw new IOException(INVALID);
                DataOutputStream frame=new DataOutputStream(output);
                frame.writeInt(0);
                frame.writeInt(body.length);
                frame.write(body);
                frame.flush();
                JSONObject value=readReply();
                if(!Boolean.TRUE.equals(readReply().opt("end")))throw new IOException(INVALID);
                return value;
            },timeoutMs);
            if(reply.has("error"))throw error(reply.optString("error"));
            return reply;
        }
        JSONObject start(JSONObject request,int timeoutMs)throws IOException{
            return start(request,timeoutMs,null);
        }
        JSONObject start(JSONObject request,int timeoutMs,FilePicker picker)throws IOException{
            JSONObject reply=call(()->{
                connect();
                if(picker!=null)request.put("allowFileChoice",true);
                writeLine(request.toString());
                return readReply();
            },timeoutMs);
            if(picker!=null&&"episode".equals(reply.optString("error"))&&reply.optJSONArray("files")!=null){
                org.json.JSONArray rows=reply.optJSONArray("files");
                if(rows.length()==0||rows.length()>2048)throw new IOException(INVALID);
                List<VideoFile> choices=new java.util.ArrayList<>();
                for(int i=0;i<rows.length();i++){
                    if(rows.optJSONObject(i)==null)throw new IOException(INVALID);
                    choices.add(new VideoFile(rows.optJSONObject(i)));
                }
                int slot=call(()->picker.choose(choices),170000);
                if(slot<0||slot>=choices.size())throw cancelled();
                reply=call(()->{
                    writeLine(new JSONObject().put("fileIndex",choices.get(slot).index).toString());
                    return readReply();
                },75000);
            }
            if(reply.has("error"))throw error(reply.optString("error"));
            return reply;
        }
        long buffered(long position,long duration)throws IOException{
            return call(()->{
                writeLine(new JSONObject().put("position",position).put("duration",duration).toString());
                return readReply().getLong("end");
            },3000);
        }
        private JSONObject readReply()throws Exception {
            ByteArrayOutputStream line=new ByteArrayOutputStream();
            for(int b;(b=input.readUnsignedByte())!='\n';){
                if(line.size()>=256*1024)throw new IOException();
                line.write(b);
            }
            return new JSONObject(new String(line.toByteArray(),UTF_8));
        }
        private void writeLine(String line)throws IOException{
            output.write((line+"\n").getBytes(UTF_8));
            output.flush();
        }
        // A seek interrupts the Media3 loader. Finish draining its frame on the pipe thread
        // before writing the new position. No abandoned read ever writes to a caller's array.
        private <T> T call(Callable<T> action,int timeoutMs)throws IOException{
            Future<T> work;
            synchronized(this){
                if(stopped)throw cancelled();
                pending=work=pipe.submit(action);
            }
            try{return work.get(timeoutMs,TimeUnit.MILLISECONDS);}
            catch(InterruptedException interrupted){
                work.cancel(false);
                Thread.currentThread().interrupt();
                throw cancelled();
            }catch(CancellationException ignored){throw cancelled();}
            catch(TimeoutException timeout){
                stop();
                throw new SocketTimeoutException("Встроенный движок не отвечает");
            }catch(ExecutionException failure){
                stop();
                throw new IOException(child==null?"Не удалось запустить встроенный движок на этом ТВ":
                        "Связь со встроенным движком прервана");
            }finally{synchronized(this){if(pending==work)pending=null;}}
        }
        int read(long position,byte[] out,int offset,int size)throws IOException{
            if(size==0)return 0;
            synchronized(block){
                if(stopped)throw cancelled();
                if(position==length)return C.RESULT_END_OF_INPUT;
                if(position<0||position>length)throw outOfRange();
                if(position<blockStart||position-blockStart>=buffered){
                    buffered=0;
                    int want=(int)Math.min(BLOCK,length-position);
                    int count=call(()->{
                        long ms=duration;
                        if(ms>0&&ms!=sentDuration){
                            writeLine("@"+ms);
                            sentDuration=ms;
                        }
                        writeLine(position+" "+want);
                        int n=input.readInt();
                        if(n< -1||n>want)throw new IOException();
                        if(n>0)input.readFully(block,0,n);
                        return n;
                    },30000);
                    if(count==-1)throw new IOException("Раздача не отвечает");
                    if(count==0)throw new EOFException("Поток прерван");
                    blockStart=position;
                    buffered=count;
                }
                int start=(int)(position-blockStart);
                int n=Math.min(size,buffered-start);
                System.arraycopy(block,start,out,offset,n);
                return n;
            }
        }
        synchronized void stop(){
            if(stopped)return;
            stopped=true;
            if(pending!=null)pending.cancel(true);
            pipe.shutdownNow();
            // destroy() may close a pipe which another thread is reading. Keep this off the UI.
            if(child!=null)new Thread(()->terminate(child),"VesperStop").start();
        }
        private void terminate(Process process){
            if(Build.VERSION.SDK_INT>=26)process.destroyForcibly();
            else process.destroy();
        }
    }

    private static DataSourceException outOfRange(){
        return new DataSourceException(PlaybackException.ERROR_CODE_IO_READ_POSITION_OUT_OF_RANGE);
    }
    private static final class Source extends BaseDataSource {
        private final Channel channel;
        private Uri address;
        private long position,remaining;
        Source(Channel channel){super(true);this.channel=channel;}
        @Override public long open(DataSpec spec)throws IOException{
            transferInitializing(spec);
            if(channel==null||channel.session==null||channel.stopped||!MEDIA_URI.equals(spec.uri.toString())||
                    spec.httpMethod!=DataSpec.HTTP_METHOD_GET)throw new IOException("Сеанс недоступен");
            position=spec.position;
            if(position<0||position>channel.length)throw outOfRange();
            remaining=channel.length-position;
            if(spec.length!=C.LENGTH_UNSET)remaining=Math.min(remaining,spec.length);
            address=spec.uri;
            transferStarted(spec);
            return spec.length==C.LENGTH_UNSET?remaining:spec.length;
        }
        @Override public int read(byte[] out,int offset,int size)throws IOException{
            if(size==0)return 0;
            if(remaining==0)return C.RESULT_END_OF_INPUT;
            int n=channel.read(position,out,offset,(int)Math.min(remaining,size));
            position+=n;remaining-=n;bytesTransferred(n);
            return n;
        }
        @Override public Uri getUri(){return address;}
        @Override public void close(){
            // Media3 reopens the same source at every seek. Only the owner ends the session.
            remaining=0;
            if(address!=null){address=null;transferEnded();}
        }
    }
}
