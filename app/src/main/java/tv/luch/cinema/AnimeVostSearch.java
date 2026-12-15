package tv.luch.cinema;

import java.io.UnsupportedEncodingException;
import java.net.URLEncoder;
import java.util.*;
import java.util.regex.*;
import org.json.*;
import org.jsoup.parser.Parser;

/**
 * Finds one exact AnimeVost title ID through the public /search endpoint.
 * The endpoint matches a literal substring of the card title; HTTP 404 is returned
 * by the reader as a JSON error body, while network failures propagate to the caller.
 */
final class AnimeVostSearch {
    private static final String PATH="/search";
    private static final int MAX_BODY=512*1024, MAX_ROWS=60, MAX_QUERY=200, MAX_SEASON=30;
    private static final Set<String> MOVIE_TYPES=new HashSet<>(Arrays.asList(
        "полнометражный фильм","короткометражный фильм"));
    private static final Set<String> SERIES_TYPES=new HashSet<>(Arrays.asList(
        "тв","ona","ova","тв-спэшл","тв-спешл"));
    private static final Pattern SPACE=Pattern.compile("\\s+");
    private static final Pattern CONTROL=Pattern.compile("[\\p{Cntrl}]+");
    private static final Pattern PUNCT=Pattern.compile("[^\\p{L}\\p{Nd}]+");
    private static final Pattern EDGE=Pattern.compile("^[\\s,;:–—\\-]+|[\\s,;:–—\\-]+$");
    private static final Pattern SUFFIX=Pattern.compile("\\s*\\[[^\\[\\]]*\\]\\s*$");
    private static final Pattern YEAR=Pattern.compile("[0-9]{4}");
    private static final Pattern ANONS=Pattern.compile("(?iu)\\[анонс\\]|\\(анонс\\)");
    private static final Pattern SUBTITLE=Pattern.compile(
        "(?iu)субтитр|(?<![\\p{L}])суб(?![\\p{L}])|\\bsubtitles?\\b|\\bsubbed\\b|\\bsub\\b");
    private static final Pattern RU_WORD=Pattern.compile(
        "(?iu)(?<![\\p{L}\\p{Nd}])(первый|второй|третий|четв[её]ртый|пятый|шестой|седьмой|восьмой|девятый|десятый|одиннадцатый|двенадцатый)\\s+сезон(?![\\p{L}\\p{Nd}])");
    private static final Pattern RU_NUMBER=Pattern.compile(
        "(?iu)(?<![\\p{L}\\p{Nd}])(?:сезон\\s*([0-9]{1,2})|([0-9]{1,2})\\s*(?:-?[йя])?\\s*сезон)(?![\\p{L}\\p{Nd}])");
    private static final Pattern EN_NUMBER=Pattern.compile(
        "(?iu)(?<![\\p{L}\\p{Nd}])(?:season\\s*([0-9]{1,2})|([0-9]{1,2})\\s*(?:st|nd|rd|th)?\\s+season)(?![\\p{L}\\p{Nd}])");
    private static final Pattern YEAR_PAREN=Pattern.compile("\\(\\s*(?:18|19|20)[0-9]{2}\\s*\\)");
    private static final Pattern EMPTY_PAREN=Pattern.compile("\\(\\s*\\)");
    private static final Pattern TRAIL_NUMBER=Pattern.compile("(?:^|\\s)([0-9]{1,2})\\s*$");
    private static final Pattern TRAIL_ROMAN=Pattern.compile(
        "(?iu)(?:^|\\s)(xii|xi|ix|viii|vii|vi|iv|v|x|iii|ii)\\s*$");
    private static final Pattern WORD=Pattern.compile("[\\p{L}]+");

    private AnimeVostSearch(){}

    private static final class Part {
        final String text, base;
        final int season; // 0 means that this title side has no explicit season marker
        Part(String text,String base,int season){this.text=text;this.base=base;this.season=season;}
    }

