package tv.luch.cinema;

import org.json.*;
import org.jsoup.Jsoup;
import org.jsoup.nodes.*;
import java.util.*;
import java.util.regex.*;
import static tv.luch.cinema.DirectVideo.*;
import static tv.luch.cinema.VideoHttp.*;
import static tv.luch.cinema.ReleaseFeed.normalized;

final class OkVideo {
    private static final String CDN="vd[0-9]+\\.okcdn\\.ru";
    private static final Pattern PACK=Pattern.compile("(?iu)\\b(все серии|сборник|серии|все сезоны|часть|клип|тизер|фрагмент)\\b");
    private static final Pattern ID=Pattern.compile("/video/([0-9]{1,20})(?:\\?.*)?");
    private static final Pattern QUALITY=Pattern.compile("(?:^|[:,])QUALITY=([a-z0-9]+)(?:,|$)");
    private static final Pattern SIZE=Pattern.compile("(?:^|[:,])RESOLUTION=\\d+x(\\d{1,4})(?:,|$)");

    static boolean matches(StreamTarget t,String title,int seconds){
        if(title.length()>350||title.contains("://")||SKIP.matcher(title).find()||PACK.matcher(title).find())return false;
        if(t.episode>0){
            Matcher m=SERIES.matcher(title);
            return seconds>=300&&seconds<=10800&&m.find()&&same(t.film,title.substring(0,m.start()))
                &&pair(m,1)==t.season&&pair(m,3)==t.episode&&!normalized(title.substring(m.end())).matches("\\d+($| .*)");
        }
        if(seconds<2400||seconds>21600||t.film.year==0)return false;
        String text=normalized(title)+" ";
        if(text.contains("сезон")||text.contains("серия"))return false;
        for(String name:new String[]{t.film.name,CinemaWeb.original(t.film)}){
            String prefix=normalized(name)+" ";
            if(text.startsWith(prefix+t.film.year+" ")||text.startsWith(prefix+"фильм "+t.film.year+" "))return true;
        }
        return false;
    }
    static List<Option> find(StreamTarget t,VideoHttp http)throws Exception{
        String q=query(t)+(t.episode==0?" "+t.film.year:"");
        String[] cards=http.get("https://ok.ru/video/search?st.v.sq="+encode(q)).split("tsid=\"movie-card\"",25);
        List<Option> out=new ArrayList<>();
        Set<String> done=new HashSet<>(),ids=new HashSet<>();
        record Candidate(String key,String voice,int seconds){}
        List<Candidate> candidates=new ArrayList<>();
        for(int i=1;i<Math.min(24,cards.length);i++){
            Document card=Jsoup.parseBodyFragment("<div "+cards[i]);
            Element title=card.selectFirst("h3.video_search_result_name[title]");
            if(title==null)continue;
            Matcher id=ID.matcher(title.select("a").attr("href"));
            String clock=card.select(".video-card_duration").text();
            if(!id.matches()||!clock.matches("(?:\\d{1,2}:)?[0-5]\\d:[0-5]\\d"))continue;
            int seconds=0;
            for(String part:clock.split(":"))seconds=seconds*60+Integer.parseInt(part);
            String raw=title.attr("title"),voice=voice(raw);
            if(!matches(t,raw,seconds))continue;
            candidates.add(new Candidate(id.group(1),voice,seconds));
        }
        Collections.sort(candidates,(a,b)->Integer.compare(runtimeRank(t,a.seconds()),runtimeRank(t,b.seconds())));
        for(Candidate c:candidates){
            String voice=c.voice(),key=c.key();
            int seconds=c.seconds();
            if(done.contains(voice)||!ids.add(key))continue;
            try{
                List<Option> rows=extract(t,key,seconds,voice,http);
                if(!rows.isEmpty()){out.addAll(rows);done.add(voice);}
            }catch(java.io.IOException|JSONException ignored){}
            if(ids.size()>=3)break;
        }
        return out;
    }
    static List<Option> extract(StreamTarget t,String id,int seconds,String voice,VideoHttp http)throws Exception{
        return extract(t,id,seconds,voice,http,true);
    }
    private static List<Option> extract(StreamTarget t,String id,int seconds,String voice,VideoHttp http,boolean retry)throws Exception{
        Document doc=Jsoup.parse(http.get("https://ok.ru/video/"+id));
        List<Option> out=new ArrayList<>();
        for(Element el:doc.select("[data-options]")){
            String json=el.attr("data-options");
            if(!json.contains("VideoPopup_player_"+id))continue;
            JSONObject player=new JSONObject(json);
            if(!("VideoPopup_player_"+id).equals(player.optString("playerId")))continue;
            JSONObject data=player.getJSONObject("flashvars").getJSONObject("metadata");
            JSONObject movie=data.getJSONObject("movie");
            int duration=movie.optInt("duration");
            String title=movie.optString("title"),master=data.optString("hlsManifestUrl");
            if(!data.optString("provider").matches("UPLOADED_ODKL|PARTNER")||data.has("drm")||data.optBoolean("blocked")
                ||data.optBoolean("isPaid")||!id.equals(movie.optString("id"))||!"OK".equals(movie.optString("status"))
                ||!Boolean.FALSE.equals(movie.opt("isLive"))||!Boolean.FALSE.equals(movie.opt("notPublished"))
                ||movie.optBoolean("isClip")||movie.optBoolean("isPaid")||seconds>0&&Math.abs(duration-seconds)>5
                ||!matches(t,title,duration)||!voice.isEmpty()&&!voice.equalsIgnoreCase(voice(title))
                ||!allowed(master,CDN)||!java.net.URI.create(master).getPath().endsWith(".m3u8"))return out;
            Map<String,Integer> heights;
            try{heights=heights(http.get(master));}
            catch(VideoHttp.StatusException e){
                if(retry&&(e.code==400||e.code==410))return extract(t,id,seconds,voice,http,false);
                throw e;
            }
            JSONArray files=data.getJSONArray("videos");
            for(int i=0;i<Math.min(10,files.length());i++){
                JSONObject file=files.optJSONObject(i);
                if(file==null||!Boolean.FALSE.equals(file.opt("disallowed")))continue;
                Integer h=heights.get(file.optString("name"));
                String url=file.optString("url");
                if(h==null||!allowed(url,CDN)||!url.matches("https://[^/]+/\\?.+")
                    ||!url.matches(".*[?&]id=\\d+(&.*)?")||!url.matches(".*[?&]expires=\\d+(&.*)?")
                    ||!url.matches(".*[?&]sig=[^&]+(&.*)?"))continue;
                try{if(http.mp4(url,0))out.add(new Option(Provider.OK,id,voice(title),h,url,duration));}
                catch(java.io.IOException ignored){}
            }
            break;
        }
        return out;
    }
    static Map<String,Integer> heights(String playlist){
        Map<String,Integer> result=new HashMap<>();
        if(!playlist.startsWith("#EXTM3U")||playlist.contains("#EXT-X-SESSION-KEY"))return result;
        for(String line:playlist.split("\\r?\\n",129)){
            if(!line.startsWith("#EXT-X-STREAM-INF:"))continue;
            Matcher quality=QUALITY.matcher(line),size=SIZE.matcher(line);
            if(quality.find()&&size.find()){
                int h=Integer.parseInt(size.group(1));
                if(h>0&&h<=4320)result.put(quality.group(1),h);
            }
        }
        return result;
    }
}
