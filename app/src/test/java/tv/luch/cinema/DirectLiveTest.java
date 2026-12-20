package tv.luch.cinema;

import org.json.JSONObject;
import org.junit.*;
import java.util.*;
import static tv.luch.cinema.DirectVideo.*;

public class DirectLiveTest {
    @Test public void publicExamples()throws Exception{
        Assume.assumeTrue("1".equals(System.getenv("VESPER_LIVE")));
        sample(Provider.RUTUBE,"Иван Васильевич меняет профессию","",1973,false);
        sample(Provider.MOSFILM,"Иван Васильевич меняет профессию","",1973,false);
        sample(Provider.ARCHIVE,"Генерал","The General",1926,false);
        sample(Provider.COMMONS,"Ночь живых мертвецов","Night of the Living Dead",1968,false);
        sample(Provider.MOBILE,"Высокая кухня","",2014,true);
    }
    @Test public void publicOkEpisode()throws Exception{
        Assume.assumeTrue("1".equals(System.getenv("VESPER_LIVE")));
        sample(Provider.OK,"Высокая кухня","",2014,true);
    }
    private void sample(Provider p,String name,String original,int year,boolean series)throws Exception{
        Film f=new Film(new JSONObject().put("name",name).put("original",original).put("id","sample")
            .put("year",year).put("type",series?"series":"movie"));
        StreamTarget t=StreamTarget.of(f,series?"sample:1:1":"sample");
        String binary=System.getenv("VESPER_TEST_ENGINE");
        Assume.assumeTrue(binary!=null&&!binary.isEmpty());
        VideoProviders video=new VideoProviders(new ProviderSession.Pool(()->new ProcessBuilder(binary,"session-v1").start()));
        List<Option> rows=video.direct(p,t,null);
        System.out.println(p+" rows="+rows.size());
        if(p!=Provider.MOBILE)Assert.assertFalse(p.label,rows.isEmpty());
        for(Option row:rows){
            Assert.assertTrue(row.height>0&&row.height<=4320);
            Assert.assertTrue(Source.accepts(row.url));
            System.out.println(row.label());
        }
    }
}