    private static final class Row {
        final int id, year, season;
        final boolean movie;
        final Part ru, orig;
        Row(int id,int year,boolean movie,int season,Part ru,Part orig){
            this.id=id;this.year=year;this.movie=movie;this.season=season;this.ru=ru;this.orig=orig;
        }
    }

    private static final class State {int season;}

    static int find(Film film,AnimeVost.Reader reader)throws Exception{
        if(film==null||reader==null||!AnimeCatalog.owns(film))return 0;
        if(film.year<1800||film.year>2100)return 0;
        String name=clean(decode(film.name));
        String original=clean(decode(CinemaWeb.original(film)));
        if(name.isEmpty()&&original.isEmpty())return 0;
        Part filmName=parsePart(name), filmOriginal=parsePart(original);
        if(filmName.base.isEmpty()&&filmOriginal.base.isEmpty())return 0;
        int filmSeason=1;
        int declared=AnimeCatalog.value(film,"season");
        if(declared>=1&&declared<=MAX_SEASON)filmSeason=Math.max(filmSeason,declared);
        if(filmName.season>0)filmSeason=Math.max(filmSeason,filmName.season);
        if(filmOriginal.season>0)filmSeason=Math.max(filmSeason,filmOriginal.season);
        if(filmSeason>MAX_SEASON)return 0;

        for(String query:queries(name,filmName.text,original,filmOriginal.text)){
            String body=reader.post(PATH,form(query));
            if(body==null||body.trim().isEmpty())continue;
            if(body.length()>MAX_BODY)return 0;
            JSONObject root=new JSONObject(body);
            JSONArray data=root.optJSONArray("data");
            if(data==null)continue; // {"error":"Ничего не найдено"}
            JSONObject state=root.optJSONObject("state");
            if(state!=null&&state.has("status")&&!"ok".equalsIgnoreCase(state.optString("status","")))continue;
            if(data.length()>MAX_ROWS)return 0;
            Set<Integer> matched=new LinkedHashSet<>();
            for(int i=0;i<data.length();i++){
                Object item=data.opt(i);
                if(!(item instanceof JSONObject))continue;
                Row row=rowOf((JSONObject)item);
                if(row==null||!matches(film,filmName,filmOriginal,filmSeason,row))continue;
                matched.add(row.id);
                if(matched.size()>1)return 0;
            }
            // A valid search answer is authoritative; do not guess past it.
            return matched.size()==1?matched.iterator().next():0;
        }
        return 0;
    }

    private static boolean matches(Film film,Part name,Part original,int season,Row row){
        if(row.movie==film.series||film.year!=row.year||season!=row.season)return false;
        return same(name.base,row.ru.base)||same(name.base,row.orig.base)
            ||same(original.base,row.ru.base)||same(original.base,row.orig.base);
    }

    private static boolean same(String left,String right){
        return left!=null&&right!=null&&!left.isEmpty()&&left.equals(right);
    }

    private static List<String> queries(String name,String nameBase,String original,String originalBase){
        LinkedHashMap<String,String> unique=new LinkedHashMap<>();
        addQuery(unique,name);
        addQuery(unique,nameBase);
        addQuery(unique,original);
        addQuery(unique,originalBase);
        String token=token(nameBase.isEmpty()?name:nameBase);
        if(token.isEmpty())token=token(originalBase.isEmpty()?original:originalBase);
        addQuery(unique,token);
        return new ArrayList<>(unique.values());
    }

    private static void addQuery(Map<String,String> unique,String value){
        String query=clean(value);
        if(query.length()<2||query.length()>MAX_QUERY)return;
        String key=Film.fold(query);
        if(!unique.containsKey(key))unique.put(key,query);
    }

    private static String token(String text){
        if(text==null||text.isEmpty())return "";
        Matcher matcher=WORD.matcher(text);
        String best="";
        while(matcher.find())if(matcher.group().length()>best.length())best=matcher.group();
        return best.length()>=4?best:"";
    }

    private static String form(String query)throws UnsupportedEncodingException{
        return "name="+URLEncoder.encode(query,"UTF-8");
    }

