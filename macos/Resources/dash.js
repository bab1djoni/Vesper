// Some DASH players on WebKit attach Opus audio but omit AV1 in WebM.
// Keep the site's audio selection and clock. WebKit needs both tracks in fMP4.
(() => {
    const bytes = (...a) => Uint8Array.of(...a);
    const word = n => bytes(n >>> 8, n);
    const uint = n => bytes(n >>> 24, n >>> 16, n >>> 8, n);
    const zeros = n => new Uint8Array(n);
    const tag = s => new TextEncoder().encode(s);
    function join(parts) {
        const out = zeros(parts.reduce((n, p) => n + p.length, 0));
        let offset = 0;
        for (const p of parts) { out.set(p, offset); offset += p.length; }
        return out;
    }
    function box(type, ...parts) {
        const size = 8 + parts.reduce((n, p) => n + p.length, 0);
        return join([uint(size), tag(type), ...parts]);
    }
    const full = (type, flags, ...parts) => box(type, uint(flags), ...parts);
    const matrix = join([uint(65536), zeros(12), uint(65536), zeros(12), uint(0x40000000)]);

    function readInt(data) {
        let n = 0;
        for (const b of data) n = n * 256 + b;
        return n;
    }
    function vint(data, offset, id = false) {
        const length = Math.clz32(data[offset]) - 23;
        if (length > (id ? 4 : 8) || offset + length > data.length) throw Error('EBML');
        let n = id ? data[offset] : data[offset] & (255 >> length);
        for (let i = 1; i < length; i++) n = n * 256 + data[offset+i];
        return [n,offset+length];
    }
    function* elements(data) {
        for (let i = 0; i < data.length;) {
            const [id, at] = vint(data, i, true);
            const [size, start] = vint(data, at);
            i = Math.min(data.length, start + size);
            yield [id, data.subarray(start, i)];
        }
    }
    function child(data, key) {
        for (const [id, value] of elements(data)) if (id === key) return value;
        throw Error('Missing WebM element');
    }
    function initSegment(data) {
        const segment = child(data, 0x18538067);
        const tracks = child(segment, 0x1654ae6b);
        const entry = child(tracks, 0xae);
        const codec = new TextDecoder().decode(child(entry,0x86));
        const config = child(entry,0x63a2);
        if (codec === 'A_OPUS') {
            if (config.length < 19 || config[18] !== 0) throw Error('Opus channels');
            const dOps = box('dOps', bytes(0,config[9],config[11],config[10]), uint(48000),bytes(config[17],config[16],0));
            const opus = box('Opus', zeros(6), word(1), zeros(8), word(config[9]), word(16), zeros(4), uint(48000*65536),dOps);
            return movie(opus,0,0);
        }
        const video = child(entry, 0xe0);
        const width = readInt(child(video, 0xb0)), height = readInt(child(video, 0xba));
        if (!width || !height || config[0] !== 129 || codec !== 'V_AV1') throw Error('AV1');
        const av1 = box('av01', zeros(6), word(1), zeros(16), word(width), word(height),
            uint(72 << 16), uint(72 << 16), zeros(4), word(1), zeros(32), word(24), word(65535), box('av1C',config));
        return movie(av1,width,height);
    }
    function movie(sample,width,height) {
        const video = width > 0;
        const stbl = box('stbl', full('stsd',0,uint(1),sample), full('stts',0,uint(0)),
            full('stsc',0,uint(0)), full('stsz',0,zeros(8)), full('stco',0,uint(0)));
        const minf = box('minf',video ? full('vmhd',1,zeros(8)) : full('smhd',0,zeros(4)),
            box('dinf',full('dref',0,uint(1),full('url ',1))), stbl);
        const mdia = box('mdia',full('mdhd',0,zeros(8),uint(video?1000:48000),uint(0),word(0x55c4),word(0)),
            full('hdlr',0,uint(0),tag(video?'vide':'soun'),zeros(13)),minf);
        const trak = box('trak',full('tkhd',7,zeros(8),uint(1),zeros(20),word(video?0:256),word(0),matrix,uint(width<<16),uint(height<<16)),mdia);
        const moov = box('moov',full('mvhd',0,zeros(8),uint(1000),uint(0),uint(65536),word(256),zeros(10),matrix,zeros(24),uint(2)),
            trak,box('mvex',full('trex',0,uint(1),uint(1),zeros(12))));
        return join([box('ftyp',tag('iso6'),uint(1),tag('iso6mp41')), moov]);
    }
    // RFC 6716 section 3.1. Opus timestamps use a 48 kHz clock.
    function opusSamples(packet) {
        const config = packet[0] >> 3;
        const samples = config < 12 ? [480,960,1920,2880][config & 3] :
            config < 16 ? [480,960][config & 1] : 120 << (config & 3);
        const count = [1,2,2,packet[1] & 63][packet[0] & 3];
        if (!count || samples * count > 5760) throw Error('Opus duration');
        return samples * count;
    }
    function fragment(data, sequence, duration) {
        const frames = [];
        let trackNumber;
        for (const [id, cluster] of elements(data)) {
            if (id !== 0x1f43b675) continue;
            const base = readInt(child(cluster, 0xe7));
            for (const [key, value] of elements(cluster)) {
                if (key !== 0xa3 && key !== 0xa0) continue;
                const block = key === 0xa0 ? child(value,0xa1) : value;
                const [track,i] = vint(block,0);
                if (trackNumber == null) trackNumber = track;
                if (track !== trackNumber || block.length <= i+3 || block[i+2] & 6) throw Error('WebM block');
                const delta = (block[i] << 24 | block[i+1] << 16) >> 16;
                frames.push({pts:base + delta, key:duration == null || key === 0xa0 || !!(block[i+2]&128), data:block.subarray(i+3)});
            }
        }
        if (!frames.length || !frames[0].key) throw Error('No keyframe');
        const audio = duration == null;
        const start = frames[0].pts;
        const entries = zeros(frames.length*12);
        const view = new DataView(entries.buffer);
        frames.forEach((f,i)=>{
            const next = frames[i+1]?.pts ?? start + duration;
            if (!audio && next <= f.pts) throw Error('WebM timestamp');
            view.setUint32(i*12,audio ? opusSamples(f.data) : next-f.pts);
            view.setUint32(i*12+4,f.data.length);
            view.setUint32(i*12+8,f.key ? 0x02000000 : 0x01010000);
        });
        const trun = full('trun',0x701,uint(frames.length),uint(0),entries);
        const moof = box('moof',full('mfhd',0,uint(sequence)),box('traf',
            full('tfhd',0x020000,uint(1)),full('tfdt',0,uint(audio ? start*48 : start)),trun));
        new DataView(moof.buffer).setUint32(moof.length-entries.length-4,moof.length+8);
        return join([moof,uint(8+frames.reduce((n,f)=>n+f.data.length,0)),tag('mdat'),...frames.map(f=>f.data)]);
    }

    if (typeof module !== 'undefined' && typeof document === 'undefined') {
        module.exports = {initSegment,fragment};
        return;
    }
    if (!['kinoserial.online','muvanime.vip','sci-fi-online.vip'].includes(location.hostname) || !window.MediaSource) return;
    let manifest, height = 480;
    function parseManifest(doc) {
        if (doc.querySelector('ContentProtection') || doc.documentElement.getAttribute('type') === 'dynamic') return;
        const bases = Array.from(doc.documentElement.children).filter(x=>x.localName==='BaseURL')
            .map(x=>x.textContent.trim()).filter(x=>x.startsWith('https://')).slice(0,3);
        const choices = [];
        for (const row of doc.querySelectorAll('Representation[mimeType="video/webm"][height]')) {
            const codec = row.getAttribute('codecs') || '';
            const type = 'video/mp4;codecs="'+codec+'"';
            if (!codec.startsWith('av01.') || !MediaSource.isTypeSupported(type) ||
                MediaSource.isTypeSupported(type.replace('mp4','webm'))) continue;
            const tpl = row.querySelector('SegmentTemplate');
            if (!tpl || tpl.getAttribute('timescale') !== '1000') continue;
            const init = tpl.getAttribute('initialization'), media = tpl.getAttribute('media');
            if (!init || !media?.includes('$Number$')) continue;
            const timeline = [];
            let time = 0;
            for (const s of tpl.querySelectorAll('S')) {
                const d = Number(s.getAttribute('d')), r = Number(s.getAttribute('r'));
                if (s.hasAttribute('t')) time = Number(s.getAttribute('t'));
                if (!(d>0 && r>=0 && r<10000) || timeline.length+r>20000) return;
                for(let i=0;i<=r;i++){timeline.push({time,d});time+=d}
            }
            if (timeline.length) choices.push({type,init,media,timeline,first:Number(tpl.getAttribute('startNumber')||1),height:Number(row.getAttribute('height'))});
        }
        if (bases.length && choices.length) return {bases,choices};
    }

    function choice(plan) {
        return plan.choices.reduce((a,b)=>Math.abs(a.height-height)<=Math.abs(b.height-height)?a:b);
    }
    function stream(source, buffer, plan, row) {
        const abort = new AbortController();
        const signal = abort.signal;
        let busy = false, initialized = false, timer, failures = 0;
        function stop(){clearInterval(timer);abort.abort()}
        source.addEventListener('sourceclose',stop,{once:true});
        buffer.addEventListener('error',stop,{once:true});
        async function load(path) {
            for(const base of plan.bases) {
                try {
                    const url = new URL(path,base);
                    if (url.origin !== new URL(base).origin || url.username || url.password) continue;
                    const timeout = AbortSignal.timeout(12000);
                    const res=await fetch(url,{signal:AbortSignal.any([signal,timeout]),credentials:'omit'});
                    if(res.ok && Number(res.headers.get('Content-Length')) < 32*1024*1024)
                        return new Uint8Array(await res.arrayBuffer());
                } catch(e) {if(signal.aborted) throw e}
            }
            throw Error('DASH segment');
        }
        async function pump() {
            if (busy || signal.aborted || source.readyState!=='open' || buffer.updating) return;
            const v = document.querySelector('video');
            if (!v) return;
            busy = true;
            try {
                const desired=choice(plan);
                if (desired !== row) {
                    const ranges=buffer.buffered;
                    if (ranges.length) {
                        buffer.remove(0,ranges.end(ranges.length-1));
                        return;
                    }
                    if (buffer.changeType) buffer.changeType(desired.type);
                    row=desired;
                    initialized=false;
                }
                if (!initialized) {
                    const init = initSegment(await load(row.init));
                    if (!signal.aborted) buffer.appendBuffer(init);
                    initialized = true;
                    return;
                }
                const time=v.currentTime;
                let target=time;
                const ranges=buffer.buffered;
                for(let i=0;i<ranges.length;i++) {
                    if (ranges.start(i)<time-40 && ranges.end(i)>time-25) {
                        buffer.remove(0,time-20);
                        return;
                    }
                    if (ranges.end(i)<time-25 || ranges.start(i)>time+40) {
                        buffer.remove(ranges.start(i),ranges.end(i));
                        return;
                    }
                    if(ranges.start(i)<=time+0.08 && ranges.end(i)>time) target=ranges.end(i);
                }
                if (target-time>15 || v.paused && target-time>2) return;
                const i=row.timeline.findIndex(s=>s.time+s.d>target*1000+3);
                if(i<0) return;
                const n=row.first+i;
                const data=await load(row.media.replace('$Number$',String(n)));
                if (!signal.aborted && source.readyState==='open' && row===choice(plan)) buffer.appendBuffer(fragment(data,n,row.timeline[i].d));
                failures=0;
            } catch (e) {
                if (++failures>=3) stop();
            } finally {busy=false}
        }
        timer=setInterval(pump,300);
        pump();
    }

    const parse = DOMParser.prototype.parseFromString;
    DOMParser.prototype.parseFromString = function(text,kind) {
        const doc=parse.call(this,text,kind);
        if (doc.documentElement?.localName==='MPD') {
            manifest=undefined;
            try {manifest=parseManifest(doc)} catch {}
        }
        return doc;
    };
    document.addEventListener('click',e=>{
        const button=e.target.closest?.('.vjs-quality-option');
        const value=parseInt(button?.querySelector('.vjs-button-option-text')?.textContent || button?.textContent);
        if (value>0) height=value;
        else if (button) height=0;
    },true);
    const add=MediaSource.prototype.addSourceBuffer;
    MediaSource.prototype.addSourceBuffer=function(type) {
        const opus='audio/mp4;codecs="Opus"';
        const convert=manifest && !this.sourceBuffers.length && type.startsWith('audio/webm') && type.includes('opus') && MediaSource.isTypeSupported(opus);
        const audio=add.call(this,convert ? opus:type);
        if (convert) {
            let seq=1;
            const append=audio.appendBuffer;
            audio.appendBuffer=function(bytes) {
                const data=new Uint8Array(bytes.buffer||bytes,bytes.byteOffset||0,bytes.byteLength);
                const result=data[0]===0x1a ? initSegment(data) : fragment(data, seq++);
                return append.call(this,result);
            };
            const plan=manifest;
            const row=choice(plan);
            try {stream(this,add.call(this,row.type),plan,row)} catch {}
        }
        return audio;
    };
})();
