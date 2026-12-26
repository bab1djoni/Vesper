// Run from the project directory with node Checks/web-audio.js. No network or audio output.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const script = fs.readFileSync('Resources/player.js', 'utf8');

let tick;
let video;
const frame = {
    top: {}, directVideo: false, initialVolume: 0.6, resumeAt: 0,
    location: {hostname: 'sci-fi-online.vip'},
    document: {
        createElement: () => ({}), addEventListener() {},
        querySelector: key => key === 'video' ? video : null,
    },
    setInterval(callback) { tick = callback; },
    webkit: {messageHandlers: {clock: {postMessage() {}}}},
};
frame.window = frame;
vm.runInNewContext(script, frame);
function stream(...tracks) {
    return {duration: 500, currentTime: 100, readyState: 4, paused: false, volume: 1,
            muted: false, buffered: {length: 0}, audioTracks: tracks.map(enabled => ({enabled}))};
}
video = stream(true);
tick();
video.audioTracks[0].enabled = false;
tick();
assert.equal(video.audioTracks[0].enabled, true);
assert.equal(video.volume, 0.6);
frame.vesper('sound', 0);
video = stream(false);
tick();
assert.equal(video.muted, true);
assert.equal(video.volume, 0);
frame.vesper('sound', 0.35);
assert.equal(video.audioTracks[0].enabled, true);
assert.equal(video.muted, false);
assert.equal(video.volume, 0.35);
video = stream(false, true, false);
tick();
assert.deepEqual(video.audioTracks.map(track => track.enabled), [false, true, false]);
video = stream(false, false);
tick();
assert.deepEqual(video.audioTracks.map(track => track.enabled), [false, false]);
video = stream();
tick();
for (const [before, after] of [[0.04, 1], [1, 0]]) {
    frame.vesper('sound', before);
    video = null;
    frame.vesper('sound', after);
    video = stream(true);
    tick();
    assert.equal(video.volume, after);
    assert.equal(video.muted, after === 0);
}
frame.vesper('sound', 0.35);
console.log('Web audio checks passed');

// Simulate a site handoff with a ready-looking buffer but no playback clock.
let now = 0, message, active = 0, opened = false;
const clicks = [];
const labels = ['MP4', 'Студия · 32 HLS', 'Другая · 32 HLS', 'Студия · 32 DASH'];
const buttons = labels.map((textContent,id)=>({
    textContent, isConnected:true, disabled:false, querySelector:()=>null,
    matches:selector=>selector.includes('-active') && active===id,
    click(){ active=id; clicks.push(id); opened=false; }
}));
const drawer = {
    querySelectorAll:()=>buttons,
    querySelector:()=>({click(){ opened=false; }})
};
frame.Date = {now:()=>now};
frame.webkit.messageHandlers.clock.postMessage = data=>message=data;
frame.document.querySelector = selector=>{
    if (selector === 'video') return video;
    if (selector === '.vjs-settings-popup') return opened ? drawer : null;
    if (selector.includes('quality-button')) return {click(){ opened=true; }};
};
function choose(id) {
    frame.vesper('options');
    frame.vesper('choose',id);
    frame.vesper('close');
}
function advance(ms){ now+=ms; tick(); }
video = stream(true);
video.buffered={length:1,start:()=>0,end:()=>200};
choose(1);
video.currentTime=0;
video.readyState=0;
advance(600);
assert.equal(message.state[0],100);
assert.equal(message.state[2],0);
assert.equal(message.switching,true);
assert.equal(video.muted,true);
video.currentTime=100;
video.readyState=4;
video.seeking=true;
advance(1600);
assert.deepEqual(clicks,[1,1]);
assert.equal(message.state[4],1);
video.seeking=false;
advance(300);
video.currentTime+=0.3;
advance(300);
assert.equal(message.voice,labels[1]);
assert.equal(message.switching,false);
assert.equal(video.volume,0.35);
assert.equal(video.muted,false);
advance(7000);
assert.equal(clicks.length,2);
choose(2);
advance(900);
choose(3);
video.seeking=true;
advance(8000);
assert.deepEqual(clicks,[1,1,2,3]);
advance(13000);
assert.equal(message.timedOut,true);
assert.equal(message.switching,false);
video.seeking=false;
frame.vesper('sound',0);
choose(1);
advance(2200);
advance(5000);
advance(5000);
assert.deepEqual(clicks.slice(4),[1,1,1]);
video.currentTime+=0.3;
advance(300);
assert.equal(video.muted,true);
assert.equal(message.switching,false);
console.log('Web handoff checks passed');

