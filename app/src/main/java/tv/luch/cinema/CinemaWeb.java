package tv.luch.cinema;

import org.jsoup.Jsoup;
import org.jsoup.nodes.*;
import org.json.*;
import java.util.*;
import java.util.concurrent.ConcurrentHashMap;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.io.IOException;

/** Reads the HTML listings. There is no dependency on a proprietary app or its credentials. */
final class CinemaWeb {
    static final String PLAYER_ORIGIN="https://w1."+CatalogContract.WEB+".im";
    static final String BASE="https://w140."+CatalogContract.WEB+".plus";
    final Map<String,String> countries=new ConcurrentHashMap<>(), genres=new ConcurrentHashMap<>();
    final Luch app;
    private final Luch.Requests<Film> fetching=new Luch.Requests<>();
    final Map<String,Film> details=new LinkedHashMap<String,Film>(40,.75f,true){
        protected boolean removeEldestEntry(Map.Entry<String,Film> entry){return size()>40;}
    };
    CinemaWeb(Luch app){this.app=app;}

    static boolean allowed(String url) {
        try {
            URI u=new URI(url);
            return "https".equals(u.getScheme())&&u.getRawAuthority()!=null&&
                u.getRawAuthority().matches("[we][0-9]{1,4}\\."+CatalogContract.WEB+"\\.(plus|im)")&&
                u.getRawPath().matches("/(movies|tvseries)/(embed/)?[a-zA-Z0-9_-]+(/season-[0-9]{1,3})?");
        }catch(Exception e){return false;}
    }
    // Only public title pages are handed to an external browser. Never forward a query or a fragment.
    static String titlePage(String url){
        if(!allowed(url))return "";
        String path=URI.create(url).getRawPath();
        if(path.contains("/embed/"))return "";
        return BASE+path.replaceFirst("/season-[0-9]+$","");
    }
    static String modern(String url){
        String title=titlePage(url);
        return title.isEmpty()?"":PLAYER_ORIGIN+title.substring(BASE.length());
    }
    // The catalog lists seasons. The desktop player opens an individual episode, even for episode 1.
    static String playerAddress(String card,int season,int episode){
        if(!allowed(card)||card.length()>512)return "";
        URI uri=URI.create(card);
        if(uri.getRawQuery()!=null||uri.getRawFragment()!=null)return "";
        String path=uri.getRawPath();
        if(season==0&&episode==0)
            return path.matches("/movies/[a-zA-Z0-9_-]+")?PLAYER_ORIGIN+path:"";
        if(season<1||season>999||episode<1||episode>99999||
            !path.matches("/tvseries/[a-zA-Z0-9_-]+(/season-[1-9][0-9]{0,2})?"))return "";
        return modern(card)+"/season-"+season+"/episode-"+episode;
    }
    static String original(Film film){
        try{
            String title=new JSONObject(film.json).optString("original","").trim();
            if(!title.isEmpty()&&title.length()<=180)return title;
        }catch(JSONException ignored){}
        return film.name;
    }
    static String serviceId(String imdb,String filmId,String key,boolean series){
        if(imdb==null||!imdb.matches("tt[0-9]{5,12}")||key==null)return "";
        if(!series)return key.equals(filmId)?imdb:"";
        if(!key.startsWith(filmId+":"))return "";
        String episode=key.substring(filmId.length());
        return episode.matches(":[1-9][0-9]{0,2}:[1-9][0-9]{0,4}")?imdb+episode:"";
    }
    static boolean mediaUrl(String url){
        try{
            URI u=new URI(url);
            String host=u.getHost();
            return url.length()<8192&&"https".equals(u.getScheme())&&host!=null&&
              host.matches("(?i)[a-z0-9.-]+\\.[a-z]{2,}")&&!host.endsWith(".local")&&
              !host.endsWith(".internal")&&!host.endsWith(".localhost")&&
              (u.getPort()==-1||u.getPort()==443)&&u.getUserInfo()==null;
        }catch(Exception e){return false;}
    }
    void episodes(String url,Luch.Answer<Map<Integer,String>> done){
        if(!allowed(url)){done.accept(Collections.emptyMap());return;}
        app.io.execute(()->{
            Map<Integer,String> titles=new TreeMap<>();
            try{
                for(Element e:Jsoup.parse(html(url),url).select(".entity-episode-link[data-episode]")){
                    String episodeDigits=e.attr("data-episode");
                    if(!episodeDigits.matches("[1-9][0-9]{0,4}"))continue;
                    String name=e.select(".entity-episode-name").text();
                    titles.put(Integer.parseInt(episodeDigits),name.isEmpty()?"Серия "+episodeDigits:name);
                }
            }catch(Exception ignored){}
            app.ui.post(()->done.accept(titles));
        });
    }
    static String cap(String s){return s.isEmpty()?"":Character.toUpperCase(s.charAt(0))+s.substring(1);}
    static String html(String url)throws IOException{
        return new String(Luch.get(url,3*1024*1024),StandardCharsets.UTF_8);
    }
    static void collect(Element doc,String key,Map<String,String> out){
        for(Element o:doc.select("select[name="+key+"] option[value]")){
            String val=o.val();
            if(val.matches(key+"-[a-z0-9_-]+"))out.put(cap(o.text()),val);
        }
    }
    static String filters(Film.Filter filter,Map<String,String> genres, Map<String,String> countries){
        List<String> rules=new ArrayList<>();
        for(String g:filter.include)if(genres.containsKey(g))rules.add(genres.get(g));
        if(filter.start>0&&filter.start==filter.end)rules.add("year-"+filter.start);
        for(String c:filter.yes)if(countries.containsKey(c))rules.add(countries.get(c));
        if(filter.rating>0)rules.add("rating-"+filter.rating);
        return rules.isEmpty()?"":"/filter/"+Film.join(rules,"/");
    }
    static List<Film> parse(String html,Map<String,String> genres,Map<String,String> countries) throws Exception {
        Document doc=Jsoup.parse(html,BASE);
        collect(doc,"genre",genres);collect(doc,"country",countries);
        List<Film> out=new ArrayList<>();
        for(Element li:doc.select("li.results-item-wrap")){
            String path=li.select("a.results-item").attr("href");
            String name=li.select(".results-item-title").text();
            if(!allowed(BASE+path)||name.isEmpty())continue;
            String img=li.select("meta[itemprop=image]").attr("content");
            JSONObject obj=new JSONObject().put("id",CatalogContract.WEB+path).put("name",name).put("web",BASE+path)
              .put("type",path.startsWith("/tvseries/")?"series":"movie")
              .put("year",li.select(".results-item-year").text())
              .put("imdbRating",li.select(".results-item-rating").text().replace(',','.'))
              .put("poster",img.startsWith("https://")?img:"");
            out.add(new Film(obj));
        }
        if(out.isEmpty()&&doc.select("form.filters,.results,.search-results,.results-list,.results-not-found").isEmpty()&&!doc.title().contains("Поиск"))
            throw new IOException("Недоступная страница");
        return out;
    }
    void list(boolean series,String term,int page,String rules,Luch.Answer<List<Film>> done){
        String path=series?"/tvseries":"/movies";
        if(!term.isEmpty())path="/search/"+android.net.Uri.encode(term);
        String url=BASE+path+rules+(page>0?"?page="+(page+1):"");
        List<Film> hit=app.pages.get(url);
        if(hit!=null){app.ui.post(()->done.accept(hit));return;}
        if(!app.listings.first(url,done))return;
        app.io.execute(()->{
            try{
                List<Film> rows=parse(html(url),genres,countries);
                app.ui.post(()->{
                    if(!rows.isEmpty()||!term.isEmpty()||page>0||!rules.isEmpty())app.pages.put(url,rows);
                    app.listings.finish(url,rows);
                });
            }catch(Exception e){app.ui.post(()->app.listings.finish(url,null));}
        });
    }
    static String synopsis(Document doc){
        List<String> blocks=new ArrayList<>();
        for(Element el:doc.select(".entity-desc-description")){
            String text=el.text();
            if(text.isEmpty()||blocks.contains(text))continue;
            int last=blocks.size()-1;
            if(last>=0){
                String previous=blocks.get(last);
                if(text.startsWith(previous+" ")){blocks.set(last,text);continue;}
                if(previous.startsWith(text+" "))continue;
            }
            blocks.add(text);
        }
        return Film.join(blocks,"\n\n");
    }
    static Film parseDetail(Film f,String html)throws Exception{
        Document doc=Jsoup.parse(html,f.web);
        JSONObject obj=new JSONObject(f.json);
        obj.put("stills",StillGallery.cinema(doc));
        String embed=doc.select("link[itemprop=embedUrl]").attr("abs:href");
        String photo=doc.select("video[poster]").attr("abs:poster");
        if(allowed(embed))obj.put("embed",embed);
        if(photo.startsWith("https://"))obj.put("bg",photo);
        Element original=doc.selectFirst("[itemprop=alternateName]");
        if(original!=null)obj.put("original",original.text());
        obj.put("desc",synopsis(doc));
        obj.put("author",Film.join(new ArrayList<>(new LinkedHashSet<>(doc.select("[itemprop=director] [itemprop=name]").eachText())),", "));
        obj.put("runtime",doc.select("meta[itemprop=duration]").attr("content"));
        JSONArray genres=new JSONArray(),seasons=new JSONArray();
        for(Element g:doc.select("[itemprop=genre]"))genres.put(cap(g.text()));
        for(Element el:doc.select("a.entity-season")){
            String link=el.absUrl("href");
            if(allowed(link)&&link.startsWith(f.web+"/season-"))seasons.put(link);
        }
        obj.put("genres",genres).put("seasons",seasons);
        List<String> countries=new ArrayList<>();
        for(Element c:doc.select("a[href*=/filter/country-]"))countries.add(c.text());
        obj.put("country",Film.join(countries,", "));
        return new Film(obj);
    }
    void detail(Film f,Luch.Answer<Film> done){
        Film hit=details.get(f.id);
        if(hit!=null){done.accept(hit);return;}
        if(!allowed(f.web)){done.accept(f);return;}
        if(!fetching.first(f.id,item->done.accept(item==null?f:item)))return;
        app.io.execute(()->{
            try{
                Film item=parseDetail(f,html(f.web));
                app.ui.post(()->{details.put(f.id,item);fetching.finish(f.id,item);});
            }catch(Exception e){app.ui.post(()->fetching.finish(f.id,null));}
        });
    }
}
