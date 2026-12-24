// ホスト側の再生エンジン（自前のプレーヤー）を <video> 要素に似た形で扱うためのアダプター。
// 映像そのものはホストが WebView2 の下の子ウィンドウへ描画し、このページは背景を透過にして
// 操作画面だけを重ねる。video-glue.js は <video> と同じ感覚（currentTime / paused / play() /
// イベント）でこのオブジェクトを操作する。
//
// ホストとのやり取り:
//   invoke('player_load', { path, gen, paused }) / invoke('player_seek', { time }) / invoke('player_set', { ... })
//   listen('player_state', { gen, time, duration, pause, eof, speed, ... })  変化した項目だけ
//   listen('player_event', { gen, type: 'loaded' | 'restart' | 'error', message })
(() => {
  'use strict';

  function create(surface) {
    const invoke = window.invoke;
    const bus = new EventTarget();
    const fire = (type) => bus.dispatchEvent(new Event(type));
    const send = (props) => { invoke('player_set', props).catch(() => {}); };

    let gen = 0;            // 読み込み番号。古い読み込みの通知を捨てる
    let opened = false;     // 何か開いているか
    let loaded = false;     // 今の読み込みでメタデータが届いたか
    let firstFrame = false; // 今の読み込みで最初のフレームが出たか
    let paused = true, ended = false;
    let time = 0, duration = NaN, buffered = 0;
    let volume = 1, muted = false, rate = 1, loop = false;
    let width = 0, height = 0;
    let seekTarget = null;  // シーク要求中の目標位置（完了までホストの位置通知より優先する）
    let seekTimer = null, seekQueued = null, seekSentAt = 0;
    const SEEK_INTERVAL_MS = 40; // スクラブ中のシーク要求の間隔

    function flushSeek() {
      seekTimer = null;
      if (seekQueued === null) return;
      const t = seekQueued; seekQueued = null;
      seekSentAt = performance.now();
      invoke('player_seek', { time: t }).catch(() => {});
    }
    function requestSeek(t) {
      seekQueued = t;
      if (seekTimer) return;
      const wait = SEEK_INTERVAL_MS - (performance.now() - seekSentAt);
      if (wait <= 0) flushSeek(); else seekTimer = setTimeout(flushSeek, wait);
    }

    const vid = {
      autoplay: true,
      get paused() { return paused; },
      get ended() { return ended; },
      get duration() { return duration; },
      get videoWidth() { return width; },
      get videoHeight() { return height; },
      /** メタデータが届いていれば 1、最初のフレームが出ていれば 4。 */
      get readyState() { return firstFrame ? 4 : loaded ? 1 : 0; },
      /** 読み込み済みの終端（秒）。 */
      get bufferedEnd() { return buffered; },

      get currentTime() { return seekTarget !== null ? seekTarget : time; },
      set currentTime(t) {
        if (!opened) return;
        const max = isFinite(duration) ? duration : Infinity;
        t = Math.max(0, Math.min(max, +t || 0));
        seekTarget = t;
        ended = false;
        requestSeek(t);
        fire('seeking');
        fire('timeupdate');
      },

      get volume() { return volume; },
      set volume(v) {
        v = Math.max(0, Math.min(1, +v || 0));
        if (v === volume) return;
        volume = v; send({ volume: v }); fire('volumechange');
      },
      get muted() { return muted; },
      set muted(m) {
        m = !!m;
        if (m === muted) return;
        muted = m; send({ mute: m }); fire('volumechange');
      },
      get playbackRate() { return rate; },
      set playbackRate(r) {
        r = +r || 1;
        if (r === rate) return;
        rate = r; send({ speed: r }); fire('ratechange');
      },
      get loop() { return loop; },
      set loop(l) {
        l = !!l;
        if (l === loop) return;
        loop = l; send({ loop: l });
      },

      play() {
        if (!opened) return Promise.resolve();
        if (ended) {
          // 終端で止まっている状態からの再生は先頭から（<video> と同じ）。
          ended = false; seekTarget = 0; requestSeek(0);
        }
        if (paused) { paused = false; send({ pause: false }); fire('play'); }
        return Promise.resolve();
      },
      pause() {
        if (!opened || paused) return;
        paused = true; send({ pause: true }); fire('pause');
      },

      /** ファイルを開く（再生中のものと置き換える）。 */
      open(path) {
        gen++;
        opened = true; loaded = false; firstFrame = false; ended = false;
        time = 0; duration = NaN; buffered = 0; width = 0; height = 0;
        seekTarget = null; seekQueued = null;
        const wasPaused = paused;
        paused = !vid.autoplay;
        invoke('player_load', { path, gen, paused }).catch(() => {});
        if (paused !== wasPaused) fire(paused ? 'pause' : 'play');
        fire('durationchange');
        fire('timeupdate');
      },

      /** A-B リピートの区間（秒）。null で解除。区間の端での折り返しはホストが行う。 */
      setAbLoop(a, b) { send({ ab_a: a, ab_b: b }); },
      /** 右側を覆う詳細ペインの幅の割合（0〜1）。映像を残りの領域に収める。 */
      setRightMargin(ratio) { send({ margin_right: ratio }); },

      addEventListener(type, fn, opts) {
        // クリック類は映像の位置にある（透明な）要素で受ける。
        if (type === 'click' || type === 'dblclick') surface.addEventListener(type, fn, opts);
        else bus.addEventListener(type, fn, opts);
      },
      removeEventListener(type, fn, opts) {
        if (type === 'click' || type === 'dblclick') surface.removeEventListener(type, fn, opts);
        else bus.removeEventListener(type, fn, opts);
      },
      classList: surface.classList,
    };

    function onState(s) {
      if (!s || s.gen !== gen) return;
      const has = (k) => Object.prototype.hasOwnProperty.call(s, k);
      if (has('width') && typeof s.width === 'number') width = s.width;
      if (has('height') && typeof s.height === 'number') height = s.height;
      if (has('duration')) {
        const d = typeof s.duration === 'number' && s.duration > 0 ? s.duration : NaN;
        if (d !== duration && !(isNaN(d) && isNaN(duration))) {
          duration = d;
          fire('durationchange');
          if (!loaded && !isNaN(d)) { loaded = true; fire('loadedmetadata'); }
        }
      }
      if (has('buffered') && typeof s.buffered === 'number') { buffered = s.buffered; fire('progress'); }
      if (has('time') && typeof s.time === 'number' && seekTarget === null) { time = s.time; fire('timeupdate'); }
      if (has('volume') && typeof s.volume === 'number' && Math.abs(s.volume - volume) > 1e-3) { volume = s.volume; fire('volumechange'); }
      if (has('mute') && typeof s.mute === 'boolean' && s.mute !== muted) { muted = s.mute; fire('volumechange'); }
      if (has('speed') && typeof s.speed === 'number' && Math.abs(s.speed - rate) > 1e-6) { rate = s.speed; fire('ratechange'); }
      // 終端到達は pause より先に反映する（pause の受け手が vid.ended を見るため）。
      const eofNow = has('eof') && s.eof === true && !ended;
      if (has('eof') && s.eof !== true) ended = false;
      if (eofNow) {
        ended = true;
        if (isFinite(duration)) { time = duration; seekTarget = null; }
      }
      if (has('pause') && typeof s.pause === 'boolean' && s.pause !== paused) {
        paused = s.pause;
        fire(paused ? 'pause' : 'play');
      }
      if (eofNow) {
        if (!paused) { paused = true; fire('pause'); }
        fire('timeupdate');
        fire('ended');
      }
    }

    function onEvent(e) {
      if (!e || e.gen !== gen) return;
      if (e.type === 'restart') {
        // シーク（または読み込み）後の最初のフレームが出た。
        if (seekQueued === null && !seekTimer) {
          if (seekTarget !== null) time = seekTarget;
          seekTarget = null;
        }
        if (!firstFrame) { firstFrame = true; fire('loadeddata'); }
        fire('seeked');
        fire('timeupdate');
      } else if (e.type === 'error') {
        opened = false;
        vid.errorMessage = e.message || '';
        fire('error');
      }
    }

    const ev = window.__TAURI__ && window.__TAURI__.event;
    if (ev) {
      ev.listen('player_state', (m) => onState(m && m.payload));
      ev.listen('player_event', (m) => onEvent(m && m.payload));
    }
    return vid;
  }

  window.PlayerVideo = { create };
})();
