package tv.luch.cinema;

import java.util.*;
import java.nio.charset.StandardCharsets;
import org.json.*;
import static tv.luch.cinema.AnimeCatalog.*;

final class VideoSearch {
    private static JSONArray get(String path)throws Exception{
        String s=new String(Luch.get(path,4*1024*1024),StandardCharsets.UTF_8).trim();
        return s.startsWith("[")?new JSONArray(s):new JSONObject(s).getJSONArray("data");
    }
    static List<Film> search(CatalogCore.Query term)throws Exception{
        String url=CatalogPlan.anime(false,0,0,term,0).liberty;
        if(url.isEmpty())return Collections.emptyList();
        return verified(get(url),term.title,term.year,false);
    }
    static List<Film> latest(String json)throws Exception{
        JSONArray list=json.trim().startsWith("[")?new JSONArray(json):new JSONObject(json).getJSONArray("data");
        return verified(list,"",0,true);
    }
    static JSONArray batches(JSONArray data,String query,int year,boolean latest)throws JSONException{
        return CatalogCore.call("anime.batches",new JSONObject().put("tv",true).put("body",data)
            .put("query",query).put("year",year).put("latest",latest)).getJSONArray("batches");
    }
    static JSONArray candidates(JSONArray data,JSONObject group)throws JSONException{
        JSONArray indices=group.getJSONArray("indices"),selected=new JSONArray();
        for(int i=0;i<indices.length();i++)selected.put(data.getJSONObject(indices.getInt(i)));
        return selected;
    }
    private static List<Film> verified(JSONArray data,String query,int year,boolean latest)throws Exception{
        JSONArray groups=batches(data,query,year,latest);
        List<Film> result=new ArrayList<>();
        for(int i=0;i<groups.length();i++){
            JSONObject group=groups.getJSONObject(i);
            result.addAll(films(candidates(data,group),get(group.getString("url")),latest));
        }
        return result;
    }
    static List<Film> films(JSONArray rows,JSONArray batch,boolean latest)throws JSONException{
        return cards(CatalogCore.call("anime.verify",new JSONObject().put("tv",true)
            .put("candidates",rows).put("body",batch).put("latest",latest)));
    }
}
