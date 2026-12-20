package tv.luch.cinema;

import java.util.*;

final class DirectVideo {
    static final int TTL=PlaybackCore.call("provider.policy").optInt("ttl");
    enum Provider {
        RUTUBE("RUTUBE"), OK("ОК"), MOSFILM("Мосфильм"),
        ARCHIVE("Internet Archive"), COMMONS("Wikimedia Commons"), MOBILE("Каталог");
        final String label;
        Provider(String name){label=name;}
        boolean supports(StreamTarget t){
            return !AnimeCatalog.owns(t.film) && PlaybackCore.call("provider.policy",
                "provider",name().toLowerCase(Locale.ROOT),"title",t.film.name,"year",t.film.year,
                "series",t.episode>0,"tv",true).optBoolean("allowed");
        }
    }
    static int runtimeRank(StreamTarget t,int seconds){
        return PlaybackCore.call("provider.rank","minutes",t.episode==0?t.film.minutes:0,"seconds",seconds).optInt("rank");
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
            return PlaybackCore.call("selection.tier","height",height).optInt("height");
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
    static List<Option> merge(List<Option> all,StreamTarget target){
        var input=new org.json.JSONArray();
        Map<String,Integer> links=new HashMap<>();
        for(Option item:all){
            int link=links.computeIfAbsent(item.url,k->links.size());
            input.put(PlaybackCore.fields("provider",item.provider.name().toLowerCase(Locale.ROOT),
                "key",item.key,"height",item.height,"seconds",item.seconds,"link",link));
        }
        var indices=PlaybackCore.call("provider.order","rows",input,
            "minutes",target.episode==0?target.film.minutes:0,"tv",true).optJSONArray("indices");
        List<Option> rows=new ArrayList<>(indices.length());
        for(int i=0;i<indices.length();i++)rows.add(all.get(indices.optInt(i)));
        return rows;
    }
}
