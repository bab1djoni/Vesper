package tv.luch.cinema;

import android.app.SearchManager;
import android.content.Context;
import org.json.*;
import android.os.CancellationSignal;
import android.content.pm.PackageManager;
import android.content.pm.ProviderInfo;
import android.database.Cursor;
import android.net.Uri;
import java.util.*;
import java.util.regex.*;

/** Read-only integration with Android TV's public search suggestions from the release provider. */
final class ReleaseIndex {
    static final String PACKAGE="ru.yourok."+CatalogContract.FEED;
    private static final String AUTHORITY=PACKAGE+".atvsearch";
    private static final String TMDB="https://www.themoviedb.org/";
    private static final Pattern ID=Pattern.compile("[1-9][0-9]{0,9}");
    private static final Pattern YEAR=Pattern.compile("(?<![0-9])(?:18|19|20)[0-9]{2}(?![0-9])");
    private static final Pattern BREAKS=Pattern.compile("[^\\p{L}\\p{N}]+");
    private ReleaseIndex(){}

    static boolean available(Context context){
        try{
            PackageManager pm=context.getPackageManager();
            ProviderInfo provider=pm.resolveContentProvider(AUTHORITY,0);
            return provider!=null&&provider.exported&&PACKAGE.equals(provider.packageName);
        }catch(RuntimeException ignored){return false;}
    }

    private static String value(Cursor cursor,String column){
        int n=cursor.getColumnIndex(column);
        return n<0||cursor.isNull(n)?"":cursor.getString(n);
    }
    private static final Pattern POSTER=Pattern.compile("https://image\\.tmdb\\.org/t/p/(?:w92|w154|w185|w342|w500|w780|original)/[A-Za-z0-9_-]{1,90}\\.(?:jpg|png|webp)");
    static String poster(String url){
        return url!=null&&POSTER.matcher(url).matches()?url:"";
    }
    static Film toFilm(Hit hit,String image,String description)throws JSONException{
        String id=(hit.series?CatalogContract.FEED+"-tv-":CatalogContract.FEED+"-movie-")+hit.url.substring(hit.url.lastIndexOf('/')+1);
        JSONObject data=new JSONObject().put("id",id).put("name",hit.title).put("year",hit.year)
            .put("type",hit.series?"series":"movie").put("poster",poster(image));
        if(!hit.detail.isEmpty())data.put("genres",new JSONArray().put(hit.detail));
        if(description!=null){
            Matcher rating=Pattern.compile("^\\s*(10|[0-9](?:[.,]\\d+)?)\\s*·").matcher(description);
            if(rating.find())data.put("imdbRating",Double.parseDouble(rating.group(1).replace(',','.')));
        }
        return new Film(data);
    }
    // Never open a result intent, execute a link or accept an arbitrary image host.
    static List<Film> search(Context context,String title,CancellationSignal cancel){
        if(title.isEmpty()||title.length()>180||!available(context))return Collections.emptyList();
        Uri uri=new Uri.Builder().scheme("content").authority(AUTHORITY).appendPath("search")
            .appendPath(SearchManager.SUGGEST_URI_PATH_QUERY).appendPath(title).build();
        Map<String,Film> found=new LinkedHashMap<>();
        try(Cursor c=context.getContentResolver().query(uri,null,null,null,null,cancel)){
            if(c==null)return Collections.emptyList();
            for(int i=0;i<100&&found.size()<80&&!cancel.isCanceled()&&c.moveToNext();i++){
                String id=value(c,SearchManager.SUGGEST_COLUMN_INTENT_DATA_ID);
                if(id.isEmpty())id=value(c,"_id");
                String info=value(c,SearchManager.SUGGEST_COLUMN_TEXT_2);
                Hit hit=parse(value(c,SearchManager.SUGGEST_COLUMN_INTENT_EXTRA_DATA),id,
                    value(c,SearchManager.SUGGEST_COLUMN_TEXT_1),value(c,SearchManager.SUGGEST_COLUMN_PRODUCTION_YEAR),info);
                if(hit!=null){
                    Film row=toFilm(hit,value(c,SearchManager.SUGGEST_COLUMN_RESULT_CARD_IMAGE),info);
                    if(!found.containsKey(row.id))found.put(row.id,row);
                }
            }
        }catch(RuntimeException|JSONException ignored){return Collections.emptyList();}
        return new ArrayList<>(found.values());
    }

    static final class Hit {
        final String url,title,key,detail;
        final boolean series;
        final int year;
        Hit(String url,boolean series,String title,int year,String detail){
            this.url=url;this.series=series;this.title=title;this.year=year;this.detail=detail;
            key=normalize(title);
        }
        String caption(){
            return title+(year>0?"\u2003"+year:"")+(detail.isEmpty()?"":"\u2003"+detail);
        }
    }

    private static String normalize(String title){
        return BREAKS.matcher(Film.fold(title)).replaceAll(" ").trim();
    }

    // A movie and a series can have the same numeric TMDB id. Never infer the
    // type from the search term or forward a provider-supplied arbitrary URI.
    static Hit parse(String kind,String id,String name,String production,String info){
        if(!"movie".equals(kind)&&!"tv".equals(kind))return null;
        if(id==null||!ID.matcher(id).matches()||name==null||name.length()>240)return null;
        String title=name.trim().replace('\n',' ').replace('\r',' ');
        if(title.isEmpty()||title.contains("://")||title.toLowerCase(Locale.ROOT).contains("magnet:"))return null;
        String detail=info==null||info.length()>512?"":info.trim();
        Matcher date=YEAR.matcher(production==null?"":production);
        Matcher fallback=YEAR.matcher(detail);
        int year=date.matches()?Integer.parseInt(date.group()):fallback.find()?Integer.parseInt(fallback.group()):0;
        String genre="";
        for(String part:detail.split("·")){
            String value=part.trim();
            if(!value.isEmpty()&&Character.isLetter(value.charAt(0))){
                genre=value.split(",",2)[0].trim();
                if(genre.length()>26)genre="";
                break;
            }
        }
        return new Hit(TMDB+kind+"/"+id,"tv".equals(kind),title,year,genre);
    }

    static List<Hit> rank(List<Hit> rows,Film film){
        String key=normalize(film.name);
        List<Hit> matches=new ArrayList<>();
        for(Hit row:rows)if(row.series==film.series)matches.add(row);
        // Keep the original order for ties. Sort before deduplication so a more
        // complete duplicate can supply the missing year.
        Collections.sort(matches,(a,b)->{
            int exact=Boolean.compare(b.key.equals(key),a.key.equals(key));
            if(exact!=0)return exact;
            return Integer.compare(distance(a.year,film.year),distance(b.year,film.year));
        });
        Map<String,Hit> unique=new LinkedHashMap<>();
        for(Hit item:matches){
            Hit prior=unique.get(item.url);
            if(prior==null||prior.year==item.year&&prior.key.equals(item.key)
                &&prior.detail.isEmpty()&&!item.detail.isEmpty())unique.put(item.url,item);
        }
        return new ArrayList<>(unique.values());
    }
    private static int distance(int year,int target){
        if(year==0)return Integer.MAX_VALUE;
        return target==0?0:Math.abs(year-target);
    }
}
