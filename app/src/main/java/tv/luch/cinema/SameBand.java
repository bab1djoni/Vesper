package tv.luch.cinema;

import java.io.*;
import java.net.*;
import java.util.*;
import java.util.regex.*;
import java.nio.charset.StandardCharsets;
import org.json.*;
import org.jsoup.Jsoup;
import org.jsoup.nodes.*;

final class SameBand {
    static final String SITE="https://sameband.studio";
    private static final Pattern FILE=Pattern.compile("\\bfile\\s*:\\s*\"(/v/list/[^\"\\r\\n]{1,220}_list\\.txt)\"");
    private static final Pattern QUALITY=Pattern.compile("\\[(480|720|1080)p\\](/v/anime/[^,\\[\\]]+\\.m3u8)");
    private volatile String key="";
    private long at;
    private List<Source> last=Collections.emptyList();
    void clear(){key="";}
    static boolean video(String url){
        return url!=null&&url.length()<1024&&url.startsWith(SITE+"/v/anime/")&&url.endsWith(".m3u8")
            &&!url.contains("..")&&url.substring(SITE.length()).matches("(?:[a-zA-Z0-9._()/'!-]|%20)+");
    }
    interface Reader {String get(String path)throws IOException;}
    private final Reader reader;
    SameBand(){this(SameBand::fetch);}
    SameBand(Reader reader){this.reader=reader;}
    private static String fetch(String path)throws IOException{
        HttpURLConnection c=(HttpURLConnection)new URL(SITE+path.replace(" ","%20")).openConnection();
        c.setConnectTimeout(3000);c.setReadTimeout(5000);c.setInstanceFollowRedirects(false);
        c.setUseCaches(false);c.setRequestProperty("User-Agent","VesperTV/"+BuildConfig.VERSION_NAME+" Android TV");
        try{
            if(c.getResponseCode()!=200)throw new IOException();
            return new String(Luch.read(c.getInputStream(),524288),StandardCharsets.UTF_8);
        }catch(IOException e){throw new IOException("Студия не отвечает");}
        finally{c.disconnect();}
    }
    private static boolean name(String left,String right){
        String a=ReleaseFeed.normalized(left),b=ReleaseFeed.normalized(right);
        if(a.isEmpty()||b.isEmpty())return false;
        if(a.equals(b))return true;
        String[] x=a.split(" "),y=b.split(" ");
        if(x.length<4||x.length!=y.length)return false;
        Arrays.sort(x);Arrays.sort(y);
        return Arrays.equals(x,y);
    }
    static String page(Film f,String html){
        String path="";
        for(Element a:Jsoup.parse(html).select("a.info[href]")){
            String href=a.attr("href");
            if(href.startsWith(SITE+"/"))href=href.substring(SITE.length());
            if(!href.matches("/anime/[0-9]{1,8}-[a-z0-9_-]{1,190}\\.html")||
                    !a.text().contains("Аниме, "+f.year+" г.")||!name(f.name,a.select(".info-title").text()))continue;
            if(!path.isEmpty()&&!path.equals(href))return "";
            path=href;
        }
        return path;
    }
    static String frame(Film f,String html){
        Document doc=Jsoup.parse(html);
        if(!name(f.name,doc.select("h1").text())||!doc.select(".first-info span").eachText().contains(""+f.year)||
                !doc.select(".first-info span").eachText().contains("Аниме"))return "";
        String original=doc.select("small.infocontent").text();
        if(!original.isEmpty()&&!CinemaWeb.original(f).equals(f.name)&&!name(original,CinemaWeb.original(f)))return "";
        boolean dub=false;
        for(Element label:doc.select("strong")){
            if(label.text().equals("Озвучка:")&&label.parent().nextElementSibling()!=null)
                dub=label.parent().nextElementSibling().text().equals("Дубляж");
        }
        String path=doc.select("#player iframe[src]").attr("src");
        return dub&&path.matches("/v/play/[a-zA-Z0-9_()-]{1,200}\\.html")?path:"";
    }
    static List<Source> options(int ep,String body)throws JSONException{
        JSONArray rows=new JSONArray(body);
        if(rows.length()>500)return Collections.emptyList();
        List<Source> list=new ArrayList<>();
        boolean found=false;
        for(int i=0;i<rows.length();i++){
            JSONObject row=rows.optJSONObject(i);
            if(row==null||!Jsoup.parse(row.optString("title")).body().ownText().matches("Серия\\s+0*"+ep))continue;
            if(found)return Collections.emptyList();
            found=true;
            for(String part:row.optString("file").split(",")){
                Matcher m=QUALITY.matcher(part.trim());
                if(!m.matches()||!m.group(2).matches(".* - 0*"+ep+"[ _]+RUS_.*"))continue;
                String url=SITE+m.group(2).replace(" ","%20");
                if(video(url))list.add(new Source(url,m.group(1)+"p",Integer.parseInt(m.group(1)),-1));
            }
        }
        Collections.sort(list,(a,b)->Integer.compare(b.height,a.height));
        return list;
    }
    synchronized List<Source> resolve(StreamTarget t)throws Exception{
        if(t==null||!AnimeCatalog.owns(t.film)||!t.film.series||t.film.year<1900||t.episode<1)return Collections.emptyList();
        if(key.equals(t.key)&&System.nanoTime()-at<120_000_000_000L)return last;
        String search="/index.php?do=search&subaction=search&story="+URLEncoder.encode(t.film.name,"UTF-8").replace("+","%20");
        String path=page(t.film,reader.get(search));
        if(path.isEmpty())return Collections.emptyList();
        String frame=frame(t.film,reader.get(path));
        if(frame.isEmpty())return Collections.emptyList();
        Matcher m=FILE.matcher(reader.get(frame));
        if(!m.find())return Collections.emptyList();
        String file=m.group(1);
        if(m.find()||!file.matches("/v/list/[a-zA-Z0-9_ ()-]+_list\\.txt"))return Collections.emptyList();
        List<Source> found=options(t.episode,reader.get(file));
        if(!found.isEmpty()){
            last=Collections.unmodifiableList(found);at=System.nanoTime();key=t.key;
        }
        return found;
    }
}
