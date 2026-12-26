// Keep the provider's own playback controls, including available audio and quality options.
(() => {
    const hosts = ['kinoserial.online', 'muvanime.vip','sci-fi-online.vip'];
    if (window === top && !directVideo) {
        function fit() {
            if (!document.documentElement) return;
            if (!document.getElementById('vesper-stage')) {
                const style = document.createElement('style');
                style.id = 'vesper-stage';
                style.textContent = 'html,body{background:black!important;overflow:hidden!important} body,body *{visibility:hidden!important} iframe[data-vesper]{visibility:visible!important;position:fixed!important;inset:0!important;z-index:2147483647!important;width:100vw!important;height:100vh!important;border:none!important;max-width:none!important;max-height:none!important}';
                document.documentElement.append(style);
            }
            for (const frame of document.querySelectorAll('iframe[src]')) {
                if (hosts.includes(new URL(frame.src,location.href).hostname)) {
                    frame.dataset.vesper = '';
                    window.scrollTo(0,0);
                }
            }
        }
        fit();
        new MutationObserver(fit).observe(document,{subtree:true,childList:true,attributes:true,attributeFilter:['src']});
    } else if (directVideo || hosts.includes(location.hostname)) {
        const one = selector => document.querySelector(selector);
        const style = document.createElement('style');
        style.textContent = '.vjs-control-bar,.custom-big-play-button,.vjs-first-screen,.video-shadow,.vjs-settings-popup,.vjs-big-play-button{visibility:hidden!important;pointer-events:none!important}';
        document.addEventListener('DOMContentLoaded',()=>document.head.append(style));
        let resumed = false, started = false, menu = false, buttons = [], volume = initialVolume;
        let requestedVideo;
        let siteStartRequested = false, userPaused = false;
        let restore = typeof savedTrack === 'undefined' ? null : savedTrack;
        let timedOut = false;
        let change = null, voice = '', quality = '';
        function syncSound(v) {
            const level = change || restore ? 0 : volume;
            if (v.volume !== level) v.volume = level;
            if (v.muted !== (level === 0)) v.muted = level === 0;
            // A site dub switch can disable the only WebKit track while video keeps playing.
            // Keep mute on the element and leave multi-track selection to the site.
            const tracks = v.audioTracks;
            if (!directVideo && v.readyState >= 2 && tracks?.length === 1 && !tracks[0].enabled) {
                tracks[0].enabled = true;
            }
        }
        const drawer = () => one('.vjs-settings-popup');
        const options = () => one('.vjs-quality-button:enabled');
        function rows() {
            buttons = Array.from(drawer()?.querySelectorAll('button.vjs-quality-option:enabled,button.vjs-audio-option:enabled:not(.vjs-audio-option-error):not(.vjs-aspect-ratio-option)') || []);
            return buttons.map((b,id)=>{
                const quality = b.matches('.vjs-quality-option');
                const name = b.querySelector('.vjs-button-option-text')?.textContent.trim() || b.textContent.trim();
                const extra = b.querySelector('.vjs-button-option-text-stream')?.textContent.trim();
                let label = quality && /^\d+$/.test(name) ? name+'p' : name;
                if (label === 'LQ') label = 'Низкое';
                if (!quality && extra) label += ' · ' + extra;
                return {id,label,quality,active:b.matches('.vjs-quality-option-active,.vjs-audio-option-active')};
            });
        }
        function openRows() {
            if (!drawer()) options()?.click();
            return rows();
        }
        function closeDrawer() {
            if (!menu) drawer()?.querySelector('.vjs-settings-closeBtn')?.click();
        }
        function select(v, row) {
            const button = buttons[row.id];
            if (!button?.isConnected || button.disabled) return;
            if (row.quality) {
                if (!row.active) button.click();
                if (menu && !drawer()) options()?.click();
                return;
            }
            if (row.active && !v.seeking && v.readyState >= 3 && !change && !/\bHLS\b/i.test(row.label)) return;
            quality = '';
            timedOut = false;
            const target = change?.target ?? v.currentTime;
            change = {label:row.label, target, paused:change?.paused ?? v.paused,
                      since:Date.now(), retries:0, last:target, moved:false};
            syncSound(v);
            button.click();
        }
        function restoreTrack(v) {
            if (!restore || !resumed || change) return;
            restore.since ??= Date.now();
            const now = Date.now();
            if (now - restore.since > 16000) { restore = null; closeDrawer(); return; }
            if (v.seeking || v.readyState < 3 || now < (restore.next || 0)) return;
            const list = openRows();
            if (!list.length) return;
            const audio = list.find(r=>!r.quality && r.label === restore.voice);
            if (audio && !audio.active && !restore.selected) {
                restore.selected = true;
                select(v,audio);
            } else {
                voice = list.find(r=>!r.quality && r.active)?.label || '';
                const level = list.find(r=>r.quality && r.label === restore.quality);
                if (level && !level.active && !restore.next) {
                    select(v,level);
                    restore.next = now + 900;
                } else {
                    quality = list.find(r=>r.quality && r.active)?.label || '';
                    restore = null;
                }
            }
            closeDrawer();
        }
        // On an MP4 → HLS handoff the site can seek video but leave the audio
        // buffer at zero. Reapply only this same rendition at the pending seek.
        function settle(v) {
            const c = change;
            if (!c) return;
            const elapsed = Date.now()-c.since;
            const ready = v.readyState >= 3 && !v.seeking;
            if (ready && v.currentTime >= c.target-0.5 && elapsed > 400) {
                if (c.paused && !v.paused) v.pause();
                if (!c.paused && v.paused && !v.ended) v.play().catch(()=>{});
                if (c.paused || c.moved && v.currentTime > c.last+0.05) {
                    voice = c.label;
                    change = null;
                    return;
                }
                c.moved = true;
                c.last = v.currentTime;
            } else c.moved = false;
            if (elapsed > 20000 || v.error) {
                timedOut = true;
                voice = '';
                change = restore = null;
                closeDrawer();
                return;
            }
            if (!/\bHLS\b/i.test(c.label) || c.retries >= 2 || !v.readyState ||
                elapsed < (c.retries ? 6500 : 2100)) return;
            const same = openRows().find(r=>!r.quality && r.active && r.label === c.label);
            if (!same) {
                if (buttons.length) closeDrawer();
                return;
            }
            c.retries++;
            buttons[same.id].click();
            closeDrawer();
        }
        window.vesper = (action,value) => {
            const v = one('video');
            if (action === 'play' || action === 'pause') userPaused = action === 'pause';
            if (action === 'sound') {
                volume = value;
                if (v) syncSound(v);
                return;
            }
            if (!v) return;
            switch(action) {
            case 'play': if (change) change.paused = false; v.play().catch(()=>{}); break;
            case 'pause': if (change) change.paused = true; v.pause(); break;
            case 'seek':
                if (change) change.target = value;
                if (Number.isFinite(v.duration)) v.currentTime = value;
                break;
            case 'options': menu = true; openRows(); break;
            case 'close': menu = false; closeDrawer(); break;
            case 'choose': {
                const row = rows().find(r=>r.id===value);
                if (row) { restore = null; select(v,row); }
                break;
            }
            }
        };
        setInterval(() => {
            const v = one('video');
            if (!v) return;
            if (!started && !directVideo && one('.vjs-ad-playing,.vast-ad-playing,.vjs-error')) return;
            const starting = !started && v.readyState >= 1;
            const canStart = !started && !userPaused && !change && v.paused && !v.error &&
                !v.seeking && !v.ended;
            if (canStart && v.readyState === 0 && requestedVideo !== v) {
                if (v.currentSrc || v.src || v.srcObject || v.querySelector?.('source[src]')) {
                    // preload=none can leave readyState at HAVE_NOTHING until the first play().
                    requestedVideo = v;
                    syncSound(v);
                    v.play().catch(()=>{});
                } else if (!directVideo && !siteStartRequested && !v.currentTime) {
                    // The site may attach the source only when its start button is clicked.
                    const button = one('.custom-big-play-button');
                    if (button && !button.disabled && !button.hidden && button.getAttribute?.('aria-disabled') !== 'true') {
                        siteStartRequested = true;
                        syncSound(v);
                        button.click();
                    }
                }
            }
            settle(v);
            restoreTrack(v);
            if (v.readyState >= 1) syncSound(v);
            if (starting) {
                started = true;
                if (canStart && v.paused) {
                    const play = one('.vjs-play-control');
                    if (play) play.click(); else v.play().catch(()=>{});
                }
            }
            if (!resumed && v.readyState >= 1 && v.duration > 0) {
                resumed = true;
                if (resumeAt > 0 && v.duration > resumeAt) v.currentTime = resumeAt;
            }
            let end = 0;
            for (let i=0;i<v.buffered.length;i++) {
                if (v.buffered.start(i)<=v.currentTime && v.buffered.end(i)>=v.currentTime) end=v.buffered.end(i);
            }
            const visibleRows = menu ? rows() : [];
            const switching = !!(change || restore);
            if (!switching && v.readyState >= 3 && !v.seeking && visibleRows.length) {
                voice = visibleRows.find(r=>!r.quality && r.active)?.label || voice;
                quality = visibleRows.find(r=>r.quality && r.active)?.label || '';
            }
            if (v.readyState >= 3 && !v.seeking && !v.error) timedOut = false;
            const time = change?.target ?? (restore ? resumeAt : v.currentTime || 0);
            const state = [time, Number.isFinite(v.duration) ? v.duration : 0, switching ? 0 : end,
                +(change?.paused ?? v.paused), +(switching || v.readyState<3 || v.seeking), +!!options()];
            const sample = {state,rows:JSON.stringify(visibleRows),switching,voice,quality,timedOut};
            if (starting) sample.initialVolume = volume;
            window.webkit.messageHandlers.clock.postMessage(sample);
        },300);
    }
})();
