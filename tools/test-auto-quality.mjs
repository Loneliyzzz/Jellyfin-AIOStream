import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

// The Auto quality: how the connection's speed is measured and kept, what is picked for it, and when it's left alone.
const page = readFileSync(new URL('../Jellyfin.Plugin.AioStream/Configuration/streamPage.html', import.meta.url), 'utf8');
const section = (start, end) => {
  const i = page.indexOf(start), j = page.indexOf(end, i);
  assert.ok(i >= 0 && j > i, start);
  return page.slice(i, j);
};
const source = [
  section('  var ANDROID_APP =', '  var playerOpen ='),
  section('  function startStream(', '  /** Empties the player'),
  section('  var HEVC_HLS_KEY =', '  function stopHls('),
  section('  function stopLoading()', '  /** No room for another conversion'),
  section('  function serverBusy(', '  /**'),
  section('  function backToDirect(', "  video.addEventListener('error'"),
  section('  function bufferedEnd()', '  setInterval(checkSlow'),
  section('  function pickAudio(', '  function pickSubtitle(')
].join('\n');
const settle = () => new Promise(r => setImmediate(r));
const film = (width, height, bitrate, codec = 'hevc') => ({ container: 'matroska', bitrate, video: { codec, bitDepth: 8, width, height }, audio: [{ index: 0, codec: 'aac', channels: 2 }] });
const Mbps = 1e6;

