package tv.luch.cinema;

import java.util.ArrayList;
import java.util.Collection;
import org.json.JSONArray;

final class HistoryKeys {
    private HistoryKeys(){}

    static ArrayList<String> matching(Collection<String> keys,String film,boolean remote){
        JSONArray matching=PlaybackCore.call("library.reset","id",film,
            "remote",remote,"keys",new JSONArray(keys)).optJSONArray("remove");
        ArrayList<String> result=new ArrayList<>(matching.length());
        for(int i=0;i<matching.length();i++)result.add(matching.optString(i));
        return result;
    }
}
