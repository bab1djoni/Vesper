// Run from the project directory with node Checks/dash.js.
// FFmpeg generates two seconds of media locally. Nothing is sent to an output device.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const {execFileSync} = require('node:child_process');
const {initSegment, fragment} = require('../Resources/dash.js');

const cwd = fs.mkdtempSync('.build.dash-');
const options = {cwd, env:{...process.env,TMPDIR:require('node:path').resolve(cwd)}};
function check(name, input, codec, args) {
    execFileSync('ffmpeg', ['-loglevel','error','-f','lavfi','-i',input,'-t','2', ...args,
        '-f','dash','-seg_duration','1','-dash_segment_type','webm','-init_seg_name',name+'.webm',
        '-media_seg_name',name+'-$Number$.webm',name+'.mpd'], options);
    const read = file => fs.readFileSync(cwd+'/'+file);
    const chunks = fs.readdirSync(cwd).filter(file => file.startsWith(name+'-')).sort();
    assert.ok(chunks.length>=2);
    const init=initSegment(read(name+'.webm'));
    const media=chunks.map((file,i)=>fragment(read(file),i+1,codec==='av1'?1000:undefined));
    const file=name+'.mp4';
    fs.writeFileSync(cwd+'/'+file, Buffer.concat([init,...media]));
    const out=execFileSync('ffprobe',['-v','error','-count_frames','-show_entries',
        'stream=codec_name,nb_read_frames,duration','-of','json',file],options);
    const [stream]=JSON.parse(out).streams;
    assert.equal(stream.codec_name,codec);
    assert.ok(Math.abs(Number(stream.duration)-2)<0.05);
    if(codec==='av1') assert.equal(Number(stream.nb_read_frames),48);
    else assert.ok(Number(stream.nb_read_frames)>=100);
    console.log(codec, stream.nb_read_frames, stream.duration);
}
try {
    check('video','testsrc2=size=320x180:rate=24','av1',['-an','-c:v','libsvtav1','-preset','12','-svtav1-params','lp=2','-g','24']);
    check('audio','sine=frequency=440:sample_rate=48000:duration=2','opus',['-ac','2','-c:a','libopus']);
    assert.throws(()=>fragment(new Uint8Array([0]),1,1000),/EBML/);
    assert.throws(()=>initSegment(new Uint8Array()),/Missing WebM/);
} finally {
    fs.rmSync(cwd,{recursive:true});
}