/** `speed`: what the connection takes, in Mbps (null: the server doesn't answer). Time is simulated. */
function player({ speed = 9, place = 'away', config = {}, storage = new Map(), capable = true, late = 50, burst = 0 } = {}) {
  const noop = () => {}, timers = new Map(), calls = { sources: [], toasts: [], failed: [], tests: 0, status: [], logs: [], loads: 0 };
  let now = 1e9, ids = 0;
  const net = { speed, late, burst };
  const later = (ms, fn) => { timers.set(++ids, { at: now + ms, fn }); return ids; };
  const canPlayType = m => /matroska/.test(m) ? '' : /avc1|mp4a\.40\.2|mpegurl|wav/.test(m) || (capable && /hvc1/.test(m)) ? 'probably' : '';
  const video = {
    paused: false, currentTime: 0, buffered: { length: 0 }, networkState: 2, pause() { this.paused = true; }, play: noop, getAttribute: () => 'https://debrid/a.mp4',
    removeAttribute() { calls.loads--; calls.stopped = now; }, load: noop
  };
  const ctx = vm.createContext({
    navigator: { vendor: 'Apple Computer, Inc.', userAgent: 'test' }, window: {}, video, URLSearchParams, encodeURIComponent, AbortController,
    document: { createElement: tag => tag === 'video' ? { canPlayType } : { addEventListener(_, fn) { this.click = a => fn({ target: { closest: () => ({ getAttribute: () => a }) } }); }, remove() { ctx.boxes = []; } } },
    localStorage: { getItem: k => storage.get(k) ?? null, setItem: (k, v) => storage.set(k, String(v)), removeItem: k => storage.delete(k) },
    Date: { now: () => now }, setTimeout: (fn, ms) => later(ms, fn), clearTimeout: id => timers.delete(id),
    BASE: '', PLAYER_ID: 'test', startGeneration: 0, USER: null, sheetEl: null, watchdog: 0, boxes: [], panels: [],
    CONFIG: { proxy: false, remux: true, transcode: true, probe: true, maxHeight: 1080, place, network: place === 'away' ? 'mobile' : null, ...config },
    qs: q => new URLSearchParams(Object.entries(q).filter(([, v]) => v != null && v !== '')).toString(),
    log: (...a) => calls.logs.push(a.join(' ')), setStatus: t => calls.status.push(t), absTime: () => 100, toast: t => calls.toasts.push(t), fail: r => calls.failed.push(r),
    cancelStart: noop, markSource: noop, renderSubs: noop, stopExtraction: noop, stopIndexed: noop, pgsStop: noop, removeOverlays: noop,
    clearStall: noop, lang3: l => l, setTrackPref: noop, showBigPlay: noop, updateSlider: noop, resumeTimer: 0, totalDuration: () => 1440,
    subWarmQuery: () => '', loadAniSkip: noop, chooseAudio: () => 0, autoSubtitles: noop, stopMedia: noop, nextSource: () => -1, authHeader: () => 'token',
    playerEl: { querySelector: () => ctx.panels[0] || ctx.boxes[0] || null, querySelectorAll: () => ctx.panels.slice(), appendChild: b => ctx.boxes.push(b) },
    keyframeAt: async (_, at) => at, api: async () => ({ busy: false }),
    fetchWithin: async url => /Probe/.test(url) ? new Promise(ok => later(net.probe ?? 5000, () => ok({ ok: true, status: 200, json: async () => ctx.file })))
      : (calls.asked = url, { ok: true, json: async () => ({ id: 'mock' }) }),
    // 12 MB at the connection's speed, in pieces every 50 ms, slower while it warms up.
    fetch: async (url, opts) => {
      assert.match(url, /\/AioStream\/Speed$/);
      assert.equal(opts.headers.Authorization, 'token');
      calls.tests++;
      if (net.speed === null) return { ok: false, status: 404 };
      let left = 12 * Mbps, pieces = 0, stop;
      opts.signal.addEventListener('abort', () => { calls.aborted = true; stop?.(new Error('aborted')); });
      return { ok: true, body: { getReader: () => ({ read: () => new Promise((ok, no) => {
        stop = no;
        if (left <= 0) return ok({ done: true });
        if (net.speed === 0 && pieces) return; // nothing more comes
        later(pieces ? 50 : net.late, () => {
          const size = pieces === 1 && net.burst ? net.burst * net.speed * Mbps / 8 : Math.min(left, Math.ceil((net.speed || 0.1) * Mbps / 8 * 0.05 * Math.min(1, (pieces + 1) / 8)));
          pieces++; left -= size; ok({ value: { byteLength: size, length: size } });
        });
      }) }) } };
    }
  });
  vm.runInContext(source, ctx);
  ctx.setSource = (url, mode) => { Object.assign(ctx.P, { mode, gotData: false, starting: false, pendingSeek: null, bufferingSince: now }); calls.sources.push({ url, mode, at: now }); calls.loads++; };
  async function pass(ms) {
    for (const until = now + ms; now < until;) {
      now += 10;
      for (const [id, t] of [...timers]) if (t.at <= now && timers.delete(id)) t.fn();
      await settle();
    }
  }
  return {
    ctx, calls, storage, net, pass, at: () => now,
    /** Plays a file from the start and gives it eight seconds. Returns what the server was asked for. */
    async play(file, stream = {}, wait = 8000) {
      ctx.file = file;
      ctx.P = { info: {}, streams: [{ ticket: 't', filename: 'a.mkv', url: 'https://debrid/a.mkv', ...stream }], triedSources: [], seq: 1, where: Promise.resolve(), tries: {}, startAt: 0 };
      calls.sources.length = 0; calls.asked = null;
      const from = now;
      ctx.startStream(0, 0);
      await pass(wait);
      const q = new URLSearchParams((calls.asked || '').split('?')[1]), last = calls.sources.at(-1);
      return { mode: last && last.mode, q: q.get('q') && +q.get('q'), b: q.get('b') && +q.get('b'), after: last ? last.at - from : null };
    }
  };
}
const pick = ({ mode, q, b }) => [mode, q, b];

