namespace Vesper;

// Injected into the video frame so the timeline uses the site's media clock and buffer.
internal static class SitePlayerControls
{
    internal const string Script = """
        const ui=document.createElement('div');
        ui.id='vesper-ui';
        style.textContent+=[
          '#vesper-ui{--beam:__THEME_ACCENT__;--pad:clamp(12px,2.4vw,36px);position:fixed;inset:0;z-index:2147483647;pointer-events:none;visibility:visible;color:white;font:500 15px/1.35 "Segoe UI",sans-serif;transition:opacity .18s ease}',
          '#vesper-ui *{box-sizing:border-box}',
          '#vesper-ui button,#vesper-ui input{pointer-events:auto;cursor:pointer;margin:0}',
          '#vesper-ui button{appearance:none;display:inline-flex;align-items:center;justify-content:center;flex:none;gap:8px;min-width:40px;height:40px;padding:0 8px;border:0;border-radius:10px;background:transparent;color:inherit;font:600 14px "Segoe UI",sans-serif}',
          '#vesper-ui button:hover{background:#ffffff26}',
          '#vesper-ui button:focus-visible,#vesper-ui input:focus-visible{outline:2px solid var(--beam);outline-offset:2px}',
          '#vesper-ui svg{width:24px;height:24px;flex:none;pointer-events:none;fill:none;stroke:currentColor;stroke-width:1.9;stroke-linecap:round;stroke-linejoin:round}',
          '#vesper-top,#vesper-row{display:flex;align-items:center;gap:8px}',
          '#vesper-top{padding:18px var(--pad) 50px;background:linear-gradient(#000b,transparent)}',
          '#vesper-title{flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;font-size:clamp(15px,1.55vw,22px);font-weight:600;text-shadow:0 1px 5px #0009}',
          '#vesper-status{display:none;position:absolute;left:50%;top:50%;transform:translate(-50%,-50%);padding:12px 18px;border-radius:12px;background:__THEME_INK__df;text-align:center}',
          '#vesper-bottom{position:absolute;inset:auto 0 0;padding:52px var(--pad) 18px;background:linear-gradient(transparent,#000a 48%,#000e)}',
          '#vesper-ui #vesper-play{width:44px;height:44px;border-radius:50%;background:#faf9f7;color:#151619;margin-right:4px}',
          '#vesper-ui #vesper-play:hover{background:var(--beam)}',
          '#vesper-ui #vesper-fullscreen{width:44px;height:44px;padding:0;margin-left:auto}',
          '#vesper-ui #vesper-options{background:#ffffff18;padding:0 12px;margin-left:auto}',
          '#vesper-ui #vesper-options:hover,#vesper-ui #vesper-options[aria-expanded=true]{background:#ffffff30}',
          '#vesper-time{font-variant-numeric:tabular-nums;white-space:nowrap;font-size:14px;margin-left:10px}',
          '#vesper-duration{color:#d3d3d6}',
          '#vesper-track{position:relative;margin:0 0 5px}',
          '#vesper-ui input[type=range]{appearance:none;display:block;width:100%;height:28px;padding:0;background:transparent;border:0;touch-action:none}',
          '#vesper-ui input[type=range]::-webkit-slider-runnable-track{height:5px;border-radius:4px;background:linear-gradient(to right,var(--beam) 0 var(--played),#ffffffa6 var(--played) var(--loaded),#ffffff4d var(--loaded) 100%)}',
          '#vesper-ui input[type=range]::-webkit-slider-thumb{appearance:none;width:14px;height:14px;margin-top:-4.5px;border-radius:50%;background:var(--beam);box-shadow:0 1px 4px #0007}',
          '#vesper-ui input[type=range]:hover::-webkit-slider-thumb{transform:scale(1.15)}',
          '#vesper-ui #vesper-volume{width:clamp(62px,8vw,116px);--loaded:var(--played)}',
          '#vesper-tip{position:absolute;bottom:32px;transform:translateX(-50%);background:__THEME_INK__ed;border-radius:7px;padding:5px 10px;font:600 13px "Segoe UI",sans-serif}',
          '#vesper-ui[aria-hidden=true] *{pointer-events:none!important}',
          '@media(max-width:820px){#vesper-options span{display:none}#vesper-ui #vesper-options{padding:0 8px}#vesper-row{gap:4px}}',
          '@media(max-width:570px){#vesper-ui #vesper-volume{display:none}#vesper-bottom{padding-bottom:10px}#vesper-time{font-size:12px;margin-left:0}#vesper-row{gap:0}}',
          '@media(max-width:420px){#vesper-ui #vesper-back,#vesper-ui #vesper-fwd{display:none}}'
        ].join('');
        ui.innerHTML='<div id="vesper-top"><span id="vesper-title"></span></div><div id="vesper-status" role="status"></div>'+
            '<div id="vesper-bottom"><div id="vesper-track"><output id="vesper-tip" hidden></output>'+
            '<input id="vesper-seek" type="range" min="0" step="0.1" value="0" aria-label="Позиция видео"></div>'+
            '<div id="vesper-row"><input id="vesper-volume" type="range" min="0" max="100" step="1" aria-label="Громкость">'+
            '<span id="vesper-time"><span id="vesper-now"></span><span id="vesper-duration"></span></span></div></div>';
        const find=id=>ui.querySelector('#vesper-'+id);
        find('title').textContent=__PLAYBACK_TITLE__;
        const row=find('row'),status=find('status'),seek=find('seek'),tip=find('tip'),volume=find('volume');
        const icon=body=>'<svg aria-hidden="true" viewBox="0 0 24 24">'+body+'</svg>';
        function mkbtn(id,body,title){
            const b=document.createElement('button');
            b.type='button';b.id=id;b.title=title;b.setAttribute('aria-label',title);
            b.innerHTML=icon(body);
            return b;
        }
        const close=mkbtn('vesper-close','<path d="M20 12H4m7-7-7 7 7 7"/>','Вернуться к описанию');
        find('top').prepend(close);
        const fullscreen=mkbtn('vesper-fullscreen','','');
        function setFullscreen(active){
            fullscreen.innerHTML=icon(active?'<path d="M4 9h5V4m6 0v5h5M4 15h5v5m6 0v-5h5"/>':
                '<path d="M9 4H4v5m11-5h5v5M4 15v5h5m11-5v5h-5"/>');
            fullscreen.title=active?'Выйти из полноэкранного режима (Esc)':'Во весь экран (F11)';
            fullscreen.setAttribute('aria-label',fullscreen.title);
        }
        setFullscreen(__FULLSCREEN__);
        const play=mkbtn('vesper-play','','Пауза (Пробел)');
        const skip=mirror=>'<path transform="'+(mirror?'translate(24 0) scale(-1 1)':'')+'" d="M4 9a9 9 0 1 1-.5 5M4 4v5h5"/>'+
            '<text x="12" y="15.7" fill="currentColor" stroke="none" text-anchor="middle" style="font:700 9px Segoe UI">10</text>';
        const back=mkbtn('vesper-back',skip(false),'Назад на 10 секунд');
        const fwd=mkbtn('vesper-fwd',skip(true),'Вперёд на 10 секунд');
        const mute=mkbtn('vesper-mute','','Выключить звук (M)');
        row.prepend(play,back,fwd,mute);
        row.append(fullscreen);
        document.documentElement.append(ui);
        function updatePlay(){
            const paused=video.paused;
            play.innerHTML=icon(paused?'<path fill="currentColor" d="M7 4.5L19 12 7 19.5Z"/>':
                '<path stroke-width="4" d="M8 5.5v13m8-13v13"/>');
            play.title=paused?'Продолжить (Пробел)':'Пауза (Пробел)';
            play.setAttribute('aria-label',play.title);
        }
        function updateVolume(){
            const silent=video.muted || !video.volume;
            volume.value=silent?0:Math.round(video.volume*100);
            volume.style.setProperty('--played',volume.value+'%');
            volume.title=volume.value+'%';
            mute.title=silent?'Включить звук (M)':'Выключить звук (M)';
            mute.setAttribute('aria-label',mute.title);
            mute.innerHTML=icon('<path d="M3 9h4l5-4v14l-5-4H3Z"/>'+(silent?
                '<path d="m16 9 6 6m-6 0 6-6"/>':'<path d="M16 8a6 6 0 0 1 0 8m3-11a10 10 0 0 1 0 14"/>'));
        }
        function applyUserVolume(){
            if(handoff){
                handoff.volume=video.volume;
                handoff.muted=video.muted;
            }
            updateVolume();show();
        }
        mute.onclick=()=>{
            if(!video.volume){video.volume=.5;video.muted=false;}
            else video.muted=!video.muted;
            applyUserVolume();
        };
        volume.oninput=()=>{
            video.volume=Number(volume.value)/100;
            video.muted=false;
            applyUserVolume();
        };
        function adjustVolume(step){
            volume.value=Number(volume.value)+step;
            volume.oninput();
        }
        video.addEventListener('volumechange',updateVolume);
        updateVolume();
        let scrubbing=false;
        function updateTime(){
            const dur=Number.isFinite(video.duration)?video.duration:0;
            const pos=scrubbing?Number(seek.value):seekArmed?seekTarget:video.currentTime||0;
            seek.disabled=dur<=0;
            if(!scrubbing){seek.max=dur;seek.value=pos;}
            let loaded=pos;
            const ranges=video.buffered;
            for(let i=0;i<ranges.length;i++){
                if(ranges.start(i)<=pos && pos<=ranges.end(i)){loaded=ranges.end(i);break;}
            }
            const percent=t=>(dur?Math.min(100,t/dur*100):0)+'%';
            seek.style.setProperty('--played',percent(pos));
            seek.style.setProperty('--loaded',percent(loaded));
            find('now').textContent=fmt(pos*1000);
            find('duration').textContent=' / '+(dur?fmt(dur*1000):'--:--');
            seek.setAttribute('aria-valuetext',find('time').textContent);
        }
        function preview(fraction){
            if(seek.disabled)return;
            fraction=Math.min(1,Math.max(0,fraction));
            tip.textContent=fmt(Math.round(fraction*Number(seek.max)*1000));
            tip.style.left='clamp(42px,'+fraction*100+'%,calc(100% - 42px))';
            tip.hidden=false;
        }
        seek.onpointermove=e=>{
            const rect=seek.getBoundingClientRect();
            preview(scrubbing?seek.value/seek.max:(e.clientX-rect.left-7)/(rect.width-14));
        };
        seek.onpointerleave=()=>{if(!scrubbing)tip.hidden=true;};
        seek.oninput=()=>{
            stopHandoff();
            clearTimeout(seekTimer);seekTimer=null;seekArmed=false;
            scrubbing=true;preview(seek.value/seek.max);updateTime();show();
        };
        seek.onchange=()=>{
            scrubbing=false;tip.hidden=true;
            if(!seek.disabled)video.currentTime=Number(seek.value);
            updateTime();show();
        };
        seek.onpointercancel=()=>{scrubbing=false;tip.hidden=true;updateTime();show();};
        ui.addEventListener('focusin',()=>show());
        video.addEventListener('progress',updateTime);
        video.addEventListener('durationchange',updateTime);
        """;
}
