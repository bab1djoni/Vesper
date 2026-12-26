// Offline checks for the packaged player script. Run with node --test on this file.
const test = require('node:test');
const assert = require('node:assert/strict');
const vm = require('node:vm');
const fs = require('node:fs');
const path = require('node:path');
const script = fs.readFileSync(path.resolve(__dirname, '../../main/assets/vesper-player.js'), 'utf8');

function fixture(browser={}) {
    let active, frame, observer, loadingObserver;
    const listeners = {}, messages = [], parent = {}, writes = [], timers = new Map();
    let clock=0, id=0;
    function advance(ms) {
        const end=clock+ms;
        for (;;) {
            const next=[...timers.values()].sort((a,b)=>a.at-b.at)[0];
            if (!next || next.at>end) break;
            timers.delete(next.id);
            clock=next.at;
            next.fn();
        }
        clock=end;
    }
    function element(textContent='', selected=false) {
        const attrs = new Map();
        return {
            textContent, isConnected: true, classList: {contains: () => false},
            matches: selector => selector.includes('-active') && selected,
            setAttribute: (key,value) => attrs.set(key,value), getAttribute: key => attrs.get(key),
            hasAttribute: key => attrs.has(key), removeAttribute: key => attrs.delete(key),
            toggleAttribute: key => attrs.has(key)?attrs.delete(key):attrs.set(key,''),
            removeEventListener(type) {delete listeners[type];},
            focus() {active=this;}, scrollIntoView() {}, closest: () => null,
            click() {}, remove() {}, addEventListener(type, fn) {listeners[type]=fn;}
        };
    }
    const root=element(), popup=element(), show=element(), player=element(), close=element();
    player.classList.contains=key=>key==='vjs-content-not-ready' && browser.loading;
    const tabs=[element('1080'),element('720',true)], rows=[element('Дубляж'),element('Дубляж',true)];
    const video=Object.assign(element(),{paused:true, currentTime:50, readyState:4,querySelector:()=>null,
        videoWidth:1280,videoHeight:720,ended:false,seeking:false,duration:900,buffered:{length:0}},browser.media);
    show.click=()=>{video.paused=!video.paused;};
    let time=video.currentTime;
    Object.defineProperty(video,'currentTime',{get:()=>time,set:value=>{
        writes.push({value,overlap:video.seeking});
        time=value;video.seeking=true;video.readyState=2;
    }});
    const step = delta => ({...element(),click(){video.currentTime+=delta;}});
    const buttons={'.vjs-forward-button':step(10),'.vjs-rewind-button':step(-10),
        '.vjs-play-control':show,'.vjs-quality-button':element(),'.vjs-control-bar':element()};
    popup.querySelector = s => s.includes('closeBtn') ? close : null;
    popup.querySelectorAll = s => s.includes('quality-option') ? tabs : rows;
    player.querySelector = s => s==='video' ? video : buttons[s] || null;
    const document = {documentElement:root, createElement:()=>element(),head:{appendChild(){}},
        querySelector:s=>s==='.video-js' ? player : s.includes('settings-popup') ? popup : buttons[s] || null};
    const port={postMessage:s=>messages.push(s.startsWith('{')?JSON.parse(s):s)};
    const window=Object.assign(element(),{parent,vesperControls:port,removeEventListener(){}});
    vm.runInNewContext(script+'("",'+!!browser.preferDash+')',{...browser,document,window,top:parent,parent,
        requestAnimationFrame(fn){frame=fn;return 1;},cancelAnimationFrame(){},
        setTimeout(fn,delay){timers.set(++id,{id,fn,at:clock+delay});return id;},clearTimeout(i){timers.delete(i);},
        MutationObserver:class {
            constructor(fn){this.fn=fn;}
            observe(node){if(node===document)loadingObserver=this.fn;else observer=this.fn;}
            disconnect(){if(loadingObserver===this.fn)loadingObserver=null;}
        }
    });
    listeners.message({origin:'https://w1.z\u006fna.im',source:parent,data:'vesper:controls'});
    return {root,video,document,popup,tabs,rows,buttons,active:()=>active,messages,change:()=>observer(),advance,writes,
        loaded(){browser.loading=false;loadingObserver?.();},
        setTime(t){time=t;}, leave(){listeners.pagehide();},
        send:data=>port.onmessage({data}), media(type){listeners[type]({type});if(frame){frame();frame=null;}}};
}

