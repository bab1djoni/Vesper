package tv.luch.cinema;

import java.io.*;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.util.concurrent.TimeUnit;

class VideoHttp {
    static final String AGENT="Vesper/"+BuildConfig.VERSION_NAME;
    private final long deadline;
    VideoHttp(int seconds){deadline=System.nanoTime()+TimeUnit.SECONDS.toNanos(seconds);}
    private int remaining()throws IOException{
        long ms=TimeUnit.NANOSECONDS.toMillis(deadline-System.nanoTime());
        if(ms<=0||Thread.currentThread().isInterrupted())throw new InterruptedIOException();
        return (int)Math.min(6000,ms);
    }
    static boolean allowed(String url,String hosts){
        if(url==null||url.length()>8192)return false;
        try{
            URI u=new URI(url);
            return "https".equals(u.getScheme())&&u.getHost()!=null&&u.getHost().matches(hosts)
                &&(u.getPort()==-1||u.getPort()==443)&&u.getRawUserInfo()==null&&u.getFragment()==null
                &&!u.getPath().contains("..")&&!u.getPath().contains("\\");
        }catch(URISyntaxException bad){return false;}
    }
    private HttpURLConnection open(String url)throws IOException{
        int timeout=remaining();
        HttpURLConnection c=(HttpURLConnection)new URL(url).openConnection();
        c.setInstanceFollowRedirects(false);
        c.setUseCaches(false);
        c.setConnectTimeout(timeout);
        c.setReadTimeout(timeout);
        c.setRequestProperty("User-Agent",AGENT);
        return c;
    }
    String get(String url)throws IOException{
        HttpURLConnection c=open(url);
        try{
            int code=c.getResponseCode();
            if(code!=200)throw new IOException("HTTP "+code);
            try(InputStream in=c.getInputStream();ByteArrayOutputStream out=new ByteArrayOutputStream()){
                byte[] buffer=new byte[16384];
                for(int n;(n=in.read(buffer))!=-1;){
                    remaining();
                    if(out.size()+n>3*1024*1024)throw new IOException("Слишком большой ответ");
                    out.write(buffer,0,n);
                }
                return new String(out.toByteArray(),StandardCharsets.UTF_8);
            }
        }finally{c.disconnect();}
    }
}
