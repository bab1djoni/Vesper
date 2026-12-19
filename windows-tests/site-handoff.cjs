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