// A reloaded iframe starts with the volume embedded when WebMovie was created.
const initialLevels = [];
frame.webkit.messageHandlers.clock.postMessage = data => {
    if (data.initialVolume === undefined) return;
    initialLevels.push(data.initialVolume);
    frame.vesper('sound', 1);
};
frame.initialVolume = 0.04;
video = stream(true);
vm.runInNewContext(script, frame);
tick();
tick();
assert.deepEqual(initialLevels, [0.04]);
assert.equal(video.volume, 1);
console.log('Web frame volume check passed');

// With preload=none the video cannot report metadata until play() is requested.
let starts = 0;
video = stream(true);
Object.assign(video, {
    src:'https://example.invalid/episode.mp4', paused:true, readyState:0,
    currentTime:0, duration:NaN,
    play(){ starts++; return Promise.resolve(); }
});
frame.document.querySelector = selector => selector === 'video' ? video : null;
frame.webkit.messageHandlers.clock.postMessage = data => message=data;
frame.initialVolume = 0;
vm.runInNewContext(script,frame);
for(let n=0;n<12;n++) tick();
assert.equal(starts,1);
assert.equal(video.muted,true);
video.readyState=4;
video.duration=500;
video.paused=false;
tick();
video.paused=true;
tick();
assert.equal(starts,1,'must respect pause after playback began');
console.log('Web startup check passed');

// Some site episodes attach the video source only after their own start button is clicked.
let siteStarts = 0, blocked = '', button;
video = { ...stream(true), currentTime:0, paused:true, readyState:0, duration:NaN,
          pause(){ this.paused=true; }, play(){ starts++; return Promise.resolve(); } };
frame.document.querySelector = selector => {
    if (selector === 'video') return video;
    if (selector === '.custom-big-play-button') return button;
    if (selector === '.vjs-settings-popup') return drawer;
    if (blocked && selector.includes(blocked)) return {};
};
frame.initialVolume = 0.6;
frame.resumeAt = 45;
vm.runInNewContext(script,frame);
tick();
button = {click(){ siteStarts++; }};
blocked = '.vjs-ad-playing';
Object.assign(video,{readyState:4,duration:60,paused:false});
tick();
Object.assign(video,{readyState:0,duration:NaN,paused:true});
for (blocked of ['.vjs-ad-playing','.vast-ad-playing','.vjs-error']) tick();
blocked = '';
video.error = {code:4};
tick();
video.error = null;
assert.equal(siteStarts,0);
for (let i=0;i<8;i++) tick();
assert.equal(siteStarts,1);
assert.equal(video.volume,0.6);
assert.equal(starts,1,'no play() on an empty video');
Object.assign(video,{readyState:4,duration:500,paused:false});
tick();
assert.equal(video.currentTime,45);
Object.assign(video,{readyState:0,currentTime:0,paused:true});
tick();
vm.runInNewContext(script,frame);
frame.vesper('pause');
tick();
vm.runInNewContext(script,frame);
choose(1);
tick();
assert.equal(message.switching,true);
frame.directVideo = true;
vm.runInNewContext(script,frame);
tick();
assert.equal(siteStarts,1,'do not restart, override a pause or click on direct video');
console.log('Web site start button check passed');
