package tv.luch.cinema;

import android.app.Instrumentation;
import android.content.Intent;
import android.media.*;
import android.net.Uri;
import android.os.SystemClock;
import android.view.KeyEvent;
import android.view.MotionEvent;
import androidx.media3.common.Player;
import java.io.*;
import java.nio.ByteBuffer;
import javax.net.ssl.*;

/** Reuse the optional SDK sample for a seekable movie long enough for five steps. */
final class SeekCheck {
    private final Instrumentation test;
    private Watch watch;
    private int seeks;
    private static final String KEY="seek-test";
    SeekCheck(Instrumentation test){this.test=test;}

    private void makeMovie(File movie,boolean extraAudio)throws Exception{
        MediaExtractor input=new MediaExtractor();
        MediaMuxer output=new MediaMuxer(movie.getPath(),MediaMuxer.OutputFormat.MUXER_OUTPUT_MPEG_4);
        try(android.content.res.AssetFileDescriptor asset=test.getContext().getAssets().openFd("fixture.mp4")){
            input.setDataSource(asset.getFileDescriptor(),asset.getStartOffset(),asset.getLength());
            int track=0;
            while(!input.getTrackFormat(track).getString(MediaFormat.KEY_MIME).startsWith("video/"))track++;
            input.selectTrack(track);
            MediaFormat format=input.getTrackFormat(track);
            long length=format.getLong(MediaFormat.KEY_DURATION);
            int dest=output.addTrack(format);
            int audio=0,foreign=-1,russian=-1;
            if(extraAudio){
                while(!input.getTrackFormat(audio).getString(MediaFormat.KEY_MIME).startsWith("audio/"))audio++;
                input.selectTrack(audio);
                MediaFormat sound=input.getTrackFormat(audio);
                foreign=output.addTrack(sound);russian=output.addTrack(sound);
                length=Math.max(length,sound.getLong(MediaFormat.KEY_DURATION));
            }
            output.start();
            ByteBuffer data=ByteBuffer.allocate(1024*1024);
            MediaCodec.BufferInfo info=new MediaCodec.BufferInfo();
            for(long offset=0;offset<180000000L;offset+=length){
                input.seekTo(0,MediaExtractor.SEEK_TO_CLOSEST_SYNC);
                while(input.getSampleTrackIndex()>=0){
                    int n=input.readSampleData(data,0);
                    info.set(0,n,offset+input.getSampleTime(),(input.getSampleFlags()&MediaExtractor.SAMPLE_FLAG_SYNC)!=0?MediaCodec.BUFFER_FLAG_KEY_FRAME:0);
                    if(input.getSampleTrackIndex()==track)output.writeSampleData(dest,data,info);
                    else{
                        output.writeSampleData(foreign,data,info);
                        output.writeSampleData(russian,data,info);
                    }
                    if(!input.advance())break;
                }
            }
            output.stop();
        }finally{input.release();output.release();}
    }

