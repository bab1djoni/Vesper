(function(allowed){
    function originOf(frame){
        try {return new URL(frame.src,location.href).origin;}catch(_){return '';}
    }
    function findFrame(){
        var frames=document.querySelectorAll('iframe[src]'), first=null;
        for(var i=0;i<frames.length;++i){
            var frame=frames[i];
            if(allowed.indexOf(originOf(frame))<0)continue;
            if(frame.id==='z-iframe')return frame;
            if(!first)first=frame;
        }
        return first;
    }
    var f=findFrame();
    if(!f||!document.body)return false;
    var origin=originOf(f);
    document.documentElement.style.overflow='hidden';
    document.body.style.overflow='hidden';
    f.style.cssText='position:fixed!important;top:0!important;left:0!important;width:100vw!important;height:100vh!important;max-width:none!important;max-height:none!important;margin:0!important;border:0!important;z-index:2147483646!important';
    window.scrollTo(0,0);
    if(Math.abs(f.getBoundingClientRect().top)>2)f.scrollIntoView();
    function send(data){
        if(f.isConnected && originOf(f)===origin)f.contentWindow.postMessage(data,origin);
    }
    window.vesperDismiss=function(){send({type:'outside_click'});};
    var loaded=false;
    function attach(){
        if(loaded && window.vesperEvents)window.vesperEvents.postMessage('frame_changed');
        loaded=true;
        send('vesper:controls');
    }
    function receive(e){
        if(!window.vesperEvents || e.source!==f.contentWindow ||
            !f.isConnected || e.origin!==origin || originOf(f)!==origin)return;
        var m=e.data;
        if(typeof m==='string'){try{m=JSON.parse(m);}catch(_){return;}}
        if(m && ['player_ready','video_started','video_paused','video_ended'].indexOf(m.type)>=0)
            window.vesperEvents.postMessage(m.type);
    }
    window.addEventListener('message',receive);
    f.addEventListener('load',attach);
    if(window.vesperEvents){
        var observer=new MutationObserver(function(){
            if(f.isConnected && originOf(f)===origin && findFrame()===f)return;
            observer.disconnect();
            window.removeEventListener('message',receive);
            f.removeEventListener('load',attach);
            window.vesperEvents.postMessage('frame_replaced');
        });
        observer.observe(document,{subtree:true,childList:true,attributes:true,attributeFilter:['src']});
    }
    send('vesper:controls');
    return true;
})
