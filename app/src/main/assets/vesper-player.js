// Runs in the selected video frame only. The site owns the video and the track list.
(function (css, preferDash) {
    'use strict';
    if (window === top || window.parent !== top || !window.vesperControls) return;

    const port = window.vesperControls;
    let root;
    const one = (selector, node = document) => node.querySelector(selector);
    const all = (selector, node) => Array.from(node.querySelectorAll(selector));
    const present = el => el && el.isConnected && !el.disabled && !el.closest('.vjs-layout-control-hidden');
    const press = el => { if (present(el)) el.click(); };
    const seconds = value => Number.isFinite(value) && value > 0 ? Math.round(value * 1000) : 0;
    function parseClock(node) {
        const match = node && node.textContent.match(/(?:\d+:)?\d+:\d\d/);
        return match ? 1000 * match[0].split(':').reduce((n, part) => n * 60 + Number(part), 0) : 0;
    }

    let player, video, style, awake = true, started = false, bound = false, pointer = false;
    let popup = null, focus = null, audio = '', previous = '', phase = '', pending = 0, lastTick = -1;
    const events = ['loadedmetadata','durationchange','canplay','resize','waiting','playing','play',
                    'pause','timeupdate','seeked','seeking','ended','error','emptied'];

    // Keep the remote's destination separate from the media clock. During a
    // seek WebView can report both the old clock and the requested time.
    let target = null, inFlight = null, origin, source, seekTimer, retryTimer, deferred = false;
    let frameId = null, stalled = false, retried = false;
    let generation = 0, completed = false, lateClock = null, from = 0, submittedAt = 0;
    function stopTracking() {
        generation++;
        if (lookup) finishLookup(true);
        clearTimeout(retryTimer);
        if (frameId !== null) video.cancelVideoFrameCallback(frameId);
        frameId = inFlight = null;
        stalled = retried = false;
        completed = false;
        lateClock = null;
    }
    function cancelSeek() {
        clearTimeout(seekTimer);
        stopTracking();
        target = null;
        deferred = false;
    }
    function sameMovie() {
        return bound && video.isConnected && video.currentSrc === source && !video.error && !video.ended;
    }
    function progressed(time) {
        // A stale pre-seek sample can be far ahead of a backward destination.
        return !video.seeking && time > inFlight + 0.06 && time < inFlight + 5;
    }
    function confirmed(time) {
        if (video.seeking || video.readyState < 2) return false;
        if (progressed(time)) return true;
        if (!completed || !Number.isFinite(time)) return false;
        // A paused seek can finish on the exact requested frame. Do not wait
        // for its clock to advance, or treat a pre-seek sample as a new frame.
        if (video.paused) return Math.abs(time-inFlight) < 0.5;
        if (time < inFlight + 5 || video.readyState < 3) return false;
        if (from > inFlight && time >= from - 0.5) {
            const elapsed = Math.max(0,Date.now()-submittedAt)/1000;
            if (time-inFlight > elapsed*Math.max(1,video.playbackRate || 1)+0.5) return false;
        }
        const previous = lateClock;
        if (previous === null || time < previous) lateClock = time;
        return previous !== null && time > previous + 0.06;
    }
    function requestFrame(run) {
        frameId = video.requestVideoFrameCallback((_, metadata) => {
            if (generation === run) checkFrame(run, metadata);
        });
    }
    function checkFrame(run, metadata) {
        frameId = null;
        if (!sameMovie()) { cancelSeek(); return; }
        if (deferred && !video.seeking && video.readyState >= 3) commitSeek();
        else if (!deferred && confirmed(metadata.mediaTime)) {
            stopTracking();
            report();
        }
        else requestFrame(run);
    }
    function watchSeek() {
        clearTimeout(retryTimer);
        retryTimer = setTimeout(recover,preferDash && isStream() && bufferedAt(inFlight) ? 4000 : 8000);
    }
    function bufferedAt(to) {
        const ranges = video.buffered;
        for (let i=0;i<ranges.length;i++)
            if (ranges.start(i)<=to && ranges.end(i)>to+1) return true;
        return false;
    }
    function recover() {
        if (!sameMovie()) { cancelSeek(); return; }
        // A user pause may outlast the deadline. Keep the outstanding seek
        // so play can re-arm the watchdog, without unpausing from a timer.
        if (video.paused && !deferred) return;
        const to = target === null ? inFlight : target;
        const queued = deferred && target !== inFlight;
        if (queued) {
            cancelSeek();
            if (isStream()) {
                submit(to);
                watchSeek();
            } else video.currentTime = to;
        } else if (inFlight === null || progressed(video.currentTime)) {
            cancelSeek();
        } else if (!isStream()) {
            cancelSeek();
            video.currentTime = to;
        } else if (!video.paused) {
            // Never reopen the player on a timer. Only nudge inside already
            // buffered media once. Do not repeat an outstanding network seek.
            if (!preferDash && !retried && bufferedAt(to) && !popup && !pointer && !document.hidden) {
                retried = true;
                video.currentTime = to + 0.1;
                retryTimer = setTimeout(recover,4000);
            } else {
                stalled = true;
            }
        }
        report();
    }
    const resumeKey = 'vesper.seek.once';
    let restored = null, recovering = false, lookup = null;
    function isStream() {
        return video.currentSrc && video.currentSrc.startsWith('blob:');
    }
    function canRestore() {
        return stalled && inFlight !== null && sameMovie() && !progressed(video.currentTime) &&
            !video.paused && !popup && !pointer && !document.hidden && isStream() && !recovering;
    }
    // On CHiQ, prefer a matching stream in the site's own selector. Never
    // switch language, quality or source automatically on a timer.
    function restoreByRequest() {
        if (lookup || !canRestore()) return;
        if (preferDash && present(one('.vjs-quality-button',player))) {
            press(one('.vjs-quality-button',player));
            const drawer = one('.vjs-settings-popup:not(.vjs-zoom-popup)');
            if (drawer) {
                // Options can arrive separately. Allow a short quiet period
                // for duplicates, with a single deadline from the user's OK.
                const observer = new MutationObserver(checkOptions);
                lookup = {drawer, observer, timer:setTimeout(finishLookup,2500)};
                observer.observe(drawer,{childList:true,subtree:true,characterData:true,
                    attributes:true,attributeFilter:['class','disabled']});
                checkOptions();
                report();
                return;
            }
        }
        reopenFrame();
    }
    function checkOptions() {
        if (!lookup) return;
        clearTimeout(lookup.quiet);
        if (!canRestore()) { finishLookup(true); return; }
        if (matchingDash(audioRows(lookup.drawer))) {
            lookup.quiet = setTimeout(() => {
                if (lookup && matchingDash(audioRows(lookup.drawer))) finishLookup();
            },150);
        }
    }
    function finishLookup(cancelled=false) {
        if (!lookup) return;
        const {drawer,observer,timer,quiet} = lookup;
        lookup = null;
        observer.disconnect();
        clearTimeout(timer);
        clearTimeout(quiet);
        if (!drawer.isConnected) { if (bound) report(); return; }
        const requested = !cancelled && canRestore();
        const match = requested && matchingDash(audioRows(drawer));
        if (match) {
            cancelSeek();
            recovering = true;
            report();
            press(match);
        }
        if (drawer.isConnected) press(one('.vjs-settings-closeBtn',drawer));
        if (requested && !match) reopenFrame();
        else if (!cancelled) report();
    }
    function reopenFrame() {
        if (!canRestore()) return;
        const to = inFlight;
        try {
            sessionStorage.setItem(resumeKey,JSON.stringify({to, duration:video.duration,
                path:location.pathname, expires:Date.now()+90000, crop:root.hasAttribute('data-v-crop')}));
            recovering = true;
            cancelSeek();
            report();
            location.reload();
        } catch (_) {
            recovering = false;
            stalled = true;
            inFlight = to;
            try { sessionStorage.removeItem(resumeKey); } catch (_) {}
            report();
        }
    }
    function checkRestore() {
        try {
            const raw = sessionStorage.getItem(resumeKey);
            if (!raw) return;
            sessionStorage.removeItem(resumeKey);
            const data = JSON.parse(raw);
            const navigation = performance.getEntriesByType('navigation')[0];
            if (navigation && navigation.type === 'reload' && data.path === location.pathname &&
                Number.isFinite(data.expires) && data.expires > Date.now()) {
                restored = data;
                recovering = true;
            }
        } catch (_) {}
        resumeStream();
    }
    function resumeStream() {
        if (!restored || video.readyState < 1 || !Number.isFinite(video.duration)) return;
        const {to,duration,expires,crop} = restored;
        restored = null;
        if (document.hidden || Date.now()>expires || !Number.isFinite(duration) ||
            Math.abs(duration-video.duration)>1 || !Number.isFinite(to) || to<0 || to>=video.duration) {
            recovering = false;
            return;
        }
        if (crop) root.setAttribute('data-v-crop','');
        if (video.paused) playButton();
        video.currentTime = to;
    }
    function submit(to) {
        stopTracking();
        inFlight = to;
        from = video.currentTime;
        submittedAt = Date.now();
        video.currentTime = to;
        if (video.requestVideoFrameCallback && video.cancelVideoFrameCallback)
            requestFrame(generation);
    }
    function commitSeek() {
        if (!sameMovie()) { cancelSeek(); return; }
        clearTimeout(retryTimer);
        if (video.seeking || (inFlight !== null && !video.paused && video.readyState < 3)) {
            deferred = true;
            watchSeek();
            return;
        }
        const to = target;
        target = null;
        deferred = false;
        if (to !== origin) submit(to);
        if (inFlight !== null) watchSeek();
        report();
    }
    function jump(key) {
        const button = one(key === 'backward' ? '.vjs-rewind-button' : '.vjs-forward-button',player);
        if (!present(button)) return;
        if (!started || !Number.isFinite(video.duration) || video.duration <= 0) {
            press(button);
            return;
        }
        if (source !== video.currentSrc) cancelSeek();
        stalled = false;
        if (target === null) {
            origin = target = inFlight !== null && sameMovie() ? inFlight : video.currentTime;
            source = video.currentSrc;
        }
        target = Math.max(0,Math.min(video.duration - 0.5,target + (key === 'forward' ? 10 : -10)));
        clearTimeout(retryTimer);
        clearTimeout(seekTimer);
        deferred = false;
        seekTimer = setTimeout(commitSeek,300);
    }

    function report() {
        pending = 0;
        if (!bound) return;
        if (!player.isConnected || !video.isConnected) {
            detach();
            return;
        }
        if (unavailable()) return;
        const history = one('.vjs-first-screen-continue-button', player);
        const resume = !started && history && history.getClientRects().length ? parseClock(history) : 0;
        const now = video.currentTime;
        let buffered = 0;
        const ranges = video.buffered;
        for (let i = 0; i < ranges.length; ++i) {
            if (ranges.start(i) <= now && now <= ranges.end(i)) buffered = ranges.end(i);
        }
        const playing = !video.paused && !video.ended;
        const waiting = !video.paused && (video.readyState < 3 || video.seeking || stalled);
        if (popup) describePicture();
        // Android also shows the transport on a playback change without a key press.
        const nextPhase = video.ended ? 'ended' : waiting ? 'waiting' : playing ? 'playing' : 'paused';
        if (phase !== nextPhase) awake = true;
        phase = nextPhase;
        const data = JSON.stringify({
            version: 1, started, playing, ended: video.ended, waiting,
            seeking: (video.seeking || inFlight !== null) || undefined,
            looking: !!lookup || undefined,
            metadata: (!started && (resume > 0 || video.readyState >= 1 ||
                video.duration > 0 && Number.isFinite(video.duration) || !!parseClock(one('.vjs-duration',player)))) || undefined,
            starting: startTimer !== null || undefined,
            retry: startExpired || undefined,
            recovering: recovering || undefined,
            stalled: (stalled && playing && !recovering) || undefined,
            preview: target === null ? undefined : seconds(target),
            origin: target === null ? undefined : seconds(origin),
            position: seconds(now), duration: seconds(video.duration) || parseClock(one('.vjs-duration',player)),
            width: video.videoWidth, height: video.videoHeight, buffered: seconds(buffered), resume,
            menu: !!popup, quality: !!present(one('.vjs-quality-button', player)),
            cover: root.hasAttribute('data-v-crop')
        });
        if (previous !== data) {
            previous = data;
            port.postMessage(data);
        }
    }
    function onMedia(e) {
        if (handoff && (e.type === 'ended' || e.type === 'error' ||
            (e.type === 'timeupdate' && !video.seeking && video.readyState >= 3 &&
             video.currentTime > handoff.at + 0.5))) cancelHandoff();
        if (e.type === 'playing' || e.type === 'pause' || e.type === 'ended' || e.type === 'error') resetStart();
        if (e.type === 'loadedmetadata' && video.paused) resetStart();
        if (e.type === 'playing') watchFirstFrame();
        if (e.type === 'playing' && !video.seeking && video.readyState >= 3) recovering = false;
        if (restored) resumeStream();
        if (e.type === 'emptied' || e.type === 'ended' || e.type === 'error' || source !== video.currentSrc) cancelSeek();
        if (e.type === 'play' && inFlight !== null && target === null) {
            clearTimeout(retryTimer);
            watchSeek();
        }
        if (deferred && !video.seeking && (video.paused || video.readyState >= 3)) commitSeek();
        if (lookup && (video.paused || !sameMovie())) finishLookup(true);
        if (inFlight !== null && !deferred && e.type === 'seeked' && !video.seeking) completed = true;
        let settled = false;
        if (inFlight !== null && !deferred && (e.type === 'timeupdate' ||
                (video.paused && (e.type === 'seeked' || e.type === 'canplay'))) && confirmed(video.currentTime)) {
            stopTracking();
            settled = true;
        }
        if (e.type === 'playing') started = true;
        if (e.type === 'timeupdate') {
            // Sparse progress checkpoints without polling or waking the overlay.
            const tick = Math.floor(video.currentTime);
            if (!settled && Math.abs(tick - lastTick) < (awake && !pointer ? 1 : 5)) return;
            lastTick = tick;
        }
        if (!pending) pending = requestAnimationFrame(report);
    }

    // Re-query after each change. The player replaces audio buttons when quality changes.
    const tabs = () => all('button.vjs-quality-option:enabled',popup);
    const audioRows = drawer => all('button.vjs-audio-option:enabled:not(.vjs-audio-option-error):not(.vjs-aspect-ratio-option)',drawer);
    const rows = () => audioRows(popup);
    const active = el => el.matches('.vjs-quality-option-active,.vjs-audio-option-active');
    const current = items => items.find(active) || items[0];
    const label = el => el.textContent.trim().replace(/\s+/g,' ');
    // A site-driven MP4 → HLS switch replaces currentSrc, cancelling the
    // normal seek watchdog. Reapply only the exact, still active rendition.
    let handoff = null;
    function closeHandoffDrawer() {
        const drawer = handoff.drawer;
        handoff.drawer = null;
        if (drawer && drawer.isConnected) {
            press(one('.vjs-settings-closeBtn',drawer));
            setTimeout(() => drawer.removeAttribute('data-v-handoff'),230);
        }
    }
    function cancelHandoff() {
        if (!handoff) return;
        clearTimeout(handoff.timer);
        closeHandoffDrawer();
        handoff = null;
    }
    function watchHandoff(row) {
        const name = label(row);
        if (!/\bHLS\b/i.test(name) || video.paused || active(row) || isStream() ||
            !rows().some(b => active(b) && /\bmp4\b/i.test(label(b)))) return;
        handoff = {name, at:video.currentTime, attempts:0, loads:0, timer:setTimeout(checkHandoff,3500)};
    }
    function checkHandoff() {
        const change = handoff;
        if (!change) return;
        if (!bound || !video.isConnected || video.ended || video.error || video.paused ||
            pointer || popup || lookup || document.hidden ||
            (!video.seeking && video.readyState >= 3 && video.currentTime > change.at + 0.5)) {
            cancelHandoff();
            return;
        }
        // Slow metadata should not consume either retry.
        if (!isStream() || !video.readyState) {
            if (++change.loads >= 5) cancelHandoff();
            else change.timer = setTimeout(checkHandoff,2000);
            return;
        }
        if (!change.drawer) {
            press(one('.vjs-quality-button',player));
            change.drawer = one('.vjs-settings-popup:not(.vjs-zoom-popup)');
            if (!change.drawer) { cancelHandoff(); return; }
            change.drawer.setAttribute('data-v-handoff','');
            // Let the site finish inserting and reordering rows before selecting.
            change.timer = setTimeout(checkHandoff,500);
            return;
        }
        const tracks = audioRows(change.drawer);
        const matches = tracks.filter(b => label(b) === change.name);
        if (matches.length !== 1 || !active(matches[0]) || tracks.filter(active).length !== 1 ||
            !present(matches[0])) {
            cancelHandoff();
            return;
        }
        press(matches[0]);
        if (handoff !== change) return;
        closeHandoffDrawer();
        if (handoff !== change) return;
        if (++change.attempts >= 2) cancelHandoff();
        else change.timer = setTimeout(checkHandoff,3500);
    }
    function matchingDash(tracks) {
        const selected = tracks.filter(active);
        if (selected.length !== 1) return null;
        const av1 = label(selected[0]).match(/^(.+?\s*DASH)\s*\(AV1\)$/i);
        if (!av1) return null;
        const matches = tracks.filter(el=>present(el) && label(el) === av1[1]);
        return matches.length === 1 ? matches[0] : null;
    }
    function describePicture() {
        const picture = video.videoWidth && video.videoHeight && started
            ? 'Кадр ' + video.videoWidth + ' × ' + video.videoHeight : '';
        const caption = [picture, audio].filter(Boolean).join('\u2003');
        if (popup.getAttribute('data-v-caption') !== caption) popup.setAttribute('data-v-caption',caption);
    }
    function describeOptions(){
        const tracks = rows(), names = tracks.map(label), counts = new Map(), order = new Map();
        const compatible = preferDash && matchingDash(tracks);
        audio = '';
        names.forEach(name => counts.set(name,(counts.get(name) || 0)+1));
        tracks.forEach((item,i) => {
            const name = names[i], n = (order.get(name) || 0)+1;
            order.set(name,n);
            const duplicate = counts.get(name)>1;
            if (duplicate) item.setAttribute('data-v-choice',String(n));
            else item.removeAttribute('data-v-choice');
            if (item === compatible) item.setAttribute('data-v-compatible','');
            else item.removeAttribute('data-v-compatible');
            item.setAttribute('aria-label','Озвучка, '+name+(duplicate?', вариант '+n+' из '+counts.get(name):'')+
                (item === compatible?', для CHiQ':''));
            item.setAttribute('aria-pressed',String(active(item)));
            if (active(item)) audio = 'Озвучка — ' + name + (duplicate?' № '+n:'');
        });
        tabs().forEach(item => {
            item.setAttribute('aria-label','Качество, '+label(item));
            item.setAttribute('aria-pressed',String(active(item)));
        });
        const close = one('.vjs-settings-closeBtn',popup);
        if (close) close.setAttribute('aria-label','Закрыть настройки');
        describePicture();
    }
    function highlight(el) {
        if (!el) return;
        if (focus) focus.removeAttribute('data-v-focus');
        focus = el;
        el.setAttribute('data-v-focus','');
        el.focus({preventScroll:true});
        el.scrollIntoView({block:'nearest',inline:'nearest'});
    }
    // Updates from the site can rebuild a list while the viewer is choosing.
    const optionsChanged = new MutationObserver(() => {
        if (!popup) return;
        if (!popup.isConnected) { closeMenu(); return; }
        describeOptions();
        const level = !focus || focus.matches('.vjs-quality-option');
        const choices = level ? tabs() : rows();
        if (choices.includes(focus)) return;
        const match = focus && choices.find(el => label(el) === label(focus) &&
            el.getAttribute('data-v-choice') === focus.getAttribute('data-v-choice'));
        highlight(match || current(choices) || current(tabs()) || current(rows()));
    });
    function closeMenu() {
        if (!popup) return;
        const old = popup;
        optionsChanged.disconnect();
        popup = null;
        if (focus) focus.removeAttribute('data-v-focus');
        focus = null;
        if (old.isConnected) press(one('.vjs-settings-closeBtn',old));
        // Keep the drawer styled during its exit transition.
        setTimeout(() => { if (old !== popup) old.removeAttribute('data-v-menu'); },230);
        report();
    }
    function openMenu() {
        if (popup) return;
        press(one('.vjs-quality-button',player));
        const el = one('.vjs-settings-popup:not(.vjs-zoom-popup)');
        if (!el) {
            // A changed layout should leave the original controls usable.
            detach();
            return;
        }
        popup = el;
        popup.removeAttribute('data-v-handoff');
        popup.setAttribute('data-v-menu','');
        describeOptions();
        // The site can show an empty drawer while it fetches the first choices.
        // Keep Back active and let the observer set focus when options appear.
        highlight(current(tabs()) || current(rows()));
        optionsChanged.observe(el,{childList:true,subtree:true,attributes:true,attributeFilter:['class','disabled']});
        optionsChanged.observe(player,{childList:true});
        report();
    }
    function menuKey(key) {
        if (!popup.isConnected || key === 'back') { closeMenu(); return; }
        const levels = tabs(), tracks = rows();
        const onLevel = levels.includes(focus);
        const list = onLevel ? levels : tracks;
        const index = list.indexOf(focus);
        if (key === 'ok') {
            if (index < 0) { highlight(current(tracks) || current(levels)); return; }
            if (!onLevel) watchHandoff(focus);
            press(focus);
            if (onLevel && popup.isConnected) highlight(current(rows()) || current(tabs()));
            else closeMenu();
        } else if (onLevel) {
            if (key === 'down') highlight(current(tracks));
            if (key === 'left' || key === 'right') highlight(levels[index + (key === 'left' ? -1 : 1)]);
        } else {
            if (key === 'up' && index <= 0 || key === 'left') highlight(current(levels));
            else if (key === 'up' || key === 'down') highlight(tracks[index + (key === 'up' ? -1 : 1)]);
        }
    }
    let startTimer = null, startExpired = false, firstFrame = null, presented = false;
    function resetStart() {
        clearTimeout(startTimer);
        startTimer = null;
        startExpired = false;
    }
    function watchFirstFrame() {
        if (presented || firstFrame !== null || !video.requestVideoFrameCallback || !video.cancelVideoFrameCallback) return;
        firstFrame = video.requestVideoFrameCallback(() => {
            firstFrame = null;
            if (!bound || !video.isConnected || video.ended || video.error) return;
            presented = true;
            port.postMessage('first_frame');
        });
    }
    function stopStartup() {
        resetStart();
        if (firstFrame !== null) video.cancelVideoFrameCallback(firstFrame);
        firstFrame = null;
        if (errorObserver) errorObserver.disconnect();
    }
    function unavailable() {
        if (!player || !player.classList.contains('vjs-error')) return false;
        port.postMessage('unavailable');
        return true;
    }
    let errorObserver;
    function playButton(key) {
        if (startTimer !== null && key === 'toggle' && !video.readyState) return;
        if (video.paused && !started) {
            if (startTimer !== null || !video.isConnected || video.error ||
                one('.vjs-ad-playing,.vast-ad-playing,.vjs-error')) return;
            startExpired = false;
            startTimer = setTimeout(() => {
                startTimer = null;
                if (!bound || started) return;
                startExpired = true;
                report();
            },20000);
        }
        if (key === 'restart') { press(one('.vjs-first-screen-restart-button',player)); return; }
        const resume = one('.vjs-first-screen-continue-button',player);
        if (resume && resume.getClientRects().length) { press(resume); return; }
        // Some episodes attach their source only when the viewer presses the site's large button.
        if ((key === 'play' || key === 'toggle') && !started && video.paused && !video.ended && !video.seeking && !video.currentTime &&
            video.readyState === 0 && !video.currentSrc && !video.src && !video.srcObject && !one('source[src]',video)) {
            const start = one('.custom-big-play-button',player.closest('.player-wrapper') || document);
            if (present(start) && !start.hidden && start.getAttribute('aria-disabled') !== 'true' && start.getClientRects().length) {
                press(start);
                return;
            }
        }
        press(one('.vjs-play-control',player));
    }
    function command(key) {
        if (!bound) return;
        if (key !== 'sleep' && key !== 'wake' && key !== 'panel') cancelHandoff();
        if (key === 'restore') { restoreByRequest(); return; }
        if (lookup && !['sleep','wake','panel'].includes(key)) {
            finishLookup(true);
            if (key === 'back') { report(); return; }
        }
        if (key === 'pause') resetStart();
        if (recovering && !restored && key !== 'pause') return;
        if (key !== 'sleep' && key !== 'panel' && key !== 'wake') {
            restored = null;
            recovering = false;
        }
        if (key === 'pointer') {
            pointer = true;
            root.removeAttribute('data-vesper');
            return;
        }
        if (key === 'panel') {
            pointer = false;
            root.setAttribute('data-vesper','');
            previous = '';
        }
        if (key === 'sleep') { awake = phase !== 'playing'; return; }
        awake = true;
        if (popup && key !== 'pause' && key !== 'play' && key !== 'toggle') {
            menuKey(key);
            return;
        }
        if (key === 'quality') { openMenu(); }
        if (key === 'crop') root.toggleAttribute('data-v-crop');
        if (key === 'backward' || key === 'forward') jump(key);
        if (key === 'restart' || key === 'toggle' || key === 'play' && video.paused || key === 'pause' && !video.paused) {
            playButton(key);
        }
        if (bound) report();
    }

    function detach() {
        if (!bound) return;
        cancelHandoff();
        stopStartup();
        finishLookup(true);
        bound = false;
        cancelSeek();
        optionsChanged.disconnect();
        if (pending) cancelAnimationFrame(pending);
        events.forEach(name => video.removeEventListener(name,onMedia));
        root.removeAttribute('data-vesper');
        root.removeAttribute('data-v-crop');
        style.remove();
        port.onmessage = null;
        port.postMessage('stock');
    }
    function mount() {
        root = document.documentElement;
        player = one('.video-js');
        if (unavailable()) return true;
        if (!player || player.classList.contains('vjs-content-not-ready')) return false;
        video = one('video',player);
        if (!video || !one('.vjs-play-control',player) || !one('.vjs-control-bar',player)) return false;
        started = !video.paused && video.readyState >= 3 && !video.seeking;
        bound = true;
        style = document.createElement('style');
        style.textContent = css;
        document.head.appendChild(style);
        root.setAttribute('data-vesper','');
        events.forEach(name => video.addEventListener(name,onMedia));
        errorObserver = new MutationObserver(unavailable);
        errorObserver.observe(player,{attributes:true,attributeFilter:['class']});
        if (started) watchFirstFrame();
        port.onmessage = e => { try { command(e.data); } catch (_) { detach(); } };
        checkRestore();
        report();
        return true;
    }
    let loadingObserver;
    function stopMounting() {
        if (loadingObserver) loadingObserver.disconnect();
        loadingObserver = null;
    }
    function initialize(e) {
        if (e.source !== parent || e.origin !== 'https://w1.z\u006fna.im' || e.data !== 'vesper:controls') return;
        window.removeEventListener('message',initialize);
        // The site's first screen can stay in vjs-content-not-ready for over
        // a minute. Wait for the DOM itself; polling used to give up at 15s
        // and leave the remote sending individual clicks for the whole film.
        function attempt() {
            try {
                if (bound || mount()) stopMounting();
            } catch (_) { stopMounting(); detach(); }
        }
        loadingObserver = new MutationObserver(attempt);
        loadingObserver.observe(document,{subtree:true, childList:true, attributes:true, attributeFilter:['class']});
        attempt();
    }
    window.addEventListener('pagehide',() => {
        cancelHandoff();
        stopStartup();
        finishLookup(true);
        stopMounting();
        cancelSeek();
        if (bound) port.postMessage('detached');
    });
    window.addEventListener('message',initialize);
})
