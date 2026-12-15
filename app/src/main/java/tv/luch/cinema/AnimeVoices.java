package tv.luch.cinema;

import java.util.*;

final class AnimeVoices {
    private AnimeVoices(){}
    static String display(String value){
        String text=value.replaceFirst("(?i)\\s*[,|/]\\s*(?:aac|ac3|dts|flac|mp3|eac3).*$","")
            .replaceFirst("(?iu)^(?:Russian|Rus|Русский|DUB|MVO|DVO|AVO)\\s+","").trim();
        if(text.startsWith("(")&&text.endsWith(")"))text=text.substring(1,text.length()-1).trim();
        String key=ReleaseFeed.normalized(text).replace(" ","");
        if(key.matches("(?:audio|track|ru|rus|дорожка|аудио|звук|стерео|stereo|ac3|aac|dts|flac)[0-9]*"))return "";
        return switch(key){
            case "мегааниме","megaanime","megaanime2x2","2x2megaanime","2х2мегааниме","мегааниме2х2","мегааниме2x2"->"Mega-Anime";
            case "свдубль","svdubl"->"СВ-Дубль";
            case "anilibria","anilibriatv","анилибрия"->"AniLibria";
            case "сербин","юсербин","юрийсербин"->"Юрий Сербин";
            case "bandstudio","studioband","студийнаябанда"->"Студийная Банда";
            case "kansaistudio","kansai"->"Kansai";
            case "deepdub","dubdeep"->"DEEP DUB";
            case "deepvo"->"DEEP VO";
            case "anidub","анидуб"->"AniDub";
            case "anifilm","анифильм"->"AniFilm";
            // TSM is the explicit alias of Студия МИР. Never match the bare word "мир".
            case "tsm","тсм","студиямир","творческаястудиямир","studiomir",
                 "tsmстудиямир","студиямирtsm","тсмстудиямир","студиямиртсм",
                 "tsmstudiomir","studiomirtsm","творческаястудиямирtsm"->"Студия МИР";
            // Onibaku is the alternate label of SENU in regular torrent tracks.
            case "senu","сену","onibaku","onibakugroup","онибаку","senuonibaku","onibakusenu",
                 "senuонибаку","онибакуsenu","сенуонибаку","онибакусену","senuonibakugroup","onibakugroupsenu"->"SENU";
            case "","dub","rus","русский","russian","озвучка","многоголосый","дубляж","профессиональный","original"->"";
            default->text;
        };
    }
    static String key(String label){return ReleaseFeed.normalized(display(label));}
    static String track(RemoteStreams.Result row,String voice){
        if(row==null||voice==null)return "";
        String wanted=key(voice);
        if(wanted.isEmpty())return "";
        for(String name:row.studios){
            String id=key(name);
            if(!id.equals(wanted))continue;
            // For Provider SENU the studio comes from the site page while the real
            // (often single) Russian track can be labelled with actor names. Do not
            // send the synthetic studio name to the strict RussianAudio selector:
            // an empty studio lets it choose the only track and verify its language.
            if("SENU".equals(row.provider)&&"senu".equals(id))return "";
            return name;
        }
        return "";
    }
    static final class Group {
        final String name;
        final List<RemoteStreams.Result> releases=new ArrayList<>();
        Group(String name){this.name=name;}
        String hint(){
            Set<Integer> heights=new TreeSet<>(Collections.reverseOrder());
            for(RemoteStreams.Result r:releases)if(r.height>0)heights.add(r.height);
            List<String> labels=new ArrayList<>();
            for(int height:heights)if(labels.size()<4)labels.add(height+"p");
            return "Вариантов "+releases.size()+(labels.isEmpty()?"":"  ·  "+Film.join(labels,"  "));
        }
    }
    static List<Group> groups(List<RemoteStreams.Result> rows){
        Map<String,Group> found=new LinkedHashMap<>();
        for(RemoteStreams.Result row:rows){
            Set<String> seen=new HashSet<>();
            for(String raw:row.studios){
                String id=key(raw);
                if(id.isEmpty()||!seen.add(id))continue;
                Group g=found.get(id);
                if(g==null){g=new Group(display(raw));found.put(id,g);}
                g.releases.add(row);
            }
        }
        List<Group> ordered=new ArrayList<>(found.values());
        Collections.sort(ordered,(a,b)->Integer.compare(b.releases.size(),a.releases.size()));
        return ordered;
    }
}
