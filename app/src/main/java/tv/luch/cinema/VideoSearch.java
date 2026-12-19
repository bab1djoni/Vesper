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
        return verified(rows,false);
    }
    static List<Film> latest(String json)throws Exception{
        JSONArray list=json.trim().startsWith("[")?new JSONArray(json):new JSONObject(json).getJSONArray("data");
        JSONArray indices=CatalogCore.call("anime.liberty",new JSONObject().put("tv",true)
            .put("body",list).put("latest",true)).getJSONArray("indices");
        List<Film> result=new ArrayList<>();
        int cursor=0;
        for(int start=0;start<Math.min(28,list.length());start+=14){
            Map<Integer,JSONObject> rows=new LinkedHashMap<>();
            while(cursor<indices.length()&&indices.getInt(cursor)<start+14){
                JSONObject row=list.getJSONObject(indices.getInt(cursor++));
                rows.put(row.getInt("id"),row);
            }
            result.addAll(verified(rows,true));
        }
        return result;
    }
    private static List<Film> verified(Map<Integer,JSONObject> rows,boolean latest)throws Exception{
        if(rows.isEmpty())return Collections.emptyList();
        StringBuilder ids=new StringBuilder();
        for(int id:rows.keySet()){if(ids.length()>0)ids.append(',');ids.append(id);}
        return films(rows,get("anime/releases/list?ids="+ids+
            "&include=id,episodes.ordinal,episodes.release_id,episodes.hls_480,episodes.hls_720,episodes.hls_1080,members.role"),latest);
    }
    static Map<Integer,JSONObject> candidates(JSONArray data,String query,int year)throws JSONException{
        JSONObject request=new JSONObject().put("tv",true).put("body",data)
            .put("query",query).put("year",year).put("limit",15);
        JSONArray indices=CatalogCore.call("anime.liberty",request).getJSONArray("indices");
        Map<Integer,JSONObject> rows=new LinkedHashMap<>();
        for(int i=0;i<indices.length();i++){
            JSONObject row=data.getJSONObject(indices.getInt(i));
            rows.put(row.getInt("id"),row);
        }
        return rows;
    }
    static int episodes(JSONObject release)throws JSONException{
        return CatalogCore.call("anime.episodes",new JSONObject()
            .put("tv",true).put("body",release)).getInt("episodes");
    }
    static List<Film> films(Map<Integer,JSONObject> rows,JSONArray batch)throws JSONException{
        return films(rows,batch,false);
    }
    private static List<Film> films(Map<Integer,JSONObject> rows,JSONArray batch,boolean latest)throws JSONException{
        return cards(CatalogCore.call("anime.verify",new JSONObject().put("tv",true)
            .put("candidates",new JSONArray(rows.values())).put("body",batch).put("latest",latest)));
    }
}
