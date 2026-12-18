package tv.luch.cinema;

import org.json.*;
import java.util.*;
import java.util.regex.*;
import static tv.luch.cinema.DirectVideo.*;

final class MobileVideo {
    private static final Pattern POSTER=Pattern.compile("https://img\\d{1,3}\\.zonapic\\.com/images/film_240/\\d{1,8}/(\\d{1,10})\\.jpg");
    private static final Pattern OK=Pattern.compile("https://ok\\.ru/video/([0-9]{1,20})/?");
    private static final Pattern RT=Pattern.compile("https://rutube\\.ru/(?:video|play/embed)/([0-9a-f]{32})/?");

    private static JSONArray request(VideoHttp http,String method,JSONObject params)throws Exception{
        JSONObject root=new JSONObject(http.get("https://apirn1.mzona.net/"+method+"?params="+VideoHttp.encode(params.toString())));
        return root.optJSONArray("data");
    }
    static List<Option> find(StreamTarget t,VideoHttp http)throws Exception{
        Film f=t.film;
        Matcher poster=POSTER.matcher(f.poster);
        String candidate=poster.matches()?poster.group(1):"";
        JSONArray cards=candidate.isEmpty()?request(http,"search",new JSONObject().put("query",f.name)):
            request(http,"getMovieOrSerialById",new JSONObject().put("id",candidate).put("occupancy","Full"));
        List<Option> out=new ArrayList<>();
        if(cards==null||cards.length()>128)return out;
        JSONObject card=null;
        for(int i=0;i<cards.length();i++){
            JSONObject row=cards.optJSONObject(i);
            if(row==null||!candidate.isEmpty()&&!candidate.equals(row.optString("id"))||row.optInt("year")!=f.year
                ||!(f.series?"Serial":"Movie").equals(row.optString("_type")))continue;
            JSONObject names=row.optJSONObject("name");
            if(names==null||!(same(f,names.optString("ru",""))||same(f,names.optString("en",""))
                ||same(f,names.optString("original",""))))continue;
            if(card!=null)return out;
            card=row;
        }
        if(card==null||!card.optString("id").matches("[1-9][0-9]{0,9}"))return out;
        String id=card.optString("id");
        if(Long.parseLong(id)>Integer.MAX_VALUE)return out;
        JSONArray types=card.optJSONArray("movieSourceTypes");
        if(types==null||types.length()>128)return out;
        Set<String> valid=new LinkedHashSet<>();
        for(int i=0;i<types.length();i++)if(types.opt(i) instanceof String s&&s.matches("[0-9]{1,6}"))valid.add(s);
        if(valid.isEmpty())return out;
        String key="";
        if(f.series){
            key=String.format(Locale.ROOT,"S%02dE%02d",t.season,t.episode);
            JSONArray episodes=card.optJSONArray("episodes");
            boolean found=false;
            if(episodes!=null)for(int i=0;i<episodes.length();i++)if(key.equals(episodes.opt(i))){found=true;break;}
            if(!found)return out;
        }
        JSONArray rows=request(http,"getVideoSources",new JSONObject().put("kinopoiskId",Integer.parseInt(id))
            .put("episodeKey",key).put("movieSourceTypes",new JSONArray(valid)).put("trailer",false));
        if(rows==null)return out;
        Set<String> tried=new HashSet<>();
        for(int i=0;i<Math.min(128,rows.length())&&tried.size()<6;i++){
            JSONObject row=rows.optJSONObject(i);
            if(row==null||!id.equals(row.optString("kinopoisk_id"))||!key.equals(row.optString("episode_key",""))
                ||!valid.contains(row.optString("video_source_type_id")))continue;
            String value=row.optString("download_link_key");
            Matcher ok=OK.matcher(value),rt=RT.matcher(value);
            if((!ok.matches()&&!rt.matches())||!tried.add(value))continue;
            try{
                out.addAll(ok.matches()?OkVideo.extract(t,ok.group(1),0,"",http):
                    RutubeVideo.extract(t,rt.group(1),0,"",Provider.RUTUBE,http));
            }catch(java.io.IOException|JSONException ignored){}
        }
        return out;
    }
}