    private static String clean(String value){
        if(value==null)return "";
        String text=value.replace('\u00a0',' ');
        text=CONTROL.matcher(text).replaceAll(" ");
        return SPACE.matcher(text).replaceAll(" ").trim();
    }

    private static String decode(String value){
        if(value==null)return "";
        if(value.indexOf('&')<0)return value;
        return Parser.unescapeEntities(value,false);
    }

    private static boolean hasSubtitle(String text){
        return text!=null&&!text.isEmpty()&&SUBTITLE.matcher(Film.fold(text)).find();
    }

    private static String str(JSONObject obj,String key){
        Object value=obj.opt(key);
        if(value instanceof String)return (String)value;
        if(value instanceof Number)return value.toString();
        return "";
    }

    private static int year(String value){
        String text=clean(value);
        if(text.endsWith("+"))text=text.substring(0,text.length()-1).trim();
        if(!YEAR.matcher(text).matches())return 0;
        int parsed=number(text);
        return parsed>=1800&&parsed<=2100?parsed:0;
    }

    private static int number(String value){
        try{return Integer.parseInt(value);}catch(NumberFormatException bad){return 0;}
    }

    private static String stripSuffixes(String title){
        String text=title.trim();
        for(int i=0;i<8;i++){
            Matcher matcher=SUFFIX.matcher(text);
            if(!matcher.find())break;
            text=text.substring(0,matcher.start()).trim();
        }
        return text;
    }

    private static Row rowOf(JSONObject obj){
        if(obj==null)return null;
        int id=obj.optInt("id",0);
        if(id<=0)return null;
        // API does not expose the category: cards from the "Русские субтитры" category on
        // https://animevost.org/rus-sub/ (all 3 pages, checked 2026-12-15), plus separately verified 3071 (Xian Ni).
        switch(id){
            case 403,438,445,457,509,511,518,519,551,598,599,600,601,602,605,620,725,726,809,865,1007,3071:
                return null;
            default:
                break;
        }
        String title=clean(decode(str(obj,"title")));
        if(title.isEmpty()||title.length()>400)return null;
        if(ANONS.matcher(Film.fold(title)).find())return null;
        String type=clean(decode(str(obj,"type")));
        String genre=clean(decode(str(obj,"genre")));
        if(type.isEmpty()||hasSubtitle(title)||hasSubtitle(type)||hasSubtitle(genre))return null;
        String kind=Film.fold(type);
        boolean movie=MOVIE_TYPES.contains(kind);
        if(!movie&&!SERIES_TYPES.contains(kind))return null;
        int cardYear=year(str(obj,"year"));
        if(cardYear==0)return null;
        if(obj.has("series")){
            Object episodes=obj.opt("series");
            if(episodes==JSONObject.NULL)return null;
            if(episodes instanceof String){
                String value=((String)episodes).trim();
                if(value.isEmpty()||"{}".equals(value)||"[]".equals(value)||"null".equalsIgnoreCase(value))return null;
            }else if(episodes instanceof JSONObject&&((JSONObject)episodes).length()==0)return null;
            else if(episodes instanceof JSONArray&&((JSONArray)episodes).length()==0)return null;
        }
        String cleanTitle=stripSuffixes(title);
        if(cleanTitle.isEmpty())return null;
        int slash=cleanTitle.indexOf(" / ");
        String russian,original;
        if(slash>=0){
            russian=cleanTitle.substring(0,slash).trim();
            original=cleanTitle.substring(slash+3).trim();
        }else{
            russian=cleanTitle;
            original="";
        }
        if(russian.isEmpty())return null;
        Part ru=parsePart(russian), orig=parsePart(original);
        if(ru.base.isEmpty()&&orig.base.isEmpty())return null;
        if(ru.season>0&&orig.season>0&&ru.season!=orig.season)return null;
        int season=ru.season>0?ru.season:orig.season;
        if(season<=0)season=1;
        if(season>MAX_SEASON)return null;
        return new Row(id,cardYear,movie,season,ru,orig);
    }

