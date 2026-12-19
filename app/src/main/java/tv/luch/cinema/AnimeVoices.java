package tv.luch.cinema;

import java.util.*;
import org.json.JSONArray;
import org.json.JSONObject;

final class AnimeVoices {
    private AnimeVoices(){}
    static String display(String value){
        return PlaybackCore.call("selection.studio","label",value).optString("display");
    }
    static String key(String label){
        return PlaybackCore.call("selection.studio","label",label).optString("key");
    }
    static String track(RemoteStreams.Result row,String voice){
        if(row==null||voice==null)return "";
        return PlaybackCore.call("selection.track","studio",voice,"provider",row.provider,
            "names",new JSONArray(row.studios)).optString("studio");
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
        JSONArray names=new JSONArray();
        for(RemoteStreams.Result row:rows)names.put(new JSONArray(row.studios));
        JSONArray groups=PlaybackCore.call("selection.groups","rows",names).optJSONArray("groups");
        List<Group> ordered=new ArrayList<>();
        for(int i=0;i<groups.length();i++){
            JSONObject data=groups.optJSONObject(i);
            Group group=new Group(data.optString("name"));
            JSONArray indexes=data.optJSONArray("rows");
            for(int j=0;j<indexes.length();j++)group.releases.add(rows.get(indexes.optInt(j)));
            ordered.add(group);
        }
        return ordered;
    }
}
