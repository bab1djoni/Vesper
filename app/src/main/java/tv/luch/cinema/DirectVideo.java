package tv.luch.cinema;

import java.util.*;
import java.util.regex.*;
import static tv.luch.cinema.ReleaseFeed.normalized;

final class DirectVideo {
    static final Pattern SKIP=Pattern.compile("(?iu)\\b(трейлер|тизер|обзор|пересказ|нарезка|отрывок|реакция|интервью|саундтрек|trailer|teaser|shorts|review|recap|soundtrack)\\b");
    static final Pattern VOICE=Pattern.compile("(?iu)\\b(дубляж|дублированный|оригинал|original|закадровый|с тифлокомментариями|кубик в кубе|lostfilm|newstudio|hdrezka studio|alexfilm|coldfilm)\\b");
    static final Pattern SERIES=Pattern.compile("(?iu)\\b(?:([0-9]{1,3})\\s*сезон|сезон\\s*([0-9]{1,3}))[\\s,|.–-]+(?:([0-9]{1,5})\\s*серия|серия\\s*([0-9]{1,5}))\\b(?!\\s*[-–—+]\\s*\\d)");
    static final Pattern YEAR=Pattern.compile("\\b(19\\d{2}|20\\d{2})\\b");
    static String voice(String raw){
        Matcher m=VOICE.matcher(raw);
        return m.find()?m.group():"";
    }
    static int pair(Matcher m,int first){return Integer.parseInt(m.group(first)==null?m.group(first+1):m.group(first));}
    static boolean same(Film f,String title){
        String name=normalized(title);
        return !name.isEmpty()&&(name.equals(normalized(f.name))||name.equals(normalized(CinemaWeb.original(f))));
    }
    static String query(StreamTarget t){
        return t.film.name+(t.episode>0?" "+t.season+" сезон "+t.episode+" серия":"");
    }
    enum Provider {
        RUTUBE("RUTUBE",18), OK("ОК",12), MOSFILM("Мосфильм",16),
        ARCHIVE("Internet Archive",14), COMMONS("Wikimedia Commons",10), MOBILE("Каталог",6);
        final String label;
        final int timeout;
        Provider(String name,int seconds){label=name;timeout=seconds;}
        boolean supports(StreamTarget t){
            if(t.film.name.trim().isEmpty()||t.film.name.length()>250||AnimeCatalog.owns(t.film))return false;
            if(t.episode>0)return this==RUTUBE||this==OK||this==MOBILE&&t.film.year>0;
            return t.film.year>0&&(this!=MOSFILM||t.film.year>=1924&&t.film.name.matches(".*[А-яЁё].*"));
        }
        List<Option> resolve(StreamTarget t,VideoHttp http)throws Exception{
            if(!supports(t))return Collections.emptyList();
            return switch(this){
                case RUTUBE -> RutubeVideo.find(t,http);
                case OK -> OkVideo.find(t,http);
                case MOSFILM -> RutubeVideo.studio(t,http);
                case ARCHIVE -> OpenFilms.archive(t,http);
                case COMMONS -> OpenFilms.commons(t,http);
                case MOBILE -> MobileVideo.find(t,http);
            };
        }
    }
    static int runtimeRank(StreamTarget t,int seconds){
        if(t.episode!=0||t.film.minutes<=0)return 0;
        if(seconds<=0)return 1;
        long expected=t.film.minutes*60L;
        return Math.abs(seconds-expected)>Math.max(900,expected/5)?2:0;
    }
    static final class Option {
        final Provider provider;
        final String key,voice,url;
        final int height,seconds;
        Option(Provider provider,String key,String voice,int height,String url){
            this(provider,key,voice,height,url,0);
        }
        Option(Provider provider,String key,String voice,int height,String url,int seconds){
            this.seconds=seconds;
            this.provider=provider;this.key=key;this.voice=voice;this.height=height;this.url=url;
        }
        int tier(){
            return height>=1800?2160:height>=1260?1440:height>=900?1080:height>=600?720:height>=420?480:height>=300?360:height>=200?240:144;
        }
        String preference(){return provider.name()+"|"+height+"|"+voice;}
        String display(StreamTarget t){
            return label()+(runtimeRank(t,seconds)==2?" · "+(seconds+30)/60+" мин (другая длительность)":"");
        }
        String label(){
            return provider.label+" · "+height+"p"+(voice.isEmpty()?"":" · "+voice);
        }
        String identity(){
            return (provider==Provider.MOSFILM?Provider.RUTUBE:provider)+":"+key+":"+height;
        }
        Option refresh(StreamTarget t)throws Exception{
            VideoHttp http=new VideoHttp(provider.timeout);
            List<Option> rows=switch(provider){
                case OK -> OkVideo.extract(t,key,0,voice,http);
                case RUTUBE -> RutubeVideo.extract(t,key,0,voice,provider,http);
                default -> provider.resolve(t,http);
            };
            for(Option row:rows)
                if(identity().equals(row.identity())&&voice.equalsIgnoreCase(row.voice))return row;
            return null;
        }
    }
    static List<Option> merge(Collection<Option> all){
        List<Option> rows=new ArrayList<>();
        Set<String> keys=new HashSet<>(),urls=new HashSet<>();
        for(Option item:all){
            if(!keys.contains(item.identity())&&!urls.contains(item.url)){
                keys.add(item.identity());urls.add(item.url);rows.add(item);
            }
        }
        Collections.sort(rows,(a,b)->Integer.compare(b.height,a.height));
        return rows;
    }
}
