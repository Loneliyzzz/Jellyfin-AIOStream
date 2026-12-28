import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

// A slow connection isn't a broken file: what the player does as time passes with data trickling in, plentiful or
// stopped. Time is simulated, so minutes of buffering take no time here.
const page = readFileSync(new URL('../Jellyfin.Plugin.AioStream/Configuration/streamPage.html', import.meta.url), 'utf8');
const section = (start, end) => {
  const i = page.indexOf(start), j = page.indexOf(end, i);
  assert.ok(i >= 0 && j > i, start);
  return page.slice(i, j);
};
const source = [
  section('  var ANDROID_APP =', '  var playerOpen ='),
  section('  function begin(at, forced)', '  function stopMedia()'),
  section('  var watchdog;', '  // What an HLS player does on the way'),
  section('  function backToDirect(', "  video.addEventListener('loadedmetadata'"),
  section('  var videoUnlocked = false;', '  // Start with plain cues'),
  section('  var resumeTimer;', "  video.addEventListener('pause', function () { if (P && P.holding)"),
  section('  var lastSave = 0, lastPosition = 0;', "  video.addEventListener('progress', updateSlider);"),
  section('  function pickQuality(', '  function pickSubtitle(')
].join('\n');
const film = (width, height, bitrate) => ({ container: 'mp4', bitrate, video: { codec: 'h264', bitDepth: 8, width, height }, audio: [] });

function scene({ apple = false, probe = film(1920, 1080, 12e6), config = {}, hls = {} } = {}) {
  const noop = () => {}, storage = new Map(), listeners = {}, timers = new Map();
  let now = 1e6, ids = 0, buffer = [0, 0];
  const calls = { modes: [], urls: [], failed: [], toasts: [], restarts: 0 };
  const boxes = [];
  const video = {
    currentTime: 0, paused: false, seeking: false, readyState: 2, error: null, duration: 1440, networkState: 2, videoWidth: 1920, videoHeight: 1080,
    buffered: { get length() { return buffer[1] > buffer[0] ? 1 : 0; }, start: () => buffer[0], end: () => buffer[1] },
    seekable: { length: 0 }, attributes: {},
    addEventListener: (name, fn) => (listeners[name] ||= []).push(fn),
    getAttribute(n) { return this.attributes[n]; },
    set src(url) { this.attributes.src = url; buffer = [0, 0]; this.currentTime = 0; calls.urls.push(url); calls.modes.push(ctx.P.mode); },
    pause() { this.paused = true; }, play() { this.paused = false; }
  };
  const fire = (name, props) => { Object.assign(video, props); (listeners[name] || []).forEach(fn => fn({})); };
  const ctx = vm.createContext({
    navigator: { vendor: apple ? 'Apple Computer, Inc.' : 'Google Inc.', userAgent: 'test' }, window: {}, URLSearchParams, video,
    Date: { now: () => now },
    document: { createElement: tag => tag === 'video' ? { canPlayType: m => /avc1|mp4a\.40\.2/.test(m) || (apple && /mpegurl/.test(m)) ? 'probably' : '' } : {
      addEventListener(_, fn) { this.click = action => fn({ target: { closest: () => ({ getAttribute: () => action }) } }); },
      remove() { boxes.splice(boxes.indexOf(this), 1); }
    } },
    playerEl: {
      appendChild: b => boxes.push(b), querySelector: () => boxes[0] || null, querySelectorAll: () => boxes.slice()
    },
    localStorage: { getItem: k => storage.get(k) ?? null, setItem: (k, v) => storage.set(k, v), removeItem: k => storage.delete(k) },
    setTimeout: (fn, ms) => { timers.set(++ids, { at: now + ms, fn }); return ids; }, clearTimeout: id => timers.delete(id), setInterval: noop,
    BASE: '', PLAYER_ID: 'test', startGeneration: 0, USER: null, ix: null, playerOpen: true, encodeURIComponent,
    CONFIG: { proxy: true, remux: true, transcode: true, maxHeight: 1080, ...config },
    qs: q => new URLSearchParams(Object.entries(q).filter(([, v]) => v != null && v !== '')).toString(),
    log: noop, setStatus: noop, showOsd: noop, showBigPlay: noop, updatePlayButton: noop, scheduleHide: noop, reportPlayback: noop,
    api: async () => ({ busy: false }), ensureExtraction: noop, updatePositionState: noop, updateSlider: noop, saveProgress: noop, checkSubtitles: noop, prepareNext: noop, totalDuration: () => 1440, holdForSubtitles: () => false, esc: s => s, $: () => ({ textContent: '' }),
    absTime: () => (ctx.P.mode === 'direct' ? 0 : ctx.P.offset) + video.currentTime,
    toast: t => calls.toasts.push(t), fail: r => calls.failed.push(r),
    fetch: async url => hls.gone ? { ok: false, status: 404 } : { ok: true, status: 200, json: async () => /\/state$/.test(url) ? { repeats: 0, ts: true, sending: !!hls.sending, more: !!hls.more, ...hls.state } : { id: 'mock', t: 0 } }
  });
  vm.runInContext(source, ctx);
  ctx.fetchWithin = hls.start || (async url => /HlsStart/.test(url) ? (hls.gone = false, { ok: true, json: async () => ({ id: 'mock', playlist: hls.master ? 'master.m3u8' : 'index.m3u8' }) }) : { ok: true, json: async () => ({ t: +/[?&]t=([\d.]+)/.exec(url)[1] }) });
  ctx.restartAt = () => { calls.restarts++; };
  ctx.P = { stream: { ticket: 'test', filename: 'a.mp4' }, probe, audioIndex: 0, tries: {}, seq: 1, mode: null, offset: 0 };
  const settle = () => new Promise(r => setImmediate(r));
  /** Lets time pass, a second at a time. arriving: data comes in; grow: seconds of video it adds per second. */
  async function pass(seconds, { arriving = false, grow = 0 } = {}) {
    for (let s = 0; s < seconds; s++) {
      now += 1000;
      if (grow) buffer[1] += grow;
      if (arriving) fire('progress');
      for (const [id, t] of [...timers].sort((a, b) => a[1].at - b[1].at)) if (t.at <= now && timers.delete(id)) t.fn();
      if (s % 2) ctx.checkSlow();
      await settle();
    }
  }
  return {
    ctx, calls, video, fire, pass, boxes, storage, settle,
    setBuffer: (from, to) => { buffer = [from, to]; },
    /** Starts it and lets it play for a moment, then run dry at 60 s. */
    async playThenBuffer() {
      ctx.begin(0); await settle();
      buffer = [0, 60];
      fire('progress'); fire('canplay', { readyState: 4 }); fire('playing');
      await pass(2, { arriving: true });
      video.currentTime = 60;
      fire('waiting', { readyState: 2 });
    }
  };
}
const slow = { arriving: true, grow: 0.1 };