// The clip that took 87 seconds: 34 Mbps on 5G that takes about 9.
{
  const p = player({ speed: 9 });
  const r = await p.play(film(1920, 1080, 34 * Mbps));
  assert.deepEqual(pick(r), ['transcode', 1080, 6 * Mbps]);
  assert.ok(r.after <= 5100, 'measured while the file\'s details are read, so no later: ' + r.after);
  assert.ok(p.calls.status.some(t => /1080p for your connection/.test(t)), 'says why');
  assert.ok(p.calls.logs.some(l => /auto quality: 1080p.*34 Mbps.*about \d(\.\d)? Mbps/.test(l)), p.calls.logs.join('\n'));
  assert.equal(p.storage.has('aioStream.quality.away'), false, 'nothing is saved as the viewer\'s pick');
}
// What's picked for a speed.
for (const [speed, file, expected] of [
  [60, film(1920, 1080, 34 * Mbps), ['remux', null, null]],
  [7, film(1920, 1080, 34 * Mbps), ['transcode', 720, 3 * Mbps]],
  [7.8, film(1920, 1080, 34 * Mbps), ['transcode', 720, 3 * Mbps]],
  [3, film(1920, 1080, 34 * Mbps), ['transcode', 480, 1.5 * Mbps]],
  [0.5, film(1920, 1080, 34 * Mbps), ['transcode', 360, 0.8 * Mbps]],
  [9, film(1920, 1080, 5 * Mbps), ['remux', null, null]],
  [9, film(1920, 1080, 6.9 * Mbps), ['remux', null, null]],            // tight, but it plays
  [9, film(1920, 1080, 7.6 * Mbps), ['transcode', 720, 3 * Mbps]],     // 1080p at 6 Mbps wouldn't save much
  [45, film(1920, 1080, 34 * Mbps), ['remux', null, null]],
  [9, film(3840, 2160, 60 * Mbps), ['transcode', 1080, 6 * Mbps]],
  [9, film(1920, 800, 20 * Mbps), ['transcode', 1080, 6 * Mbps]],
  [1, film(640, 360, 0.9 * Mbps), ['remux', null, null]],              // nothing clearly smaller
  [9, film(1920, 1080, 0), ['remux', null, null]],                     // bitrate unknown
  [null, film(1920, 1080, 34 * Mbps), ['remux', null, null]]           // speed unknown
]) {
  const p = player({ speed });
  assert.deepEqual(pick(await p.play(file)), expected, `${speed} Mbps, ${file.video.height}p at ${file.bitrate / Mbps} Mbps`);
}
{
  // It has to be converted anyway (about 8 Mbps then): to something that fits.
  const p = player({ speed: 9, capable: false });
  assert.deepEqual(pick(await p.play(film(1920, 1080, 12 * Mbps))), ['transcode', 1080, 6 * Mbps]);
  p.net.speed = 60; p.storage.clear();
  assert.deepEqual(pick(await p.play(film(1920, 1080, 12 * Mbps))), ['transcode', null, null], 'fast: as before');
}

{
  // A repackaged file carries its video and one audio track, not the others.
  const many = (video, ...audio) => ({ ...film(1920, 1080, 8.5 * Mbps), video: { codec: 'hevc', bitDepth: 8, width: 1920, height: 1080, bitrate: video }, audio: audio.map((bitrate, index) => ({ index, codec: 'flac', channels: 2, bitrate })) });
  for (const [file, mode, why] of [
    [many(5 * Mbps, 1.75 * Mbps, 1.75 * Mbps), 'remux', 'the video\'s own is known'],
    [many(0, 1.75 * Mbps, 1.75 * Mbps), 'remux', 'only the audio\'s'],
    [many(0, 0, 0), 'transcode', 'neither: all of the file'],
    [many(8.2 * Mbps, 0.2 * Mbps), 'transcode', 'it\'s the video']
  ]) assert.equal((await player({ speed: 9 }).play(file)).mode, mode, why);
}

