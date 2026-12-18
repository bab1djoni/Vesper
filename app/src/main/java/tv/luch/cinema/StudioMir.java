package tv.luch.cinema;

import java.io.*;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.util.*;
import java.util.concurrent.atomic.AtomicLong;
import java.util.regex.*;
import org.json.*;
import org.jsoup.Jsoup;
import org.jsoup.nodes.*;
import org.jsoup.select.Elements;

/**
 * Resolves one public StudioMir episode from its own TSM HLS playlist.
 * No tokens, cookies, registration or third-party players are used.
 */
final class StudioMir {
    static final String SITE="https://studiomir.club";
    static final String API="https://api.studiomir.club/api/main";
    static final String CDN="https://nero.studiomir.club";
    static final int MAX_SEARCH=512*1024, MAX_PAGE=1024*1024;
    private static final int MAX_CARDS=60, MAX_CANDIDATES=4, MAX_PLAYLIST=500;
    private static final int MAX_PLAYER=256*1024, MAX_ARRAY=256*1024, MAX_FILE=8192, MAX_PARTS=8;
    private static final long TTL=120_000_000_000L;
    private static final Pattern SPACE=Pattern.compile("[\\s\\u00a0]+");
    private static final Pattern CONTROL=Pattern.compile("[\\p{Cntrl}]+");
    private static final Pattern PAGE_LINK=Pattern.compile("\\A/anime/([1-9][0-9]{0,7})-[a-z0-9-]{1,190}\\z");
    private static final Pattern YEAR_VALUE=Pattern.compile("\\A[0-9]{4}\\z");
    private static final Pattern EPISODE_TITLE=Pattern.compile("\\AСерия\\s+0*([1-9][0-9]{0,3})\\z");
    private static final Pattern QUALITY_PART=Pattern.compile("\\A\\[([0-9]{3,4})p\\]([^\\s,]+)\\z");
    private static final Pattern HLS_URL=Pattern.compile(
        "\\Ahttps://nero\\.studiomir\\.club/animes/vids/encoded/([1-9][0-9]{0,7})/"+
        "([1-9][0-9]{0,7})/hls/(720|1080|4k)/([0-9a-f]{32})_(720|1080|4k)\\.m3u8\\z");
    private static final Pattern PLAYER_START=Pattern.compile("\\bnew\\s+Playerjs\\s*\\(");
    private static final Pattern TSMP_ID=Pattern.compile("(?:\\bid|[\"']id[\"'])\\s*:\\s*[\"']tsmp[\"']");
    private static final Pattern FILE_ARRAY=Pattern.compile("(?:\\bfile\\b|[\"']file[\"'])\\s*:\\s*\\[");
    private static final Pattern[] SEASONS={
        Pattern.compile("(?iu)(?<![\\p{L}\\p{Nd}])сезон\\s*([0-9]{1,2})(?![0-9])"),
        Pattern.compile("(?iu)(?<![\\p{L}\\p{Nd}])([0-9]{1,2})\\s*(?:-?й|-?ый|-?ой)?\\s+сезон(?![\\p{L}\\p{Nd}])"),
        Pattern.compile("(?iu)(?<![\\p{L}\\p{Nd}])season\\s*([0-9]{1,2})(?![0-9])"),
        Pattern.compile("(?iu)(?<![\\p{L}\\p{Nd}])([0-9]{1,2})\\s*(?:st|nd|rd|th)?\\s+season(?![\\p{L}\\p{Nd}])"),
        Pattern.compile("第\\s*([0-9]{1,2})\\s*期")
    };

    interface Reader {
        String get(String path)throws IOException;
        String post(String form)throws IOException;
    }

    private static final class Cached {
        final String key;
        final List<Source> options;
        final long generation,time=System.nanoTime();
        Cached(String key,List<Source> options,long generation){
            this.key=key;this.options=options;this.generation=generation;
        }
    }

    static final class Card {
        final String path,title;
        final int animeId;
        Card(String path,int animeId,String title){this.path=path;this.animeId=animeId;this.title=title;}
    }

    private static final class Page {
        final int animeId;
        final String html;
        Page(int animeId,String html){this.animeId=animeId;this.html=html;}
    }

    private final Reader reader;
    private final AtomicLong generation=new AtomicLong();
    private volatile Cached last;

