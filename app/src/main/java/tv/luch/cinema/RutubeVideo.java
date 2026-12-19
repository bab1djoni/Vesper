package tv.luch.cinema;

import org.json.*;
import org.jsoup.Jsoup;
import org.jsoup.nodes.*;
import java.net.URI;
import java.util.*;
import java.util.regex.*;
import static tv.luch.cinema.DirectVideo.*;
import static tv.luch.cinema.VideoHttp.*;

final class RutubeVideo {
    private static final String CDN="(?:[a-zA-Z0-9-]+\\.)*(?:rutube|rtbcdn)\\.ru";
    private static final String SITE="https://www.mosfilm.ru";
    private static final Pattern RES=Pattern.compile("(?:^|[:,])RESOLUTION=\\d+x(\\d{1,4})(?:,|$)");
    private static final Pattern MAP=Pattern.compile("URI=\"([^\"]+)\"");
    private static final Pattern EMBED=Pattern.compile("https://rutube\\.ru/play/embed/([a-f0-9]{32})/?");
    static final class Hit {
        String id,title,voice,poster;
        int year,season,episode,seconds;
        double rating;
        boolean official;
        boolean matches(StreamTarget t){
            return same(t.film,title)&&season==t.season&&episode==t.episode&&
                (season==0?year==t.film.year:year==0||t.film.year==0||year>=t.film.year&&year<t.film.year+season+2);
        }
    }
    static Hit parse(String id,String raw,int seconds,String kind,boolean official){
        if(!id.matches("[0-9a-f]{32}")||raw.length()<2||raw.length()>350||SKIP.matcher(raw).find())return null;
        Hit h=new Hit();
        h.id=id;h.voice=voice(raw);h.seconds=seconds;h.official=official;
        Matcher year=YEAR.matcher(raw),episode=SERIES.matcher(raw);
        if(year.find(1))h.year=Integer.parseInt(year.group());
        int end;
        if(episode.find()){
            h.season=pair(episode,1);h.episode=pair(episode,3);
            if(h.season<1||h.episode<1||seconds<180)return null;
            end=episode.start();
        }else{
            if(h.year==0||seconds<2400||Film.fold(raw).contains("сезон"))return null;
            end=year.start();
        }
        if(kind.isEmpty()?!official&&h.voice.isEmpty():!kind.equals(h.season==0?"Фильм":"Сериал"))return null;
        h.title=raw.substring(0,end).split("[(/|\\[]",2)[0].replaceAll("^[ «»\"]+|[ ,–—.\\-«»\"]+$","");
        return h.title.isEmpty()?null:h;
    }
    static List<Hit> search(String query,VideoHttp http)throws Exception{
        JSONArray list=new JSONObject(http.get("https://rutube.ru/api/search/video/?query="+encode(query))).getJSONArray("results");
        List<Hit> hits=new ArrayList<>();
        for(int i=0;i<Math.min(100,list.length());i++){
            JSONObject row=list.optJSONObject(i);
            if(row==null||!Boolean.FALSE.equals(row.opt("is_paid"))||!Boolean.FALSE.equals(row.opt("is_locked"))
                ||row.optBoolean("is_hidden")||row.optBoolean("is_adult")||row.optBoolean("is_deleted")
                ||row.optBoolean("is_audio")||row.optBoolean("is_livestream"))continue;
            JSONObject meta=row.optJSONObject("movie_meta");
            Hit h=parse(row.optString("id"),Jsoup.parseBodyFragment(row.optString("title")).text(),row.optInt("duration"),
                meta==null?"":meta.optString("content_type",""),row.optBoolean("is_official"));
            if(h==null)continue;
            h.poster=row.optString("thumbnail_url");
            h.rating=meta==null?0:meta.optDouble("kinopoisk_rating",0);
            hits.add(h);
        }
        Collections.sort(hits,(a,b)->Boolean.compare(b.official,a.official));
        return hits;
    }
    static List<Film> catalog(String term)throws Exception{
        int year=ReleaseFeed.queryYear(term);
        String q=year==0?term:term.replaceFirst("\\(?\\d{4}\\)?$","").trim();
        if(q.isEmpty())return Collections.emptyList();
        List<Film> out=new ArrayList<>();
        for(Hit h:search(q,new VideoHttp(6))){
            if(h.season>1||year>0&&year!=h.year||!allowed(h.poster,"pic\\.rtbcdn\\.ru")||h.poster.length()>400)continue;
            String name=ReleaseFeed.normalized(h.title);
            boolean match=true;
            for(String token:ReleaseFeed.normalized(q).split(" "))if(!name.contains(token))match=false;
            if(match)out.add(new Film(new JSONObject().put("id","rutube-"+h.id).put("name",h.title)
                .put("year",h.year).put("poster",h.poster).put("type",h.season>0?"series":"movie")
                .put("imdbRating",h.rating>0&&h.rating<=10?h.rating:0)));
        }
        return out;
    }
    static List<Option> find(StreamTarget t,VideoHttp http)throws Exception{
        List<Option> out=new ArrayList<>();
        Set<String> done=new HashSet<>();
        int count=0;
        List<Hit> hits=search(query(t),http);
        Collections.sort(hits,(a,b)->Integer.compare(runtimeRank(t,a.seconds),runtimeRank(t,b.seconds)));
        for(Hit h:hits){
            if(!h.matches(t)||done.contains(Film.fold(h.voice)))continue;
            if(++count>6||done.size()>=4)break;
            try{
                List<Option> rows=extract(t,h.id,h.seconds,h.voice,Provider.RUTUBE,http);
                if(!rows.isEmpty()){out.addAll(rows);done.add(Film.fold(h.voice));}
            }catch(java.io.IOException|JSONException ignored){}
        }
        return out;
    }
    static List<Option> studio(StreamTarget t,VideoHttp http)throws Exception{
        Document search=Jsoup.parse(http.get(SITE+"/search/?search="+encode(t.film.name)));
        for(Element card:search.select("a.films-search__item[href]")){
            String path=card.attr("href");
            if(!path.matches("/cinema/films/[a-zA-Z0-9_-]+/")||
                !ReleaseFeed.normalized(card.select(".card-shiny__title").text()).equals(ReleaseFeed.normalized(t.film.name))
                ||!card.select(".card-shiny__bottom span").eachText().contains(String.valueOf(t.film.year)))continue;
            Document doc=Jsoup.parse(http.get(SITE+path));
            if(!same(t.film,doc.select("h1.lead-movie__title").text()))continue;
            int minutes=0,year=0;
            for(Element value:doc.select(".lead-movie__item-value")){
                Element field=value.previousElementSibling();
                if(field==null)continue;
                if(field.text().equals("Дата выхода:")&&value.text().matches("\\d{4}"))year=Integer.parseInt(value.text());
                if(field.text().equals("Длительность:")&&value.text().matches("\\d{2,3} мин.*"))
                    minutes=Integer.parseInt(value.text().split(" ")[0]);
            }
            if(year!=t.film.year||minutes<40||minutes>360)continue;
            for(Element el:doc.select("#modal-movie-1 [data-tab-src]")){
                Matcher m=EMBED.matcher(el.attr("data-tab-src"));
                if(m.matches())return extract(t,m.group(1),minutes*60,"",Provider.MOSFILM,http);
            }
        }
        return Collections.emptyList();
    }
    static List<Option> extract(StreamTarget t,String id,int seconds,String voice,Provider source,VideoHttp http)throws Exception{
        JSONObject root=new JSONObject(http.get("https://rutube.ru/api/play/options/"+id+"/"));
        JSONObject access=root.optJSONObject("acl_access"),balancer=root.optJSONObject("video_balancer");
        JSONArray limits=root.optJSONArray("limits");
        if(!id.equals(root.optString("video_id"))||!root.optBoolean("has_video")||!root.optBoolean("is_licensed")
            ||root.optBoolean("is_hidden")||root.optBoolean("is_adult")||root.optBoolean("is_paid")
            ||access==null||!access.optBoolean("allowed")||balancer==null||limits!=null&&limits.length()>0
            ||!root.isNull("drm_token")&&!root.optString("drm_token").isEmpty())return Collections.emptyList();
        if(seconds==0){
            seconds=root.optInt("duration")/1000;
            Hit h=parse(id,root.optString("title"),seconds,t.episode==0?"Фильм":"Сериал",true);
            if(h==null||!h.matches(t))return Collections.emptyList();
            voice=h.voice;
        }
        String master=balancer.optString("m3u8");
        if(!allowed(master,CDN))return Collections.emptyList();
        String body=http.get(master);
        List<Option> out=new ArrayList<>();
        if(!body.startsWith("#EXTM3U")||body.contains("#EXT-X-SESSION-KEY"))return out;
        String[] lines=body.split("\\r?\\n");
        Set<Integer> seen=new HashSet<>();
        for(int i=0;i+1<lines.length&&i<256&&seen.size()<8;i++){
            String line=lines[i].trim();
            Matcher res=RES.matcher(line);
            if(!line.startsWith("#EXT-X-STREAM-INF:")||line.contains("AUDIO=")||!res.find())continue;
            int height=Integer.parseInt(res.group(1));
            if(height<1||height>4320||seen.contains(height))continue;
            try{
                String url=URI.create(master).resolve(lines[++i].trim()).toString();
                if(allowed(url,CDN)&&media(http.get(url),url,seconds)){
                    out.add(new Option(source,id,voice,height,url,seconds));seen.add(height);
                }
            }catch(IllegalArgumentException|java.io.IOException ignored){}
        }
        return out;
    }
    static boolean media(String body,String url,int seconds){
        if(!body.startsWith("#EXTM3U")||!body.contains("#EXT-X-ENDLIST")||body.contains("#EXT-X-KEY")
            ||body.contains("#EXT-X-STREAM-INF")||body.contains("#EXT-X-SESSION-KEY"))return false;
        double duration=0;
        int count=0;
        URI base=URI.create(url);
        for(String line:body.split("\\r?\\n")){
            line=line.trim();
            if(line.startsWith("#EXTINF:"))duration+=Double.parseDouble(line.substring(8).split(",",2)[0]);
            else if(line.startsWith("#EXT-X-MAP:")){
                Matcher m=MAP.matcher(line);
                if(!m.find()||!allowed(base.resolve(m.group(1)).toString(),CDN))return false;
            }else if(!line.isEmpty()&&!line.startsWith("#")){
                if(!allowed(base.resolve(line).toString(),CDN))return false;
                count++;
            }else if(line.contains("URI="))return false;
        }
        return count>0&&Math.abs(duration-seconds)<=Math.max(30,seconds*.03);
    }
}
