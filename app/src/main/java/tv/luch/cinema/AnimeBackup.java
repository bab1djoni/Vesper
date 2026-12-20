package tv.luch.cinema;

import java.io.IOException;
import java.util.*;
import org.json.*;
import static tv.luch.cinema.AnimeCatalog.*;

/** Anime365 supplies public metadata only. Never copy links to its players or translations. */
final class AnimeBackup {
    static final String SITE="https://smotret-anime.org";
    private AnimeBackup(){}
    static String url(boolean tv,int mode,int index,CatalogCore.Query term,int year,int currentYear)throws IOException{
        return CatalogPlan.anime(tv,mode,index,term,year,currentYear).backup;
    }
    static List<Film> parse(String json,int year,String want)throws JSONException{
        return cards(CatalogCore.call("anime.backup",new JSONObject()
            .put("tv",true).put("body",json).put("year",year).put("kind",want)));
    }
}
