package tv.luch.cinema;

import java.util.Calendar;
import org.json.JSONArray;
import org.json.JSONObject;

/** JNI boundary. The UI supplies the date and zero-based TV page. */
final class CatalogPlan {
    private static final JSONObject rules=PlaybackCore.call("provider.catalog");
    private static final JSONObject policy=rules.optJSONObject("tv");
    static String origin(String key){return rules.optString(key);}
    static long ttl(String kind){
        if("anime".equals(kind))return limit("pageMs");
        JSONObject nested=rules.optJSONObject(kind);
        long seconds=nested==null?rules.optLong(kind):nested.optLong("ttl");
        if(seconds<=0)throw new IllegalStateException("Нет срока хранения "+kind);
        return seconds*1000;
    }
    static final int AHEAD_SCREENS=rules.optInt("aheadScreens");
    static int limit(String key){
        int value=policy.optInt(key);
        if(value<=0)throw new IllegalStateException("Нет параметра каталога "+key);
        return value;
    }

    final String primary,backup,type,liberty;
    final boolean latest;
    final int year,exact;

    private CatalogPlan(JSONObject plan){
        primary=plan.optString("primary");
        backup=plan.optString("backup");
        type=plan.optString("type");
        liberty=plan.optString("liberty");
        latest=plan.optBoolean("latest");
        year=plan.optInt("year");
        exact=plan.optInt("exact");
    }

    static CatalogPlan anime(boolean tv,int mode,int index,CatalogCore.Query term,int year,int current){
        return new CatalogPlan(PlaybackCore.call("catalog.plan","kind","anime","tv",tv,"mode",mode,
            "index",index,"query",term==null?null:term.title,"year",term==null?year:term.year,"current",current));
    }
    static CatalogPlan anime(boolean tv,int mode,int index,CatalogCore.Query term,int year){
        return anime(tv,mode,index,term,year,Calendar.getInstance().get(Calendar.YEAR));
    }
    JSONObject route(long now,long retryAt,boolean failed){
        return PlaybackCore.call("catalog.animeRoute","primary",primary,"backup",backup,
            "latest",latest,"now",now,"retryAt",retryAt,"failed",failed);
    }
    static String detail(int id,String field){
        return PlaybackCore.call("catalog.plan","kind","details","id",id).optString(field);
    }
    static String voices(int id,boolean tv){
        return PlaybackCore.call("catalog.plan","kind","voices","id",id,"tv",tv).optString("path");
    }
    static JSONObject feed(boolean tv,int year){
        return PlaybackCore.call("catalog.plan","kind","feed","tv",tv,"year",year);
    }
    static String listing(boolean tv,String title,String rules,int index){
        return PlaybackCore.call("catalog.plan","kind","zona","tv",tv,"title",title,
            "rules",rules,"page",index+1).optString("url");
    }
    static String filters(Film.Filter filter,JSONArray genres,JSONArray countries){
        return PlaybackCore.call("catalog.plan","kind","filters","genres",genres,"countries",countries,
            "start",filter.start,"end",filter.end,"rating",filter.rating).optString("rules");
    }
}
