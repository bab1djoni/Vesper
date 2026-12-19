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
    static List<Film> parse(String json,int year,String want)throws JSONException{
        return cards(CatalogCore.call("anime.backup",new JSONObject()
            .put("tv",true).put("body",json).put("year",year).put("kind",want)));
    }
}
