const test = require('node:test');
const assert = require('node:assert/strict');
const vm = require('node:vm');
const fs = require('node:fs');
const path = require('node:path');
const src = fs.readFileSync(path.resolve(__dirname,'../../main/assets/vesper-frame.js'),'utf8');
const code = fs.readFileSync(path.resolve(__dirname,'../../main/java/tv/luch/cinema/SitePlayer.java'),'utf8');
const allowed = code.match(/PLAYERS=([\s\S]*?);/)[1].match(/https:\/\/[a-z.-]+/g);
function frame(src,id='') {
    const sent=[];
    return {src,id,sent,isConnected:true,style:{},getBoundingClientRect:()=>({top:0}),
        contentWindow:{postMessage:(data,target)=>sent.push([data,target])},
        addEventListener(){},removeEventListener(){}};
}
function open(frames){
    let receive,changed;
    const events=[];
    const document={body:{style:{}},documentElement:{style:{}},querySelectorAll:()=>frames};
    const window={scrollTo(){},addEventListener:(_,fn)=>receive=fn,removeEventListener(){},
        vesperEvents:{postMessage:s=>events.push(s)}};
    const attached=vm.runInNewContext(src+'(allowed)',{document,window,URL,allowed,
        location:{href:'https://example.org/'},MutationObserver:class{
            constructor(fn){changed=fn;} observe(){} disconnect(){}
        }});
    return {attached,events,receive,changed};
}
test('Supernatural S01E01 uses the sci-fi player, even without the old frame id',()=>{
    const bad=frame('https://sci-fi-online.vip.example.org/','z-iframe');
    const good=frame('https://sci-fi-online.vip/player');
    const page=open([bad,good]);
    assert.ok(page.attached);
    assert.deepEqual(bad.sent,[]);
    assert.deepEqual(good.sent,[['vesper:controls','https://sci-fi-online.vip']]);
    const event={source:good.contentWindow,origin:'https://sci-fi-online.vip',data:{type:'player_ready'}};
    page.receive({...event,source:bad.contentWindow});
    page.receive({...event,origin:'https://muvanime.vip'});
    assert.deepEqual(page.events,[]);
    page.receive(event);
    good.src='https://invalid.example/';
    page.changed();
    page.receive(event);
    assert.deepEqual(page.events,['player_ready','frame_replaced']);
});
test('prefer the published frame and reject unknown origins and ports',()=>{
    const other=frame('https://muvanime.vip/embed');
    const main=frame('https://kinoserial.online/video','z-iframe');
    const page=open([other,main]);
    assert.ok(page.attached);
    assert.equal(other.sent.length,0);
    assert.equal(main.sent.length,1);
    main.isConnected=false;
    page.changed();
    assert.deepEqual(page.events,['frame_replaced']);
    for(const src of ['http://sci-fi-online.vip','https://muvanime.vip:8989','https://foreign.invalid/'])
        assert.equal(open([frame(src,'z-iframe')]).attached,false);
});