    private static Part parsePart(String raw){
        State state=new State();
        String text=raw==null?"":raw.trim();
        if(text.isEmpty())return new Part("","",0);
        text=strip(RU_WORD,text,state,true);
        text=strip(RU_NUMBER,text,state,false);
        text=strip(EN_NUMBER,text,state,false);
        text=YEAR_PAREN.matcher(text).replaceAll(" ");
        text=EMPTY_PAREN.matcher(text).replaceAll(" ");
        text=SPACE.matcher(text).replaceAll(" ").trim();
        for(int pass=0;pass<2;pass++){
            Matcher numeric=TRAIL_NUMBER.matcher(text);
            if(numeric.find()){
                int value=number(numeric.group(1));
                String before=text.substring(0,numeric.start()).trim();
                if(value>=2&&value<=MAX_SEASON&&!before.isEmpty()&&!excluded(before)){
                    state.season=Math.max(state.season,value);
                    text=before;
                    continue;
                }
            }
            Matcher roman=TRAIL_ROMAN.matcher(text);
            if(roman.find()){
                int value=romanValue(roman.group(1));
                String before=text.substring(0,roman.start()).trim();
                if(value>=2&&value<=MAX_SEASON&&!before.isEmpty()&&!excluded(before)){
                    state.season=Math.max(state.season,value);
                    text=before;
                    continue;
                }
            }
            break;
        }
        text=YEAR_PAREN.matcher(text).replaceAll(" ");
        text=EMPTY_PAREN.matcher(text).replaceAll(" ");
        text=SPACE.matcher(text).replaceAll(" ").trim();
        text=EDGE.matcher(text).replaceAll("").trim();
        text=SPACE.matcher(text).replaceAll(" ").trim();
        String base=PUNCT.matcher(Film.fold(text)).replaceAll(" ").trim();
        return new Part(text,base,state.season);
    }

    private static String strip(Pattern pattern,String text,State state,boolean word){
        Matcher matcher=pattern.matcher(text);
        StringBuffer out=new StringBuffer();
        while(matcher.find()){
            int value=word?ordinal(matcher.group(1)):number(matcher.group(1)!=null?matcher.group(1):matcher.group(2));
            if(value>=1&&value<=MAX_SEASON){
                state.season=Math.max(state.season,value);
                matcher.appendReplacement(out," ");
            }else{
                matcher.appendReplacement(out,Matcher.quoteReplacement(matcher.group()));
            }
        }
        matcher.appendTail(out);
        return out.toString();
    }

    private static int ordinal(String word){
        switch(Film.fold(word)){
            case "первый": return 1;
            case "второй": return 2;
            case "третий": return 3;
            case "четвертый": return 4;
            case "пятый": return 5;
            case "шестой": return 6;
            case "седьмой": return 7;
            case "восьмой": return 8;
            case "девятый": return 9;
            case "десятый": return 10;
            case "одиннадцатый": return 11;
            case "двенадцатый": return 12;
            default: return 0;
        }
    }

    private static int romanValue(String token){
        switch(Film.fold(token)){
            case "ii": return 2;
            case "iii": return 3;
            case "iv": return 4;
            case "v": return 5;
            case "vi": return 6;
            case "vii": return 7;
            case "viii": return 8;
            case "ix": return 9;
            case "x": return 10;
            case "xi": return 11;
            case "xii": return 12;
            default: return 0;
        }
    }

    private static boolean excluded(String before){
        String text=before.trim();
        int cut=Math.max(text.lastIndexOf(' '),Math.max(text.lastIndexOf('('),text.lastIndexOf('-')));
        String word=Film.fold(PUNCT.matcher(text.substring(cut+1)).replaceAll(" ").trim());
        switch(word){
            case "часть": case "part": case "том": case "volume": case "глава": case "chapter":
            case "фильм": case "movie": case "ova": case "ова": case "спецвыпуск": case "спэшл":
            case "спешл": case "special": case "серия": case "episode": case "эп": case "season": case "сезон":
                return true;
            default: return false;
        }
    }
}