    private long position(boolean playing){
        long[] pos={-1};
        test.runOnMainSync(()->{
            if(watch.player!=null&&watch.player.isPlaying()==playing&&watch.player.getPlaybackState()==Player.STATE_READY)
                pos[0]=watch.player.getCurrentPosition();
        });
        return pos[0];
    }
    private long await(long expected,boolean playing)throws Exception{
        long pos=-1;
        for(int i=0;i<80;i++){
            pos=position(playing);
            if(pos>=expected-500&&pos<expected+3000)return pos;
            Thread.sleep(100);
        }
        throw new AssertionError("Expected "+expected+" playing="+playing+", got "+pos);
    }
    private void key(int code){
        test.runOnMainSync(()->{
            watch.dispatchKeyEvent(new KeyEvent(KeyEvent.ACTION_DOWN,code));
            watch.dispatchKeyEvent(new KeyEvent(KeyEvent.ACTION_UP,code));
        });
    }
    private String burst(String keys,int delta)throws Exception{
        long at=position(true);
        seeks=0;
        for(char key:keys.toCharArray()){
            key(key=='>'?KeyEvent.KEYCODE_DPAD_RIGHT:KeyEvent.KEYCODE_DPAD_LEFT);
            Thread.sleep(120);
        }
        String[] feedback={""};
        test.runOnMainSync(()->feedback[0]=watch.controls.seek.getText().toString());
        if(!feedback[0].equals(PlayerState.seekLabel(delta,false)))throw new AssertionError("Seek hint "+feedback[0]);
        long after=await(at+delta,true);
        Thread.sleep(650);
        long later=position(true);
        String report=keys+" "+at+" -> "+after+" -> "+later+" ms, seeks="+seeks;
        android.util.Log.i("SeekCheck",report);
        if(later<after+200||seeks!=1)throw new AssertionError(report);
        return report;
    }
    private void checkResults(Luch app,Film film)throws Exception{
        Main main=(Main)test.startActivitySync(new Intent(app,Main.class).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK));
        try{
            boolean[] opened={false};
            test.runOnMainSync(()->{
                main.streams.choose(StreamTarget.of(film,KEY),null);
                Main.Panel menu=main.panels.get(main.panels.size()-1);
                for(int i=0;i<menu.list.getChildCount();i++){
                    if(menu.list.getChildAt(i) instanceof android.widget.TextView item
                            &&item.getText().toString().startsWith("Торренты\n")){
                        opened[0]=item.performClick();
                        break;
                    }
                }
            });
            if(!opened[0])throw new AssertionError("Cannot open torrents from the source menu");
            String[] label={""};
            for(int i=0;i<60&&label[0].isEmpty();i++){
                Thread.sleep(100);
                test.runOnMainSync(()->{
                    Main.Panel panel=main.panels.get(main.panels.size()-1);
                    if(panel.list.getChildCount()>0&&panel.list.getChildAt(0).hasFocus())
                        label[0]=((android.widget.TextView)panel.list.getChildAt(0)).getText().toString();
                });
            }
            if(!label[0].contains("1080p")||!label[0].contains("Русский дубляж")||
                    !label[0].contains("20,0 ГиБ")||!label[0].contains("64"))
                throw new AssertionError("Unexpected release list "+label[0]);
        }finally{
            test.runOnMainSync(main::finish);
            test.waitForIdleSync();
        }
    }
    // Optional emulator-only integration. The host runs app/src/test/js/gateway-fixture.mjs.
    // The test process trusts exactly the supplied test certificate, never a permissive verifier.
    String overHttps(String certificate)throws Exception{
        if(!android.os.Build.FINGERPRINT.contains("generic")&&!android.os.Build.MODEL.contains("x86"))
            throw new AssertionError("Emulator required");
        Luch app=(Luch)test.getTargetContext().getApplicationContext();
        if(RemoteStreams.load(app)!=null)throw new AssertionError("Use a fresh emulator");
        String origin="https://127.0.0.1:18443";
        RemoteStreams.Config config=new RemoteStreams.Config(origin,"fixture_only_for_local_emulator_0123456789");
        java.security.KeyStore store=java.security.KeyStore.getInstance(java.security.KeyStore.getDefaultType());
        store.load(null,null);
        byte[] der=android.util.Base64.decode(certificate,android.util.Base64.DEFAULT);
        store.setCertificateEntry("fixture",java.security.cert.CertificateFactory.getInstance("X.509")
            .generateCertificate(new ByteArrayInputStream(der)));
        TrustManagerFactory trust=TrustManagerFactory.getInstance(TrustManagerFactory.getDefaultAlgorithm());
        trust.init(store);
        SSLContext ssl=SSLContext.getInstance("TLS");
        ssl.init(null,trust.getTrustManagers(),null);
        SSLSocketFactory before=HttpsURLConnection.getDefaultSSLSocketFactory();
        File movie=new File(app.getCacheDir(),"remote-fixture.mp4");
        Film film=new Film("{'id':'seek-test','name':'Река','year':2024}");
        try{
            makeMovie(movie,true);
            try{
                new RemoteStreams(config).health();
                throw new AssertionError("Untrusted TLS connected");
            }catch(IOException expected){}
            HttpsURLConnection.setDefaultSSLSocketFactory(ssl.getSocketFactory());
            RemoteStreams.save(app,config);
            RemoteStreams client=new RemoteStreams(RemoteStreams.load(app));
            client.health();
            HttpsURLConnection upload=(HttpsURLConnection)new java.net.URL(origin+"/fixture").openConnection();
            upload.setDoOutput(true);upload.setFixedLengthStreamingMode(movie.length());
            upload.setInstanceFollowRedirects(false);
            upload.setConnectTimeout(5000);upload.setReadTimeout(10000);
            try(InputStream input=new FileInputStream(movie);OutputStream out=upload.getOutputStream()){
                byte[] buf=new byte[32768];int n;
                while((n=input.read(buf))!=-1)out.write(buf,0,n);
            }
            if(upload.getResponseCode()!=204)throw new AssertionError("Upload failed");
            upload.disconnect();
            movie.delete();
            app.remember(film);
            checkResults(app,film);
            java.util.List<RemoteStreams.Result> results=client.search(StreamTarget.of(film,KEY).query());
            if(results.size()!=1||results.get(0).bytes!=(20L<<30))throw new AssertionError("Search results "+results.size());
            String id=results.get(0).id;
            app.streamed(KEY,KEY,id,80000,180000,false);
            Intent intent=new Intent(app,Watch.class).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                .putExtra("parent",KEY).putExtra("key",KEY).putExtra("name",film.name)
                .putExtra("route","remote").putExtra("release",id);
            String report=playAndSeek(intent);
            test.runOnMainSync(watch::finish);
            test.waitForIdleSync();
            Thread.sleep(800);
            long saved=app.resumePos(film);
            HttpsURLConnection change=(HttpsURLConnection)new java.net.URL(origin+"/fixture/foreign").openConnection();
            if(change.getResponseCode()!=204)throw new AssertionError("Language switch failed");
            change.disconnect();
            watch=(Watch)test.startActivitySync(new Intent(intent));
            boolean[] rejected={false};
            for(int i=0;i<100&&!rejected[0];i++){
                Thread.sleep(100);
                test.runOnMainSync(()->rejected[0]=watch.broken&&watch.player==null&&
                    watch.getCurrentFocus() instanceof android.widget.TextView t&&"Сменить источник".contentEquals(t.getText()));
            }
            if(!rejected[0]||saved!=app.resumePos(film))throw new AssertionError("Foreign audio not rejected");
            test.runOnMainSync(watch::finish);
            test.waitForIdleSync();
            Thread.sleep(750);
            HttpsURLConnection cut=(HttpsURLConnection)new java.net.URL(origin+"/fixture/drop").openConnection();
            cut.setInstanceFollowRedirects(false);
            cut.setConnectTimeout(5000);cut.setReadTimeout(5000);
            if(cut.getResponseCode()!=204)throw new AssertionError("Drop fixture unavailable");
            cut.disconnect();
            watch=(Watch)test.startActivitySync(new Intent(intent));
            boolean[] stopped={false};
            for(int i=0;i<200&&!stopped[0];i++){
                Thread.sleep(100);
                test.runOnMainSync(()->stopped[0]=watch.broken&&watch.player==null&&watch.resolver==null&&
                    watch.getCurrentFocus() instanceof android.widget.TextView t&&"Повторить".contentEquals(t.getText()));
            }
            if(!stopped[0]||saved!=app.resumePos(film)||!"remote".equals(app.route(film)))
                throw new AssertionError("Failure did not preserve the position and wait for manual recovery");
            return report+", results shown, rus selected over eng, eng+ukr blocked, TLS interruption stopped at manual retry, position intact";
        }finally{
            if(watch!=null)test.runOnMainSync(watch::finish);
            test.waitForIdleSync();
            Thread.sleep(1000);
            HttpsURLConnection.setDefaultSSLSocketFactory(before);
            RemoteStreams.save(app,null);app.resetHistory(film);app.byId.remove(film.id);
            app.streamsHistory.edit().commit();
            app.prefs.edit().remove("item:"+film.id).commit();
            movie.delete();
        }
    }
    String run()throws Exception{
        File movie=new File(test.getTargetContext().getCacheDir(),"seek-fixture.mp4");
        Luch app=(Luch)test.getTargetContext().getApplicationContext();
        try{
            makeMovie(movie,false);
            String web=new PlayerUiCheck(test).run(movie);
            Intent intent=new Intent(test.getTargetContext(),Watch.class).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                .putExtra("parent",KEY).putExtra("key",KEY).putExtra("name","Seek test")
                .putExtra("source",Uri.fromFile(movie).toString());
            app.prefs.edit().putLong("pos:"+KEY,80000).apply();
            return playAndSeek(intent)+", "+web;
        }finally{
            if(watch!=null)test.runOnMainSync(watch::finish);
            test.waitForIdleSync();
            android.content.SharedPreferences.Editor edit=app.prefs.edit();
            for(String key:app.prefs.getAll().keySet())if(key.endsWith(":"+KEY))edit.remove(key);
            edit.apply();
            movie.delete();
        }
    }
    private void tapVideo(boolean expectedVisible){
        int[] center=new int[2];
        test.runOnMainSync(()->{
            watch.surface.getLocationOnScreen(center);
            center[0]+=watch.surface.getWidth()/2;
            center[1]+=watch.surface.getHeight()/2;
        });
        long down=SystemClock.uptimeMillis();
        for(int action:new int[]{MotionEvent.ACTION_DOWN,MotionEvent.ACTION_UP}){
            MotionEvent event=MotionEvent.obtain(down,SystemClock.uptimeMillis(),action,center[0],center[1],0);
            try{test.sendPointerSync(event);}finally{event.recycle();}
        }
        test.waitForIdleSync();
        boolean[] ok={false};
        test.runOnMainSync(()->ok[0]=watch.controls.visible()==expectedVisible&&watch.player.getPlayWhenReady());
        if(!ok[0])throw new AssertionError("Tap should set controls visible="+expectedVisible+" without pausing");
    }
    private String playAndSeek(Intent intent)throws Exception{
            watch=(Watch)test.startActivitySync(intent);
            await(80000,true);
            tapVideo(true);
            tapVideo(false);
            if(watch.russianAudioOnly()){
                String[] language={""};
                test.runOnMainSync(()->language[0]=watch.player.getAudioFormat().language);
                if(!"ru".equals(language[0])&&!"rus".equals(language[0]))throw new AssertionError("Wrong audio "+language[0]);
            }
            test.runOnMainSync(()->watch.player.addListener(new Player.Listener(){
                @Override public void onPositionDiscontinuity(Player.PositionInfo before,Player.PositionInfo after,int reason){
                    if(reason==Player.DISCONTINUITY_REASON_SEEK)seeks++;
                }
            }));
            String results=burst(">>>>>",50000)+", "+burst("<<<<<",-50000)+", "+burst(">>><<",10000)+", "+burst("<",-10000);
            key(KeyEvent.KEYCODE_MEDIA_PAUSE);
            long now=position(false);
            key(KeyEvent.KEYCODE_DPAD_RIGHT);
            long paused=await(now+10000,false);
            test.runOnMainSync(watch::finish);
            test.waitForIdleSync();
            watch=(Watch)test.startActivitySync(new Intent(intent));
            long resumed=await(paused,true);
            Thread.sleep(650);
            if(position(true)<=resumed)throw new AssertionError("Restart did not play");
            return "PASS "+results+", paused="+paused+", resumed="+resumed;
    }
}