test('a late player still receives one seek after a minute of startup, unless the viewer left',()=>{
    for (const leave of [true,false]){
        const f=fixture({loading:true});
        f.advance(65000);
        assert.equal(f.messages.length,0);
        if (leave) f.leave();
        f.loaded();
        if (leave){assert.equal(f.messages.length,0);continue;}
        f.video.paused=false;f.media('playing');
        for(let i=0;i<5;i++){f.send('forward');f.advance(125);}
        f.advance(500);
        assert.deepEqual(f.writes,[{value:100,overlap:false}]);
    }
});

test('opening a paused player with a remembered position is not playback', () => {
    const f=fixture();
    assert.equal(f.messages.at(-1).started,false);
    f.video.paused=false;
    f.media('playing');
    assert.equal(f.messages.at(-1).started,true);
    f.send('sleep');
    f.setTime(60);
    f.media('timeupdate');
    assert.equal(f.messages.at(-1).position,60000);
    const n=f.messages.length;
    f.setTime(61);f.media('timeupdate');
    assert.equal(f.messages.length,n);
    f.video.paused=true;f.media('pause');
    assert.equal(f.messages.at(-1).position,61000);
});

function movie(browser) {
    const f=fixture(browser);
    f.setTime(400); f.video.paused=false; f.media('playing');
    return f;
}
for (const [keys,target] of [['>>>>>',450],['<<<<<',350],['>>><<',410],['<',390],['><',400]]) {
    test('rapid '+keys+' from 400s submits only the final seek',()=>{
        const f=movie();
        for(const key of keys){
            f.send(key==='>'?'forward':'backward'); f.advance(135);
            f.media('timeupdate');
        }
        assert.equal(f.messages.at(-1).origin,400000);
        assert.equal(f.messages.at(-1).preview-f.messages.at(-1).origin,(target-400)*1000);
        f.advance(400);
        assert.deepEqual(f.writes,target===400?[]:[{value:target,overlap:false}]);
        if(target===400)return;
        f.media('waiting');assert.equal(f.messages.at(-1).waiting,true);
        f.video.seeking=false;f.video.readyState=4;f.media('seeked');f.media('playing');
        f.setTime(target+1);f.media('timeupdate');
        assert.equal(f.messages.at(-1).waiting,false);
        assert.equal(f.messages.at(-1).position,(target+1)*1000);
    });
}

function streaming() {
    const store=new Map();
    const browser={
        sessionStorage:{getItem:k=>store.get(k),setItem:(k,v)=>store.set(k,v),removeItem:k=>store.delete(k)},
        location:{pathname:'/movie',reload(){browser.reloads++;}},
        performance:{getEntriesByType:()=>[{type:'reload'}]},
        media:{currentSrc:'blob:video',buffered:{length:1,start:()=>380,end:()=>468}},
        reloads:0
    };
    return browser;
}

test('CHiQ Restore selects the exact DASH twin once without retrying the seek or opening a new frame',()=>{
    const browser=streaming();
    browser.preferDash=true;
    const f=movie(browser);
    f.rows[1].textContent='Studio (18+)32 DASH (AV1)';
    f.rows[0].textContent='Studio (18+)32 DASH';
    let picks=0;
    f.rows[0].click=()=>picks++;
    f.send('quality');
    assert.equal(f.rows[0].hasAttribute('data-v-compatible'),true);
    f.send('back');
    f.send('forward'); f.advance(4500);
    assert.equal(f.messages.at(-1).stalled,true);
    f.advance(900000);
    assert.deepEqual(f.writes.map(w=>w.value),[410]);
    assert.equal(picks,0);
    f.send('restore'); f.send('restore'); f.advance(180);
    assert.equal(picks,1);
    assert.equal(browser.reloads,0);
    f.video.currentSrc='blob:other';
    f.media('emptied');
    f.video.readyState=4; f.video.seeking=false; f.media('playing');
    assert.equal(f.messages.at(-1).recovering,undefined);
    assert.equal(f.messages.at(-1).stalled,undefined);
});

