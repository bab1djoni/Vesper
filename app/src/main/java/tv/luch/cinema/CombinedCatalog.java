package tv.luch.cinema;

import java.util.*;

/** One list per section. The web catalog is paged, the release feed is a single snapshot. */
final class CombinedCatalog {
    private final Map<String,Integer> slots=new HashMap<>();
    private final Set<String> ids=new HashSet<>(),primary=new HashSet<>();
    private final List<Film> rows=new ArrayList<>();
    private List<Film> extras=Collections.emptyList();
    private int cursor;

    static String key(Film film){
        String name=ReleaseFeed.normalized(film.name);
        if(film.year<=0||name.isEmpty())return "id:"+film.id;
        return (film.series?"s:":"m:")+film.year+":"+name;
    }

    static int indexByKey(List<Film> items,String key){
        for(int i=0;i<items.size();i++)if(key.equals(key(items.get(i))))return i;
        return -1;
    }

    private boolean include(Film film,boolean preferred){
        if(!ids.add(film.id))return false;
        String key=key(film);
        Integer slot=slots.get(key);
        if(slot==null){
            slots.put(key,rows.size());
            rows.add(film);
            if(preferred)primary.add(key);
            return true;
        }
        // Keep the focused slot stable when a later page supplies a better match.
        if(preferred&&primary.add(key)){
            rows.set(slot,film);
            return true;
        }
        return false;
    }

    boolean primaryPage(List<Film> page){
        boolean changed=false;
        for(Film f:page)changed|=include(f,true);
        return changed;
    }

    void supplement(List<Film> feed){
        extras=feed;
        cursor=0;
    }

    void appendExtras(boolean lastPage){
        // One TV row per page leaves room for the next page of preferred results.
        int left=lastPage?Integer.MAX_VALUE:7;
        while(cursor<extras.size()&&left>0){
            if(include(extras.get(cursor++),false))left--;
        }
    }

    List<Film> items(){return Collections.unmodifiableList(rows);}

    static List<Film> search(List<Film> catalog,List<Film> releases,String term){
        CombinedCatalog merged=new CombinedCatalog();
        merged.primaryPage(catalog);
        List<Film> ranked=new ArrayList<>(releases);
        Main.rankSearch(ranked,term);
        merged.supplement(ranked);
        merged.appendExtras(true);
        return merged.items();
    }
}