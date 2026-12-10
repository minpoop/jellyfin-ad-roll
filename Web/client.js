/*
 * Ad Roll web client: YouTube-style ad UI for the Jellyfin web/desktop app.
 *  - During an ad: "Ad · 0:07" badge, native Next/Prev and seeking hidden,
 *    "Skip in 5" that turns into a "Skip Ad" button.
 *  - During a video: yellow markers on the timeline at each mid-roll break,
 *    an "Ad in 5" warning, and the break is requested at the exact moment.
 * Talks to the plugin's /AdRoll endpoints through the web app's ApiClient.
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
    var skipBusy = false;
    var adKey = null;
    var ui = null;
    var markerKey = null;
    var endingSent = {};

    // ------------------------------------------------------------ helpers

    function api() { return window.ApiClient; }

    function video() {
        var v = document.querySelector('video');
        return v && (v.currentSrc || v.src) ? v : null;
    }

    function pick(o, k) {
        if (o == null) { return undefined; }
        return o[k] !== undefined ? o[k] : o[k.charAt(0).toLowerCase() + k.slice(1)];
    }

    function normalize(s) {
        return {
            ItemId: pick(s, 'ItemId'),
            IsAd: !!pick(s, 'IsAd'),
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

    // ----------------------------------------------------------------- UI

    function ensureUi() {
        if (ui && document.body.contains(ui.box)) { return; }

        var css = document.createElement('style');
        css.textContent = [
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

        var badge = document.createElement('div');
        badge.id = 'adroll-badge';

        var box = document.createElement('div');
        box.id = 'adroll-box';
        var skip = document.createElement('button');
        skip.id = 'adroll-skip';
        skip.type = 'button';
        skip.addEventListener('click', function () {
            if (skip.disabled || skipBusy) { return; }
            skipBusy = true;
            skip.disabled = true;
            send('POST', 'AdRoll/Skip').then(function () {
                setTimeout(function () { skipBusy = false; }, 3000);
            });
        });
        box.appendChild(skip);

        var warn = document.createElement('div');
        warn.id = 'adroll-warn';

        document.body.appendChild(badge);
        document.body.appendChild(box);
        document.body.appendChild(warn);
        ui = { badge: badge, box: box, skip: skip, warn: warn };
    }

    function show(el, on) { el.style.display = on ? (el === ui.box ? 'flex' : 'block') : 'none'; }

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

    // --------------------------------------------------------------- loop

    function poll() {
        if (polling) { return; }
        if (!video()) { state = null; return; }
        polling = true;
        send('GET', 'AdRoll/State').then(function (s) {
            state = s ? normalize(s) : null;
            stateAt = Date.now();
        }).finally(function () { polling = false; });
    }

    function render() {
        var v = video();
        if (!v || !state) { hideAll(); return; }
        ensureUi();

        if (state.IsAd) {
            document.body.classList.add('adroll-ad');
            clearMarkers();
            show(ui.warn, false);
            if (adKey !== state.ItemId) { adKey = state.ItemId; skipBusy = false; delete endingSent[state.ItemId]; }

            var t = v.currentTime || 0;
            var dur = isFinite(v.duration) && v.duration > 0 ? v.duration : state.RunTimeTicks / TICKS;
            ui.badge.textContent = 'Ad · ' + fmt(dur - t);

            // Just before the ad ends, ask the server to start the video at
            // the right spot (avoids loading it at 0:00 and then jumping).
            if (dur - t <= 0.5 && !v.paused && !endingSent[state.ItemId]) {
                endingSent[state.ItemId] = true;
                send('POST', 'AdRoll/AdEnding');
            }
            show(ui.badge, true);

            var wait = Math.ceil(state.SkipAfterSeconds - t);
            if (wait > 0) {
                ui.skip.disabled = true;
                ui.skip.textContent = 'Skip in ' + wait;
            } else {
                ui.skip.disabled = skipBusy;
                ui.skip.textContent = 'Skip Ad ⏭';
            }
            show(ui.box, true);
            return;
        }

        // A normal video.
        document.body.classList.remove('adroll-ad');
        show(ui.badge, false);
        show(ui.box, false);
        adKey = null;
        drawMarkers();

        var pos = positionTicks(v);
        var playing = !v.paused && !state.IsPaused;
        var next = null;

        state.Breaks.forEach(function (b, i) {
            if (state.BreaksDone.indexOf(i) !== -1) { return; }
            var key = state.ItemId + ':' + i;
            // Right at the break: ask the server to start it now.
            if (playing && pos >= b && pos < b + 5 * TICKS && !requested[key]) {
                requested[key] = true;
                send('POST', 'AdRoll/Break', { positionTicks: Math.floor(pos) });
            }
            if (b > pos && (next === null || b < next)) { next = b; }
        });

        var secs = next === null ? Infinity : Math.ceil((next - pos) / TICKS);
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
