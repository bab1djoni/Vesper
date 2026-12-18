package tv.luch.cinema;

import android.view.*;
import android.widget.*;
import static tv.luch.cinema.Stage.*;

/** TV transport over the live HTML player. No timer runs while the controls are hidden. */
final class SiteTransport {
    private static final String CROP="M3,9 V4 H9 M15,4 H21 V9 M21,15 V20 H15 M9,20 H3 V15";
    private static final String FIT="M9,4 V9 H3 M21,9 H15 V4 M15,20 V15 H21 M3,15 H9 V20";
    private static final String DOWN="M12,4 V20 M5,13 L12,20 L19,13";
    private static final String CURSOR="M4,3 L21,11 L14,13 L19,19 L16,21 L11,15 L8,21 Z";
    private final SitePlayer a;
    private final FrameLayout panel;
    private final boolean basic;
    private final TextView play, state, time, seek, quality, fit, restart, pointer;
    private final TextView[] buttons;
    private final PlaybackRail rail;
    private final Runnable timeout=this::hide;
    private PlayerState current;
    private TextView lastButton;
    private int delay;

    SiteTransport(SitePlayer a,String name,Film film,boolean basic){
        this.a=a;this.basic=basic;
        panel=a.put(a.root,a.frame(),0,0,960,540);
        panel.setVisibility(View.GONE);
        if(basic){
            a.wash(panel,960,540,true,0xbd0d0b12,0x390d0b12,0x000d0b12,0x000d0b12,0x000d0b12,
                0x000d0b12,0x150d0b12,0xa50d0b12,0xb90d0b12,0x000d0b12,0x000d0b12);
            a.put(panel,new View(a),0,476,960,64).setBackgroundColor(0xff100f16);
        }else a.wash(panel,960,540,true,0xbd0d0b12,0x480d0b12,0x000d0b12,0x000d0b12,0x000d0b12,
            0x000d0b12,0x090d0b12,0x5c0d0b12,0xc50d0b12,0xe90d0b12,0xfa0d0b12);
        a.logo(panel,40,18);
        state=a.label(panel,"",175,21,450,38,14.4f,MILK,1);
        TextClock clock=a.put(panel,new TextClock(a),791,20,126,40);
        clock.setFormat24Hour("HH:mm");clock.setFormat12Hour("HH:mm");
        clock.setTypeface(a.app.bold);clock.setTextColor(PAPER);a.size(clock,16);
        clock.setGravity(Gravity.END|Gravity.CENTER_VERTICAL);

        String facts=film==null?"":film.year>0?Integer.toString(film.year):"";
        TextView title=a.label(panel,name,41,facts.isEmpty()?372:347,871,51,28,PAPER,2);
        title.setLetterSpacing(-.026f);
        float measured=title.getPaint().measureText(name);
        if(measured>a.u(860))a.size(title,Math.max(16,28*a.u(860)/measured));
        a.label(panel,facts,43,393,628,28,14.5f,MILK,1);
        time=a.label(panel,"",670,393,247,28,15,PAPER,1);
        time.setGravity(Gravity.END|Gravity.CENTER_VERTICAL);
        time.setFontFeatureSettings("tnum");
        rail=a.put(panel,new PlaybackRail(a),41,423,878,23);

        if(basic){time.setVisibility(View.GONE);rail.setVisibility(View.GONE);}
        play=button(43,165,this::primary);
        seek=a.label(panel,PlayerState.STEP,227,basic?481:460,basic?255:145,43,15,MILK,1);
        restart=button(221,140,this::secondary);
        quality=button(basic?494:373,basic?232:225,()->command("quality"));
        fit=button(610,145,()->command("crop"));
        fit.setVisibility(basic?View.GONE:View.VISIBLE);
        pointer=button(basic?737:767,basic?180:150,a::enterPointer);
        buttons=new TextView[]{play,restart,quality,fit,pointer};
        paint(quality,"Качество и озвучка",DOWN);
        paint(pointer,"Указатель",CURSOR);
        pointer.setContentDescription("Указатель. Чтобы вернуться к кнопкам, нажмите Назад");
        paint(restart,"С начала",AGAIN);
    }
    private TextView button(int x,int width,Runnable action){
        TextView t=a.label(panel,"",x,basic?481:460,width,43,14.5f,PAPER,1);
        t.setGravity(Gravity.CENTER);
        Stage.key(t,action);
        t.setOnFocusChangeListener((v,on)->{if(on)lastButton=t;style(t);});
        return t;
    }
    private void paint(TextView t,String text,String icon){
        if(text.contentEquals(t.getText())&&icon.equals(t.getTag()))return;
        t.setText(text);t.setTag(icon);
        a.size(t,14.5f);
        float width=t.getPaint().measureText(text);
        int room=t.getLayoutParams().width-a.u(34);
        if(width>room)a.size(t,14.5f*room/width);
        int pad=Math.max(a.u(5),(t.getLayoutParams().width-a.u(24)-(int)t.getPaint().measureText(text))/2);
        t.setPadding(pad,0,Math.max(1,pad-a.u(3)),0);
        style(t);
    }
    private void style(TextView t){
        if(t.getTag()!=null)a.style(t,t.getText().toString(),(String)t.getTag(),false,t.hasFocus(),false,false);
    }
    private boolean visible(){return panel.getVisibility()==View.VISIBLE;}
    private void schedule(){
        panel.removeCallbacks(timeout);
        if(current.started&&current.playing&&!current.waiting&&!current.menu)panel.postDelayed(timeout,3800);
    }
    private void show(){
        if(!visible()){
            if(basic)a.expanded(false);
            panel.animate().cancel();panel.setVisibility(View.VISIBLE);
            panel.setAlpha(.2f);panel.animate().alpha(1).setDuration(125).start();
            a.focus(play);
        }
        schedule();
    }
    private void hide(){
        panel.removeCallbacks(timeout);
        panel.setVisibility(View.GONE);
        if(basic)a.expanded(true);
        a.focus(a.playerView());
        a.send("sleep");
    }
    void suspend(){
        panel.removeCallbacks(timeout);panel.animate().cancel();
        panel.setVisibility(View.GONE);
    }
    void resume(){
        if(current==null||current.menu)return;
        show();update(current);a.focus(pointer);
    }
    void dispose(){
        panel.removeCallbacks(timeout);panel.animate().cancel();
        a.root.removeView(panel);
    }
    void requested(int steps){PlaybackRail.feedback(seek,steps*10000L,true);}
    void delay(int value){
        if(current!=null)update(current,value);
    }
    void update(PlayerState s,int value){
        boolean changed=delay!=value;
        if(delay>=2&&value<2&&restart.hasFocus())a.focus(play);
        delay=value;
        if(changed&&!s.menu&&!visible()&&current!=null)show();
        update(s);
    }
    private void update(PlayerState s){
        PlayerState old=current;
        current=s;
        if(s.menu){
            if(visible()){panel.removeCallbacks(timeout);panel.setVisibility(View.GONE);}
            return;
        }
        boolean history=s.resume>0&&!s.playing;
        if(old==null||old.menu||s.playing!=old.playing||s.waiting!=old.waiting||s.ended!=old.ended||s.stalled!=old.stalled||s.looking!=old.looking){
            show();
        }
        if(!visible())return;
        long pos=history?s.resume:s.displayPosition;
        rail.duration=s.duration;rail.position=pos;rail.loaded=s.buffered;rail.invalidate();
        time.setText(s.duration>0?Luch.time(pos)+"   /   "+Luch.time(s.duration):pos>0?Luch.time(pos):"");
        String status=s.looking?"Ищем подходящую дорожку…":s.stalled?"Перемотка затянулась. ОК — восстановить поток":s.recovering?"Возобновляем после перемотки…":
            s.retry?"Фильм ещё не запустился":delay>0?"Ждём ответ источника…":
            s.opening()?"Загружаем фильм…":
            s.ended?"Просмотр завершён":s.waiting?"Загрузка…":s.playing?"Сейчас идёт":
            history?"Продолжить с "+Luch.time(pos):s.started?"На паузе":"";
        if(s.width>0&&s.height>0&&s.started&&!s.stalled)status+="\u2003"+s.width+" × "+s.height;
        state.setText(status);
        if(s.looking)paint(play,"Отменить",BACK);
        else if(s.stalled)paint(play,"Восстановить",AGAIN);
        else if(delay>=2&&!s.playing)paint(play,"Повторить",AGAIN);
        else if(s.starting&&!s.playing)paint(play,"Запускаем…",PLAY);
        else paint(play,s.playing?"Пауза":s.ended?"Ещё раз":history||s.started?"Продолжить":s.opening()?"Запустить":"Смотреть",s.playing?Transport.PAUSE:PLAY);
        if(!basic)paint(fit,s.cover?"Вписать":"Заполнить",s.cover?FIT:CROP);
        if(delay>=2)paint(restart,"Назад",BACK);
        else paint(restart,"С начала",AGAIN);
        restart.setVisibility(history||delay>=2?View.VISIBLE:View.GONE);
        seek.setVisibility(s.started&&!history?View.VISIBLE:View.GONE);
        if(s.preview&&(old==null||!old.preview||old.seekDelta!=s.seekDelta))
            PlaybackRail.feedback(seek,s.seekDelta,false);
        quality.setVisibility(s.quality?View.VISIBLE:View.GONE);
        if(old!=null&&old.menu&&s.quality)a.focus(quality);
        else restoreFocus();
        if(basic)panel.postDelayed(this::restoreFocus,170);
    }
    private void restoreFocus(){
        if(panel.isShown()&&!panel.hasFocus())a.focus(lastButton!=null&&lastButton.isShown()?lastButton:play);
    }
    private void adjacent(int direction){
        int at=0;
        for(int i=0;i<buttons.length;i++)if(buttons[i].hasFocus()){at=i;break;}
        for(int i=at+direction;i>=0&&i<buttons.length;i+=direction){
            if(buttons[i].getVisibility()==View.VISIBLE){a.focus(buttons[i]);break;}
        }
    }
    private void primary(){
        if(current.looking){command("back");return;}
        if(delay>=2&&!current.playing&&!current.retry){a.retryOpening();return;}
        if(current.stalled && !visible()){show();update(current);a.focus(play);return;}
        command(current.stalled?"restore":"toggle");
    }
    private void secondary(){
        if(delay>=2)a.finish();
        else if(current.resume>0)command("restart");
    }
    private void command(String cmd){
        if(!current.menu){
            if(!visible()){show();update(current);}
            schedule();
            if("toggle".equals(cmd)||"play".equals(cmd)||"pause".equals(cmd)||"restart".equals(cmd))a.focus(play);
        }
        a.send(cmd);
        if(basic)panel.postDelayed(this::restoreFocus,220);
    }
    boolean key(int key,int repeat){
        PlayerState s=current;
        if(s==null)return false;
        boolean ok=key==23||key==66||key==160;
        boolean media=key==85||key==126||key==127||key==89||key==90;
        if(!ok&&!media&&!arrow(key)&&key!=4)return false;
        if(repeat>0&&(ok||key==4||key==85||key==126||key==127))return true;
        if(key==85||key==126||key==127){
            command(key==85?"toggle":key==126?"play":"pause");return true;
        }
        if(s.menu){
            if(repeat==0||repeat%3==0)command(switch(key){
                case 4->"back";case 19->"up";case 20->"down";case 21,89->"left";case 22,90->"right";default->"ok";
            });
            return true;
        }
        if(key==4){
            if(s.looking){command("back");return true;}
            if(visible()&&!play.hasFocus()){a.focus(play);schedule();}
            else if(visible()&&s.playing)hide();
            else a.finish();
            return true;
        }
        if(ok){
            if(!visible()||!panel.hasFocus()||play.hasFocus())primary();
            else if(restart.hasFocus())secondary();
            else if(quality.hasFocus())command("quality");
            else if(pointer.hasFocus())a.enterPointer();
            else command("crop");
            return true;
        }
        if(key==89||key==90||((key==21||key==22)&&(!visible()||!panel.hasFocus()||play.hasFocus())&&s.started&&s.resume==0)){
            if(repeat%3==0)command(key==21||key==89?"backward":"forward");
            return true;
        }
        if(!visible()){show();update(s);}
        schedule();a.send("wake");
        if(key==19)a.focus(play);
        else if(key==20)a.focus(s.quality?quality:basic?pointer:fit);
        else if(key==21||key==22)adjacent(key==21?-1:1);
        return true;
    }
}
