// Exercise the actual WebView2 handoff with a deterministic clock and no media output.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const source = fs.readFileSync('windows/Cinema/SiteOptionsMenu.cs','utf8');
const code = source.slice(source.indexOf('let trackChoice='),source.indexOf('function refreshChoices()'))
    .replace('__SAVED_TRACKS__','{}');
let clicks=0, now=0;
const video={currentTime:42, duration:90, volume:0, muted:true, paused:false, readyState:3,
    play:async()=>{}, audioTracks:[{enabled:false}]};
const row={label:'HLS RU',kind:'audio',node:{click:()=>clicks++}};
const run = new Function('video','performance','siteRows','drawer','choices',
    'let scrubbing=false,seekArmed=false;'+code+
    'return {selectTrack,checkHandoff,stopHandoff}');
const test=run(video,{now:()=>now},()=>[row],()=>null,{hidden:true});
const step=()=>{now+=4000;test.checkHandoff()};
test.selectTrack(row,42,false);
test.checkHandoff();
assert.equal(video.audioTracks[0].enabled,true);
video.currentTime=43;step();step();
assert.equal(clicks,1);
const retry=run(video,{now:()=>now},()=>[row],()=>({}),{hidden:false});
retry.selectTrack(row,42,false);
for(let i=0;i<5;i++){now+=4000;retry.checkHandoff()}
assert.equal(clicks,4);
retry.selectTrack(row,42,false);
retry.stopHandoff();now+=4000;retry.checkHandoff();
assert.equal(clicks,5);
assert.equal(video.muted,true);
console.log('PASS HLS switching, retry limit, cancellation, audio selection');

// A fresh site page can populate quality first, and reorder voice buttons.
let pending, rows = [], chosen = [];
const saved = {audio:'HLS RU',quality:'1080p'};
const delayed = new Function('video','performance','siteRows','drawer','choices','setInterval','clearInterval',
    'let scrubbing=false,seekArmed=false;'+code.replace('trackChoice={}', 'trackChoice='+JSON.stringify(saved))+
    'return {restoreTracks,checkHandoff}');
const restore=delayed(video,{now:()=>now},()=>rows,()=>({}),{hidden:false},
    fn=>{pending=fn;return 1},()=>{pending=null});
const option=(kind,label)=>({kind,label,node:{click:()=>chosen.push(label)}});
restore.restoreTracks(27000);
pending();
rows=[option('quality','720p'),option('quality','1080p')];
pending();
pending();
rows=[option('audio','MP4'),option('audio','HLS RU')];
pending();
restore.checkHandoff();
assert.equal(pending,null);
assert.deepEqual(chosen,['1080p','HLS RU']);
assert.equal(video.currentTime,27);
assert.equal(video.muted,true);
console.log('PASS delayed controls, reordered voices, resume at 27s');

// While a new track loads, only a user action can replace the saved sound settings.
const controls=script('SitePlayerControls');
const sound=controls.slice(controls.indexOf('function updateVolume()'),controls.indexOf('let scrubbing='));
const player=new Function('video','volume','mute','performance',
    'const icon=x=>x, show=()=>{};let scrubbing=false,seekArmed=false;'+sound+code+
    'return {selectTrack,checkHandoff,adjustVolume}');
const slider={style:{setProperty(){}}}, mute={setAttribute(){}};
const clip={...video,volume:.04,muted:false,readyState:0,addEventListener(){}};
const audio=player(clip,slider,mute,{now:()=>now});
function switchTrack(action){
    clip.readyState=0;
    audio.selectTrack(row,42,false);
    action();
    // The site resets its own video element while changing sources.
    clip.volume=.02;
    clip.muted=false;
    clip.readyState=3;
    audio.checkHandoff();
}
switchTrack(()=>{slider.value=100;slider.oninput()});
assert.equal(clip.volume,1);
switchTrack(()=>mute.onclick());
assert.equal(clip.muted,true);
switchTrack(()=>audio.adjustVolume(5));
assert.equal(clip.muted,false);
assert.equal(clip.volume,.05);
switchTrack(()=>{});
assert.equal(clip.volume,.05);
console.log('PASS volume, mute and arrow key during a track switch');

function script(name, key='Script') {
    const file = fs.readFileSync('windows/Cinema/'+name+'.cs','utf8');
    return file.split('const string '+key+' = """')[1].split('"""')[0];
}
const combined=script('CinemaPlayerView','BrowserControllerTemplate')
    .replace('__CONTROLS__',script('SitePlayerControls'))
    .replace('__OPTIONS_MENU__',script('SiteOptionsMenu'))
    .replace('__SAVED_TRACKS__',JSON.stringify(saved));
new Function(combined);
console.log('PASS combined WebView2 controller syntax');
