package tv.luch.cinema;

enum TvTheme {
    GRAPHITE("Сумерки",
        0xff100f16,0xff17151f,0xff201e2a,0xff2b2838,0xffc4bfd2,0xffe9e6f1,0xfff9f7ff,0xffcdbbff,0xffff947f,0xff413a54,0xff39304e),
    BLACK("Чёрная",
        0xff0b0c10,0xff101218,0xff16181f,0xff22242c,0xffb3b3b3,0xffe8e8e8,0xffffffff,0xffe8e8ec,0xffd4b483,0xff2e3038,0xff2a2c34),
    COOL("Синяя",
        0xff0f172a,0xff1e293b,0xff243044,0xff334155,0xffcbd5e1,0xffe2e8f0,0xfff8fafc,0xffc7d8f0,0xff75d5ef,0xff3e4c63,0xff1e3a5f),
    SOFT("Серая",
        0xff2c2c2e,0xff3a3a3c,0xff48484a,0xff545456,0xffd1d1d6,0xffe5e5ea,0xfff2f2f7,0xffd8dce4,0xffa5e5d2,0xff636366,0xff3a3a4a),
    WARM("Тёплая",
        0xff2b261d,0xff231e17,0xff3a342a,0xff453e32,0xffc4b8a6,0xffe8e0d4,0xfff4f1eb,0xfff3d2a2,0xffffb569,0xff564e40,0xff5a4a36),
    INDIGO("Индиго",
        0xff12121c,0xff1a1a2e,0xff22223a,0xff2e2e4a,0xffc8c8dc,0xffe8e8f2,0xfff6f6fc,0xffc8c8f0,0xffbcacff,0xff3a3a5a,0xff2a2a4e);

    final String title;
    final int ink,drawer,panel,tile,muted,milk,paper,focus,accent,hover,marked;
    TvTheme(String title,int ink,int drawer,int panel,int tile,int muted,int milk,int paper,int focus,int accent,int hover,int marked){
        this.title=title;this.ink=ink;this.drawer=drawer;this.panel=panel;this.tile=tile;
        this.muted=muted;this.milk=milk;this.paper=paper;this.focus=focus;this.accent=accent;
        this.hover=hover;this.marked=marked;
    }
    static TvTheme from(String id){
        for(TvTheme theme:values())if(theme.name().equals(id))return theme;
        return GRAPHITE;
    }
}