// When it applies.
for (const [why, options, before] of [
  ['at home', { place: 'home' }],
  ['can\'t be told where', { place: 'unknown' }],
  ['converting is off', { config: { transcode: false } }],
  ['Original was picked away', {}, p => p.storage.set('aioStream.quality.away', '0')],
  ['another quality was picked at home', {}, p => p.storage.set('aioStream.quality', '1080')]
]) {
  const p = player(options);
  before?.(p);
  assert.deepEqual(pick(await p.play(film(1920, 1080, 34 * Mbps))), ['remux', null, null], why);
  assert.equal(p.calls.tests, 0, why + ': nothing to measure for');
}
{
  const p = player({ place: 'home' });
  p.ctx.saveQuality('auto');
  assert.equal(p.ctx.savedQuality(), 'auto');
  assert.equal((await p.play(film(1920, 1080, 34 * Mbps))).q, 1080, 'picked at home');
  p.ctx.saveQuality(0);
  assert.equal(p.ctx.savedQuality(), 0);
}
{
  // A home behind a tunnel, once the viewer has said so.
  const p = player();
  assert.equal(p.ctx.savedQuality(), 'auto');
  p.ctx.markHome(true);
  assert.equal(p.ctx.savedQuality(), 0);
}

// Files the browser loads straight from the debrid service don't use this connection.
{
  const p = player();
  assert.equal(p.ctx.aboveQuality({ resolution: '2160p' }), false);
  const h264 = { ...film(1920, 1080, 34 * Mbps, 'h264'), container: 'mov,mp4' };
  const r = await p.play(h264, { filename: 'a.mp4' });
  assert.deepEqual([r.mode, p.calls.sources.length, p.calls.tests], ['direct', 1, 0], 'starts at once and stays');
  // One that turns out not to play that way does: what it was loading stops first, or both would be measured.
  const s = await p.play(film(1920, 1080, 34 * Mbps), { filename: 'a.mp4' }, 12000);
  assert.deepEqual([p.calls.sources[0].mode, ...pick(s), p.calls.tests], ['direct', 'transcode', 1080, 6 * Mbps, 1]);
  assert.equal(p.calls.loads, 2, 'three loads, one of them stopped');
  assert.ok(p.calls.stopped <= p.at() - 5000);
  assert.equal((await p.play(null, { filename: 'a.mp4', __probe: h264 })).mode, 'direct', 'also when its details were read beforehand');
  p.ctx.CONFIG.proxy = true;
  assert.deepEqual(pick(await p.play(h264, { filename: 'a.mp4' })), ['transcode', 1080, 6 * Mbps], 'played through the server');
}

