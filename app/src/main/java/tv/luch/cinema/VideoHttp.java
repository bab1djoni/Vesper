package tv.luch.cinema;

import java.io.*;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.util.concurrent.TimeUnit;
import java.util.regex.*;

class VideoHttp {
    static final String AGENT="Vesper/"+BuildConfig.VERSION_NAME;
    private final long deadline;
    VideoHttp(int seconds){deadline=System.nanoTime()+TimeUnit.SECONDS.toNanos(seconds);}
    private int remaining()throws IOException{
        long ms=TimeUnit.NANOSECONDS.toMillis(deadline-System.nanoTime());
        if(ms<=0||Thread.currentThread().isInterrupted())throw new InterruptedIOException();
        return (int)Math.min(6000,ms);
    }
    static String encode(String text)throws IOException{return URLEncoder.encode(text,"UTF-8").replace("+","%20");}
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
    static final class StatusException extends IOException {
        final int code;
        StatusException(int code){super("HTTP "+code);this.code=code;}
    }
    String get(String url)throws IOException{
        HttpURLConnection c=open(url);
        try{
            if(url.startsWith("https://apirn1.mzona.net/getVideoSources?")){
                c.setRequestProperty("X-Zona-App-Version","1080");
                c.setRequestProperty("X-Zona-Ts",Long.toString(System.currentTimeMillis()/1000));
            }
            int code=c.getResponseCode();
            if(code!=200)throw new StatusException(code);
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
    boolean mp4(String url,long size)throws IOException{
        HttpURLConnection c=open(url);
        try{
            c.setRequestProperty("Range","bytes=0-15");
            if(c.getResponseCode()!=206||c.getContentLength()!=16||!"video/mp4".equalsIgnoreCase(c.getContentType()))return false;
            Matcher range=Pattern.compile("bytes 0-15/([0-9]{2,12})").matcher(String.valueOf(c.getHeaderField("Content-Range")));
            if(!range.matches())return false;
            long total=Long.parseLong(range.group(1));
            if(total<=16||size>0&&total!=size)return false;
            try(DataInputStream in=new DataInputStream(c.getInputStream())){
                int box=in.readInt();
                return box>=8&&box<=total&&in.readInt()==0x66747970;
            }
        }finally{c.disconnect();}
    }
}