    StudioMir(){
        this(new Reader(){
            @Override public String get(String path)throws IOException{return fetchGet(path);}
            @Override public String post(String form)throws IOException{return fetchPost(form);}
        });
    }
    StudioMir(Reader reader){this.reader=Objects.requireNonNull(reader);}

    void clear(){
        generation.incrementAndGet();
        last=null;
    }

    /** Only direct TSM HLS files on StudioMir's own CDN are ever returned. */
    static boolean video(String url){return height(url,0)>0;}
    static boolean video(String url,int animeId){return animeId>0&&height(url,animeId)>0;}

    private static int height(String url,int animeId){
        if(url==null||url.length()>256)return 0;
        Matcher m=HLS_URL.matcher(url);
        if(!m.matches())return 0;
        int id;
        try{id=Integer.parseInt(m.group(1));}catch(NumberFormatException bad){return 0;}
        if(id<=0||animeId>0&&id!=animeId)return 0;
        String quality=m.group(3);
        if(!quality.equals(m.group(5)))return 0;
        return switch(quality){
            case "4k"->2160;
            case "1080"->1080;
            case "720"->720;
            default->0;
        };
    }

    static String form(String query){
        try{
            return "aniSeName="+URLEncoder.encode(query,"UTF-8").replace("+","%20")+
                "&filters=&page=1&scrWdt=1920";
        }catch(UnsupportedEncodingException impossible){
            throw new IllegalStateException(impossible);
        }
    }

    static List<Card> cards(String body){
        List<Card> parsed=parseCards(body);
        return parsed==null?Collections.emptyList():parsed;
    }

    private static List<Card> parseCards(String body){
        if(body==null||body.length()>MAX_SEARCH)return null;
        JSONObject root;
        try{root=new JSONObject(body);}catch(JSONException bad){return null;}
        Object content=root.opt("content");
        if(!(content instanceof String))return null;
        String html=(String)content;
        if(html.length()>MAX_SEARCH)return null;
        Elements links=Jsoup.parse(html).select("a.m-ani-ti[href]");
        if(links.size()>MAX_CARDS)return null;
        Map<String,Card> unique=new LinkedHashMap<>();
        for(Element a:links){
            String href=a.attr("href").trim();
            if(href.startsWith(SITE+"/"))href=href.substring(SITE.length());
            Matcher path=PAGE_LINK.matcher(href);
            if(!path.matches())continue;
            Element heading=a.selectFirst("h2");
            if(heading==null)continue;
            String title=clean(heading.text());
            if(title.isEmpty()||title.length()>300)continue;
            int id;
            try{id=Integer.parseInt(path.group(1));}catch(NumberFormatException bad){continue;}
            if(id>0&&!unique.containsKey(href))unique.put(href,new Card(href,id,title));
        }
        return new ArrayList<>(unique.values());
    }

    private static List<Card> select(List<Card> all,String nameKey,String originalKey){
        List<Card> exact=new ArrayList<>();
        for(Card card:all){
            String title=normalized(card.title);
            if(!title.isEmpty()&&(title.equals(nameKey)||title.equals(originalKey)))exact.add(card);
        }
        List<Card> chosen=exact.isEmpty()?all:exact;
        return chosen.size()>MAX_CANDIDATES?null:chosen;
    }

    private static Page parsePage(Film film,int animeId,int expectedSeason,String html){
        if(html==null||html.length()>MAX_PAGE)return null;
        Document doc=Jsoup.parse(html);
        Elements names=doc.select("h2.ani-full-name-ru");
        if(names.size()!=1)return null;
        String ru=clean(names.first().text());
        if(ru.isEmpty()||ru.length()>300)return null;
        Map<String,String> info=info(doc);
        if(info==null)return null;
        String year=info.get("год");
        if(year==null||!YEAR_VALUE.matcher(year).matches()||Integer.parseInt(year)!=film.year)return null;
        String type=info.get("тип");
        if(type!=null){
            String kind=Film.fold(type);
            if(kind.contains("фильм")||kind.contains("movie")||kind.contains("полнометраж"))return null;
        }
        for(Map.Entry<String,String> row:info.entrySet())
            if(subtitlesOnly(row.getKey(),row.getValue()))return null;
        for(Element label:doc.select("strong")){
            String key=Film.fold(clean(label.text()));
            if(key.equals("озвучка")||key.equals("озвучка:")||key.equals("перевод")||key.equals("перевод:")){
                Element parent=label.parent(),next=parent==null?null:parent.nextElementSibling();
                if(next!=null&&subtitlesOnly(key,clean(next.text())))return null;
            }
        }
        List<String> alts=alternatives(doc);
        String nameKey=normalized(film.name),originalKey=normalized(CinemaWeb.original(film));
        boolean sameTitle=!nameKey.isEmpty()&&nameKey.equals(normalized(ru));
        if(!sameTitle&&!originalKey.isEmpty()){
            for(String alt:alts)if(originalKey.equals(normalized(alt))){sameTitle=true;break;}
        }
        if(!sameTitle)return null;
        int pageSeason=seasonOf(ru);
        for(String alt:alts)pageSeason=combine(pageSeason,seasonOf(alt));
        if(pageSeason<0||Math.max(1,pageSeason)!=expectedSeason)return null;
        return new Page(animeId,html);
    }