// Whatever way a file ends up going through the server, it's made to fit.
{
  // The browser gives up on it before the file's details are in.
  const p = player();
  const playing = p.play(film(1920, 1080, 34 * Mbps), { filename: 'a.m2ts' }, 12000);
  await p.pass(0);
  p.ctx.onMediaError('no picture');
  const r = await playing;
  assert.deepEqual([p.calls.sources.length, ...pick(r)], [2, 'transcode', 1080, 6 * Mbps]);
  assert.ok(r.after <= 5200, 'measured meanwhile: ' + r.after);
}
{
  // Details never come: repackaged as before, once the wait for a picture is over.
  const p = player();
  p.net.probe = 1e9;
  const playing = p.play(film(1920, 1080, 34 * Mbps), { filename: 'a.m2ts' }, 4000);
  await p.pass(0);
  p.ctx.onMediaError('no picture');
  await playing;
  assert.equal(p.calls.sources.length, 1);
  p.ctx.onMediaError('no picture'); await p.pass(100);
  assert.notEqual(p.calls.sources.at(-1).mode, 'direct');
}
{
  // After its details were read, and for another audio track.
  const h264 = { ...film(1920, 1080, 34 * Mbps, 'h264'), container: 'mov,mp4' };
  const p = player();
  await p.play(h264, { filename: 'a.mp4' });
  p.ctx.onMediaError('no picture'); await p.pass(3000);
  assert.deepEqual([p.calls.sources.at(-1).mode, /q=1080/.test(p.calls.asked)], ['transcode', true]);
  const q = player();
  await q.play({ ...h264, audio: [...h264.audio, { index: 1, codec: 'aac', channels: 2 }] }, { filename: 'a.mp4' });
  Object.assign(q.ctx.P, { bufferingSince: 0, gotData: true }); q.ctx.video.networkState = 1;
  q.ctx.pickAudio(1); await q.pass(3000);
  assert.deepEqual([q.calls.sources.at(-1).mode, /q=1080/.test(q.calls.asked)], ['transcode', true]);
  assert.equal(q.calls.stopped, undefined, 'its picture stays meanwhile');
  assert.match(q.calls.asked, /[?&]t=100\.000/);
}
// No link the browser could load itself.
assert.deepEqual(pick(await player().play({ ...film(1920, 1080, 34 * Mbps, 'h264'), container: 'mov,mp4' }, { filename: 'a.mp4', url: null })), ['transcode', 1080, 6 * Mbps]);
{
  // Another pick while the speed is measured goes on from the same spot, though nothing is loaded then.
  const p = player();
  p.ctx.file = null;
  const playing = p.play(film(1920, 1080, 34 * Mbps), { filename: 'a.mp4' }, 6000); // 5 s of details, 1 s of measuring
  await playing;
  assert.equal(p.calls.sources.length, 1);
  p.ctx.P.pendingSeek = 700; p.ctx.absTime = () => 0;
  p.ctx.pickQuality(480); await p.pass(5000);
  assert.match(p.calls.asked, /t=700\.000.*q=480/);
  assert.equal(p.calls.sources.length, 2, 'and the start that waited doesn\'t come after it');
}
{
  const p = player();
  await p.play(film(1920, 1080, 34 * Mbps), { filename: 'a.mp4' }, 6000);
  assert.equal(p.ctx.P.pendingSeek, 0, 'where it will start');
  p.ctx.P.streams.push({ ticket: 'other', filename: 'b.mkv' });
  p.ctx.startStream(1, 0); await p.pass(8000);
  assert.equal(p.calls.sources.length, 2, 'another source was picked: only that one starts');
}

{
  // A jump while the speed is measured: still in a size that fits.
  const p = player();
  await p.play(film(1920, 1080, 34 * Mbps), { filename: 'a.mp4' }, 6000);
  p.ctx.begin(300, p.ctx.P.plan); await p.pass(4000);
  assert.match(p.calls.asked, /t=300\.000.*q=1080/);
  assert.deepEqual([p.calls.sources.length, p.calls.tests], [2, 1]);
}

