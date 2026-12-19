package tv.luch.cinema;

import java.util.*;

final class DirectVideo {
    enum Provider {
        RUTUBE("RUTUBE"), OK("ОК"), MOSFILM("Мосфильм"),
        ARCHIVE("Internet Archive"), COMMONS("Wikimedia Commons"), MOBILE("Каталог");
        final String label;
        Provider(String name){label=name;}
        boolean supports(StreamTarget t){
            if(t.film.name.trim().isEmpty()||t.film.name.length()>250||AnimeCatalog.owns(t.film))return false;
            if(t.episode>0)return this==RUTUBE||this==OK||this==MOBILE&&t.film.year>0;
            return t.film.year>0&&(this!=MOSFILM||t.film.year>=1924&&t.film.name.matches(".*[А-яЁё].*"));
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
        final String key,voice,url,channel;
        final int height,seconds;
        Option(Provider provider,String key,String voice,int height,String url){
            this(provider,key,voice,height,url,0);
        }
        Option(Provider provider,String key,String voice,int height,String url,int seconds){
            this(provider,key,voice,height,url,seconds,"");
        }
        Option(Provider provider,String key,String voice,int height,String url,int seconds,String channel){
            this.seconds=seconds;this.channel=channel;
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
        Option refresh(StreamTarget t,VideoProviders videos)throws Exception{
            List<Option> rows=videos.direct(provider,t,this);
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