    private static Map<String,String> info(Document doc){
        Map<String,String> map=new LinkedHashMap<>();
        for(Element span:doc.select("span.ani-full-info-con")){
            Element bold=span.selectFirst("b");
            if(bold==null)continue;
            String rawLabel=clean(bold.text()),label=rawLabel;
            if(label.endsWith(":"))label=label.substring(0,label.length()-1).trim();
            if(label.isEmpty())continue;
            String full=clean(span.text()),value="";
            int colon=full.indexOf(':');
            if(colon>=0)value=clean(full.substring(colon+1));
            else if(full.startsWith(rawLabel))value=clean(full.substring(rawLabel.length()));
            else if(full.startsWith(label))value=clean(full.substring(label.length()));
            String key=Film.fold(label),old=map.get(key);
            if(old==null)map.put(key,value);
            else if(!old.equals(value))return null;
        }
        return map;
    }

    private static List<String> alternatives(Document doc){
        Element alt=doc.selectFirst("span.ani-full-name-alt");
        List<String> lines=new ArrayList<>();
        if(alt==null)return lines;
        String[] parts=alt.html().split("(?i)<br\\s*/?>",-1);
        if(parts.length>4)return lines;
        for(String part:parts){
            String line=clean(Jsoup.parse(part).text());
            if(!line.isEmpty()&&line.length()<=300)lines.add(line);
        }
        return lines;
    }

    private static boolean subtitlesOnly(String key,String value){
        String k=Film.fold(key),v=Film.fold(value);
        if(!(k.contains("озвуч")||k.equals("перевод")||k.startsWith("перевод ")))return false;
        return v.contains("субтитр")||v.contains("сабы")||v.contains("сабов")||
            v.contains("оригинал")||v.contains("японск")||v.contains("без озвуч");
    }

    private static int seasonOf(String text){
        if(text==null||text.isEmpty())return 0;
        int found=0;
        for(Pattern pattern:SEASONS){
            Matcher matcher=pattern.matcher(text);
            int from=0;
            while(from<text.length()&&matcher.find(from)){
                int value;
                try{value=Integer.parseInt(matcher.group(1));}catch(NumberFormatException bad){return -1;}
                if(value<1||value>99)return -1;
                if(found>0&&found!=value)return -1;
                found=value;
                if(matcher.end()<=from)break;
                from=matcher.end();
            }
        }
        return found;
    }

    private static int combine(int... values){
        int found=0;
        for(int value:values){
            if(value<0)return -1;
            if(value>0){
                if(found>0&&found!=value)return -1;
                found=value;
            }
        }
        return found;
    }

    private static String clean(String value){
        if(value==null)return "";
        String text=value.replace('\u00a0',' ');
        text=CONTROL.matcher(text).replaceAll(" ");
        return SPACE.matcher(text).replaceAll(" ").trim();
    }

    private static String normalized(String value){
        return ReleaseFeed.normalized(clean(value));
    }

    static List<Source> options(int episode,String html){
        return options(0,episode,html);
    }

