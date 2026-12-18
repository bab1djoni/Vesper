package tv.luch.cinema;

import org.json.*;
import java.util.*;
import static tv.luch.cinema.DirectVideo.*;
import static tv.luch.cinema.VideoHttp.*;
import static tv.luch.cinema.ReleaseFeed.normalized;

final class OpenFilms {
    private static final String API="https://commons.wikimedia.org/w/api.php?action=query&format=json&prop=videoinfo&";
    private static boolean title(Film film,String raw,boolean commons){
        String title=normalized(raw);
        for(String name:new String[]{film.name,CinemaWeb.original(film)}){
            String key=normalized(name);
            if(key.isEmpty())continue;
            if(title.equals(key+" "+film.year)||title.equals(commons?key+" "+film.year+" film":key))return true;
        }
        return false;
    }
    private static boolean licensed(Film f,JSONObject info){
        return title(f,info.optString("title"),false)&&info.optString("licenseurl").matches(
            "https?://creativecommons\\.org/(?:publicdomain/(?:zero|mark)/1\\.0|licenses/(?:publicdomain|by(?:-nc)?(?:-sa|-nd)?/[1-4]\\.0))/?");
    }
    static List<Option> archive(StreamTarget t,VideoHttp http)throws Exception{
        Film f=t.film;
        Set<String> terms=new LinkedHashSet<>();
        for(String name:new String[]{CinemaWeb.original(f),f.name}){
            String key=normalized(name);
            if(!key.isEmpty()&&key.length()<=200)terms.add("title:\""+key+"\"");
        }
        List<Option> out=new ArrayList<>();
        if(terms.isEmpty())return out;
        String q="("+Film.join(terms," OR ")+") AND year:"+f.year+" AND mediatype:movies AND collection:feature_films";
        JSONArray docs=new JSONObject(http.get("https://archive.org/advancedsearch.php?q="+encode(q)
            +"&fl[]=identifier&fl[]=title&fl[]=year&fl[]=licenseurl&rows=25&output=json")).getJSONObject("response").getJSONArray("docs");
        Set<String> ids=new TreeSet<>(Collections.reverseOrder());
        for(int i=0;i<Math.min(25,docs.length());i++){
            JSONObject row=docs.optJSONObject(i);
            if(row==null||row.optInt("year")!=f.year||!licensed(f,row))continue;
            String id=row.optString("identifier");
            if(id.matches("[a-zA-Z0-9][a-zA-Z0-9_.-]{0,99}"))ids.add(id);
        }
        int tries=0;
        for(String id:ids){
            if(++tries>3)break;
            JSONObject root=new JSONObject(http.get("https://archive.org/metadata/"+id));
            JSONObject info=root.optJSONObject("metadata");
            String dir=root.optString("dir"),server=root.optString("d1");
            if(info==null||!id.equals(info.optString("identifier"))||!"movies".equals(info.optString("mediatype"))
                ||!licensed(f,info)||!info.optString("date").split("-",2)[0].equals(String.valueOf(f.year))
                ||info.has("access-restricted-item")||info.has("require_auth")||root.has("is_dark")
                ||!server.matches("(dn|ia)[0-9]{5,8}(\\.[a-z]{2})?\\.archive\\.org")
                ||!dir.matches("/[0-9]{1,3}/items/"+java.util.regex.Pattern.quote(id)))continue;
            JSONArray files=root.getJSONArray("files");
            List<JSONObject> good=new ArrayList<>();
            double longest=0;
            for(int i=0;i<files.length();i++){
                JSONObject file=files.optJSONObject(i);
                if(file==null||file.has("private"))continue;
                String name=file.optString("name");
                int height=file.optInt("height");
                double seconds=file.optDouble("length",0);
                if(!name.matches("(?i)[^/\\\\\\p{Cntrl}]{1,251}\\.mp4")||SKIP.matcher(name).find()
                    ||height<1||height>4320||!(seconds>=2400&&seconds<=21600)||file.optLong("size")<=16)continue;
                good.add(file);longest=Math.max(longest,seconds);
            }
            Collections.sort(good,(a,b)->Integer.compare(b.optInt("height"),a.optInt("height")));
            Set<Integer> tried=new HashSet<>();
            for(JSONObject file:good){
                int h=file.optInt("height");
                if(longest-file.optDouble("length")>30||!tried.add(h))continue;
                if(tried.size()>6)break;
                String url="https://"+server+dir+"/"+encode(file.getString("name"));
                try{if(http.mp4(url,file.optLong("size")))out.add(new Option(Provider.ARCHIVE,id,"",h,url));}
                catch(java.io.IOException ignored){}
            }
            if(!out.isEmpty())break;
        }
        return out;
    }
    private static JSONObject info(JSONObject page,Film film,String id){
        if(page==null||page.optInt("ns")!=6||!id.matches("[1-9][0-9]{0,17}")||!id.equals(page.optString("pageid")))return null;
        String file=page.optString("title");
        JSONArray videos=page.optJSONArray("videoinfo");
        if(!file.startsWith("File:")||!file.endsWith(".webm")||file.length()<=10||!title(film,file.substring(5,file.length()-5),true)
            ||videos==null||videos.length()!=1)return null;
        JSONObject video=videos.optJSONObject(0);
        double length=video==null?0:video.optDouble("duration",0);
        return length>=2400&&length<=21600?video:null;
    }
    static List<Option> commons(StreamTarget t,VideoHttp http)throws Exception{
        Film f=t.film;
        Set<String> names=new LinkedHashSet<>();
        for(String title:new String[]{CinemaWeb.original(f),f.name}){
            if(title.isEmpty()||title.length()>200||title.contains("|"))continue;
            names.add("File:"+title+" ("+f.year+").webm");
            names.add("File:"+title+" ("+f.year+" film).webm");
            names.add("File:"+title+" "+f.year+".webm");
        }
        List<Option> out=new ArrayList<>();
        if(names.isEmpty())return out;
        JSONObject pages=new JSONObject(http.get(API+"viprop=size&redirects=1&titles="+encode(Film.join(names,"|"))))
            .getJSONObject("query").getJSONObject("pages");
        for(Iterator<String> it=pages.keys();it.hasNext();){
            String id=it.next();
            JSONObject candidate=info(pages.optJSONObject(id),f,id);
            if(candidate==null)continue;
            JSONObject detail=new JSONObject(http.get(API+"viprop=url%7Csize%7Cderivatives&pageids="+id))
                .getJSONObject("query").getJSONObject("pages");
            JSONObject video=info(detail.optJSONObject(id),f,id);
            if(video==null||Math.abs(video.optDouble("duration")-candidate.optDouble("duration"))>2)continue;
            JSONArray variants=video.optJSONArray("derivatives");
            Set<Integer> heights=new HashSet<>();
            int n=variants==null?0:variants.length();
            for(int i=0;i<=n;i++){
                JSONObject file=i==n?video:variants.optJSONObject(i);
                if(file==null||i<n&&(!"video/webm".equals(file.optString("type").split(";",2)[0])||file.optInt("bandwidth")<=0))continue;
                String url=file.optString(i==n?"url":"src").split("\\?",2)[0];
                int h=file.optInt("height");
                if(h>0&&h<=4320&&allowed(url,"upload\\.wikimedia\\.org")&&url.contains("/wikipedia/commons/")
                    &&url.endsWith(".webm")&&heights.add(h))out.add(new Option(Provider.COMMONS,id,"",h,url));
            }
            if(!out.isEmpty())break;
        }
        return out;
    }
}
