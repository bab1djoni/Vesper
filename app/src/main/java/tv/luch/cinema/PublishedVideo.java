package tv.luch.cinema;

import org.json.JSONException;
import org.json.JSONObject;
import org.jsoup.Jsoup;
import org.jsoup.nodes.Document;
import org.jsoup.nodes.Element;
import org.jsoup.select.Elements;
import java.io.IOException;
import java.net.HttpURLConnection;
import java.net.URI;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import java.util.Locale;
import java.util.regex.Pattern;

/** Resolves the playback metadata of one public movie page. Does not open the media. */
final class PublishedVideo {
    static final String PREFIX="published+";
    private static final Pattern ID=Pattern.compile("[1-9][0-9]{0,11}");
    private PublishedVideo(){}

    static List<Source> resolve(String titlePage)throws Exception{
        if(!validPage(titlePage))return Collections.emptyList();
        String id=movieId(read(titlePage,3*1024*1024));
        if(id.isEmpty()||Thread.currentThread().isInterrupted())return Collections.emptyList();
        String metadata=CinemaWeb.BASE+"/ajax/video/"+id+"?client_time="+System.currentTimeMillis();
        return sources(read(metadata,256*1024));
    }

    static boolean validPage(String page){
        return page!=null&&page.length()<=512&&page.startsWith(CinemaWeb.BASE+"/movies/")
            &&CinemaWeb.allowed(page)&&page.equals(CinemaWeb.titlePage(page));
    }

    // Both requests must stay at the original HTTPS origin. A redirect or a
    // denial ends the operation; no media requests or browser session replay.
    private static String read(String address,int max)throws IOException{
        HttpURLConnection conn=(HttpURLConnection)new URL(address).openConnection();
        try{
            conn.setInstanceFollowRedirects(false);
            conn.setUseCaches(false);
            conn.setConnectTimeout(7000);
            conn.setReadTimeout(10000);
            int status=conn.getResponseCode();
            if(status!=200)throw new IOException("Сервер ответил HTTP "+status);
            if(conn.getContentLength()>max)throw new IOException("Слишком большой ответ сервера");
            return new String(Luch.read(conn.getInputStream(),max),StandardCharsets.UTF_8);
        }finally{conn.disconnect();}
    }

    static String movieId(String html){
        Document doc=Jsoup.parse(html);
        Elements players=doc.select(".entity-player[data-id]");
        if(players.size()!=1)return "";
        Element player=players.first();
        String id=player.attr("data-id");
        if(!ID.matcher(id).matches()||player.closest(".js-trailer,.entity-trailer")!=null
            ||player.selectFirst(".js-trailer,.entity-trailer")!=null)return "";
        for(Element button:doc.select(".entity-play-btn")){
            if(button.closest(".js-trailer,.entity-trailer,[hidden],[disabled],[aria-disabled=true]")!=null)continue;
            if(button.hasAttr("data-id")&&!id.equals(button.attr("data-id")))continue;
            String label=(button.text()+" "+button.attr("aria-label")+" "+button.attr("title")).toLowerCase(Locale.ROOT);
            if(!label.contains("трейлер")&&!label.contains("trailer"))return id;
        }
        return "";
    }

    static List<Source> sources(String json)throws IOException{
        final JSONObject data;
        try{data=new JSONObject(json);}
        catch(JSONException e){throw new IOException("Неверный формат ответа о видео");}
        if(!data.optBoolean("success",true)||data.optBoolean("isTrailer",false)||data.optBoolean("trailer",false)
            ||data.optInt("status",200)>=400||data.optInt("code",200)>=400
            ||!data.isNull("error")&&!Boolean.FALSE.equals(data.opt("error")))return Collections.emptyList();
        List<Source> out=new ArrayList<>(2);
        add(out,data.opt("lqHlsUrl"),".m3u8","HLS");
        add(out,data.opt("url"),".mp4","MP4");
        return out;
    }

    private static void add(List<Source> out,Object raw,String suffix,String format){
        if(!(raw instanceof String value)||!CinemaWeb.mediaUrl(value))return;
        URI uri=URI.create(value);
        String host=uri.getHost().toLowerCase(Locale.ROOT);
        if(!host.equals("vibio.tv")&&!host.endsWith(".vibio.tv"))return;
        if(uri.getRawFragment()!=null||!uri.getRawPath().toLowerCase(Locale.ROOT).endsWith(suffix))return;
        out.add(new Source(value,"Кино\u2003"+format,0,-1));
    }
}