// Starting.
{
  const s = scene();
  s.ctx.begin(0); await s.settle();
  await s.pass(80, { arriving: true });
  assert.deepEqual(s.calls.modes, ['direct'], 'no header yet, but data arrives: it waits');
  await s.pass(20, { arriving: true });
  assert.deepEqual(s.calls.modes, ['direct', 'remux'], 'still no header after 90 s: repackaged');
}
{
  const s = scene();
  s.ctx.begin(0); await s.settle();
  await s.pass(25);
  assert.deepEqual(s.calls.modes, ['direct', 'remux'], 'nothing arrives: repackaged, as before');
  await s.pass(120);
  assert.deepEqual(s.calls.modes, ['direct', 'remux'], 'converting can\'t bring back a source that stopped');
  assert.equal(s.calls.failed.length, 1);
}

// Buffering.
{
  const s = scene();
  await s.playThenBuffer();
  await s.pass(300, { arriving: true });
  assert.deepEqual(s.calls.modes, ['direct'], 'slow for minutes: still the original');
  assert.equal(s.calls.failed.length, 0);
}
{
  const s = scene();
  await s.playThenBuffer();
  s.setBuffer(0, 72);
  await s.pass(30, { arriving: true });
  assert.deepEqual(s.calls.modes, ['direct', 'remux'], '12 s buffered and no picture: the browser can\'t play it');
  s.fire('error', { error: { code: 3 } }); await s.settle();
  assert.deepEqual(s.calls.modes, ['direct', 'remux', 'transcode'], 'then converted, as before');
}
{
  const s = scene();
  s.ctx.P.tries.direct = true;
  await s.playThenBuffer();
  assert.deepEqual(s.calls.modes, ['remux']);
  await s.pass(120, { arriving: true });
  assert.deepEqual(s.calls.modes, ['remux'], 'repackaged and slow: not started again, which would lose what arrived');
}
{
  const s = scene();
  s.ctx.P.tries.direct = true;
  await s.playThenBuffer();
  await s.pass(40);
  assert.equal(s.calls.modes.length, 2, 'stopped: started again');
  for (let i = 0; i < 2; i++) { s.setBuffer(0, 5); s.fire('canplay', { readyState: 4 }); s.fire('waiting', { readyState: 2 }); await s.pass(40); }
  assert.deepEqual(s.calls.modes, ['remux', 'remux', 'remux'], 'twice, and never converted');
  assert.equal(s.calls.failed.length, 1);
}
{
  const s = scene();
  await s.playThenBuffer();
  s.ctx.pauseVideoForTest = () => { s.ctx.P.userPaused = true; s.ctx.clearStall(); s.video.pause(); };
  s.ctx.pauseVideoForTest();
  await s.pass(60, slow);
  assert.deepEqual([s.calls.modes.length, s.boxes.length], [1, 0], 'paused by the viewer: no restart, no offer');
}