// The speed: kept for ten minutes, for this network.
{
  const p = player({ speed: 9 });
  await p.play(film(1920, 1080, 34 * Mbps));
  p.net.speed = 60;
  assert.equal((await p.play(film(1920, 1080, 34 * Mbps))).q, 1080);
  assert.equal(p.calls.tests, 1, 'the next video uses it');
  p.ctx.CONFIG.network = 'other';
  assert.equal((await p.play(film(1920, 1080, 34 * Mbps))).mode, 'remux', 'another network');
  p.ctx.CONFIG.network = 'mobile'; p.net.speed = 4; p.storage.delete('aioStream.speed');
  await p.play(film(1920, 1080, 34 * Mbps));
  p.net.speed = 60;
  await p.pass(601e3);
  assert.equal((await p.play(film(1920, 1080, 34 * Mbps))).mode, 'remux', 'too old');
  assert.equal(p.calls.tests, 4);
  for (const bad of ['', 'null', '7', '{"network":"mobile"}', '{"network":"mobile","at":1e99,"speed":"x"}']) {
    p.storage.set('aioStream.speed', bad);
    assert.equal(p.ctx.knownSpeed(), 0, bad);
  }
}
// Measuring: close, and over within a few seconds whatever the connection does.
for (const speed of [0.3, 2, 9, 40]) {
  const p = player({ speed }), from = p.at();
  let got = null;
  p.ctx.measureSpeed().then(v => { got = { v, took: p.at() - from }; });
  await p.pass(6000);
  assert.ok(Math.abs(got.v / Mbps - speed) < speed * 0.15, `${speed} Mbps measured as ${got.v / Mbps}`);
  assert.ok(got.took <= 2600, 'took ' + got.took);
  if (speed < 40) assert.ok(p.calls.aborted, 'the rest isn\'t downloaded');
}
{
  // Many connections, mobile ones above all, start with more than they can keep up.
  const p = player({ speed: 6, burst: 1 });
  let got;
  p.ctx.measureSpeed().then(v => { got = v; });
  await p.pass(6000);
  assert.ok(Math.abs(got - 6 * Mbps) < 0.9 * Mbps, 'a second\'s worth at once: ' + got / Mbps);
}
for (const [why, options, check] of [
  ['nothing comes', { late: 1e6 }, v => v === 0],
  ['no such address', { speed: null }, v => v === 0],
  ['it stops after the first piece', { speed: 0 }, v => v > 0 && v < 0.1 * Mbps]
]) {
  const p = player(options), from = p.at();
  let got = null;
  p.ctx.measureSpeed().then(v => { got = { v, took: p.at() - from }; });
  await p.pass(8000);
  assert.ok(got && check(got.v) && got.took <= 3100, why + ': ' + JSON.stringify(got));
}
{
  // The file's details were read beforehand: a file nothing smaller fits needs no measuring, others wait for it.
  const p = player();
  assert.ok((await p.play(null, { __probe: film(640, 360, 0.9 * Mbps) })).after < 100);
  assert.equal(p.calls.tests, 0);
  const r = await p.play(null, { __probe: film(1920, 1080, 34 * Mbps) });
  assert.equal(r.q, 1080);
  assert.ok(r.after < 2700, String(r.after));
  // The next episode, 24 minutes on: what was measured before will do, rather than waiting. After hours it won't.
  p.net.speed = 60;
  await p.pass(24 * 60e3);
  const next = await p.play(null, { __probe: film(1920, 1080, 34 * Mbps) });
  assert.ok(next.after < 100 && next.q === 1080 && p.calls.tests === 1, JSON.stringify(next));
  await p.pass(45 * 60e3);
  assert.equal((await p.play(null, { __probe: film(1920, 1080, 34 * Mbps) })).mode, 'remux');
}
{
  // It's measured anew before an episode ends, once the rest has loaded and nothing else uses the connection.
  const p = player({ speed: 9 });
  await p.play(film(1920, 1080, 34 * Mbps));
  await p.pass(601e3);
  Object.assign(p.ctx.P, { prepared: {}, offset: 1000 });
  p.ctx.video.buffered = { length: 1, start: () => 0, end: () => p.end }; p.ctx.video.currentTime = 380;
  p.end = 420; p.ctx.measureForNext(); assert.equal(p.calls.tests, 1, 'still loading');
  p.end = 439.5; p.net.speed = 60;
  p.ctx.measureForNext(); p.ctx.measureForNext();
  await p.pass(3000);
  p.ctx.measureForNext();
  assert.equal(p.calls.tests, 2, 'once');
  p.storage.delete('aioStream.speed');
  p.ctx.measureForNext();
  assert.equal(p.calls.tests, 2, 'also when it came to nothing');
  p.ctx.rememberSpeed(60 * Mbps);
  assert.equal((await p.play(null, { __probe: film(1920, 1080, 34 * Mbps) })).mode, 'remux', 'and the next one knows');
  const home = player({ place: 'home' });
  await home.play(film(1920, 1080, 34 * Mbps));
  Object.assign(home.ctx.P, { prepared: {}, offset: 1000 });
  home.ctx.video.buffered = { length: 1, start: () => 0, end: () => 440 };
  home.ctx.measureForNext(); assert.equal(home.calls.tests, 0);
}
{
  // Another episode is tapped while the first one's speed is measured: one test for both.
  const p = player();
  await p.play(film(1920, 1080, 34 * Mbps), {}, 1000);
  const r = await p.play(film(1920, 1080, 34 * Mbps));
  assert.deepEqual([r.q, p.calls.tests], [1080, 1]);
}

