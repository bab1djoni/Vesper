package tv.luch.cinema;

import java.io.IOException;
import java.net.URLEncoder;
import java.util.*;
import org.json.*;
import static tv.luch.cinema.AnimeCatalog.*;

/** Anime365 supplies public metadata only. Never copy links to its players or translations. */
final class AnimeBackup {
    static final String SITE="https://smotret-anime.org";
    private AnimeBackup(){}
    static String url(boolean tv,int mode,int index,String term,int year,int currentYear)throws IOException{
        StringBuilder q=new StringBuilder(SITE+"/api/series?isHentai=0&isActive=1");
        if(term.isEmpty()){
            q.append("&type=").append(tv?"tv":"movie");
            if(tv&&mode==1)q.append("&isAiring=1");
            else if(mode!=0){
                q.append("&isAiring=0");
                year=currentYear;
            }
        }else{
            year=queryYear(term);
            String name=year==0?term.trim():term.trim().replaceFirst("(?:^|\\s*\\()\\d{4}\\)?$|\\s+\\d{4}$","").trim();
            if(!name.isEmpty())q.append("&query=").append(URLEncoder.encode(name,"UTF-8").replace("+","%20"));
        }
        if(year>0)q.append("&year=").append(year);
        q.append("&limit=").append(term.isEmpty()?28:40);
        if(index>0)q.append("&offset=").append(index*28);
        return q.toString();
    }
    private static int aired(JSONObject row,String kind){
        int count=row.optInt("numberOfEpisodes",0);
        if(row.optInt("isAiring",0)==0&&count>0)return count;
        int latest=0;
        JSONArray list=row.optJSONArray("episodes");
        if(list!=null)for(int i=0;i<list.length();i++){
            JSONObject ep=list.optJSONObject(i);
            if(ep==null||ep.optInt("isActive",0)!=1||ep.optInt("seriesId")!=row.optInt("id")||
                    !kind.equals(text(ep,"episodeType")))continue;
            int number=ep.optInt("episodeInt",0);
            if(number>latest&&number<=9999)latest=number;
        }
        return latest;
    }
    private static Film film(JSONObject r,int requestedYear,String want)throws JSONException{
        int id=r.optInt("myAnimeListId"),local=r.optInt("id"),year=r.optInt("year");
        String kind=text(r,"type");
        if(id<=0||local<=0||r.optInt("isActive")!=1||r.optInt("isHentai",1)!=0||
                year<1900||year>2099||requestedYear>0&&year!=requestedYear||!want.isEmpty()&&!kind.equals(want))return null;
        JSONObject titles=r.optJSONObject("titles");
        String name=text(titles,"ru"),original=text(titles,"romaji");
        if(original.isEmpty())original=text(titles,"en");
        if(name.isEmpty()||original.length()>220||original.contains("://"))return null;
        boolean movie="movie".equals(kind);
        int episodes=movie?1:aired(r,kind);
        if(episodes<=0)return null;
        JSONArray descriptions=r.optJSONArray("descriptions");
        String description=descriptions==null?"":text(descriptions.optJSONObject(0),"value");
        if(description.contains("://"))description="";
        JSONArray genres=new JSONArray(),values=r.optJSONArray("genres");
        if(values!=null)for(int i=0;i<Math.min(8,values.length());i++){
            String genre=text(values.optJSONObject(i),"title");
            if(!genre.isEmpty()&&genre.length()<=60)genres.put(new JSONObject().put("russian",genre));
        }
        // Reuse the same IDs, episode selection, restrictions and bookmarks as the primary catalogue.
        Film item=parseTitle(new JSONObject().put("id",id).put("kind",kind).put("name",original)
            .put("status",r.optInt("isAiring")==1?"ongoing":"released").put("episodes_aired",episodes)
            .put("russian",name).put("aired_on",year+"-01-01").put("episodes",episodes)
            .put("description",description).put("genres",genres).put("score",r.optDouble("myAnimeListScore",0)));
        if(item==null)return null;
        String poster=text(r,"posterUrl");
        if(!poster.startsWith(SITE+"/posters/"+local+".")||!CoverCache.publicImage(poster))poster="";
        return new Film(new JSONObject(item.json).put("poster",poster).put("anime365",local));
    }
    static List<Film> parse(String json,int year,String want)throws JSONException{
        JSONArray rows=new JSONObject(json).getJSONArray("data");
        Map<String,Film> found=new LinkedHashMap<>();
        for(int i=0;i<Math.min(rows.length(),50);i++){
            JSONObject r=rows.optJSONObject(i);
            if(r==null)continue;
            Film f=film(r,year,want);
            if(f!=null&&!found.containsKey(f.id))found.put(f.id,f);
        }
        return new ArrayList<>(found.values());
    }
}
