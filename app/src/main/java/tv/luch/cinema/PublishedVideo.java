package tv.luch.cinema;

/** Intent prefix and canonical movie-page check. Video metadata stays in the engine. */
final class PublishedVideo {
    static final String PREFIX="published+";
    private PublishedVideo(){}

    static boolean validPage(String page){
        return page!=null&&page.length()<=512&&page.startsWith(CinemaWeb.BASE+"/movies/")
            &&CinemaWeb.allowed(page)&&page.equals(CinemaWeb.titlePage(page));
    }
}
