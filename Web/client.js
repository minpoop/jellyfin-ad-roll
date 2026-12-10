/*
 * Ad Roll web client: YouTube-style ads for the Jellyfin web/desktop app.
 *
 * Overlay mode (default): ads play in a layer over the paused video. The
 * show never reloads, so going back to it is instant. Ads are downloaded a
 * few seconds before each break so they start instantly too.
 *  - Pre-roll: when a movie/episode starts, it pauses and the ad plays on top.
 *  - Mid-roll: at each break point, same thing.
 *  - "Ad 1 of 2 · 0:07" badge, "Skip in 5" then "Skip Ad".
 *  - Yellow markers on the timeline and an "Ad in 5" warning.
 *
 * Server mode (overlay off, or ads the server queued, e.g. Cinema Mode): the
 * same badge/skip UI on the server-queued ad, and a smooth return to the show.
 */
(function () {
    'use strict';
    if (window.__adRollLoaded) { return; }
    window.__adRollLoaded = true;

    var TICKS = 10000000;
    var state = null;
    var stateAt = 0;
    var polling = false;
    var requested = {};
    var endingSent = {};
    var skipBusy = false;
    var adKey = null;
    var ui = null;
    var markerKey = null;

    // Overlay mode
    var overlay = null;          // the running overlay break, or null
    var pending = {};            // itemId:breakIndex -> Promise<ids>, prefetched
    var blobs = {};              // adId -> Promise<objectURL>
    var lastItem = null;         // last item id seen in state
    var lastWasAd = false;       // previous item was a server-queued ad

    // ------------------------------------------------------------ helpers

    function api() { return window.ApiClient; }

    function video() {
        var vids = document.querySelectorAll('video');
        for (var i = 0; i < vids.length; i++) {
            var v = vids[i];
            if (v.id !== 'adroll-video' && (v.currentSrc || v.src)) { return v; }
        }
        return null;
    }

    function pick(o, k) {
        if (o == null) { return undefined; }
        return o[k] !== undefined ? o[k] : o[k.charAt(0).toLowerCase() + k.slice(1)];
    }

    function normalize(s) {
        return {
            ItemId: pick(s, 'ItemId'),
            IsAd: !!pick(s, 'IsAd'),
            OverlayMode: !!pick(s, 'OverlayMode'),
            PreRoll: !!pick(s, 'PreRoll'),
            AdsPerPlay: pick(s, 'AdsPerPlay') || 0,
            AdsPerBreak: pick(s, 'AdsPerBreak') || 1,
            RunTimeTicks: pick(s, 'RunTimeTicks') || 0,
            PositionTicks: pick(s, 'PositionTicks') || 0,
            IsPaused: !!pick(s, 'IsPaused'),
            Breaks: pick(s, 'Breaks') || [],
            BreaksDone: pick(s, 'BreaksDone') || [],
            SkipAfterSeconds: pick(s, 'SkipAfterSeconds') || 0,
            WarningSeconds: pick(s, 'WarningSeconds') || 0,
            ShowMarkers: pick(s, 'ShowMarkers') !== false
        };
    }

    function send(type, path, params) {
        var a = api();
        if (!a || !a.ajax || !a.getUrl || !a.deviceId) { return Promise.resolve(null); }
        var query = Object.assign({ deviceId: a.deviceId() }, params || {});
        var req = { type: type, url: a.getUrl(path, query) };
        if (type === 'GET') { req.dataType = 'json'; }
        return a.ajax(req).catch(function () { return null; });
    }

    function fmt(seconds) {
        seconds = Math.max(0, Math.ceil(seconds));
        var m = Math.floor(seconds / 60);
        var s = seconds % 60;
        return m + ':' + (s < 10 ? '0' : '') + s;
    }

    function positionTicks(v) {
        var slider = document.querySelector('.osdPositionSlider');
        if (slider && state.RunTimeTicks) {
            var value = parseFloat(slider.value);
            var max = parseFloat(slider.max) || 100;
            if (!isNaN(value)) { return value / max * state.RunTimeTicks; }
        }
        var running = state.IsPaused || (v && v.paused) ? 0 : (Date.now() - stateAt) * 10000;
        return state.PositionTicks + running;
    }

    // ---------------------------------------------------- ad downloading

    function nextAdIds(count) {
        return send('GET', 'AdRoll/NextAds', { count: count }).then(function (ids) {
            return Array.isArray(ids) ? ids : [];
        });
    }

    // Download the whole ad file now so it starts instantly later.
    function loadAd(id) {
        if (!blobs[id]) {
            var a = api();
            var url = a.getUrl('Videos/' + id + '/stream', { static: true });
            blobs[id] = fetch(url, { headers: { Authorization: 'MediaBrowser Token="' + a.accessToken() + '"' } })
                .then(function (r) { if (!r.ok) { throw new Error('ad ' + r.status); } return r.blob(); })
                .then(function (b) { return URL.createObjectURL(b); });
            blobs[id].catch(function () { delete blobs[id]; });
        }
        return blobs[id];
    }

    function freeAd(id) {
        if (!blobs[id]) { return; }
        blobs[id].then(function (u) { URL.revokeObjectURL(u); }).catch(function () {});
        delete blobs[id];
    }

    function prefetch(key, count) {
        if (!pending[key]) {
            pending[key] = nextAdIds(count).then(function (ids) {
                ids.forEach(loadAd);
                return ids;
            });
        }
        return pending[key];
    }

    // ----------------------------------------------------------------- UI

    function ensureUi() {
        if (ui && document.body.contains(ui.box)) { return; }

        var css = document.createElement('style');
        css.textContent = [
            '#adroll-layer{position:fixed;inset:0;z-index:99990;background:#000;display:none}',
            '#adroll-video{width:100%;height:100%;object-fit:contain;background:#000}',
            '#adroll-badge{position:fixed;left:1.5em;bottom:8em;z-index:100000;display:none;background:#fc0;color:#000;font-weight:700;padding:.3em .7em;border-radius:.25em;font-size:.95em}',
            '#adroll-box{position:fixed;right:0;bottom:8em;z-index:100000;display:none}',
            '#adroll-skip{font:inherit;font-size:1.05em;color:#fff;background:rgba(0,0,0,.78);border:1px solid rgba(255,255,255,.45);border-right:0;padding:.75em 1.5em;cursor:pointer;min-width:9em}',
            '#adroll-skip[disabled]{cursor:default;color:rgba(255,255,255,.85)}',
            '#adroll-skip:not([disabled]):hover{background:rgba(40,40,40,.9)}',
            '#adroll-warn{position:fixed;right:1.5em;bottom:8em;z-index:100000;display:none;background:rgba(0,0,0,.75);color:#fff;padding:.5em 1em;border-radius:.3em;border-left:4px solid #fc0}',
            '.adroll-markers{position:absolute;left:0;right:0;top:50%;height:0;pointer-events:none;z-index:2}',
            '.adroll-marker{position:absolute;top:0;width:4px;height:.55em;transform:translate(-50%,-50%);background:#fc0;border-radius:1px}',
            'body.adroll-ad .btnNextTrack,body.adroll-ad .btnPreviousTrack{display:none!important}',
            'body.adroll-ad .osdPositionSlider{pointer-events:none}'
        ].join('\n');
        document.head.appendChild(css);

        var layer = document.createElement('div');
        layer.id = 'adroll-layer';
        var adVideo = document.createElement('video');
        adVideo.id = 'adroll-video';
        adVideo.playsInline = true;
        adVideo.addEventListener('ended', function () { nextOverlayAd(); });
        adVideo.addEventListener('error', function () { if (overlay) { nextOverlayAd(); } });
        layer.appendChild(adVideo);

        var badge = document.createElement('div');
        badge.id = 'adroll-badge';

        var box = document.createElement('div');
        box.id = 'adroll-box';
        var skip = document.createElement('button');
        skip.id = 'adroll-skip';
        skip.type = 'button';
        skip.addEventListener('click', onSkip);
        box.appendChild(skip);

        var warn = document.createElement('div');
        warn.id = 'adroll-warn';

        document.body.appendChild(layer);
        document.body.appendChild(badge);
        document.body.appendChild(box);
        document.body.appendChild(warn);
        ui = { layer: layer, adVideo: adVideo, badge: badge, box: box, skip: skip, warn: warn };
    }

    function show(el, on) {
        el.style.display = on ? (el === ui.box ? 'flex' : 'block') : 'none';
    }

    function drawSkip(elapsed) {
        var wait = Math.ceil(state ? state.SkipAfterSeconds - elapsed : 0);
        if (wait > 0) {
            ui.skip.disabled = true;
            ui.skip.textContent = 'Skip in ' + wait;
        } else {
            ui.skip.disabled = skipBusy;
            ui.skip.textContent = 'Skip Ad ⏭';
        }
        show(ui.box, true);
    }

    function clearMarkers() {
        document.querySelectorAll('.adroll-markers').forEach(function (m) { m.remove(); });
        markerKey = null;
    }

    function drawMarkers() {
        var slider = document.querySelector('.osdPositionSlider');
        if (!state.ShowMarkers || !slider || !state.RunTimeTicks || !state.Breaks.length) {
            clearMarkers();
            return;
        }

        var host = slider.parentElement;
        var key = state.ItemId + '|' + state.Breaks.join(',');
        if (markerKey === key && host.querySelector('.adroll-markers')) { return; }

        clearMarkers();
        if (getComputedStyle(host).position === 'static') { host.style.position = 'relative'; }

        var layer = document.createElement('div');
        layer.className = 'adroll-markers';
        state.Breaks.forEach(function (b) {
            var tick = document.createElement('div');
            tick.className = 'adroll-marker';
            tick.style.left = (b / state.RunTimeTicks * 100) + '%';
            layer.appendChild(tick);
        });
        host.appendChild(layer);
        markerKey = key;
    }

    function hideAll() {
        if (!ui) { return; }
        show(ui.badge, false);
        show(ui.box, false);
        show(ui.warn, false);
        document.body.classList.remove('adroll-ad');
        clearMarkers();
        adKey = null;
    }

    // ------------------------------------------------------ overlay break

    function startOverlay(key, count, breakIndex) {
        var main = video();
        if (!main || overlay) { return; }
        var idsPromise = prefetch(key, count);
        delete pending[key];
        ensureUi();

        overlay = { ids: [], i: -1, main: main, resume: !main.paused, itemId: state && state.ItemId };
        main.pause();
        show(ui.layer, true);
        show(ui.warn, false);
        skipBusy = false;

        if (breakIndex >= 0) { send('POST', 'AdRoll/BreakDone', { index: breakIndex }); }

        idsPromise.then(function (ids) {
            if (!overlay) { return; }
            overlay.ids = ids;
            nextOverlayAd();
        }).catch(endOverlay);
    }

    function nextOverlayAd() {
        if (!overlay) { return; }
        var prev = overlay.ids[overlay.i];
        if (prev) { freeAd(prev); }

        overlay.i += 1;
        if (overlay.i >= overlay.ids.length) { endOverlay(); return; }

        var mine = overlay;
        loadAd(overlay.ids[overlay.i]).then(function (url) {
            if (overlay !== mine) { return; }
            skipBusy = false;
            ui.adVideo.src = url;
            return ui.adVideo.play();
        }).catch(function () {
            // Can't play this one (e.g. a format the browser can't play): next.
            if (overlay === mine) { nextOverlayAd(); }
        });
    }

    function endOverlay() {
        if (!overlay) { return; }
        var main = overlay.main;
        var resume = overlay.resume;
        overlay = null;

        ui.adVideo.pause();
        ui.adVideo.removeAttribute('src');
        ui.adVideo.load();
        show(ui.layer, false);
        show(ui.badge, false);
        show(ui.box, false);

        if (resume && main && document.body.contains(main)) {
            main.play().catch(function () {});
        }
    }

    function onSkip() {
        if (ui.skip.disabled || skipBusy) { return; }
        skipBusy = true;
        ui.skip.disabled = true;

        if (overlay) {
            nextOverlayAd();
            return;
        }

        // A server-queued ad.
        send('POST', 'AdRoll/Skip').then(function () {
            setTimeout(function () { skipBusy = false; }, 3000);
        });
    }

    // Keyboard shortcuts (space, arrows) would control the hidden show.
    document.addEventListener('keydown', function (e) {
        if (overlay) {
            e.stopPropagation();
            e.preventDefault();
        }
    }, true);

    // --------------------------------------------------------------- loop

    function poll() {
        if (polling) { return; }
        if (!video()) { state = null; return; }
        polling = true;
        send('GET', 'AdRoll/State', { overlay: true }).then(function (s) {
            state = s ? normalize(s) : null;
            stateAt = Date.now();
        }).finally(function () { polling = false; });
    }

    function renderOverlay() {
        var v = ui.adVideo;
        var t = v.currentTime || 0;
        var dur = isFinite(v.duration) && v.duration > 0 ? v.duration : 0;
        var count = overlay.ids.length;
        var label = count > 1 ? 'Ad ' + (overlay.i + 1) + ' of ' + count : 'Ad';
        ui.badge.textContent = dur ? label + ' · ' + fmt(dur - t) : label;
        show(ui.badge, overlay.i >= 0);
        if (overlay.i >= 0) { drawSkip(t); } else { show(ui.box, false); }

        // The show was closed or changed underneath us.
        var main = video();
        if (!main || main !== overlay.main) { endOverlay(); return; }
        if (!main.paused) { main.pause(); }
    }

    function renderServerAd(v) {
        document.body.classList.add('adroll-ad');
        clearMarkers();
        show(ui.warn, false);
        if (adKey !== state.ItemId) { adKey = state.ItemId; skipBusy = false; delete endingSent[state.ItemId]; }

        var t = v.currentTime || 0;
        var dur = isFinite(v.duration) && v.duration > 0 ? v.duration : state.RunTimeTicks / TICKS;
        ui.badge.textContent = 'Ad · ' + fmt(dur - t);
        show(ui.badge, true);

        // Just before the ad ends, ask the server to start the video at the
        // right spot (avoids loading it at 0:00 and then jumping).
        if (dur - t <= 0.5 && !v.paused && !endingSent[state.ItemId]) {
            endingSent[state.ItemId] = true;
            send('POST', 'AdRoll/AdEnding');
        }

        drawSkip(t);
    }

    function render() {
        if (overlay) { ensureUi(); renderOverlay(); return; }

        var v = video();
        if (!v || !state) { hideAll(); return; }
        ensureUi();

        // Track item changes (for overlay pre-rolls).
        var newItem = state.ItemId !== lastItem;
        var cameAfterAd = lastWasAd;
        if (newItem) {
            lastItem = state.ItemId;
            lastWasAd = state.IsAd;
        }

        if (state.IsAd) { renderServerAd(v); return; }

        document.body.classList.remove('adroll-ad');
        show(ui.badge, false);
        show(ui.box, false);
        adKey = null;
        drawMarkers();

        var pos = positionTicks(v);
        var playing = !v.paused && !state.IsPaused;

        // Overlay pre-roll: a movie/episode just started from the beginning,
        // and Cinema Mode didn't already play an ad before it.
        if (newItem && state.OverlayMode && state.PreRoll && !cameAfterAd
            && pos < 10 * TICKS && state.PositionTicks < 10 * TICKS) {
            startOverlay(state.ItemId + ':pre', state.AdsPerPlay, -1);
            return;
        }

        var next = null;
        var nextIndex = -1;
        state.Breaks.forEach(function (b, i) {
            var key = state.ItemId + ':' + i;
            if (state.BreaksDone.indexOf(i) !== -1 || requested[key]) { return; }

            if (playing && pos >= b && pos < b + 5 * TICKS) {
                requested[key] = true;
                if (state.OverlayMode) {
                    startOverlay(key, state.AdsPerBreak, i);
                } else {
                    send('POST', 'AdRoll/Break', { positionTicks: Math.floor(pos) });
                }
                return;
            }

            if (b > pos && (next === null || b < next)) { next = b; nextIndex = i; }
        });

        if (overlay) { return; }

        var secs = next === null ? Infinity : Math.ceil((next - pos) / TICKS);

        // Download the next break's ads a little early.
        if (state.OverlayMode && secs <= state.WarningSeconds + 10) {
            prefetch(state.ItemId + ':' + nextIndex, state.AdsPerBreak);
        }

        if (playing && state.WarningSeconds > 0 && secs <= state.WarningSeconds) {
            ui.warn.textContent = 'Ad in ' + secs;
            show(ui.warn, true);
        } else {
            show(ui.warn, false);
        }
    }

    setInterval(poll, 1000);
    setInterval(render, 250);
})();
