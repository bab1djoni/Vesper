package tv.luch.cinema;

/** Recognise item keys in histories written by versions up to 1.6.7. */
final class LocalStream {
    private static final String FILE=":file:";
    static String itemBase(String key){
        if(key==null)return null;
        int at=key.lastIndexOf(FILE);
        return at<0?key:key.substring(0,at);
    }
}