// Another audio track the server can't keep up with still goes back to the original one.
{
  const s = scene();
  s.ctx.P.tries.direct = true;
  await s.playThenBuffer();
  s.ctx.clearStall();
  s.ctx.P.switchedFrom = { audio: 0, url: 'original' };
  s.ctx.P.info = { metaId: 'x' };
  s.fire('waiting');
  await s.pass(12, { arriving: true });
  assert.equal(s.calls.urls.at(-1), 'original');
}

// Errors.
for (const [code, modes] of [[2, ['direct', 'remux']], [3, ['direct', 'remux', 'transcode']], [4, ['direct', 'remux', 'transcode']]]) {
  const s = scene();
  s.ctx.begin(0); await s.settle();
  s.fire('error', { error: { code } }); await s.settle();
  s.fire('error', { error: { code } }); await s.settle();
  assert.deepEqual(s.calls.modes, modes, 'error code ' + code);
}
for (const [what, start, converts] of [
  ['timed out', async () => { throw Object.assign(new Error(), { name: 'AbortError' }); }, false],
  ['refused', async () => ({ ok: false, status: 502, json: async () => ({ detail: 'ffmpeg couldn\'t repackage this source.' }) }), true]
]) {
  const asked = [];
  const s = scene({ apple: true, hls: { start: async url => { asked.push(/vt=1/.test(url)); return start(); } } });
  s.ctx.P.tries.direct = true;
  s.ctx.begin(0); await s.settle(); await s.settle(); await s.settle();
  assert.equal(asked.includes(true), converts, 'HLS start ' + what);
  assert.equal(s.calls.failed.length, 1);
}

// A picked quality: fails before it plays, back to the original; stops after it played, no larger file.
{
  const s = scene();
  s.ctx.saveQuality(480);
  await s.playThenBuffer();
  assert.deepEqual(s.calls.modes, ['transcode']);
  for (let i = 0; i < 3; i++) { await s.pass(40); s.setBuffer(0, 5); s.fire('canplay', { readyState: 4 }); s.fire('playing'); s.fire('waiting', { readyState: 2 }); }
  assert.deepEqual(new Set(s.calls.modes), new Set(['transcode']));
  assert.deepEqual([s.calls.failed.length, s.calls.toasts.length], [1, 0]);
}

// Resuming after a pause.
for (const [arriving, restarts] of [[true, 0], [false, 1]]) {
  const s = scene();
  s.ctx.P.tries.direct = true;
  await s.playThenBuffer();
  s.ctx.clearStall();
  s.ctx.watchResume();
  await s.pass(9, { arriving });
  assert.equal(s.calls.restarts > 0, restarts > 0, 'resume with data ' + (arriving ? 'arriving slowly' : 'stopped'));
}

// HLS: iOS shows no progress while a segment is on its way; the server says so.
for (const [sending, count] of [[true, 1], [false, 2]]) {
  const s = scene({ apple: true, hls: { sending } });
  s.ctx.P.tries.direct = true;
  await s.playThenBuffer();
  await s.settle();
  await s.pass(90);
  assert.equal(s.calls.modes.length, count, 'HLS segment ' + (sending ? 'on its way: waits' : 'not coming: starts again'));
}