test('CHiQ waits for a delayed track list and cancels that choice on pause',()=>{
    for (const pause of [false,true]) {
        const browser=streaming();
        browser.preferDash=true;
        const f=movie(browser);
        const [other,selected]=f.rows.splice(0);
        selected.textContent='Original 32 DASH (AV1)';
        other.textContent='Original 32 DASH';
        let picks=0;
        other.click=()=>picks++;
        f.send('forward');f.advance(4500);f.send('restore');f.advance(500);
        if(pause) f.send('pause');
        f.rows.push(selected,other);f.change();f.advance(3000);
        assert.equal(picks,pause?0:1);
        assert.equal(browser.reloads,0);
    }
});

for (const mode of ['unmatched','ambiguous','disabled','alreadyDash','paused','changed']) {
    test('CHiQ Restore avoids an unsafe stream choice: '+mode,()=>{
        const browser=streaming();
        browser.preferDash=true;
        const f=movie(browser);
        f.rows[1].textContent=mode==='alreadyDash'?'Studio32 DASH':'Studio32 DASH (AV1)';
        f.rows[0].textContent=mode==='unmatched'?'Studio (18+)32 DASH':'Studio32 DASH';
        let picks=0;
        f.rows[0].click=()=>picks++;
        if(mode==='ambiguous') f.rows.push({...f.rows[0]});
        if(mode==='disabled') f.rows[0].disabled=true;
        f.send('forward');f.advance(6000);
        if(mode==='paused'){f.video.paused=true;f.media('pause');}
        if(mode==='changed')f.video.currentSrc='blob:new';
        f.send('restore');
        assert.equal(browser.reloads,0);
        f.advance(2600);
        assert.equal(picks,0);
        assert.equal(browser.reloads,['paused','changed'].includes(mode)?0:1);
    });
}

test('only explicit Restore rebuilds a stalled stream, once at the last requested position',()=>{
    const browser=streaming(), f=movie(browser);
    f.send('crop');
    f.send('forward');f.advance(400);f.video.readyState=1;f.media('waiting');
    f.send('forward');f.send('forward');f.send('backward');
    f.advance(900000);
    assert.equal(browser.reloads,0);
    assert.equal(f.messages.at(-1).stalled,true);
    assert.deepEqual(f.writes.map(w=>w.value),[410,420,420.1]);
    f.send('restore');f.send('restore');
    assert.equal(browser.reloads,1);
    assert.equal(f.messages.at(-1).recovering,true);
    f.leave();
    browser.media.currentSrc='blob:fresh';
    browser.media.readyState=0;
    const resumed=fixture(browser);
    assert.equal(resumed.video.paused,true);
    resumed.video.readyState=1;resumed.setTime(400);resumed.media('loadedmetadata');
    assert.equal(resumed.video.paused,false);
    assert.equal(resumed.root.hasAttribute('data-v-crop'),true);
    assert.deepEqual(resumed.writes.map(w=>w.value),[420]);
    resumed.advance(31000);
    assert.equal(browser.reloads,1);
    resumed.video.seeking=false;resumed.video.readyState=4;resumed.media('playing');
    assert.equal(resumed.messages.at(-1).recovering,undefined);
    browser.media.readyState=4;
    assert.equal(fixture(browser).video.paused,true);
});

test('play after a pause never reloads a stalled stream without explicit Restore',()=>{
    const browser=streaming(), f=movie(browser);
    f.send('forward');f.advance(400);f.send('pause');f.media('pause');f.advance(30000);
    assert.equal(browser.reloads,0);
    assert.equal(f.video.paused,true);
    f.send('play');f.media('play');f.advance(13000);
    assert.equal(browser.reloads,0);
    f.send('restore');
    assert.equal(browser.reloads,1);
    const resumed=fixture(browser);
    assert.equal(resumed.video.currentTime,410);
    assert.equal(resumed.video.paused,false);
});

test('a network wait never repeats a seek and a late frame cancels recovery',()=>{
    for (const ready of [true,false]){
        const browser=streaming(), f=movie(browser);
        f.video.buffered={length:0};f.send('backward');f.advance(6000);
        assert.equal(browser.reloads,0);
        if (ready) {
            f.video.seeking=false;f.video.readyState=4;f.setTime(391);f.media('timeupdate');
        }
        f.advance(3000);
        assert.equal(browser.reloads,0);
        assert.deepEqual(f.writes.map(w=>w.value),[390]);
        assert.equal(!!f.messages.at(-1).stalled,!ready);
        f.video.seeking=false;f.video.readyState=4;f.setTime(392);f.media('timeupdate');
        f.send('restore');
        assert.equal(browser.reloads,0);
        assert.equal(f.messages.at(-1).stalled,undefined);
    }
});