    static List<Source> options(int animeId,int episode,String html){
        if(animeId<0||episode<1||episode>9999)return Collections.emptyList();
        if(html==null||html.isEmpty()||html.length()>MAX_PAGE)return Collections.emptyList();
        String object=tsmpObject(html);
        if(object==null)return Collections.emptyList();
        String array=fileArray(object);
        if(array==null||array.length()>MAX_ARRAY)return Collections.emptyList();
        JSONArray rows;
        try{rows=new JSONArray(array);}catch(JSONException bad){return Collections.emptyList();}
        if(rows.length()>MAX_PLAYLIST)return Collections.emptyList();
        JSONObject match=null;
        for(int i=0;i<rows.length();i++){
            JSONObject row=rows.optJSONObject(i);
            if(row==null)return Collections.emptyList();
            Object title=row.opt("title");
            if(!(title instanceof String))continue;
            Matcher m=EPISODE_TITLE.matcher(clean((String)title));
            if(!m.matches())continue;
            int number;
            try{number=Integer.parseInt(m.group(1));}catch(NumberFormatException bad){continue;}
            if(number!=episode)continue;
            if(match!=null)return Collections.emptyList();
            match=row;
        }
        if(match==null)return Collections.emptyList();
        Object file=match.opt("file");
        if(!(file instanceof String))return Collections.emptyList();
        return sources((String)file,animeId);
    }

    private static String tsmpObject(String html){
        Matcher matcher=PLAYER_START.matcher(html);
        String found=null;
        int count=0;
        while(matcher.find()){
            if(++count>8)return null;
            int index=matcher.end();
            while(index<html.length()&&Character.isWhitespace(html.charAt(index)))index++;
            if(index>=html.length()||html.charAt(index)!='{')return null;
            String object=block(html,index,'{','}',MAX_PLAYER);
            if(object==null)return null;
            if(!TSMP_ID.matcher(object).find())continue;
            if(found!=null)return null;
            found=object;
        }
        return found;
    }

    private static String fileArray(String object){
        Matcher matcher=FILE_ARRAY.matcher(object);
        String array=null;
        int count=0;
        while(matcher.find()){
            if(++count>1)return null;
            int bracket=matcher.end()-1;
            array=block(object,bracket,'[',']',MAX_ARRAY);
            if(array==null)return null;
        }
        return array;
    }

    private static String block(String text,int start,char open,char close,int limit){
        if(text==null||start<0||start>=text.length()||text.charAt(start)!=open)return null;
        int end=Math.min(text.length(),start+limit),depth=0;
        char quote=0;
        boolean escape=false;
        for(int i=start;i<end;i++){
            char c=text.charAt(i);
            if(quote!=0){
                if(escape)escape=false;
                else if(c=='\\')escape=true;
                else if(c==quote)quote=0;
                continue;
            }
            if(c=='\''||c=='"'||c=='`'){quote=c;continue;}
            if(c==open)depth++;
            else if(c==close){
                depth--;
                if(depth==0)return text.substring(start,i+1);
                if(depth<0)return null;
            }
        }
        return null;
    }

    private static List<Source> sources(String field,int animeId){
        if(field==null||field.length()>MAX_FILE)return Collections.emptyList();
        String[] parts=field.split(",",-1);
        if(parts.length>MAX_PARTS)return Collections.emptyList();
        List<Source> list=new ArrayList<>();
        Set<String> seen=new HashSet<>();
        for(String raw:parts){
            String part=raw.trim();
            if(part.isEmpty())continue;
            Matcher matcher=QUALITY_PART.matcher(part);
            if(!matcher.matches())continue;
            int label;
            try{label=Integer.parseInt(matcher.group(1));}catch(NumberFormatException bad){continue;}
            String url=matcher.group(2);
            int height=height(url,animeId);
            if(height==0||height!=label||!seen.add(url))continue;
            list.add(new Source(url,height+"p",height,-1));
        }
        if(list.isEmpty())return Collections.emptyList();
        Collections.sort(list,(a,b)->{
            int quality=Integer.compare(b.height,a.height);
            return quality!=0?quality:a.uri.compareTo(b.uri);
        });
        return Collections.unmodifiableList(list);
    }

