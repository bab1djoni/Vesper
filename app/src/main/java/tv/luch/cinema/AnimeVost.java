package tv.luch.cinema;

import java.io.*;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.util.*;
import java.util.regex.*;
import org.json.*;

/** Resolve one public AnimeVost film or episode on demand. No playback links enter Film. */
final class AnimeVost {
    static final String API="https://api.animevost.org/v1";
    private static final String CDN="video.animetop.info";
    private static final int MAX_BODY=512*1024, MAX_ENTRIES=2500, MAX_FORM=4096;
    private static final long TTL=120_000_000_000L;
    private static final Pattern EPISODE=Pattern.compile("(?iu)^0*([0-9]{1,5}) +серия$");
    private static final String FILE="/(?:720/)?[1-9][0-9]{0,11}\\.mp4";
    private static final Pattern CANONICAL=Pattern.compile("\\Ahttps://"+Pattern.quote(CDN)+FILE+"\\z");
    private static final Pattern REMOTE=Pattern.compile("(?i:\\Ahttps?://"+Pattern.quote(CDN)+")("+FILE+")\\z");

    private static final class Cached {
        final String key;
        final List<Source> options;
        final long time=System.nanoTime();
        Cached(String key,List<Source> options){this.key=key;this.options=options;}
    }

    private volatile Cached last;

    interface Reader {String post(String path,String form)throws IOException;}

    AnimeVost(){this(AnimeVost::fetch);}
    AnimeVost(Reader reader){this.reader=Objects.requireNonNull(reader);}
    private final Reader reader;

    void clear(){last=null;}

    /** Only HTTPS MP4 files on the fixed AnimeVost CDN are handed to the player. */
    static boolean video(String url){
        return url!=null&&url.length()<=256&&CANONICAL.matcher(url).matches();
    }

    /** The public API still returns HTTP CDN links. Upgrade only the known host and exact MP4 path. */
    private static String secure(String raw){
        if(raw==null||raw.length()>300)return "";
        Matcher m=REMOTE.matcher(raw);
        if(!m.matches())return "";
        return "https://"+CDN+m.group(1);
    }

    private static String clean(String value){
        return value==null?"":value.replace('\u00a0',' ').trim();
    }

    private static int number(String name){
        String value=clean(name);
        if(value.isEmpty()||value.length()>40)return 0;
        Matcher m=EPISODE.matcher(value);
        if(!m.matches())return 0;
        try{
            int episode=Integer.parseInt(m.group(1));
            return episode>=1&&episode<=99999?episode:0;
        }catch(NumberFormatException bad){return 0;}
    }

    private static boolean film(String name){
        return "Фильм".equalsIgnoreCase(clean(name));
    }

    private static void add(List<Source> out,Set<String> seen,JSONObject row,String field,int height){
        Object value=row.opt(field);
        if(!(value instanceof String))return;
        String url=secure((String)value);
        if(url.isEmpty()||!seen.add(url))return;
        out.add(new Source(url,height+"p",height,-1));
    }

    private static List<Source> links(JSONObject row){
        List<Source> found=new ArrayList<>(2);
        Set<String> seen=new HashSet<>();
        add(found,seen,row,"hd",720);
        add(found,seen,row,"std",480);
        if(found.isEmpty())return Collections.emptyList();
        Collections.sort(found,(a,b)->Integer.compare(b.height,a.height));
        return Collections.unmodifiableList(found);
    }

    /** Strictly choose one playlist row: a numbered series episode or the single film marker. */
    static List<Source> options(boolean series,int episode,String body){
        if(series?(episode<1||episode>99999):(episode!=0))return Collections.emptyList();
        if(body==null||body.length()>MAX_BODY)return Collections.emptyList();
        JSONArray rows;
        try{rows=new JSONArray(body);}
        catch(JSONException bad){return Collections.emptyList();}
        if(rows.length()>MAX_ENTRIES)return Collections.emptyList();
        JSONObject match=null;
        for(int i=0;i<rows.length();i++){
            Object item=rows.opt(i);
            if(!(item instanceof JSONObject))continue;
            JSONObject row=(JSONObject)item;
            Object value=row.opt("name");
            if(!(value instanceof String))continue;
            boolean wanted=series?number((String)value)==episode:film((String)value);
            if(!wanted)continue;
            if(match!=null)return Collections.emptyList();
            match=row;
        }
        return match==null?Collections.emptyList():links(match);
    }

