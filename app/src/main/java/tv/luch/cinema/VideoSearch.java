package tv.luch.cinema;

import java.util.*;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
import org.json.*;
import static tv.luch.cinema.AnimeCatalog.*;

final class VideoSearch {
    private static JSONArray get(String path)throws Exception{
        String s=new String(Luch.get(LIB+"/api/v1/"+path,4*1024*1024),StandardCharsets.UTF_8).trim();
        return s.startsWith("[")?new JSONArray(s):new JSONObject(s).getJSONArray("data");
    }
    static List<Film> search(String term)throws Exception{
        String q=term.trim();
        if(q.isEmpty()||q.length()>150)return Collections.emptyList();
        int year=queryYear(q);
        if(year!=0)q=q.replaceFirst("\\s*\\(?\\d{4}\\)?$","").trim();
        String path=q.isEmpty()?"anime/catalog/releases?limit=30&f%5Byears%5D%5Bfrom_year%5D="+year+
            "&f%5Byears%5D%5Bto_year%5D="+year:"app/search/releases?query="+URLEncoder.encode(q,"UTF-8").replace("+","%20");
        Map<Integer,JSONObject> rows=candidates(get(path),q,year);
        return verified(rows);
    }
    static List<Film> latest(String json)throws Exception{
        JSONArray list=json.trim().startsWith("[")?new JSONArray(json):new JSONObject(json).getJSONArray("data");
        List<Film> result=new ArrayList<>();
        for(int start=0;start<Math.min(28,list.length());start+=14){
            Map<Integer,JSONObject> rows=new LinkedHashMap<>();
            for(int i=start;i<Math.min(list.length(),start+14);i++){
                JSONObject row=list.optJSONObject(i);
                if(row!=null&&AniLiberty.latest(row)!=null)rows.put(row.optInt("id"),row);
            }
            for(Film verified:verified(rows)){
                Film original=AniLiberty.latest(rows.get(value(verified,"liberty")));
                if(original!=null&&value(original,"episodes")==value(verified,"episodes"))result.add(original);
            }
        }
        return result;
    }
    private static List<Film> verified(Map<Integer,JSONObject> rows)throws Exception{
        if(rows.isEmpty())return Collections.emptyList();
        StringBuilder ids=new StringBuilder();
        for(int id:rows.keySet()){if(ids.length()>0)ids.append(',');ids.append(id);}
        return films(rows,get("anime/releases/list?ids="+ids+
            "&include=id,episodes.ordinal,episodes.release_id,episodes.hls_480,episodes.hls_720,episodes.hls_1080,members.role"));
    }
    static Map<Integer,JSONObject> candidates(JSONArray data,String query,int year){
        Map<Integer,JSONObject> rows=new LinkedHashMap<>();
        String q=ReleaseFeed.normalized(query);
        if(q.isEmpty()&&!query.isEmpty())return rows;
        for(int i=0;i<data.length()&&rows.size()<15;i++){
            JSONObject row=data.optJSONObject(i);
            if(row==null||!AniLiberty.allowed(row)||row.optInt("id")<=0||row.optInt("year")<1900||
                    (year>0&&year!=row.optInt("year"))||!text(row.optJSONObject("type"),"value").matches("TV|ONA|OVA|MOVIE"))continue;
            JSONObject name=row.optJSONObject("name");
            String title=text(name,"main");
            if(title.isEmpty()||title.length()>180||title.contains("://"))continue;
            if(!q.isEmpty()&&!ReleaseFeed.normalized(title).contains(q)&&
                    !ReleaseFeed.normalized(text(name,"english")).contains(q)&&
                    !ReleaseFeed.normalized(text(name,"alternative")).contains(q))continue;
            rows.put(row.optInt("id"),row);
        }
        return rows;
    }
    static int episodes(JSONObject release){
        if(release==null)return 0;
        JSONArray members=release.optJSONArray("members"),eps=release.optJSONArray("episodes");
        if(members==null||eps==null||eps.length()>9999)return 0;
        boolean voiced=false;
        for(int i=0;i<members.length();i++){
            JSONObject m=members.optJSONObject(i);
            if(m!=null&&"voicing".equals(text(m.optJSONObject("role"),"value"))){voiced=true;break;}
        }
        if(!voiced)return 0;
        boolean[] seen=new boolean[eps.length()+1];
        for(int i=0;i<eps.length();i++){
            JSONObject ep=eps.optJSONObject(i);
            if(ep==null||ep.optInt("release_id")!=release.optInt("id"))return 0;
            int n=ep.optInt("ordinal");
            if(n<1||n>eps.length()||seen[n]||ep.optDouble("ordinal",-1)!=n)return 0;
            seen[n]=true;
            if(!AniLiberty.video(text(ep,"hls_720"))&&!AniLiberty.video(text(ep,"hls_480"))&&
                    !AniLiberty.video(text(ep,"hls_1080")))return 0;
        }
        return eps.length();
    }
    static List<Film> films(Map<Integer,JSONObject> rows,JSONArray batch)throws JSONException{
        Map<Integer,Integer> counts=new HashMap<>();
        for(int i=0;i<batch.length();i++){
            JSONObject release=batch.optJSONObject(i);
            if(release==null)continue;
            int id=release.optInt("id");
            if(rows.containsKey(id))counts.put(id,counts.containsKey(id)?0:episodes(release));
        }
        Map<String,Film> found=new LinkedHashMap<>();
        for(JSONObject row:rows.values()){
            int id=row.optInt("id");
            boolean series=!"MOVIE".equals(text(row.optJSONObject("type"),"value"));
            Integer count=counts.get(id);
            if(count==null||!RussianReleases.enough(series,count))continue;
            JSONObject ref=row.optJSONObject("shikimori"),name=row.optJSONObject("name");
            // A film adaptation can point to the original show's ID. Keep its progress separate.
            int shiki=!series||ref==null?0:Math.max(0,ref.optInt("id"));
            String key=shiki>0?"anime-"+shiki:"anime-lib-"+id;
            if(found.containsKey(key))continue;
            String title=text(name,"main"),original=text(name,"english"),desc=text(row,"description");
            String poster=text(row.optJSONObject("poster"),"preview");
            if(!poster.matches("/storage/releases/posters/"+id+"/[0-9a-zA-Z_-]{1,95}\\.(jpg|webp|png)"))poster="";
            found.put(key,new Film(new JSONObject().put("id",key).put("liberty",id).put("shiki",shiki)
                .put("name",title).put("original",original.contains("://")?"":original).put("year",row.optInt("year"))
                .put("type",series?"series":"movie").put("episodes",count).put("season",series?season(title+" "+original):0)
                .put("genres",new JSONArray().put("Аниме")).put("poster",poster.isEmpty()?"":LIB+poster)
                .put("desc",desc.contains("://")?"":desc.substring(0,Math.min(3000,desc.length())))));
        }
        return new ArrayList<>(found.values());
    }
}