test('recovery cannot start another movie, a new navigation or a hidden frame',()=>{
    for (const mode of ['path','duration','navigation','hidden','leave','storage']){
        const browser=streaming(), f=movie(browser);
        f.send('forward');f.advance(400);
        if(mode==='hidden') f.document.hidden=true;
        if(mode==='leave') f.leave();
        if(mode==='storage') browser.sessionStorage.setItem=()=>{throw Error('disabled');};
        f.advance(15000);
        if(mode!=='leave') f.send('restore');
        if(mode==='path') browser.location.pathname='/other';
        if(mode==='duration') browser.media.duration=1400;
        if(mode==='navigation') browser.performance.getEntriesByType=()=>[{type:'navigate'}];
        const next=fixture(browser);
        assert.equal(next.video.paused,true);
        assert.deepEqual(next.writes,[]);
    }
});

function firstScreen(media={}) {
    const f=fixture({media:{paused:true,currentTime:0,readyState:0,duration:NaN,currentSrc:'',src:'',...media}});
    const clicks=[];
    const button=name=>({...f.buttons['.vjs-play-control'],getClientRects:()=>[{}],click:()=>clicks.push(name)});
    f.buttons['.custom-big-play-button']=button('start');
    f.buttons['.vjs-play-control']=button('bar');
    return {...f,clicks,button};
}

test('an episode without a source needs one explicit first-screen click, even on repeated OK',()=>{
    for(const key of ['play','toggle']){
        const f=firstScreen();
        f.send('wake'); f.send('pause'); f.advance(30000);
        assert.deepEqual(f.clicks,[]);
        f.send(key); f.send(key); f.advance(21000);
        assert.deepEqual(f.clicks,['start']);
        f.send(key);
        assert.deepEqual(f.clicks,['start','start']);
    }
    const f=firstScreen();
    f.send('toggle');
    f.video.paused=false; f.media('play');
    f.send('toggle');
    assert.deepEqual(f.clicks,['start']);
    f.send('pause');
    assert.deepEqual(f.clicks,['start','bar']);
});

test('first-screen play preserves continue, restart, and normal controls for an attached source',()=>{
    for(const [key,expected] of [['toggle','continue'],['restart','restart']]){
        const f=firstScreen();
        for(const action of ['continue','restart'])f.buttons['.vjs-first-screen-'+action+'-button']=f.button(action);
        f.send(key);
        assert.deepEqual(f.clicks,[expected]);
    }
    for(const media of [{src:'movie.mp4'},{currentSrc:'blob:film'},{srcObject:{}},
        {querySelector:s=>s==='source[src]'?{}:null},{readyState:1},{currentTime:42},{seeking:true}]){
        const f=firstScreen(media);
        f.send('play');
        assert.deepEqual(f.clicks,['bar']);
    }
    const f=firstScreen({paused:false});
    f.media('playing');f.send('pause');f.video.paused=true;f.media('pause');f.send('play');
    assert.deepEqual(f.clicks,['bar','bar']);
});

test('a missing source never starts an ad or an errored player',()=>{
    for(const marker of ['vjs-ad-playing','vast-ad-playing','vjs-error','error']){
        const f=firstScreen();
        if(marker==='error')f.video.error={code:4};
        else {
            const query=f.document.querySelector;
            f.document.querySelector=selector=>selector.includes('.'+marker)?{}:query(selector);
        }
        f.send('play');
        assert.deepEqual(f.clicks,[],marker);
    }
});

test('play taps while the site is still opening only reach its start button once',()=>{
    const f=fixture({media:{readyState:0}});
    let clicks=0;
    f.document.querySelector('.video-js').querySelector('.vjs-play-control').click=()=>clicks++;
    for(let i=0;i<6;i++) f.send('play');
    assert.equal(clicks,1);
});