// An iPhone that stopped asking for segments though the server has more: it had plenty buffered when the last one came,
// and ran dry long after. Started again at once, rather than after the stall timer's minute.
const iphone = async (hls, fill) => {
  const s = scene({ apple: true, hls });
  s.ctx.P.tries.direct = true;
  s.ctx.begin(0); await s.settle(); await s.settle();
  s.setBuffer(0, fill); s.fire('canplay', { readyState: 4 }); s.fire('playing');
  await s.pass(2);
  s.video.currentTime = 2;
  s.fire('timeupdate');
  for (let t = 2; t < fill; t++) { s.video.currentTime = t; await s.pass(1); }
  s.video.currentTime = fill;
  s.fire('waiting', { readyState: 2 });
  return s;
};
{
  const s = await iphone({ more: true }, 90);
  assert.equal(s.calls.modes.length, 1);
  await s.pass(6);
  assert.deepEqual(s.calls.modes, ['remux', 'remux'], 'started again within seconds');
  s.setBuffer(0, 0); s.fire('canplay', { readyState: 4 }); s.fire('waiting', { readyState: 2 });
  await s.pass(20);
  assert.equal(s.calls.modes.length, 2, 'not again and again at one place');
}
for (const [why, hls, fill] of [['a segment is on its way', { more: true, sending: true }, 90], ['the server has no more yet', { more: false }, 90], ['it ran dry soon after the last segment: slow', { more: true }, 9]]) {
  const s = await iphone(hls, fill);
  await s.pass(20);
  assert.equal(s.calls.modes.length, 1, why + ': waits');
}
{
  const hls = { more: false }, s = await iphone(hls, 90);
  await s.pass(4);
  hls.gone = true;
  await s.pass(4);
  assert.equal(s.calls.modes.length, 2, 'the stream went away while buffering: started again at once');
}

// The offer.
{
  const s = scene();
  await s.playThenBuffer();
  await s.pass(9, slow);
  assert.equal(s.boxes.length, 0, '9 s: not yet');
  await s.pass(3, { arriving: true, grow: 0.2 });
  assert.equal(s.boxes.length, 1);
  assert.match(s.boxes[0].innerHTML, /Slow connection\? Switch to 360p/, 'under 1.5 Mbps is arriving');
  assert.match(s.boxes[0].innerHTML, /Switch<.*Not now</);
  s.boxes[0].click('switch');
  await s.settle();
  assert.equal(s.boxes.length, 0);
  assert.equal(s.storage.get('aioStream.quality'), '360');
  assert.match(s.calls.urls.at(-1), /q=360/);
}
{
  const s = scene();
  await s.playThenBuffer();
  await s.pass(12, slow);
  s.boxes[0].click('no');
  await s.pass(60, slow);
  assert.deepEqual([s.boxes.length, s.calls.modes.length], [0, 1], 'Not now: not asked again for this video');
}
{
  const s = scene();
  await s.playThenBuffer();
  for (let i = 0; i < 2; i++) { s.fire('playing', { readyState: 4 }); await s.pass(4, slow); s.fire('waiting', { readyState: 2 }); }
  await s.pass(2, slow);
  assert.equal(s.boxes.length, 1, 'three pauses to load within a minute');
  s.fire('playing', { readyState: 4 });
  await s.pass(40, { arriving: true, grow: 2 });
  assert.equal(s.boxes.length, 0, 'goes away once it plays well');
}
{
  const s = scene();
  await s.playThenBuffer();
  s.fire('playing', { readyState: 4 });
  s.ctx.P.rebuffers = [];
  for (let i = 0; i < 3; i++) {
    s.fire('seeking', { seeking: true }); s.fire('waiting', { readyState: 2 });
    await s.pass(3, slow);
    s.fire('playing', { seeking: false, readyState: 4 });
    await s.pass(1, slow);
  }
  await s.pass(2, slow);
  assert.equal(s.boxes.length, 0, 'three seeks aren\'t three pauses');
}
{
  const s = scene();
  await s.playThenBuffer();
  s.fire('seeking', { seeking: true }); s.fire('waiting', { readyState: 2 });
  await s.pass(2, slow);
  s.fire('playing', { seeking: false, readyState: 4 });
  for (let i = 0; i < 2; i++) { s.fire('waiting', { readyState: 2 }); await s.pass(2, slow); s.fire('playing', { readyState: 4 }); await s.pass(2, slow); }
  assert.equal(s.boxes.length, 0, 'a seek and two pauses aren\'t three pauses');
}
{
  const s = scene();
  await s.playThenBuffer();
  s.setBuffer(600, 600.5); s.video.currentTime = 600;
  s.fire('seeking', { seeking: true }); s.fire('waiting', { seeking: false, readyState: 2 });
  await s.pass(20, slow);
  assert.ok(s.ctx.connectionSpeed() < 1.5e6, 'a jump isn\'t a fast connection: ' + s.ctx.connectionSpeed());
}
{
  const s = scene();
  await s.playThenBuffer();
  s.boxes.push({ className: 'upNext', innerHTML: '', remove() {} });
  await s.pass(20, slow);
  assert.equal(s.boxes.length, 1, 'not over Up next');
}
for (const [why, opts] of [['converting is off', { config: { transcode: false } }], ['details not read', { probe: null }]]) {
  const s = scene(opts);
  await s.playThenBuffer();
  await s.pass(40, slow);
  assert.equal(s.boxes.length, 0, why);
}

