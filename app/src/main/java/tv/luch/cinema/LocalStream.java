package tv.luch.cinema;

/** Recognise item keys in histories written by versions up to 1.6.7. */
final class LocalStream {
    static String itemBase(String key){
        return key==null?null:PlaybackCore.call("library.tv","kind","base","item",key).optString("base");
    }
}
