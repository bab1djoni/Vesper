package tv.luch.cinema;

import java.util.*;
import org.json.*;

/** One list per section. The web catalog is paged, the release feed is a single snapshot. */
final class CombinedCatalog {
    private final Set<String> seen=new HashSet<>();
    private JSONArray preferred=new JSONArray();
    private List<Film> rows=Collections.emptyList(),extras=Collections.emptyList();
    private int cursor;

    CombinedCatalog(){}

    // Work on a snapshot. A failed operation must not advance the page being retried.
    CombinedCatalog(CombinedCatalog previous){
        seen.addAll(previous.seen);
        preferred=previous.preferred;
        rows=previous.rows;
        extras=previous.extras;
        cursor=previous.cursor;
    }

    // Bookmarks stay local so keyboard focus never requires a round trip.
    static String key(Film film){
        String name=ReleaseFeed.normalized(film.name);
        if(film.year<=0||name.isEmpty())return "id:"+film.id;
        return (film.series?"s:":"m:")+film.year+":"+name;
    }

    static int indexByKey(List<Film> items,String key){
        for(int i=0;i<items.size();i++)if(key.equals(key(items.get(i))))return i;
        return -1;
    }

    boolean primaryPage(List<Film> page)throws JSONException{
        return merge(page,Collections.emptyList(),false);
    }

    void supplement(List<Film> feed){
        extras=feed;
        cursor=0;
    }

    void appendExtras(boolean lastPage)throws JSONException{
        if(cursor<extras.size())merge(Collections.emptyList(),extras.subList(cursor,extras.size()),lastPage);
    }

    private boolean merge(List<Film> page,List<Film> pending,boolean last)throws JSONException{
        List<Film> input=new ArrayList<>(rows);
        input.addAll(page);
        input.addAll(pending);
        JSONObject request=new JSONObject().put("items",CatalogCore.titles(input)).put("existing",rows.size())
            .put("primary",page.size()).put("last",last).put("preferred",preferred).put("seen",new JSONArray(seen));
        JSONObject reply=CatalogCore.call("tvPage",request);
        List<Film> updated=CatalogCore.select(input,reply);
        int consumed=reply.getInt("consumed");
        if(consumed<0||consumed>pending.size())throw new JSONException("Неверное смещение в ленте");
        boolean changed=reply.getBoolean("changed");
        preferred=reply.getJSONArray("preferred");
        rows=updated;
        for(Film film:page)seen.add(film.id);
        for(int i=0;i<consumed;i++)seen.add(pending.get(i).id);
        cursor+=consumed;
        return changed;
    }

    List<Film> items(){return Collections.unmodifiableList(rows);}

    static List<Film> unique(List<Film> films)throws JSONException{
        JSONArray rows=new JSONArray();
        for(Film film:films)rows.put(new JSONObject().put("id",film.id));
        return CatalogCore.select(films,CatalogCore.call("tvUnique",new JSONObject().put("items",rows)));
    }

    static List<Film> search(List<Film> catalog,List<Film> releases,String term)throws JSONException{
        List<Film> input=new ArrayList<>(catalog);
        input.addAll(releases);
        return CatalogCore.select(input,CatalogCore.call("tvSearch",new JSONObject()
            .put("items",CatalogCore.titles(input)).put("primary",catalog.size()).put("query",term)));
    }
}