test('a single buffered retry can resume playback without opening a new stream',()=>{
    const browser=streaming(), f=movie(browser);
    f.send('forward');f.advance(400);f.media('waiting');
    f.advance(7000);f.send('restore');
    assert.equal(browser.reloads,0);
    assert.equal(f.writes.length,1);
    f.advance(1500);
    assert.deepEqual(f.writes.map(w=>w.value),[410,410.1]);
    f.video.seeking=false;f.video.readyState=4;f.media('playing');
    f.setTime(410.6);f.media('timeupdate');f.advance(30000);
    assert.equal(browser.reloads,0);
    assert.equal(f.messages.at(-1).stalled,undefined);
});

test('a late clock sample never resets the target and seeked alone does not mean ready',()=>{
    const f=movie();
    f.send('forward');f.advance(350);
    f.setTime(400);f.media('waiting');f.send('forward');
    f.send('backward');f.send('forward');f.advance(600);
    assert.equal(f.messages.at(-1).preview,420000);
    assert.equal(f.writes.length,1);
    f.video.seeking=false;f.media('seeked');
    assert.equal(f.writes.length,1);
    f.video.readyState=4;f.media('canplay');
    assert.deepEqual(f.writes.at(-1),{value:420,overlap:false});
    assert.equal(f.writes.length,2);
});

test('one bounded retry on a stalled seek, none on pause or normal playback',()=>{
    for (const outcome of ['stalled','paused','playing']) {
        const f=movie();
        f.send('forward');f.advance(350);f.media('waiting');
        if(outcome==='paused'){f.video.paused=true;f.media('pause');}
        if(outcome==='playing'){
            f.video.seeking=false;f.video.readyState=4;f.media('playing');
            f.setTime(411);f.media('timeupdate');
        }
        f.advance(30000);
        assert.deepEqual(f.writes.map(w=>w.value),outcome==='stalled'?[410,410]:[410]);
    }
});

for(const mode of ['quality','pointer'])test(mode+' keeps all pending remote steps',()=>{
    const f=movie();
    for(let i=0;i<5;i++){f.send('forward');f.advance(140);}
    f.send(mode);f.advance(350);
    assert.deepEqual(f.writes,[{value:450,overlap:false}]);
});

for(const interval of [320,500,700])test('no competing seeks at '+interval+' ms',()=>{
    const f=movie();
    for(let i=0;i<5;i++){f.send('forward');f.advance(interval);}
    f.advance(3000);
    assert.deepEqual(f.writes,[{value:410,overlap:false}]);
    f.video.seeking=false;f.video.readyState=3;f.media('canplay');
    assert.deepEqual(f.writes[1],{value:450,overlap:false});
});

test('only the final destination can recover a stuck first jump',()=>{
    const f=movie();
    f.send('forward');f.advance(400);f.send('backward');f.send('backward');
    f.advance(30000);
    assert.deepEqual(f.writes.map(w=>w.value),[410,390]);
});

test('ready without motion does not stop recovery, a moving frame does',()=>{
    for(const mode of ['stale','waiting','frame','replaced']){
        const f=movie();
        let next;
        f.video.requestVideoFrameCallback=fn=>{next=(...args)=>{next=null;fn(...args);};return 1;};
        f.video.cancelVideoFrameCallback=()=>{next=null;};
        f.send('forward');f.advance(350);
        f.video.seeking=false;f.video.readyState=4;f.media('canplay');
        if(mode==='stale')f.setTime(400);
        if(mode==='replaced')f.video.currentSrc='another';
        if(mode==='frame'){next(0,{mediaTime:410});next(1,{mediaTime:410.12});}
        f.video.readyState=2;f.media('waiting');f.advance(30000);
        assert.deepEqual(f.writes.map(w=>w.value),['frame','replaced'].includes(mode)?[410]:[410,410]);
        assert.ok(!next);
    }
});

test('pause is preserved, boundaries are clamped, pending work dies with its movie',()=>{
    const f=movie();
    f.video.paused=true;f.media('pause');f.setTime(4);
    f.send('backward');f.advance(400);
    assert.equal(f.video.currentTime,0);
    assert.equal(f.video.paused,true);
    for (const action of ['leave','replace','end','commit']) {
        const g=movie();
        g.setTime(899);g.send('forward');
        if(action==='leave')g.leave();
        if(action==='replace')g.video.currentSrc='new';
        if(action==='end')g.media('ended');
        g.advance(400);
        assert.deepEqual(g.writes.map(w=>w.value),action==='commit'?[899.5]:[]);
    }
});

