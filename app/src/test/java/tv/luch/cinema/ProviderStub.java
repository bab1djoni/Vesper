package tv.luch.cinema;

// Old single-command fixtures expose the exact JSON sent to the engine.
final class ProviderStub {
    static ProviderSession single(EmbeddedStreams.Launcher launcher){
        return (request,timeout)->{
            EmbeddedStreams.Channel channel=new EmbeddedStreams.Channel(launcher);
            try{return channel.start(request,timeout);}
            finally{channel.stop();}
        };
    }
    static VideoProviders videos(EmbeddedStreams.Launcher launcher){return new VideoProviders(single(launcher));}
    static AniLiberty liberty(EmbeddedStreams.Launcher launcher){return new AniLiberty(single(launcher));}
}
