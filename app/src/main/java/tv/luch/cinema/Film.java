package tv.luch.cinema;

import org.json.*;
import java.util.*;
import java.util.regex.*;

final class Film {
    final String id, name, desc, author, country, poster, bg, json, web, embed;
    final boolean series,legacy;
    final List<String> genres = new ArrayList<>();
    final List<Source> media = new ArrayList<>();
    final int year, minutes;
    final double rating;
    static String translate(String s) {
        return switch(s.trim()) {
            case "United States","USA","United States of America" -> "США";
            case "UK","United Kingdom" -> "Великобритания";
            case "Russia" -> "Россия"; case "Soviet Union" -> "СССР"; case "South Korea" -> "Южная Корея";
            case "Germany" -> "Германия"; case "Japan" -> "Япония"; case "France" -> "Франция";
            case "Spain" -> "Испания"; case "China" -> "Китай"; case "Italy" -> "Италия";
            case "Australia" -> "Австралия"; case "India" -> "Индия"; case "Canada" -> "Канада";
            case "Netherlands" -> "Нидерланды"; case "Turkey" -> "Турция"; case "Poland" -> "Польша";
            case "Brazil" -> "Бразилия"; case "Sweden" -> "Швеция"; case "Argentina" -> "Аргентина";
            case "Animation" -> "Мультфильм"; case "Adventure" -> "Приключения"; case "Comedy" -> "Комедия";
            case "Action" -> "Боевик"; case "Fantasy" -> "Фэнтези"; case "Thriller" -> "Триллер";
            case "Science Fiction","Sci-Fi" -> "Фантастика"; case "Romance" -> "Мелодрама";
            case "Drama" -> "Драма"; case "Crime" -> "Криминал"; case "Horror" -> "Ужасы";
            case "History" -> "История"; case "Mystery" -> "Детектив"; case "Drama & Romance" -> "Драма";
            case "Documentary" -> "Документальный"; case "Family" -> "Семейный"; case "War" -> "Военный";
            case "Music","Musical" -> "Музыка"; case "Biography" -> "Биография"; case "Sport" -> "Спорт";
            case "Western" -> "Вестерн"; case "Reality-TV" -> "Реалити"; case "Short" -> "Короткий метр";
            default -> s.trim();
        };
    }
    private static String opt(JSONObject o,String key) {return o.isNull(key)?"":o.optString(key,"");}
    private static final Pattern NUMBER=Pattern.compile("[0-9]{1,4}");
    private static int number(String value) {
        Matcher m=NUMBER.matcher(value);
        return m.find()?Integer.parseInt(m.group()):0;
    }
    static String joined(JSONArray list) {
        StringBuilder text=new StringBuilder();
        if (list!=null) for(int i=0;i<Math.min(3,list.length());i++){
            if(text.length()>0)text.append(", ");
            text.append(list.optString(i));
        }
        return text.toString();
    }
    Film(JSONObject data) throws JSONException {this(data,null);}
    Film(String saved) throws JSONException {this(new JSONObject(saved),saved);}
    private Film(JSONObject data,String original) throws JSONException {
        id=data.getString("id");
        web=opt(data,"web");embed=opt(data,"embed");
        name=data.getString("name");
        series="series".equals(opt(data,"type"));
        year=number(opt(data,"year").isEmpty()?opt(data,"releaseInfo"):opt(data,"year"));
        rating=data.optDouble("imdbRating",0);
        minutes=data.optInt("minutes",number(opt(data,"runtime")));
        desc=data.has("desc")?opt(data,"desc"):opt(data,"description");
        author=data.has("author")?opt(data,"author"):joined(data.optJSONArray("director"));
        StringBuilder countries=new StringBuilder();
        for(String c:opt(data,"country").split(",")){
            if(countries.length()>0)countries.append(", ");
            countries.append(translate(c));
        }
        country=countries.toString();
        JSONArray gs=data.optJSONArray("genres");
        if(gs==null)gs=data.optJSONArray("genre");
        if(gs!=null)for(int i=0;i<gs.length();i++)genres.add(translate(gs.optString(i)));
        if(genres.contains("Мультфильм")&&country.contains("Япония"))genres.add(0,"Аниме");
        // Saved titles from the old provider keep their history without requesting its images.
        legacy=id.matches("tt[0-9]+");
        poster=legacy?"":opt(data,"poster");
        bg=legacy?"":data.has("bg")?opt(data,"bg"):opt(data,"background");
        JSONArray links=data.optJSONArray("media");
        if(links!=null)for(int i=0;i<links.length();i++){
            JSONObject row=links.getJSONObject(i);
            String link=opt(row,"url");
            int h=row.optInt("h",0);
            if(Source.accepts(link))media.add(new Source(link,h>0?h+"p":"Видео",h,-1));
        }
        json=original!=null?original:data.toString();
    }
    String backdrop(){
        return bg.equals(poster)||bg.contains("/images/film_240/")||bg.contains("/poster/small/")?"":bg;
    }
    String runtime(){
        if(series)return "Сериал";
        if(minutes<=0)return "";
        String hours=minutes>=60?minutes/60+" ч":"";
        return hours+(minutes%60>0?(hours.isEmpty()?"":" ")+minutes%60+" мин":"");
    }
    String genre(){
        if(genres.isEmpty())return "";
        return genres.get(0).split("\\s*,\\s*",2)[0].trim();
    }
    String shortFacts(){
        List<String> info=new ArrayList<>(3);
        if(!genre().isEmpty())info.add(genre());
        if(year>0)info.add(Integer.toString(year));
        if(!runtime().isEmpty())info.add(runtime());
        return join(info,"\u2003");
    }
    String facts(){
        List<String> info=new ArrayList<>(3);
        if(rating>0)info.add(String.format(Locale.forLanguageTag("ru"),AnimeCatalog.owns(this)?(AnimeCatalog.value(this,"anime365")>0?"MAL %.1f":"Shikimori %.1f"):ReleaseFeed.owns(this)?"TMDB %.1f":web.isEmpty()?"IMDb %.1f":"Кино %.1f",rating));
        String shortLine=shortFacts();
        if(!shortLine.isEmpty())info.add(shortLine);
        if(!country.isEmpty())info.add(country.split(",")[0]);
        return join(info,"\u2003");
    }
    static String join(Collection<String> a,String sep){
        StringBuilder out=new StringBuilder();
        for(String s:a){if(out.length()>0)out.append(sep);out.append(s);}
        return out.toString();
    }
    static String fold(String s){ return s.toLowerCase(Locale.ROOT).replace('ё','е').trim(); }
    static class Filter {
        int start, end, rating;
        boolean fresh,ready;
        String years(){
            if(start==0)return end==0?"любой":"до "+end+" включительно";
            if(end==0)return "с "+start;
            return start==end?Integer.toString(start):start+"–"+end;
        }
        final Set<String> include=new LinkedHashSet<>(), exclude=new LinkedHashSet<>(), yes=new LinkedHashSet<>(), no=new LinkedHashSet<>();
        boolean test(Film f,boolean watched,boolean available) {return test(f,watched,available,false);}
        boolean test(Film f,boolean watched,boolean available,boolean serverFiltered) {
            if(fresh&&watched||ready&&!available||f.rating<rating)return false;
            if(start>0&&f.year<start||end>0&&(f.year==0||f.year>end))return false;
            if(serverFiltered)return true;
            List<String> countries=Arrays.asList(f.country.split(", "));
            return (include.isEmpty()||!Collections.disjoint(f.genres,include))&&Collections.disjoint(f.genres,exclude)
                &&(yes.isEmpty()||!Collections.disjoint(countries,yes))&&Collections.disjoint(countries,no);
        }
        int count(){return include.size()+exclude.size()+yes.size()+no.size()+(start>0||end>0?1:0)+(rating>0?1:0)+(fresh?1:0)+(ready?1:0);}
    }
}

