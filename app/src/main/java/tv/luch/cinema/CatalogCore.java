package tv.luch.cinema;

import android.os.Looper;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.util.*;
import org.json.*;

/** One bounded, offline request. The engine returns positions, never replacement Film objects. */
final class CatalogCore {
    private static final int LIMIT=16*1024*1024;
    private static volatile EmbeddedStreams.Launcher engine;

    private CatalogCore(){}

    static void install(Luch app){
        engine=EmbeddedStreams.launcher(app,"browse");
    }

    static JSONObject call(String op,JSONObject fields)throws JSONException{
        EmbeddedStreams.Launcher launcher=engine;
        if(launcher==null){
            // Host unit tests use the desktop executable. On TV Luch installs the bundled engine.
            String binary=System.getProperty("vesper.catalog.engine",System.getenv("VESPER_TEST_ENGINE"));
            if(binary==null||binary.isEmpty())throw new JSONException("Не задан путь к движку каталога");
            launcher=()->new ProcessBuilder(binary,"browse").start();
        }else if(Looper.myLooper()==Looper.getMainLooper()){
            throw new IllegalStateException("Движок каталога нельзя вызывать в потоке интерфейса");
        }
        byte[] request=fields.put("op",op).toString().getBytes(StandardCharsets.UTF_8);
        if(request.length>LIMIT)throw new JSONException("Слишком большой запрос каталога");
        try{
            byte[] reply=new EmbeddedStreams.Channel(launcher).exchange(request,LIMIT,10000);
            JSONObject response=new JSONObject(new String(reply,StandardCharsets.UTF_8));
            if(response.has("error"))throw new JSONException("Не удалось обработать каталог");
            return response;
        }catch(IOException failure){
            throw new JSONException("Движок каталога недоступен");
        }
    }

    private static JSONObject title(Film film)throws JSONException{
        return new JSONObject().put("id",film.id).put("title",film.name)
            .put("year",film.year).put("series",film.series);
    }

    static JSONArray titles(List<Film> films)throws JSONException{
        JSONArray rows=new JSONArray();
        for(Film film:films)rows.put(title(film));
        return rows;
    }

    static List<Film> select(List<Film> films,JSONObject reply)throws JSONException{
        JSONArray indices=reply.getJSONArray("indices");
        if(indices.length()>films.size())throw new JSONException("Неверный размер каталога");
        BitSet seen=new BitSet();
        List<Film> result=new ArrayList<>(indices.length());
        for(int i=0;i<indices.length();i++){
            Object value=indices.get(i);
            if(!(value instanceof Integer||value instanceof Long))
                throw new JSONException("Ожидался целый номер карточки");
            long position=((Number)value).longValue();
            if(position<0||position>=films.size()||seen.get((int)position))
                throw new JSONException("Неверная позиция карточки");
            int index=(int)position;
            seen.set(index);
            result.add(films.get(index));
        }
        return result;
    }

    interface Flag { boolean test(Film film); }

    static List<Film> filter(List<Film> films,Film.Filter filter,int sort,boolean cinema,
                             Flag watched,Flag available)throws JSONException{
        JSONObject rules=new JSONObject().put("start",filter.start).put("end",filter.end)
            .put("rating",filter.rating).put("sort",sort).put("fresh",filter.fresh).put("ready",filter.ready)
            .put("include",new JSONArray(filter.include)).put("exclude",new JSONArray(filter.exclude))
            .put("yes",new JSONArray(filter.yes)).put("no",new JSONArray(filter.no));
        JSONArray rows=new JSONArray();
        for(Film film:films){
            JSONObject row=title(film).put("rating",film.rating);
            if(filter.fresh)row.put("watched",watched.test(film));
            if(filter.ready)row.put("available",available.test(film));
            if(cinema&&!ReleaseFeed.owns(film))row.put("serverFiltered",true);
            else{
                row.put("genres",new JSONArray(film.genres));
                row.put("countries",new JSONArray(Arrays.asList(film.country.split(", "))));
            }
            rows.put(row);
        }
        return select(films,call("filter",new JSONObject().put("tv",true).put("items",rows).put("filter",rules)));
    }
}