test('pointer retains a live channel, returning to the panel without reopening the movie', () => {
    const f=fixture();
    f.send('pointer');
    assert.equal(f.root.hasAttribute('data-vesper'),false);
    f.send('panel');
    assert.equal(f.root.hasAttribute('data-vesper'),true);
    assert.equal(f.messages.at(-1).position,50000);
});

test('drawer keeps the active choice distinct from focus and labels identical tracks', () => {
    const f=fixture();
    f.send('quality');
    assert.equal(f.active(),f.tabs[1]);
    assert.equal(f.rows[1].getAttribute('aria-pressed'),'true');
    assert.equal(f.rows[0].getAttribute('aria-pressed'),'false');
    assert.equal(f.rows[1].getAttribute('data-v-choice'),'2');
    assert.match(f.popup.getAttribute('data-v-caption'),/Дубляж № 2/);
    assert.notEqual(f.rows[1].getAttribute('aria-label'),f.rows[0].getAttribute('aria-label'));
    f.send('down');
    assert.equal(f.active(),f.rows[1]);
    f.send('up');
    assert.equal(f.active(),f.rows[0]);
    assert.equal(f.rows[1].getAttribute('aria-pressed'),'true');
    f.send('ok');
    assert.equal(f.messages.at(-1).menu,false);
    f.send('quality');
    f.send('back');
    assert.equal(f.messages.at(-1).menu,false);
});

function tvCase() {
    const b = streaming();
    b.preferDash = true;
    const f = movie(b);
    f.send('forward');
    f.advance(300);
    f.media('waiting');
    return {f,b};
}

test('CHiQ: two real clock updates after late decoding should clear the recovery prompt', () => {
    const {f}=tvCase();
    f.advance(4300);
    assert.equal(f.messages.at(-1).stalled,true);
    f.video.readyState=4;
    f.video.seeking=false;
    f.setTime(415.2);
    f.media('seeked');
    f.media('playing');
    f.media('timeupdate');
    f.advance(1000);
    f.setTime(416.2); f.media('timeupdate');
    const s=f.messages.at(-1);
    console.log('Late clock',JSON.stringify({position:s.position,waiting:s.waiting,stalled:s.stalled}));
    assert.equal(s.waiting,false);
});

test('CHiQ: a partially loaded list should not immediately reload the whole player on Restore', () => {
    const {f,b}=tvCase();
    const twin=f.rows.shift();
    f.rows[0].textContent='Studio 32 DASH (AV1)';
    twin.textContent='Studio 32 DASH';
    let clicks=0;
    twin.click=()=>clicks++;
    f.advance(4200);
    f.send('restore');
    f.advance(350);
    f.rows.push(twin);
    if (!b.reloads) f.change();
    f.advance(2600);
    console.log('Partial list',JSON.stringify({reloads:b.reloads,clicks}));
    assert.deepEqual({reloads:b.reloads,clicks},{reloads:0,clicks:1});
});

test('CHiQ: the player must not receive new start commands while already waiting for metadata', () => {
    const browser={media:{readyState:0,networkState:2,duration:NaN}};
    let wall=10000;
    browser.Date={now:()=>wall};
    const f=fixture(browser);
    let starts=0;
    f.document.querySelector('.video-js').querySelector('.vjs-play-control').click=()=>starts++;
    for(let i=0;i<12;i++){
        f.send('toggle');
        wall+=1000;
        f.advance(1000);
    }
    console.log('Start commands in 12s',starts);
    assert.equal(starts,1);
});

test('CHiQ: pause while a seek is stuck should keep the time marked as unverified', () => {
    const {f}=tvCase();
    f.advance(4100);
    f.send('pause'); f.media('pause');
    const s=f.messages.at(-1);
    console.log('Pause during seek',JSON.stringify({seeking:f.video.seeking,started:s.started,playing:s.playing,waiting:s.waiting,position:s.position}));
    assert.ok(s.waiting || s.position===400000 || s.seeking===true);
});

