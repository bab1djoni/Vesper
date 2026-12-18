package tv.luch.cinema;

import android.app.*;
import android.content.*;
import android.graphics.*;
import android.graphics.drawable.*;
import android.os.*;
import android.text.TextUtils;
import android.util.*;
import android.view.*;
import android.view.animation.DecelerateInterpolator;
import android.widget.*;
import androidx.core.graphics.PathParser;
import java.util.*;

abstract class Stage extends Activity {
    static int INK,PAPER,FOCUS_COLOR,BEAM,MILK,MUTED,PANEL,TILE,SOFT,SHADE,DRAWER,MARKED;
    static int alpha(int color,int opacity){return color&0xffffff|opacity<<24;}
    static void applyTheme(TvTheme theme){
        INK=theme.ink;PAPER=theme.paper;FOCUS_COLOR=theme.focus;BEAM=theme.accent;MILK=theme.milk;
        MUTED=theme.muted;PANEL=theme.panel;TILE=theme.tile;DRAWER=theme.drawer;MARKED=theme.marked;
        SOFT=alpha(theme.hover,0xf0);SHADE=alpha(INK,0x9d);
    }
    Luch app;
    FrameLayout root;
    float scale, textFactor;
    static final String PLAY="M5,4 Q5,1.8 7.3,3 L20.2,10.5 Q22.5,12 20.2,13.5 L7.3,21 Q5,22.2 5,20 Z",
      SAVE="M5,21 L5,5 Q5,2.8 7,2.8 L17,2.8 Q19,2.8 19,5 L19,21 L12,16.3 Z",
      FIND="M17.5,10.3 A7.2,7.2 0 1,1 3.1,10.3 A7.2,7.2 0 0,1 17.5,10.3 M15.7,15.7 L21,21",
      INFO="M21.3,12 A9.3,9.3 0 1,1 2.7,12 A9.3,9.3 0 0,1 21.3,12 M12,11 L12,16 M12,7.6 L12,7.8",
      BACK="M20,12 L4,12 M11,5 L4,12 L11,19",
      CHECK="M4,12 L10,18 L20,6",
      GEAR="M9.3,3.8 L10,2 L14,2 L14.7,3.8 L17.3,5.3 L19.4,5.1 L21.5,8.7 L20.1,10.4 L20.1,13.6 L21.5,15.3 L19.4,18.9 L17.3,18.7 L14.7,20.2 L14,22 L10,22 L9.3,20.2 L6.7,18.7 L4.6,18.9 L2.5,15.3 L3.9,13.6 L3.9,10.4 L2.5,8.7 L4.6,5.1 L6.7,5.3 Z M15.4,12 A3.4,3.4 0 1,1 8.6,12 A3.4,3.4 0 0,1 15.4,12",
      TUNE="M3,7 H7 M13,7 H21 M3,17 H11 M17,17 H21 M13,7 A3,3 0 1,1 7,7 A3,3 0 0,1 13,7 M17,17 A3,3 0 1,1 11,17 A3,3 0 0,1 17,17",
      MIC="M9,5 A3,3 0 0,1 15,5 V11 A3,3 0 0,1 9,11 Z M5,10 V11 A7,7 0 0,0 19,11 V10 M12,18 V22",
      RIGHT="M9,5 L16,12 L9,19",LEFT="M15,5 L8,12 L15,19",
      PLUS="M4,12 H20 M12,4 V20",CROSS="M5,5 L19,19 M19,5 L5,19",
      FOLDER="M3,5 H10 L12,7 H21 V20 H3 Z",
      LINK="M9,14 L15,8 M8,9 L5,12 A5,5 0 0,0 12,19 L15,16 M9,8 L12,5 A5,5 0 0,1 19,12 L16,15",
      RECENT="M3,11 A9,9 0 1,1 6,19 M3,5 V11 H9 M12,7 V12 L16,15",
      AGAIN="M3,11 A9,9 0 1,1 6,19 M3,5 V11 H9";
    @Override public void onCreate(Bundle b){
        super.onCreate(b);
        app=(Luch)getApplication();
        applyTheme(TvTheme.from(app.prefs.getString("theme","")));
        DisplayMetrics dm=new DisplayMetrics();
        getWindowManager().getDefaultDisplay().getRealMetrics(dm);
        scale=Math.min(dm.widthPixels/960f,dm.heightPixels/540f);
        textFactor=Math.max(.96f,Math.min(1.30f,getResources().getConfiguration().fontScale));
        FrameLayout bounds=new FrameLayout(this);
        bounds.setBackgroundColor(INK);
        root=frame();
        bounds.addView(root,new FrameLayout.LayoutParams(u(960),u(540),Gravity.CENTER));
        setContentView(bounds);
        getWindow().setBackgroundDrawable(null);
        full();
    }
    void full(){
        getWindow().getDecorView().setSystemUiVisibility(5894);
    }
    @Override public void onWindowFocusChanged(boolean b){super.onWindowFocusChanged(b);if(b)full();}
    FrameLayout frame(){FrameLayout f=new FrameLayout(this); f.setClipChildren(false); f.setClipToPadding(false);return f;}
    int u(float v){return Math.round(v*scale);}
    void fitLabel(TextView view,int width){
        float actual=view.getPaint().measureText(view.getText().toString());
        if(actual>u(width))view.setTextSize(TypedValue.COMPLEX_UNIT_PX,Math.max(u(12),view.getTextSize()*u(width)/actual));
    }
    boolean gone(){return isDestroyed()||isFinishing();}
    private boolean buffering;
    private final Runnable releaseScreen=()->root.setKeepScreenOn(false);
    // Repeated buffer updates must not extend this deadline indefinitely.
    void playbackScreen(boolean playing,boolean waiting){
        boolean hold=playing&&waiting;
        if(hold&&buffering)return;
        buffering=hold;
        root.removeCallbacks(releaseScreen);
        root.setKeepScreenOn(playing);
        if(hold)root.postDelayed(releaseScreen,20000);
    }
    <T extends View>T put(FrameLayout f,T v,float x,float y,float w,float h){
        FrameLayout.LayoutParams params=new FrameLayout.LayoutParams(u(w),u(h));params.leftMargin=u(x);params.topMargin=u(y);
        f.addView(v,params);return v;
    }
    GradientDrawable box(int bg,int radius,int border,int stroke){
        GradientDrawable g=new GradientDrawable();g.setColor(bg);g.setCornerRadius(u(radius));
        if(border>0)g.setStroke(u(border),stroke);return g;
    }
    void wash(FrameLayout f,int w,int h,boolean vertical,int... colors){
        View v=put(f,new View(this),0,0,w,h);
        v.setBackground(new GradientDrawable(vertical?GradientDrawable.Orientation.TOP_BOTTOM:GradientDrawable.Orientation.LEFT_RIGHT,colors));
    }
    ImageView backdrop(FrameLayout f,int h){
        // A static dusk glow behind the still. No full-size placeholder bitmap
        // and no animation running while the network is idle.
        View sky=put(f,new View(this),0,0,960,h);
        GradientDrawable glow=new GradientDrawable();
        glow.setGradientType(GradientDrawable.RADIAL_GRADIENT);
        glow.setGradientCenter(.755f,.48f);
        glow.setGradientRadius(u(313));
        glow.setColors(new int[]{androidx.core.graphics.ColorUtils.blendARGB(INK,FOCUS_COLOR,.38f),MARKED,INK});
        sky.setBackground(glow);
        ImageView star=put(f,new ImageView(this),704,144,42,42);
        star.setImageResource(R.drawable.dusk);
        star.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        ImageView bg=put(f,new ImageView(this),0,0,960,h);bg.setScaleType(ImageView.ScaleType.CENTER_CROP);bg.setCropToPadding(true);
        wash(f,960,h,false,INK,alpha(INK,245),alpha(INK,221),alpha(INK,155),alpha(INK,23),alpha(INK,0),alpha(INK,22));
        wash(f,960,h,true,alpha(INK,243),alpha(INK,136),alpha(INK,0),alpha(INK,0),alpha(INK,6),alpha(INK,56),alpha(INK,176),INK);
        return bg;
    }
    void size(TextView t,float units){
        t.setTextSize(TypedValue.COMPLEX_UNIT_SP,units*scale*textFactor/getResources().getDisplayMetrics().scaledDensity);
    }
    TextView label(FrameLayout parent,String text,float x,float y,float w,float h,float sp,int color,int weight){
        TextView t=new TextView(this);t.setTypeface(weight==2?app.display:weight==1?app.bold:app.font);
        size(t,sp);t.setTextColor(color);t.setText(text);t.setGravity(Gravity.CENTER_VERTICAL|Gravity.START);
        t.setIncludeFontPadding(false);t.setEllipsize(TextUtils.TruncateAt.END);t.setMaxLines(1);
        t.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_AUTO);
        if(parent!=null)put(parent,t,x,y,w,h);
        return t;
    }
    TextView paragraph(FrameLayout p,String text,int x,int y,int w,int h,float sp,int n){
        TextView t=label(p,text,x,y,w,h,sp,MILK,0);
        int lines=Math.max(1,(int)((u(h)+u(3))/(t.getPaint().getFontSpacing()+u(3))));
        t.setMaxLines(Math.min(n,lines));t.setLineSpacing(u(3),1f);t.setGravity(Gravity.TOP|Gravity.START);return t;
    }
    final class Icon extends Drawable {
        final Path path;final Paint paint=new Paint(Paint.ANTI_ALIAS_FLAG);
        Icon(String d,int c,int dim,boolean fill){
            path=PathParser.createPathFromPathData(d);
            paint.setStyle(fill?Paint.Style.FILL:Paint.Style.STROKE);paint.setStrokeWidth(1.85f);
            paint.setStrokeCap(Paint.Cap.ROUND);paint.setStrokeJoin(Paint.Join.ROUND);paint.setColor(c);setBounds(0,0,u(dim),u(dim));
        }
        public void draw(Canvas c){Rect r=getBounds();c.save();c.translate(r.left,r.top);c.scale(r.width()/24f,r.height()/24f);c.drawPath(path,paint);c.restore();}
        public void setAlpha(int a){paint.setAlpha(a);}
        public void setColorFilter(ColorFilter f){paint.setColorFilter(f);}
        public int getOpacity(){return PixelFormat.TRANSLUCENT;}
    }
    static void key(View v,Runnable r){
        v.setFocusable(true);v.setFocusableInTouchMode(true);v.setClickable(true);
        v.setOnClickListener(clicked->r.run());v.setSoundEffectsEnabled(true);
    }
    void focus(View v){ if(v!=null){v.requestFocus();if(!v.hasFocus())v.post(()->{if(v.isShown())v.requestFocus();});}}
    static boolean arrow(int code){return code>=19&&code<=22;}
    void route(View v,View up, View down,View left,View right){
        v.setOnKeyListener((k,code,e)->{
            if(!arrow(code)||e.getAction()!=KeyEvent.ACTION_DOWN)return false;
            View dest=switch(code){case 19->up;case 20->down;case 21->left;default->right;};
            if(dest!=null)focus(dest);
            return true;
        });
    }
    void style(TextView v,String title,String icon,boolean selected,boolean on,boolean bare,boolean marked){
        boolean primary=selected&&PLAY.equals(icon);
        int c=on||primary?INK:selected?BEAM:bare&&!marked?MUTED:PAPER;
        v.setTextColor(c);
        v.setBackground(box(on?FOCUS_COLOR:primary?BEAM:bare?0:marked?MARKED:SOFT,8,on||bare||primary?0:1,0x1fffffff));
        if(icon!=null){
            Icon i=new Icon(icon,c,title.isEmpty()?20:17,icon.equals(PLAY)||icon.equals(Transport.PAUSE)||marked&&icon.equals(SAVE));
            if(title.isEmpty()){
                v.setBackground(new LayerDrawable(new Drawable[]{v.getBackground(), new InsetDrawable(i,(v.getLayoutParams().width-u(20))/2,(v.getLayoutParams().height-u(20))/2,(v.getLayoutParams().width-u(20))/2,(v.getLayoutParams().height-u(20))/2)}));
            }else {v.setCompoundDrawablePadding(u(7));v.setCompoundDrawables(i,null,null,null);}
        }
    }
    TextView action(FrameLayout p,String title,String icon,String desc,float x,float y,float w,float h,boolean bare,boolean selected,Runnable run){
        TextView b=label(p,title,x,y,w,h,bare?14:14.5f,PAPER,1);
        b.setGravity(Gravity.CENTER);
        if(!title.isEmpty()&&icon!=null){
            int pad=Math.max(u(7),(u(w)-u(24)-(int)b.getPaint().measureText(title))/2);
            b.setPadding(pad,0,Math.max(0,pad-u(3)),0);
        }
        key(b,run);b.setContentDescription(desc==null?title:desc);
        if(selected&&(bare||SAVE.equals(icon)||icon==null))b.setSelected(true);
        style(b,title,icon,selected,false,bare,selected);
        b.setOnFocusChangeListener((v,on)->{
            style(b,title,icon,selected,on,bare,selected);
            v.animate().scaleX(on?1.035f:1f).scaleY(on?1.035f:1f).setDuration(125).setInterpolator(new DecelerateInterpolator()).start();
        });
        return b;
    }
    TextView btn(FrameLayout p,String title,String icon,String desc,float x,float y,float w,Runnable run){
        return action(p,title,icon,desc,x,y,w,42,false,false,run);
    }
    void logo(FrameLayout p,int x,int y){
        ImageView mark=put(p,new ImageView(this),x,y+8,114,28);
        mark.setImageResource(R.drawable.vesper);
        mark.setContentDescription("Vesper");
    }
    TextView resultBar;
    void message(String text){
        if(gone())return;
        if(resultBar!=null)root.removeView(resultBar);
        TextView t=label(root,text,144,450,672,60,14.5f,PAPER,1);t.setMaxLines(2);t.setGravity(Gravity.CENTER);
        t.setBackground(box(alpha(SOFT,250),7,1,0x55ffffff));t.setPadding(u(16),0,u(16),0); t.setElevation(u(12));
        resultBar=t;t.announceForAccessibility(text);t.postDelayed(()->root.removeView(t),3600);
    }
}