    static List<Source> options(int episode,String body){
        return options(true,episode,body);
    }

    synchronized List<Source> resolve(StreamTarget t)throws Exception{
        if(t==null||t.film==null||!AnimeCatalog.owns(t.film))return Collections.emptyList();
        Film film=t.film;
        if(film.series?(t.episode<1||t.episode>99999):(t.episode!=0||t.season!=0))return Collections.emptyList();
        int season=AnimeCatalog.value(film,"season");
        if(season>0&&t.season>0&&t.season!=season)return Collections.emptyList();
        if(film.name==null||film.name.trim().isEmpty()||film.name.length()>180||
            film.year<1900||film.year>2100)return Collections.emptyList();
        String key=t.key+"|"+film.name+"|"+film.year+"|"+CinemaWeb.original(film)+"|"+(film.series?"series":"movie");
        Cached hit=last;
        if(hit!=null&&hit.key.equals(key)&&System.nanoTime()-hit.time<TTL)return hit.options;
        int id;
        try{id=AnimeVostSearch.find(film,reader);}
        catch(JSONException bad){return Collections.emptyList();}
        if(id<=0)return Collections.emptyList();
        String body=reader.post("/playlist","id="+id);
        if(body==null||body.length()>MAX_BODY)return Collections.emptyList();
        List<Source> found=options(film.series,t.episode,body);
        if(found.isEmpty())return Collections.emptyList();
        last=new Cached(key,found);
        return found;
    }

    private static String fetch(String path,String form)throws IOException{
        if(!("/search".equals(path)||"/playlist".equals(path))||form==null||form.length()>MAX_FORM)
            throw new IOException("Некорректный запрос");
        for(int i=0;i<form.length();i++)if(form.charAt(i)<0x20||form.charAt(i)==0x7f)
            throw new IOException("Некорректный запрос");
        HttpURLConnection c=null;
        try{
            URL url=new URL(API+path);
            if(!"https".equals(url.getProtocol())||url.getUserInfo()!=null||url.getPort()!=-1)
                throw new IOException("Некорректный адрес");
            c=(HttpURLConnection)url.openConnection();
            c.setConnectTimeout(4000);c.setReadTimeout(7000);
            c.setInstanceFollowRedirects(false);c.setUseCaches(false);
            c.setDoInput(true);c.setDoOutput(true);c.setRequestMethod("POST");
            c.setRequestProperty("User-Agent","VesperTV/"+BuildConfig.VERSION_NAME+" Android TV");
            c.setRequestProperty("Accept","application/json");
            c.setRequestProperty("Accept-Encoding","identity");
            c.setRequestProperty("Content-Type","application/x-www-form-urlencoded; charset=UTF-8");
            byte[] data=form.getBytes(StandardCharsets.UTF_8);
            c.setFixedLengthStreamingMode(data.length);
            try(OutputStream out=c.getOutputStream()){out.write(data);}
            int code=c.getResponseCode();
            if(code==200)return new String(Luch.read(c.getInputStream(),MAX_BODY),StandardCharsets.UTF_8);
            // The live search endpoint answers 404 with a JSON "not found" body.
            if(code==404&&"/search".equals(path)){
                InputStream stream=c.getErrorStream();
                if(stream!=null){
                    String error=new String(Luch.read(stream,4096),StandardCharsets.UTF_8);
                    if(error.trim().startsWith("{"))return error;
                }
            }
            throw new IOException("HTTP "+code);
        }catch(IOException bad){
            throw new IOException("AnimeVost не отвечает");
        }finally{
            if(c!=null)c.disconnect();
        }
    }
}
