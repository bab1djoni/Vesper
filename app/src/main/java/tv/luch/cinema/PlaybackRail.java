package tv.luch.cinema;

import android.graphics.Canvas;
import android.graphics.Paint;
import android.view.View;
import android.widget.TextView;
import static tv.luch.cinema.Stage.BEAM;

/** Shared full, buffered and played portions, in milliseconds. */
final class PlaybackRail extends View {
    // The label is transient. It never writes to the playback clock or history.
    static void feedback(TextView label,long delta,boolean command){
        if(label.getTag() instanceof Runnable previous)label.removeCallbacks(previous);
        label.setText(PlayerState.seekLabel(delta,command));
        label.setTextColor(delta==0?Stage.MILK:BEAM);
        if(delta==0){label.setTag(null);return;}
        Runnable reset=()->feedback(label,0,false);
        label.setTag(reset);
        label.postDelayed(reset,command?2800:1100);
    }
    private final Stage a;
    final Paint paint=new Paint(Paint.ANTI_ALIAS_FLAG);
    long position,duration,loaded;
    PlaybackRail(Stage a){super(a);this.a=a;paint.setStrokeCap(Paint.Cap.ROUND);}
    protected void onDraw(Canvas c){
        float y=getHeight()/2f,left=a.u(3),w=getWidth()-left*2;
        paint.setStrokeWidth(a.u(3.2f));paint.setColor(0x54ffffff);
        c.drawLine(left,y,left+w,y,paint);
        if(duration<=0)return;
        float x=left+w*Math.min(1f,position/(float)duration);
        paint.setColor(0xa6ffffff);c.drawLine(left,y,left+w*Math.min(1f,loaded/(float)duration),y,paint);
        paint.setColor(BEAM);c.drawLine(left,y,x,y,paint);
        c.drawCircle(x,y,a.u(5.1f),paint);
    }
}