final class Source {
    final String uri,label,master;
    final int height, file;
    Source(String u,String text,int quality,int fileIndex){this(u,text,quality,fileIndex,"");}
    Source(String u,String text,int quality,int fileIndex,String master){
        uri=u;label=text;height=quality;file=fileIndex;this.master=master;
    }
    boolean torrent(){String s=uri.toLowerCase(Locale.ROOT);return s.startsWith("magnet:?")||s.startsWith("torrent+")||s.split("[?#]",2)[0].endsWith(".torrent");}
    static boolean accepts(String uri){
        if(uri==null)return false;
        if(!uri.startsWith("https://"))return false;
        try{
            java.net.URI parsed=new java.net.URI(uri);
            return parsed.getHost()!=null&&parsed.getUserInfo()==null&&parsed.getPath()!=null
                    &&!parsed.getPath().toLowerCase(Locale.ROOT).endsWith(".torrent");
        }catch(java.net.URISyntaxException bad){return false;}
    }
    static Source best(List<Source> list,int quality) {
        Source win=null; int score=Integer.MAX_VALUE;
        for(Source s:list){
            int d=(s.torrent()?100000:0)+(s.height==0?10000:s.height>quality?5000+s.height-quality:quality-s.height);
            if(d<score){win=s;score=d;}
        }
        return win;
    }
    static List<Source> unpack(JSONObject response){
        List<Source> out=new ArrayList<>(); JSONArray arr=response.optJSONArray("streams");
        if(arr==null)return out;
        for(int i=0;i<Math.min(arr.length(),80);i++){
            JSONObject s=arr.optJSONObject(i); if(s==null)continue;
            String link=s.optString("url","");
            if(s.has("infoHash")||!accepts(link))continue;
            String title=(s.optString("name","")+" "+s.optString("title",s.optString("description",""))).trim().replaceAll("\\s+"," ");
            Matcher m=Pattern.compile("(?i)(2160|1440|1080|720|576|480|360)p|4k").matcher(title);
            int h=m.find()?m.group(1)==null?2160:Integer.parseInt(m.group(1)):0;
            out.add(new Source(link,(title.isEmpty()?"Источник "+(i+1):title),h,s.optInt("fileIdx",-1)));
        }
        return out;
    }
}
