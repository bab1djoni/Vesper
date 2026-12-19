package tv.luch.cinema;

final class HistoryKeys {
    private HistoryKeys(){}
    static boolean belongsTo(String key,String film){
        int i=key.indexOf(':');
        if(i<=0||film.isEmpty())return false;
        String suffix=key.substring(i+1);
        return switch(key.substring(0,i)){
            case "last","hidden","ep","route","webPos","webDur","webDone" -> suffix.equals(film);
            case "pos","dur","done","fileKey","directPick","directId","animeHeight" -> suffix.equals(film)||suffix.startsWith(film+":");
            default -> false;
        };
    }
}
