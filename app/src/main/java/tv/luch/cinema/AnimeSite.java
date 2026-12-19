package tv.luch.cinema;

import java.io.IOException;
import java.net.URI;
import java.util.*;
import java.util.regex.*;
import org.jsoup.Jsoup;
import org.jsoup.nodes.*;

/** Only follow links matching the selected release and the studio's own player. */
final class AnimeSite {
    private static final String PLAYER="https://player.ladonyvesna2005.info";
    private static final Pattern SUFFIX=Pattern.compile("(?iu)(?:\\s+|[(\\[])\\s*(?:сезон\\s+(\\d{1,2})|(\\d{1,2})(?:-й|st|nd|rd|th)?\\s+(?:сезон|season))\\s*[)\\]]?$");
    private static final Pattern SIZE=Pattern.compile("RESOLUTION=\\d+x([1-9]\\d{2,3})(?:,|$)");
    private final boolean dub;
    private final String base;
    private String cachedKey="";
    private List<Source> cached;
    private long expires;
    private int generation;

    AnimeSite(boolean dub){this.dub=dub;base=dub?"https://anidub.com":"https://amd.online";}
    synchronized void clear(){generation++;cachedKey="";cached=null;}
    List<Source> resolve(StreamTarget t)throws IOException{
        int run;
        synchronized(this){
            if(cachedKey.equals(t.key)&&System.nanoTime()<expires)return cached;
            run=generation;
        }
        List<Source> rows=find(t,new VideoHttp(22));
        synchronized(this){
            if(run==generation&&!rows.isEmpty()){
                cachedKey=t.key;cached=rows;expires=System.nanoTime()+45000000000L;
            }
        }
        return rows;
    }
    private static String norm(String text){
        return text.toLowerCase(Locale.ROOT).replace('ё','е').replaceAll("[^\\p{L}\\p{N}]+"," ").trim();
    }
    private static boolean matches(String raw,String name,int season){
        String value=norm(raw);
        return value.equals(name)||season>1&&value.equals(name+" "+season);
    }
    private static String unique(Set<String> values){
        return values.size()==1?values.iterator().next():"";
    }
    List<Source> find(StreamTarget t,VideoHttp http)throws IOException{
        Film f=t.film;
        if(!AnimeCatalog.owns(f)||f.year<1900||!dub&&!f.series)return Collections.emptyList();
        String title=f.name.trim();
        int season=Math.max(1,t.season);
        Matcher suffix=SUFFIX.matcher(title);
        if(f.series&&suffix.find()){
            int number=Integer.parseInt(suffix.group(1)!=null?suffix.group(1):suffix.group(2));
            if(number<1||season>1&&number!=season)return Collections.emptyList();
            season=number;title=title.substring(0,suffix.start()).replaceFirst("[:\\s-]+$","");
        }
        String name=norm(title);
        if(name.isEmpty()||title.length()>180)return Collections.emptyList();
        Document result=Jsoup.parse(http.get(base+"/index.php?do=search&subaction=search&story="+VideoHttp.encode(title)));
        Set<String> links=new HashSet<>();
        for(Element a:result.select(dub?"a.th-in":"a.poster__link")){
            if(!matches(a.select(dub?".th-title":"h3").text(),name,season))continue;
            if(dub){
                boolean year=false,correct=!f.series;
                // The year is a nested link. HTML parsers close the outer link early.
                Element card=a.parent()!=null&&a.parent().hasClass("th-item")?a.parent():a;
                for(Element meta:card.select(".th-subtitle")){
                    year|=meta.text().startsWith(f.year+" ");
                    correct|=meta.text().equals(season+" сезон");
                }
                if(!year||!correct)continue;
            }
            String path=a.attr("href");
            if(path.startsWith(base+"/"))path=path.substring(base.length());
            if(path.matches("/(?:anime/)?[0-9]{1,9}-[a-z0-9_-]{1,220}\\.html"))links.add(path);
        }
        if(links.size()!=1)return Collections.emptyList();
        Document page=Jsoup.parse(http.get(base+unique(links)));
        if(!matches(page.select("h1").text(),name,season))return Collections.emptyList();
        if(dub)return anidub(page,http,f,season,t.episode);
        return animedia(page,http,f,season,t.episode);
    }
    private List<Source> anidub(Document page,VideoHttp http,Film f,int season,int episode)throws IOException{
        Element meta=page.selectFirst(".fmeta");
        if(meta==null||!meta.text().contains("Аниме")||meta.select("a[href='"+base+"/xfsearch/year/"+f.year+"/']").isEmpty()
            ||meta.select("a[href='"+base+"/anime_movie/']").isEmpty()!=f.series
            ||!page.select("h4").text().startsWith("Сезон "+season+","))return Collections.emptyList();
        if(page.select("iframe#playeriframe").size()!=1)return Collections.emptyList();
        String frame=page.select("iframe#playeriframe").attr("src");
        if(!frame.matches(Pattern.quote(PLAYER)+"/index\\.php\\?v=/s\\d{1,3}/[a-f0-9]{32}&playlist"))return Collections.emptyList();
        Set<String> paths=new HashSet<>();
        for(Element item:Jsoup.parse(http.get(frame)).select("option")){
            if(f.series?item.text().equals(episode+" серия"):item.text().matches("[01] серия"))paths.add(item.val());
        }
        String path=unique(paths);
        if(!path.matches("/s\\d{1,3}/[a-f0-9]{32}"))return Collections.emptyList();
        String master=PLAYER+"/vid.php?v="+VideoHttp.encode(path);
        return variants(http.get(master),master,path);
    }
    private List<Source> animedia(Document page,VideoHttp http,Film f,int season,int episode)throws IOException{
        Element meta=page.selectFirst(".amd-meta");
        if(meta==null||meta.select("a[href='"+base+"/anime/god/"+f.year+"/']").isEmpty()
            ||meta.text().toLowerCase(Locale.ROOT).contains("фильм"))return Collections.emptyList();
        Matcher number=Pattern.compile("\\((\\d{1,2}) сезон\\)").matcher(page.title());
        if(number.find()){
            if(Integer.parseInt(number.group(1))!=season&&(season>1||page.select(".amd-sub").isEmpty()
                ||!norm(page.select(".amd-sub").text()).equals(norm(CinemaWeb.original(f)))))return Collections.emptyList();
        }else if(season>1&&!norm(page.select("h1").text()).endsWith(" "+season))return Collections.emptyList();
        Set<String> frames=new HashSet<>();
        for(Element a:page.select("a[data-vid='"+episode+"']")){
            String url=a.attr("data-vlnk");
            if(url.matches("https://aser\\.pro/vod/\\d{1,10}"))frames.add(url);
        }
        String frame=unique(frames);
        if(frame.isEmpty())return Collections.emptyList();
        String id=frame.substring(frame.lastIndexOf('/')+1);
        Matcher m=Pattern.compile("\"(https://a\\d+\\.aser\\.pro/content/stream/[A-Za-z0-9_-]+/0*"+episode+"_"+id+"/hls/index\\.m3u8)\"")
            .matcher(http.get(frame).replace("\\/","/"));
        Set<String> playlists=new HashSet<>();
        while(m.find())playlists.add(m.group(1));
        String master=unique(playlists);
        if(master.isEmpty())return Collections.emptyList();
        return variants(http.get(master),master,"");
    }
    static List<Source> variants(String text,String master,String path){
        Map<Integer,Source> rows=new TreeMap<>(Collections.reverseOrder());
        String[] lines=text.trim().split("[\\r\\n]+");
        if(!lines[0].equals("#EXTM3U"))return Collections.emptyList();
        for(int i=1;i<lines.length;i++){
            if(!lines[i-1].startsWith("#EXT-X-STREAM-INF:"))continue;
            Matcher size=SIZE.matcher(lines[i-1]);
            if(!size.find())continue;
            int height=Integer.parseInt(size.group(1));
            String url=lines[i].trim();
            if(path.isEmpty()){
                if(!url.equals(height+"/index.m3u8")&&!url.equals("./"+height+"/index.m3u8"))continue;
                url=URI.create(master).resolve(url).toString();
            }else if(!url.matches("https://cdn\\d+\\.anivids\\.link/vod\\d+"+Pattern.quote(path)+"/[a-z0-9]+\\.mp4/chunk\\.m3u8(?:\\?\\S*)?")
                ||!VideoHttp.allowed(url,"cdn\\d+\\.anivids\\.link"))continue;
            rows.put(height,new Source(url,height+"p",height,-1));
        }
        return new ArrayList<>(rows.values());
    }
}