// What it offers: the largest that fits 80% of the measured speed, and at most 70% of what's playing.
{
  const { ctx } = scene();
  const suggest = ({ playing, quality, speed = null }) => {
    ctx.P = { probe: film(1920, 1080, quality ? 12e6 : playing), mode: quality ? 'transcode' : 'direct', plan: quality ? { mode: 'transcode', quality, bitrate: playing } : { mode: 'direct' } };
    ctx.connectionSpeed = () => speed;
    return ctx.suggestQuality();
  };
  assert.equal(suggest({ playing: 12e6, speed: 4e6 }).height, 720);
  assert.equal(suggest({ playing: 12e6, speed: 2e6 }).height, 480);
  assert.equal(suggest({ playing: 12e6, speed: 0.3e6 }).height, 360, 'nothing fits: the smallest');
  assert.equal(suggest({ playing: 12e6 }).height, 720, 'speed unknown: one step down');
  assert.equal(suggest({ playing: 1.5e6, quality: 480 }).height, 360);
  assert.equal(suggest({ playing: 0.8e6, quality: 360 }), null);
  assert.equal(suggest({ playing: 0.9e6 }), null, 'a small file: nothing is clearly smaller');
  ctx.P = { probe: film(1920, 1080, 40e6), mode: 'transcode', plan: { mode: 'transcode' } };
  assert.equal(ctx.suggestQuality().height, 720, 'converted without a limit: about 8 Mbps, not the file\'s 40');
}
// How fast it arrives: 5 s of a 12 Mbps file in 20 s is 3 Mbps.
{
  const s = scene();
  await s.playThenBuffer();
  await s.pass(20, { arriving: true, grow: 0.25 });
  assert.ok(Math.abs(s.ctx.connectionSpeed() - 3e6) < 0.2e6, String(s.ctx.connectionSpeed()));
}