test('control: a prompt already clears when the first media clock sample arrives near the target',()=>{
    const {f}=tvCase();
    f.advance(4300);
    f.video.readyState=4; f.video.seeking=false;
    f.setTime(411); f.media('seeked'); f.media('playing'); f.media('timeupdate');
    assert.equal(f.messages.at(-1).waiting,false);
});

test('control: an initially empty drawer already waits for both rows',()=>{
    const {f,b}=tvCase();
    const [twin,selected]=f.rows.splice(0);
    selected.textContent='Studio 32 DASH (AV1)'; twin.textContent='Studio 32 DASH';
    let clicks=0;
    twin.click=()=>clicks++;
    f.advance(4200); f.send('restore'); f.advance(350);
    f.rows.push(selected,twin); f.change(); f.advance(2600);
    assert.deepEqual({reloads:b.reloads,clicks},{reloads:0,clicks:1});
});

test('a late sample before a backward seek cannot confirm it',()=>{
    const f=movie(streaming());
    f.send('backward'); f.advance(400); f.video.seeking=false; f.video.readyState=4;
    f.setTime(400); f.media('timeupdate'); f.setTime(401); f.media('timeupdate');
    assert.equal(f.messages.at(-1).seeking,true);
    f.setTime(390); f.media('seeked'); f.setTime(390.3); f.media('timeupdate');
    assert.equal(f.messages.at(-1).seeking,undefined);
});
test('a decoded paused frame confirms the position without playing',()=>{
    const f=movie(streaming());
    f.send('pause'); f.media('pause'); f.send('forward'); f.advance(350);
    assert.equal(f.messages.at(-1).seeking,true);
    f.video.seeking=false; f.video.readyState=2; f.media('seeked');
    assert.equal(f.messages.at(-1).seeking,undefined);
    assert.equal(f.messages.at(-1).position,410000);
    assert.equal(f.video.paused,true);
});
for(const action of ['back','pause','progress','changed','leave','duplicate']){
    test('open restore drawer handles '+action+' during a partial update',()=>{
        const {f,b}=tvCase();
        const [other,selected]=f.rows;
        selected.textContent='Original 32 DASH (AV1)'; other.textContent='Original 32 DASH';
        let picks=0; other.click=()=>picks++;
        f.advance(4300); f.send('restore');f.advance(75);
        assert.equal(f.messages.at(-1).looking,true);
        if(action==='progress'){
            f.video.seeking=false;f.video.readyState=4;f.setTime(411);f.media('timeupdate');
        }else if(action==='changed'){ f.video.currentSrc='blob:other'; f.media('emptied'); }
        else if(action==='leave')f.leave();
        else if(action==='duplicate'){ f.rows.push({...other});f.change(); }
        else f.send(action);
        f.advance(2600);
        assert.equal(picks,0);
        assert.equal(b.reloads,action==='duplicate'?1:0);
    });
}
test('start timeout is passive and retry requires a new command',()=>{
    const f=fixture({media:{readyState:0,duration:NaN}});
    let clicks=0;
    f.document.querySelector('.video-js').querySelector('.vjs-play-control').click=()=>clicks++;
    f.send('toggle'); f.advance(21000);
    assert.equal(clicks,1);
    assert.equal(f.messages.at(-1).retry,true);
    f.send('toggle');f.send('toggle');
    assert.equal(clicks,2);
    f.video.paused=false;f.video.readyState=3;f.media('playing');f.advance(30000);
    assert.equal(f.messages.at(-1).retry,undefined);
    assert.equal(f.messages.at(-1).starting,undefined);
});

test('a late backward seek may legitimately pass the original position',()=>{
    const b=streaming();
    let now=1000;
    b.Date={now:()=>now};
    const f=movie(b);
    f.send('backward'); f.advance(300);
    f.video.readyState=4; f.video.seeking=false;
    f.setTime(390); f.media('seeked');
    f.setTime(400); f.media('timeupdate');f.setTime(401); f.media('timeupdate');
    assert.equal(f.messages.at(-1).seeking,true);
    now+=14000;
    f.setTime(402); f.media('timeupdate'); f.setTime(403); f.media('timeupdate');
    assert.equal(f.messages.at(-1).seeking,undefined);
});
test('a late resume prompt after an early user click does not lock the play button',()=>{
    const f=fixture({media:{readyState:0,duration:NaN}});
    let clicks=0;
    f.document.querySelector('.video-js').querySelector('.vjs-play-control').click=()=>clicks++;
    f.send('toggle');
    f.video.readyState=1; f.video.duration=3600; f.media('loadedmetadata');
    assert.equal(f.messages.at(-1).starting,undefined);
    assert.equal(f.messages.at(-1).metadata,true);
    assert.equal(clicks,1);
    f.send('toggle');assert.equal(clicks,2);
});