// The offer, in Auto: this video goes lower, Auto stays, and the next video knows.
{
  const p = player({ speed: 9 });
  await p.play(film(1920, 1080, 34 * Mbps));
  p.ctx.connectionSpeed = () => 2.5 * Mbps;
  p.ctx.offerSlow();
  p.ctx.boxes[0].click('switch');
  await p.pass(100);
  assert.match(p.calls.asked, /q=480/);
  assert.equal(p.ctx.savedQuality(), 'auto');
  p.ctx.begin(200); await p.pass(100);
  assert.match(p.calls.asked, /q=480/, 'a restart keeps it');
  p.ctx.file = film(1920, 1080, 1.4 * Mbps);
  p.ctx.P.streams.push({ ticket: 'small', filename: 'small.mkv' });
  p.ctx.startStream(1, 100); await p.pass(8000);
  assert.equal(p.calls.sources.at(-1).mode, 'remux', 'another source is looked at afresh');
  assert.equal((await p.play(film(1920, 1080, 34 * Mbps))).q, 480);
}
{
  // On a file playing straight from the debrid service too.
  const p = player();
  await p.play({ ...film(1920, 1080, 34 * Mbps, 'h264'), container: 'mov,mp4' }, { filename: 'a.mp4' });
  p.ctx.offerSlow();
  p.ctx.boxes[0].click('switch');
  await p.pass(100);
  assert.match(p.calls.asked, /q=720/);
}
{
  const p = player({ place: 'home' });
  await p.play(film(1920, 1080, 34 * Mbps));
  p.ctx.offerSlow(); p.ctx.boxes[0].click('switch');
  assert.equal(p.ctx.savedQuality(), 720, 'without Auto it\'s saved, as before');
}

// The menu.
{
  const p = player({ speed: 7 });
  await p.play(film(1920, 1080, 34 * Mbps));
  const rows = () => Array.from(p.ctx.qualityItems(), i => [i.label, i.selected]).slice(0, 4);
  assert.deepEqual(rows(), [['Auto (720p)', true], ['Original (1080p)', false], ['720p', false], ['480p', false]]);
  p.ctx.pickQuality(0); await p.pass(100);
  assert.equal(p.calls.sources.at(-1).mode, 'remux');
  assert.deepEqual(rows(), [['Auto', false], ['Original (1080p)', true], ['720p', false], ['480p', false]]);
  assert.equal(p.storage.get('aioStream.quality.away'), '0');
  // Auto again, while the original can't keep up.
  p.ctx.P.bufferingSince = p.at();
  p.ctx.pickQuality('auto'); await p.pass(100);
  assert.match(p.calls.asked, /q=720/);
  assert.equal(p.storage.get('aioStream.quality.away'), 'auto');
}
{
  // The same with the speed not known: what loads stops first, or it'd take its share of the connection. Unless its own
  // loading already tells.
  const p = player({ speed: 7 });
  p.storage.set('aioStream.quality.away', '0');
  await p.play(film(1920, 1080, 34 * Mbps));
  p.ctx.pickQuality('auto');
  assert.equal(p.calls.stopped, p.at());
  await p.pass(3000);
  assert.match(p.calls.asked, /t=100\.000.*q=720/);
  assert.equal(p.calls.tests, 1);
  const q = player({ speed: 7 });
  q.storage.set('aioStream.quality.away', '0');
  await q.play(film(1920, 1080, 34 * Mbps));
  q.ctx.connectionSpeed = () => 3 * Mbps;
  q.ctx.pickQuality('auto'); await q.pass(100);
  assert.match(q.calls.asked, /q=480/);
  assert.equal(q.calls.tests, 0);
}
{
  // A file straight from the debrid service: nothing for Auto to do, so nothing restarts.
  const p = player();
  p.storage.set('aioStream.quality.away', '0');
  await p.play({ ...film(1920, 1080, 34 * Mbps, 'h264'), container: 'mov,mp4' }, { filename: 'a.mp4' });
  p.ctx.pickQuality('auto'); await p.pass(3000);
  assert.deepEqual([p.calls.sources.length, p.calls.tests], [1, 0]);
}
{
  // While the original plays well, Auto leaves it.
  const p = player({ speed: 7 });
  p.storage.set('aioStream.quality.away', '0');
  await p.play(film(1920, 1080, 34 * Mbps));
  Object.assign(p.ctx.P, { gotData: true, bufferingSince: 0, rebuffers: [] });
  p.ctx.pickQuality('auto'); await p.pass(4000);
  assert.equal(p.calls.sources.length, 1);
  // From a picked quality it goes to what fits, which can be the original.
  p.net.speed = 80; p.storage.delete('aioStream.speed');
  p.ctx.pickQuality(480); await p.pass(100);
  assert.match(p.calls.asked, /q=480/);
  p.ctx.P.bufferingSince = 0;
  p.ctx.pickQuality('auto'); await p.pass(4000);
  assert.equal(p.calls.sources.at(-1).mode, 'remux');
}
{
  // Not measurable: what plays stays.
  const p = player({ speed: null });
  p.storage.set('aioStream.quality.away', '480');
  await p.play(film(1920, 1080, 34 * Mbps));
  p.ctx.P.bufferingSince = 0;
  p.ctx.pickQuality('auto'); await p.pass(4000);
  assert.equal(p.calls.sources.length, 1);
}
{
  // Marking the network as home, and back.
  const p = player({ speed: 7 });
  await p.play(film(1920, 1080, 34 * Mbps));
  p.ctx.pickQuality('home'); await p.pass(100);
  assert.equal(p.calls.sources.at(-1).mode, 'remux', 'home: the original');
  p.ctx.P.bufferingSince = p.at();
  p.ctx.pickQuality('home'); await p.pass(3000);
  assert.match(p.calls.asked, /q=720/, 'away: Auto');
}