// A dropped connection, on something that played: the same again from there, whatever way it was playing.
const drop = async (s, code = 2) => { s.fire('error', { error: { code } }); await s.settle(); };
const resumePlaying = async s => { s.video.error = null; s.setBuffer(0, 30); s.fire('progress'); s.fire('canplay', { readyState: 4 }); s.fire('playing'); await s.pass(1, { arriving: true }); };
for (const [what, prepare, mode] of [
  ['as is', () => {}, 'direct'],
  ['repackaged', s => { s.ctx.P.tries.direct = true; }, 'remux'],
  ['480p', s => s.ctx.saveQuality(480), 'transcode'],
  ['as is, and not repackagable', s => { s.ctx.P.probe.video.codec = 'vp8'; s.ctx.containerOk = () => true; }, 'direct']
]) {
  const s = scene();
  prepare(s);
  await s.playThenBuffer();
  assert.deepEqual(s.calls.modes, [mode], what);
  await drop(s);
  await s.pass(3);
  assert.deepEqual(s.calls.modes, [mode, mode], what + ': reconnects');
  await drop(s, 4); // still down: nothing loads at all
  await s.pass(6);
  assert.deepEqual(s.calls.modes, [mode, mode, mode], what + ': and again');
  await resumePlaying(s);
  assert.deepEqual([s.calls.failed.length, s.calls.toasts.length], [0, 0], what);
  for (let i = 0; i < 8; i++) { await drop(s, 4); await s.pass(40); }
  assert.ok(!s.calls.modes.includes('transcode') || mode === 'transcode', what + ': never converted for it');
  assert.equal(s.calls.failed.length > 0, true, what + ': gives up in the end');
}
{
  const s = scene();
  await s.playThenBuffer();
  await drop(s);
  s.ctx.begin(300); await s.settle(); // the viewer jumped meanwhile
  const n = s.calls.modes.length;
  await s.pass(10, { arriving: true });
  assert.equal(s.calls.modes.length, n, 'a newer start replaces the wait');
}
// A converted stream cut off half way through a packet ends in a decoding error (code 3), not a network one.
for (const [what, prepare, mode] of [['480p', s => s.ctx.saveQuality(480), 'transcode'], ['repackaged', s => { s.ctx.P.tries.direct = true; }, 'remux']]) {
  const s = scene();
  prepare(s);
  await s.playThenBuffer();
  await drop(s, 3);
  await s.pass(3);
  assert.deepEqual([s.calls.modes.join(), s.calls.toasts.length], [mode + ',' + mode, 0], what + ': cut off: picks up again');
  await resumePlaying(s);
  await drop(s, 3); // at the same place again: it's the video
  await s.pass(3);
  assert.equal(s.calls.modes.at(-1), mode === 'remux' ? 'transcode' : 'direct', what + ': twice at one place: the next method, as before');
}
{
  const s = scene();
  await s.playThenBuffer();
  await drop(s, 3);
  assert.deepEqual(s.calls.modes, ['direct', 'remux'], 'as is: the file itself, so repackaged at once');
}
// Outages far apart in a long film each get their retries.
{
  const s = scene();
  s.ctx.P.tries.direct = true;
  await s.playThenBuffer();
  for (let i = 0; i < 4; i++) {
    await s.pass(30);
    await resumePlaying(s);
    s.ctx.P.watched = (s.ctx.P.watched || 0) + 1800;
    s.fire('timeupdate');
    s.fire('waiting', { readyState: 2 });
  }
  assert.deepEqual([s.calls.failed.length, new Set(s.calls.modes).size], [0, 1]);
}
{
  const s = scene();
  s.ctx.P.probe.video.codec = 'vp8'; s.ctx.containerOk = () => true;
  await s.playThenBuffer();
  await s.pass(30);
  assert.deepEqual([s.calls.modes.join(), s.calls.failed.length], ['direct,direct', 0], 'stalled, and not repackagable: started again');
}