function switchFromMp4({format='HLS', preferDash=false}={}) {
    const f=fixture({preferDash,media:{currentSrc:'https://example.org/film.mp4',paused:false,currentTime:102}});
    const [next,old]=f.rows;
    old.textContent='Дубляж 3 mp4';
    next.textContent='Студия 32 '+format;
    let clicks=0;
    next.click=()=>{
        ++clicks;
        old.matches=()=>false;
        next.matches=s=>s.includes('-active');
        f.video.currentSrc='blob:film';
        f.video.readyState=1;
        f.video.seeking=true;
        f.media('emptied');
        f.media('seeking');
    };
    f.send('quality'); f.send('down'); f.send('up'); f.send('ok');
    assert.equal(clicks,1);
    return {...f, clicks:()=>clicks};
}

for (const preferDash of [false,true]) test('MP4 to HLS retries the same stalled track, preferDash='+preferDash,()=>{
    const f=switchFromMp4({preferDash});
    f.advance(4500);
    assert.equal(f.clicks(),2);
    f.video.readyState=4; f.video.seeking=false;
    f.setTime(103); f.media('timeupdate');
    f.advance(30000);
    assert.equal(f.clicks(),2);
    assert.deepEqual(f.writes,[]);
    assert.equal(f.messages.at(-1).waiting,false);
});

test('HLS with a full buffer and frozen clock has bounded retries',()=>{
    const f=switchFromMp4();
    f.video.readyState=4; f.video.seeking=false;
    f.video.buffered={length:1,start:()=>100,end:()=>160};
    f.advance(30000);
    assert.equal(f.clicks(),3);
    assert.deepEqual(f.writes,[]);
});

for(const mode of ['progress','pause','menu','pointer','hide','leave','duplicate','other','seek','DASH','error']){
    test('cancel HLS recovery on '+mode,()=>{
        const f=switchFromMp4({format:mode==='DASH'?'DASH':'HLS'});
        if(mode==='progress') { f.video.readyState=4;f.video.seeking=false;f.setTime(103);f.media('timeupdate'); }
        if(mode==='pause') { f.send('pause'); f.send('play'); }
        if(mode==='menu') { f.send('quality'); f.send('back'); }
        if(mode==='pointer') f.send('pointer');
        if(mode==='hide') f.document.hidden=true;
        if(mode==='leave') f.leave();
        if(mode==='duplicate') f.rows[1].textContent=f.rows[0].textContent;
        if(mode==='other') f.rows[0].matches=()=>false;
        if(mode==='seek') f.send('forward');
        if(mode==='error') f.media('error');
        f.advance(30000);
        assert.equal(f.clicks(),1);
    });
}

test('HLS waits for delayed menu rows and never trusts a stale index',()=>{
    const f=switchFromMp4();
    const [selected,other]=f.rows.splice(0);
    f.advance(3600);
    f.rows.push(other,selected);
    f.advance(600);
    assert.equal(f.clicks(),2);
});

test('HLS recovery allows slow metadata and leaves the remote in control',()=>{
    const f=switchFromMp4();
    f.video.readyState=0;
    f.advance(8200);
    assert.equal(f.clicks(),1);
    f.video.readyState=1;
    f.advance(4000);
    assert.equal(f.clicks(),2);
    f.send('quality');
    f.advance(12000);
    assert.equal(f.clicks(),2);
    assert.equal(f.messages.at(-1).menu,true);
});

test('opening the menu during recovery returns control to the viewer',()=>{
    const f=switchFromMp4();
    f.advance(3700);
    assert.equal(f.popup.hasAttribute('data-v-handoff'),true);
    f.send('quality');
    f.advance(15000);
    assert.equal(f.clicks(),1);
    assert.equal(f.popup.hasAttribute('data-v-handoff'),false);
    assert.equal(f.messages.at(-1).menu,true);
});