    synchronized List<Source> resolve(StreamTarget t)throws Exception{
        if(t==null||t.film==null||!AnimeCatalog.owns(t.film)||!t.film.series)return Collections.emptyList();
        Film f=t.film;
        if(t.season<1||t.season>99||t.episode<1||t.episode>9999)return Collections.emptyList();
        if(f.year<1900||f.year>2100)return Collections.emptyList();
        String name=clean(f.name),original=clean(CinemaWeb.original(f));
        if(name.isEmpty()||name.length()>180)return Collections.emptyList();
        if(original.length()>180)original="";
        String nameKey=normalized(name),originalKey=normalized(original);
        if(nameKey.isEmpty())return Collections.emptyList();
        int declared=AnimeCatalog.value(f,"season");
        if(declared<0||declared>99)return Collections.emptyList();
        int titleSeason=combine(seasonOf(name),seasonOf(original));
        if(titleSeason<0)return Collections.emptyList();
        if(declared>0){
            if(t.season!=declared&&!(declared<=1&&titleSeason>1&&t.season==titleSeason))return Collections.emptyList();
        }else{
            int wanted=titleSeason>0?titleSeason:1;
            if(t.season!=wanted)return Collections.emptyList();
        }
        if(declared>1&&titleSeason>0&&declared!=titleSeason)return Collections.emptyList();
        int expectedSeason=titleSeason>0?titleSeason:Math.max(1,declared);
        String cacheKey=t.key+"|"+nameKey+"|"+f.year+"|"+originalKey+"|"+declared+"|"+titleSeason;
        long gen=generation.get();
        Cached hit=last;
        long now=System.nanoTime();
        if(hit!=null&&hit.generation==gen&&hit.key.equals(cacheKey)&&now-hit.time>=0&&now-hit.time<TTL)return hit.options;
        String[] queries={name,original};
        Set<String> tried=new HashSet<>();
        for(String raw:queries){
            String query=clean(raw),key=normalized(query);
            if(query.isEmpty()||key.isEmpty()||!tried.add(key))continue;
            List<Card> all=parseCards(reader.post(form(query)));
            if(all==null)return Collections.emptyList();
            if(all.isEmpty())continue;
            List<Card> candidates=select(all,nameKey,originalKey);
            if(candidates==null)return Collections.emptyList();
            Page match=null;
            for(Card card:candidates){
                Page page=parsePage(f,card.animeId,expectedSeason,reader.get(card.path));
                if(page==null)continue;
                if(match!=null)return Collections.emptyList();
                match=page;
            }
            if(match==null)continue;
            List<Source> found=options(match.animeId,t.episode,match.html);
            if(found.isEmpty())return Collections.emptyList();
            List<Source> safe=Collections.unmodifiableList(new ArrayList<>(found));
            if(generation.get()==gen)last=new Cached(cacheKey,safe,gen);
            return safe;
        }
        return Collections.emptyList();
    }

    private static String fetchGet(String path)throws IOException{
        if(path==null||!PAGE_LINK.matcher(path).matches())throw new IOException("Некорректный адрес");
        return request(SITE+path,"GET",null,MAX_PAGE,"text/html");
    }

    private static String fetchPost(String form)throws IOException{
        if(form==null||form.length()>4096||!form.startsWith("aniSeName="))
            throw new IOException("Некорректный запрос");
        for(int i=0;i<form.length();i++){
            char c=form.charAt(i);
            if(c<0x20||c==0x7f)throw new IOException("Некорректный запрос");
        }
        return request(API,"POST",form,MAX_SEARCH,"application/json");
    }

    private static String request(String address,String method,String form,int limit,String accept)throws IOException{
        HttpURLConnection c=null;
        try{
            URL url=new URL(address);
            if(!"https".equals(url.getProtocol())||url.getUserInfo()!=null||url.getPort()!=-1)
                throw new IOException("Некорректный адрес");
            c=(HttpURLConnection)url.openConnection();
            c.setConnectTimeout(4000);
            c.setReadTimeout(7000);
            c.setInstanceFollowRedirects(false);
            c.setUseCaches(false);
            c.setRequestProperty("User-Agent","VesperTV/"+BuildConfig.VERSION_NAME+" Android TV");
            c.setRequestProperty("Accept",accept);
            c.setRequestProperty("Accept-Encoding","identity");
            if("POST".equals(method)){
                c.setDoInput(true);
                c.setDoOutput(true);
                c.setRequestMethod("POST");
                c.setRequestProperty("Content-Type","application/x-www-form-urlencoded; charset=UTF-8");
                byte[] data=form.getBytes(StandardCharsets.UTF_8);
                c.setFixedLengthStreamingMode(data.length);
                try(OutputStream out=c.getOutputStream()){out.write(data);}
            }
            if(c.getResponseCode()!=200)throw new IOException("HTTP "+c.getResponseCode());
            return new String(Luch.read(c.getInputStream(),limit),StandardCharsets.UTF_8);
        }catch(IOException bad){
            throw new IOException("Студия не отвечает");
        }finally{
            if(c!=null)c.disconnect();
        }
    }
}