// A browser that stopped loading by itself has enough: it can't play it, however little that is.
{
  const s = scene();
  s.ctx.begin(0); await s.settle();
  s.video.networkState = 1;
  for (const seconds of [25, 80]) { s.setBuffer(0, 2); await s.pass(seconds); }
  assert.deepEqual(s.calls.modes.slice(0, 3), ['direct', 'remux', 'transcode']);
}
// iOS given a repackaged stream it silently doesn't start: converted, as before.
{
  const s = scene({ apple: true });
  s.ctx.P.tries.direct = true;
  s.ctx.begin(0); await s.settle(); await s.settle();
  await s.pass(50);
  assert.deepEqual(s.calls.modes, ['remux'], 'a proxy can hide a segment on its way: not at once');
  await s.pass(20);
  assert.deepEqual(s.calls.modes, ['remux', 'transcode']);
}
// An iPhone that takes the stream's description (the master playlist) and then asks for nothing: the same stream without it.
const hevc = () => ({ container: 'matroska', bitrate: 2.3e6, video: { codec: 'hevc', profile: 'Main 10', bitDepth: 10, level: 150, width: 1920, height: 800 }, audio: [] });
const hevcScene = (hls, probe = hevc()) => {
  const s = scene({ apple: true, probe, hls: { master: true, ...hls } });
  s.ctx.videoOk = () => true;
  return s;
};
{
  const state = { playlists: 0, segments: 0, sinceMaster: 1, idle: 1 }, s = hevcScene({ state });
  s.ctx.begin(0); await s.settle(); await s.settle();
  assert.match(s.calls.urls[0], /master\.m3u8/);
  await s.pass(3);
  assert.equal(s.calls.urls.length, 1, 'given a moment');
  state.sinceMaster = state.idle = 4;
  await s.pass(3);
  assert.equal(s.calls.urls.length, 2, 'within seconds, not a minute');
  assert.match(s.calls.urls[1], /mock\/index\.m3u8/, 'the same stream, not another conversion');
  assert.deepEqual(s.calls.modes, ['remux', 'remux']);
  Object.assign(state, { playlists: 1, segments: 1, idle: 0 });
  await s.pass(20, { arriving: true });
  assert.equal(s.calls.urls.length, 2, 'it plays');
  // Every jump makes a new stream: it starts without the description from then on, also in the next video of the kind.
  s.ctx.begin(600); await s.settle(); await s.settle();
  assert.match(s.calls.urls[2], /index\.m3u8/);
  const other = hevcScene({ state: {} });
  for (const [k, v] of s.storage) other.storage.set(k, v);
  other.ctx.begin(0); await other.settle(); await other.settle();
  assert.match(other.calls.urls[0], /index\.m3u8/);
  const lower = hevcScene({ state: {} }, { ...hevc(), video: { ...hevc().video, level: 120 } });
  for (const [k, v] of s.storage) lower.storage.set(k, v);
  lower.ctx.begin(0); await lower.settle(); await lower.settle();
  assert.match(lower.calls.urls[0], /master\.m3u8/, 'another kind still has it');
}
{
  // Without it too, nothing: converted after a few seconds.
  const state = { playlists: 0, segments: 0, sinceMaster: 4, idle: 4 }, s = hevcScene({ state });
  s.ctx.begin(0); await s.settle(); await s.settle();
  await s.pass(6);
  assert.equal(s.calls.urls.length, 2);
  Object.assign(state, { playlists: 1, idle: 3 });
  await s.pass(4);
  assert.equal(s.calls.modes.at(-1), 'remux', 'given a moment');
  state.idle = 9;
  await s.pass(3);
  assert.deepEqual(s.calls.modes, ['remux', 'remux', 'transcode']);
}
{
  // Nothing asked for at all: no segment can be on its way, so it isn't given the extra half minute.
  const s = hevcScene({ state: { playlists: 0, segments: 0, sinceMaster: -1, idle: 20 } });
  s.ctx.begin(0); await s.settle(); await s.settle();
  await s.pass(28);
  assert.equal(s.calls.modes.length, 1);
  await s.pass(10);
  assert.deepEqual(s.calls.modes, ['remux', 'transcode']);
}
{
  // A slow phone still fetching: left alone.
  const s = hevcScene({ sending: true, state: { playlists: 2, segments: 1, sinceMaster: 40, idle: 30 } });
  s.ctx.begin(0); await s.settle(); await s.settle();
  await s.pass(120);
  assert.equal(s.calls.urls.length, 1);
}
{
  const s = hevcScene({ state: { playlists: 0, segments: 0, sinceMaster: 4, idle: 4 } });
  s.ctx.localStorage = { getItem() { throw new Error('blocked'); }, setItem() { throw new Error('blocked'); }, removeItem() {} };
  s.ctx.begin(0); await s.settle(); await s.settle();
  await s.pass(6);
  assert.match(s.calls.urls[1], /index\.m3u8/, 'storage blocked');
}
// A release whose video this device can't decode, as some Blu-ray copies on an iPhone: its next episodes are converted at once.
{
  const names = { this: 'Sousou no Frieren - S01E02.mkv', next: 'Sousou no Frieren - S01E03.mkv', other: '[Nix-Raws] Frieren S01E03 [CR WEB-DL 1080p AVC AAC].mkv' };
  const bluray = { container: 'matroska', bitrate: 43e6, video: { codec: 'h264', profile: 'High', bitDepth: 8, level: 41, width: 1920, height: 1080 }, audio: [] };
  const open = async (filename, storage, probe = bluray, config) => {
    const s = scene({ apple: true, probe, config });
    for (const [k, v] of storage || []) s.storage.set(k, v);
    s.ctx.P.stream.filename = filename;
    s.ctx.mkvPlayable = () => false;
    s.ctx.begin(0); await s.settle(); await s.settle();
    return s;
  };
  const first = await open(names.this);
  assert.deepEqual(first.calls.modes, ['remux']);
  await drop(first, 3); await first.settle();
  assert.deepEqual(first.calls.modes, ['remux', 'transcode'], 'converted, as before');
  const later = async (filename, probe, config) => (await open(filename, first.storage, probe, config)).calls.modes[0];
  assert.equal(await later(names.this), 'transcode', 'the same episode');
  assert.equal(await later(names.next), 'transcode', 'the next one');
  assert.equal(await later(names.other), 'remux', 'another release');
  assert.equal(await later(names.next, { ...bluray, video: { ...bluray.video, level: 40 } }), 'remux', 'its video is made differently');
  assert.equal(await later(names.next, bluray, { transcode: false }), 'remux', 'the server doesn\'t convert: tried all the same');
  const old = await open(names.this);
  await drop(old, 3); await old.settle();
  const [key, value] = [...old.storage].find(([k]) => /undecodable/i.test(k));
  old.storage.set(key, value.replace(/\d{6,}/g, n => String(+n - 31 * 864e5)));
  assert.equal((await open(names.this, old.storage)).calls.modes[0], 'remux', 'a month later: tried again');
  for (const bad of ['abc', '[]', '{"x":"y"}', 'null']) assert.equal((await open(names.this, [[key, bad]])).calls.modes[0], 'remux', 'saved ' + bad);

  // Only a video that never played, and only the device's own verdict.
  for (const [why, fail] of [['the connection dropped', s => drop(s, 2)], ['not loaded at all', s => drop(s, 4)], ['it played, then broke', async s => { await resumePlaying(s); await drop(s, 3); }]]) {
    const s = await open(names.this);
    await fail(s); await s.settle();
    assert.equal([...s.storage.keys()].some(k => /undecodable/i.test(k)), false, why);
  }
  const many = await open('Show 1.mkv');
  for (let i = 0; i < 100; i++) { many.ctx.P.stream.filename = 'Show ' + String.fromCharCode(97 + i % 26) + 'x'.repeat(i) + '.mkv'; many.ctx.rememberUndecodable(); }
  assert.ok(Object.keys(JSON.parse([...many.storage].find(([k]) => /undecodable/i.test(k))[1])).length <= 40, 'the oldest go');
}
// iOS on a slow start: neither an error nor the larger original.
for (const quality of [0, 480]) {
  const s = scene({ apple: true, hls: { sending: true } });
  if (quality) s.ctx.saveQuality(quality); else s.ctx.P.tries.direct = true;
  s.ctx.begin(0); await s.settle(); await s.settle();
  await s.pass(300);
  assert.deepEqual([s.calls.modes.length, s.calls.failed.length, s.calls.toasts.length], [1, 0, 0], 'segment on its way, quality ' + quality);
}
{
  const s = scene({ apple: true });
  s.ctx.saveQuality(480);
  s.ctx.begin(0); await s.settle(); await s.settle();
  await s.pass(400);
  assert.deepEqual([...new Set(s.calls.modes)], ['transcode'], 'the server made it, so converting works: no larger file');
  assert.equal(s.calls.modes.length, 3, 'started again twice');
  assert.equal(s.calls.toasts.length, 0);
  assert.equal(s.calls.failed.length > 0, true);
}

// Quick jumps, each before the last has loaded, aren't one long wait.
{
  const s = scene();
  await s.playThenBuffer();
  s.fire('playing', { readyState: 4 });
  for (let i = 0; i < 6; i++) { s.fire('seeking', { seeking: true }); s.fire('waiting', { readyState: 2 }); await s.pass(3, slow); }
  assert.equal(s.boxes.length, 0);
}
// A quality that couldn't be converted isn't offered again.
{
  const s = scene();
  await s.playThenBuffer();
  s.ctx.P.noQuality = true;
  await s.pass(60, slow);
  assert.equal(s.boxes.length, 0);
}
console.log('PASS slow, broken and stopped streams, and the lower quality offer');
