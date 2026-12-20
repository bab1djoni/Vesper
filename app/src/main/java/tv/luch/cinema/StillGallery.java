package tv.luch.cinema;

import android.graphics.Bitmap;
import android.view.*;
import android.widget.*;
import java.util.*;
import org.json.*;
import static tv.luch.cinema.Stage.*;

/** Still images from the current title, independent of poster search. */
final class StillGallery {
    private static void addImages(Set<String> urls,String provider,int id,String body)throws JSONException{
        JSONArray images=CatalogCore.call("anime.gallery",new JSONObject().put("provider",provider)
            .put("id",id).put("body",body)).getJSONArray("images");
        for(int i=0;i<images.length()&&urls.size()<12;i++)urls.add(images.getString(i));
    }

    static List<String> anime(Film film,VideoHttp http){
        Set<String> urls=new LinkedHashSet<>();
        int liberty=AnimeCatalog.value(film,"liberty"),shiki=AnimeCatalog.value(film,"shiki");
        if(liberty>0)try{
            String url=AnimeCatalog.LIB+"/api/v1/anime/releases/list?ids="+liberty+"&include=id,episodes.ordinal,episodes.release_id,episodes.preview";
            addImages(urls,"aniliberty",liberty,http.get(url));
        }catch(Exception ignored){}
        if(shiki>0&&urls.size()<12)try{
            addImages(urls,"shiki",shiki,http.get(AnimeCatalog.SHIKI+"/api/animes/"+shiki+"/screenshots"));
        }catch(Exception ignored){}
        return new ArrayList<>(urls);
    }

    private final Main a;
    private final Main.Panel card;
    private final List<String> urls=new ArrayList<>();
    private int index;
    private TextView hint;
    private ImageView image;
    private Main.Panel viewer;
    StillGallery(Main a,Main.Panel card){this.a=a;this.card=card;}
    void load(Film film){
        if(AnimeCatalog.owns(film)){
            a.app.io.execute(()->{
                List<String> images=anime(film,new VideoHttp(12));
                a.app.ui.post(()->{if(card.active()){urls.addAll(images);probe();}});
            });
        }else try{
            JSONArray frames=new JSONObject(film.json).optJSONArray("stills");
            if(frames==null)return;
            for(int i=0;i<frames.length()&&urls.size()<12;i++){
                String url=frames.optString(i);
                if(VideoHttp.allowed(url,"img-vibio\\.imgzona\\.video|img[1-4]\\.zonapic\\.com"))urls.add(url);
            }
            probe();
        }catch(JSONException ignored){}
    }
    // Only offer the action after at least one actual frame has decoded.
    private void probe(){
        if(urls.isEmpty()||!card.active()||a.stopped())return;
        ImageView test=a.put(card.layer,new ImageView(a){
            @Override public void setImageBitmap(Bitmap bitmap){
                card.layer.removeView(this);
                if(!card.active())return;
                if(bitmap==null){urls.remove(0);probe();return;}
                card.gallery=StillGallery.this;
                // Append instead of reordering rows under the user's focus.
                addAction();
            }
        },0,0,1,1);
        a.app.art(test,urls.get(0),true);
    }
    void addAction(){card.item("Кадры",RIGHT,this::open);}
    private void open(){
        viewer=a.panel("Кадры","");
        FrameLayout screen=viewer.layer;
        screen.removeAllViews();
        screen.setBackgroundColor(android.graphics.Color.BLACK);
        image=a.put(screen,new ImageView(a),0,0,960,540);
        image.setScaleType(ImageView.ScaleType.FIT_CENTER);
        hint=a.label(screen,"",250,478,460,40,14,PAPER,1);
        hint.setBackground(a.box(alpha(INK,215),12,0,0));
        hint.setGravity(Gravity.CENTER);
        Stage.key(hint,a::pop);
        hint.setOnKeyListener((v,k,e)->{
            if(k!=KeyEvent.KEYCODE_DPAD_LEFT&&k!=KeyEvent.KEYCODE_DPAD_RIGHT)return false;
            if(e.getAction()==KeyEvent.ACTION_DOWN&&(e.getRepeatCount()%3)==0){
                index=(index+(k==KeyEvent.KEYCODE_DPAD_RIGHT?1:-1)+urls.size())%urls.size();
                show();
            }
            return true;
        });
        viewer.onClose=()->{Luch.clearArt(image);image=null;hint=null;viewer=null;};
        a.focus(hint);show();
    }
    private void show(){
        hint.setText(String.format(Locale.ROOT,"‹    Кадр %d из %d    ›      ОК · Закрыть",index+1,urls.size()));
        a.app.art(image,urls.get(index),true);
        image.setTag(R.id.poster_failure,(Runnable)()->{
            if(viewer==null||!viewer.active())return;
            if(urls.size()==1){hint.setText("Кадр недоступен · ОК для выхода");return;}
            urls.remove(index);index%=urls.size();show();
        });
    }
}
