package tv.luch.cinema;

import java.io.IOException;
import java.util.ArrayDeque;
import java.util.Timer;
import java.util.TimerTask;
import org.json.JSONObject;

interface ProviderSession {
    JSONObject exchange(JSONObject request,int timeoutMs)throws IOException;

    final class Pool implements ProviderSession {
        private static final Timer timer=new Timer("VesperEngineIdle",true);
        private final ArrayDeque<Idle> idle=new ArrayDeque<>();
        private final EmbeddedStreams.Launcher launcher;

        Pool(EmbeddedStreams.Launcher launcher){this.launcher=launcher;}

        private final class Idle extends TimerTask {
            final EmbeddedStreams.Channel channel;
            Idle(EmbeddedStreams.Channel channel){this.channel=channel;}
            @Override public void run(){
                synchronized(idle){
                    if(idle.remove(this))channel.stop();
                }
            }
        }

        private EmbeddedStreams.Channel take(){
            synchronized(idle){
                while(!idle.isEmpty()){
                    Idle lease=idle.removeFirst();
                    lease.cancel();
                    if(lease.channel.alive())return lease.channel;
                    lease.channel.stop();
                }
            }
            return new EmbeddedStreams.Channel(launcher);
        }

        public JSONObject exchange(JSONObject request,int timeoutMs)throws IOException{
            EmbeddedStreams.Channel channel=take();
            boolean parked=false;
            try{
                JSONObject reply=channel.command(request,timeoutMs);
                synchronized(idle){
                    if(idle.size()<3){
                        Idle lease=new Idle(channel);
                        idle.addFirst(lease);
                        timer.schedule(lease,15000);
                        parked=true;
                    }
                }
                return reply;
            }finally{if(!parked)channel.stop();}
        }
    }
}