// It can't be converted, or the server is busy: the original, once.
{
  const p = player({ speed: 7 });
  await p.play(film(1920, 1080, 34 * Mbps));
  p.ctx.onMediaError('no picture'); await p.pass(100);
  assert.equal(p.calls.sources.at(-1).mode, 'remux');
  assert.deepEqual(p.calls.toasts, ['Couldn\'t convert to 720p, so the original is playing.']);
}
{
  // The original doesn't play on this device after all: converted to what fits, and if that fails too, that's it.
  const p = player({ speed: 9 });
  await p.play(film(1920, 1080, 5 * Mbps));
  p.storage.set('aioStream.speed', '');
  p.ctx.P.speed = 5 * Mbps;
  p.ctx.onMediaError('no picture'); await p.pass(100);
  assert.match(p.calls.asked, /vt=1.*q=720/);
  p.ctx.onMediaError('no picture'); await p.pass(100);
  assert.equal(p.calls.failed.length, 1);
}
{
  // The server is busy: the original, and if that can't keep up the offer still comes.
  const p = player({ speed: 7 });
  const fetched = p.ctx.fetchWithin;
  p.ctx.fetchWithin = async (url, ...more) => /vt=1/.test(url) && p.busy ? { ok: false, status: 503 } : fetched(url, ...more);
  p.busy = true;
  await p.play(film(1920, 1080, 34 * Mbps));
  assert.equal(p.calls.sources.at(-1).mode, 'remux');
  p.ctx.offerSlow();
  assert.equal(p.ctx.boxes.length, 1);
  p.busy = false;
  p.ctx.boxes[0].click('switch'); await p.pass(100);
  assert.match(p.calls.asked, /q=720/);
  // One that couldn't be converted isn't offered again, as before.
  p.ctx.onMediaError('no picture'); await p.pass(100);
  p.ctx.offerSlow();
  assert.equal(p.ctx.boxes.length, 0);
}
console.log('PASS auto quality: measuring, picking, the offer, the menu and falling back');
