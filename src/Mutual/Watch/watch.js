// runs in every frame of the watch window. the video usually lives in an iframe from some other site,
// so ticks go down the frames with postMessage and reports come back up the same way.
// the seek/rate/lock-in part is syncscreen's sync.js
if (!window.__mw) {
  (function () {
    window.__mw = true;
    var MIN_AREA = 200 * 100;
    var isTop = window === window.top;
    var loadedAt = Date.now();
    // last click or key anywhere on the page. sites put the player's buttons (or a click catcher) in a
    // different frame than the video, so every frame says it got input and the top hands it back down
    var lastInput = -1e9, pageInput = -1e9, sentInput = 0;
    function mark() {
      lastInput = Date.now();
      if (isTop) pageInput = lastInput;
      else if (lastInput - sentInput > 200) { sentInput = lastInput; up({ k: 'input' }); }
    }
    ['pointerdown', 'mousedown', 'touchstart', 'keydown'].forEach(function (t) { document.addEventListener(t, mark, true); });
    function recentInput() { return Date.now() - Math.max(lastInput, pageInput) < 2000; }

    function area(el) { return el ? el.clientWidth * el.clientHeight : 0; }

    function largest() {
      var best = null, bestArea = MIN_AREA - 1;
      var els = document.querySelectorAll('video');
      for (var i = 0; i < els.length; i++) {
        var a = area(els[i]);
        if (a > bestArea) { best = els[i]; bestArea = a; }
      }
      return best;
    }

    function video() {
      var mp = document.getElementById('movie_player');
      return { mp: mp, v: mp ? mp.querySelector('video') : largest() };
    }

    // "video only": everything on the page hidden but the player, which fills the window.
    // the frame holding the video says so up the chain so each parent blows up the right iframe
    function style() {
      var st = document.getElementById('mw-style');
      if (st) return st;
      st = document.createElement('style');
      st.id = 'mw-style';
      st.textContent =
        'html,body{overflow:hidden!important;background:#000!important}' +
        'body *{visibility:hidden!important}' +
        '.mw-full,.mw-full *{visibility:visible!important}' +
        '.mw-full{position:fixed!important;left:0!important;top:0!important;width:100vw!important;height:100vh!important;' +
        'max-width:none!important;max-height:none!important;' +
        'z-index:2147483647!important;background:#000!important;margin:0!important;border:0!important;transform:none!important}' +
        '.mw-full video,video.mw-full{width:100vw!important;height:100vh!important;left:0!important;top:0!important;object-fit:contain!important}' +
        '.mw-anc{transform:none!important;filter:none!important;backdrop-filter:none!important;perspective:none!important;' +
        'contain:none!important;will-change:auto!important}';
      (document.head || document.documentElement).appendChild(st);
      return st;
    }

    var full = null, videoFrame = null, videoFrameAt = 0;
    function setFull(el) {
      if (el === full && (!el || el.classList.contains('mw-full'))) return;
      var old = document.querySelectorAll('.mw-full,.mw-anc');
      for (var i = 0; i < old.length; i++) old[i].classList.remove('mw-full', 'mw-anc');
      full = el;
      if (!el) return;
      el.classList.add('mw-full');
      for (var p = el.parentElement; p && p !== document.documentElement; p = p.parentElement) p.classList.add('mw-anc');
    }

    function frameFor(src) {
      var f = document.querySelectorAll('iframe,frame');
      for (var i = 0; i < f.length; i++) if (f[i].contentWindow === src) return f[i];
      return null;
    }

    function fit(on, mp, v) {
      if (videoFrame && (!videoFrame.isConnected || Date.now() - videoFrameAt > 3000)) videoFrame = null;
      var target = on ? (mp || v || videoFrame) : null;
      if (!target && !full) return;
      style().disabled = !target;
      setFull(target);
    }

    function up(msg) {
      msg.__mw = 1;
      if (isTop) { try { window.chrome.webview.postMessage(msg); } catch (e) {} }
      else try { window.parent.postMessage(msg, '*'); } catch (e) {}
    }

    function down(msg) {
      msg.__mw = 1;
      var f = document.querySelectorAll('iframe,frame');
      for (var i = 0; i < f.length; i++) try { f[i].contentWindow.postMessage(msg, '*'); } catch (e) {}
    }

    window.addEventListener('message', function (e) {
      var d = e.data;
      if (!d || d.__mw !== 1) return;
      if (e.source === window.parent && !isTop && d.k === 'tick') { if (d.inp) pageInput = d.inp; apply(d); down(d); return; }
      var f = frameFor(e.source);
      if (!f) return;
      if (d.k === 'video') { videoFrame = f; videoFrameAt = Date.now(); if (!isTop) up({ k: 'video' }); }
      else if (d.k === 'input') { if (isTop) pageInput = Date.now(); else up({ k: 'input' }); }
      else if (d.k === 'rep' || d.k === 'user' || d.k === 'dbg') up(d);
    });

    // you did something to the video yourself (not us syncing it), so your friend should get it too.
    // a pause always counts (autoplay never pauses anything). play and seek need a click or key somewhere
    // on the page in the last 2 s, so autoplay and "pick up where you left off" dont count.
    // a seek can take a while to land, play and pause fire right away
    function ours(v, what) {
      return performance.now() - (v['__mw' + what] || -1e9) < (what === 'Seek' ? 3000 : 500);
    }

    function onMedia(e) {
      var v = e.target;
      if (!v || v.tagName !== 'VIDEO' || area(v) < MIN_AREA) return;
      if (e.type === 'pause' && ours(v, 'Pause')) return;
      if (e.type === 'play' && ours(v, 'Play')) return;
      if (e.type === 'seeked' && ours(v, 'Seek')) return;
      var mp = document.getElementById('movie_player');
      if (mp && mp.classList.contains('ad-showing')) return;
      if (e.type === 'pause') {
        if (v.ended || Date.now() - loadedAt < 2000) return note('pause ignored: ' + (v.ended ? 'ended' : 'page just loaded'));
        return up({ k: 'user', cur: v.currentTime, paused: true, what: 'pause' });
      }
      if (recentInput()) return up({ k: 'user', cur: v.currentTime, paused: v.paused, what: e.type });
      // the click might have been in another frame and the word hasnt come down yet
      setTimeout(function () {
        if (recentInput()) up({ k: 'user', cur: v.currentTime, paused: v.paused, what: e.type });
        else note(e.type + ' ignored: no click or key');
      }, 400);
    }
    function note(msg) { up({ k: 'dbg', msg: msg }); }
    document.addEventListener('play', onMedia, true);
    document.addEventListener('pause', onMedia, true);
    document.addEventListener('seeked', onMedia, true);

    // youtube's player keeps its own idea of playing/paused. poke the video under it and it sits on a
    // spinner forever, so youtube goes thru its own api
    var yt = null;
    function seek(v, t) { v.__mwSeek = performance.now(); if (yt && yt.seekTo) yt.seekTo(t, true); else v.currentTime = t; }
    function pause(v) {
      if (yt && yt.getPlayerState ? yt.getPlayerState() === 2 : v.paused) return;
      v.__mwPause = performance.now();
      if (yt && yt.pauseVideo) yt.pauseVideo(); else v.pause();
    }
    function play(v) {
      if (!v.paused) return;
      v.__mwPlay = performance.now();
      if (yt && yt.playVideo) { yt.playVideo(); return; }
      var p = v.play();
      if (p && p.catch) p.catch(function () {});
    }

    function apply(d) {
      var t = d.t, paused = d.paused;
      var late = d.sent ? Math.max(0, Math.min(2000, Date.now() - d.sent)) : 0;
      if (!paused) t += late / 1000;
      var o = video(), mp = o.mp, v = o.v;
      yt = mp;
      fit(d.fit, mp, v);
      if (!v) return;
      if (!isTop) up({ k: 'video' });

      if (mp && mp.classList.contains('ad-showing')) {
        v.muted = true; v.__mwAdMuted = true;
        if (isFinite(v.duration) && v.duration > 0) v.currentTime = v.duration;
        var skip = document.querySelector('.ytp-skip-ad-button,.ytp-ad-skip-button,.ytp-ad-skip-button-modern');
        if (skip) skip.click();
        return;
      }
      if (v.muted && v.__mwAdMuted) { v.muted = false; v.__mwAdMuted = false; }

      var res = { k: 'rep', cur: v.currentTime, dur: 0, paused: v.paused, state: '' };
      if (v.error) { res.state = 'error'; up(res); return; }
      if (isNaN(v.duration)) { res.state = 'loading'; up(res); return; }
      var live = !isFinite(v.duration);
      if (!live) res.dur = v.duration; else res.live = true;
      if (!d.on) { res.state = 'solo'; up(res); return; }

      if (!live && t >= v.duration - 0.3) {
        pause(v);
        res.state = 'ended'; up(res); return;
      }

      if (paused) {
        pause(v);
        v.playbackRate = 1;
        if (!live && !v.seeking && Math.abs(v.currentTime - t) > 0.04) seek(v, t);
        res.cur = v.currentTime; res.paused = true; res.state = 'paused';
        up(res); return;
      }

      if (v.paused) { play(v); v.__mwLocked = false; v.__mwTries = 0; v.__mwLead = 0; }
      if (live) { res.state = 'live'; up(res); return; }

      var diff = t - v.currentTime, a = Math.abs(diff);
      res.drift = -diff;
      var key = (v.currentSrc || v.src) + '|' + Math.round(v.duration);
      if (v.__mwKey !== key) { v.__mwKey = key; v.__mwLocked = false; v.__mwTries = 0; v.__mwLead = 0; }
      if (v.seeking || v.readyState < 3) { res.state = 'buffering'; up(res); return; }
      if (!v.__mwLocked && v.__mwTries >= 4) v.__mwLocked = true;
      if (a > 1.0 || (!v.__mwLocked && a > 0.1)) {
        if (a > 1.0) { v.__mwLocked = false; v.__mwTries = 0; }
        else v.__mwLead = Math.max(0, Math.min(1, v.__mwLead + diff));
        seek(v, t + v.__mwLead);
        v.__mwTries++;
        v.playbackRate = 1;
        res.state = 'seek';
      } else {
        if (a <= 0.1) v.__mwLocked = true;
        v.playbackRate = a > 0.04 ? (diff > 0 ? 1.05 : 0.95) : 1;
        res.state = 'synced';
      }
      up(res);
    }

    // the app calls this on the top frame 4 times a second
    window.__mwTick = function (on, t, paused, sent, fitOn) {
      var d = { k: 'tick', on: on, t: t, paused: paused, sent: sent, fit: fitOn, inp: pageInput };
      apply(d);
      down(d);
    };
  })();
}
