import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

// The Quality menu: what it offers, what is saved, what the server is asked for, and going back when converting fails.
const page = readFileSync(new URL('../Jellyfin.Plugin.AioStream/Configuration/streamPage.html', import.meta.url), 'utf8');
const section = (start, end) => {
  const i = page.indexOf(start), j = page.indexOf(end, i);
  assert.ok(i >= 0 && j > i, start);
  return page.slice(i, j);
};
const source = [
  section('  var ANDROID_APP =', '  var playerOpen ='),
  section('  var HEVC_HLS_KEY =', '  function stopHls('),
  section('  function begin(at, forced)', '  /**'),
  section('  function possible(plan)', '  /** No room for another conversion'),
  section('  function serverBusy(', '  /**'),
  section('  function backToDirect(', "  video.addEventListener('error'"),
  section('  function pickQuality(', '  function pickSubtitle(')
].join('\n');

function player({ apple = false, storage = new Map(), localStorage } = {}) {
  const noop = () => {};
  const calls = { sources: [], fetched: [], toasts: [], failed: [] };
  const canPlayType = mime => /avc1|mp4a\.40\.2|wav/.test(mime) || (apple && /mpegurl/.test(mime)) ? 'probably' : '';
  const ctx = vm.createContext({
    navigator: { vendor: apple ? 'Apple Computer, Inc.' : 'Google Inc.', userAgent: 'test' }, window: {},
    document: { createElement: () => ({ canPlayType }) },
    localStorage: localStorage || {
      getItem: k => storage.has(k) ? storage.get(k) : null, setItem: (k, v) => storage.set(k, String(v)), removeItem: k => storage.delete(k)
    },
    setTimeout, clearTimeout, URLSearchParams, BASE: '', PLAYER_ID: 'test', startGeneration: 0, USER: null,
    video: { paused: false, pause() { this.paused = true; } },
    CONFIG: { proxy: true, remux: true, transcode: true, maxHeight: 1080 },
    qs: q => new URLSearchParams(Object.entries(q).filter(([, v]) => v != null && v !== '')).toString(),
    log: noop, setStatus: noop, cancelStart: noop, hideOffer: noop, panels: [], playerEl: { querySelector: () => ctx.panels[0] || null, querySelectorAll: () => ctx.panels.slice() }, absTime: () => 100, toast: t => calls.toasts.push(t), fail: r => calls.failed.push(r),
    fetchWithin: async url => { calls.fetched.push(url); return { ok: true, json: async () => ({ id: 'mock' }) }; },
    keyframeAt: async (_, at) => at, api: async () => ({ busy: false })
  });
  vm.runInContext(source, ctx);
  ctx.setSource = (url, mode) => { ctx.P.mode = mode; calls.sources.push({ url, mode }); };
  ctx.start = probe => {
    ctx.P = { stream: { ticket: 'test', filename: 'a.mp4' }, probe, audioIndex: 0, tries: {}, seq: 1, mode: null };
    ctx.begin(0);
    return settle();
  };
  return { ctx, calls, storage };
}
const settle = () => new Promise(r => setTimeout(r, 5));
const film = (width, height, bitrate) => ({ container: 'mp4', bitrate, video: { codec: 'h264', bitDepth: 8, width, height }, audio: [] });

// What's offered.
{
  const { ctx } = player();
  ctx.P = {};
  const heights = p => Array.from(ctx.qualityOptions(p), o => o.height); // Array.from: vm arrays fail strict deepEqual
  assert.deepEqual(heights(film(1920, 1080, 12e6)), [720, 480, 360]);
  assert.deepEqual(heights(film(1920, 800, 12e6)), [720, 480, 360], 'a wide 1080p film');
  assert.deepEqual(heights(film(1296, 728, 4e6)), [480, 360], 'a hair over 720p is 720p');
  assert.deepEqual(heights(film(3840, 2160, 40e6)), [1080, 720, 480, 360], '1440p is above the server\'s size');
  ctx.CONFIG.maxHeight = 2160;
  assert.deepEqual(heights(film(3840, 2160, 40e6)), [1440, 1080, 720, 480, 360]);
  ctx.CONFIG.maxHeight = 1080;
  assert.deepEqual(heights(film(640, 360, 1e6)), []);
  assert.deepEqual(heights(film(0, 0, 1e6)), [], 'size unknown');
  assert.deepEqual(heights(null), [], 'details not read');
  assert.equal(ctx.qualityOptions(film(1920, 1080, 12e6))[0].bitrate, 3e6);
  assert.equal(ctx.qualityOptions(film(1920, 1080, 2e6))[0].bitrate, 2e6, 'never above the original');
  assert.equal(ctx.qualityOptions(film(1920, 1080, 0))[0].bitrate, 3e6, 'bitrate unknown');
  ctx.CONFIG.maxBitrate = 1e6;
  assert.equal(ctx.qualityOptions(film(1920, 1080, 12e6))[0].bitrate, 1e6, 'the viewer\'s limit still applies');
  ctx.CONFIG.maxBitrate = 0;
  ctx.CONFIG.transcode = false;
  assert.deepEqual(heights(film(1920, 1080, 12e6)), [], 'converting is off');
}

// What's saved, as a maximum.
{
  const { ctx, storage } = player();
  ctx.P = {};
  ctx.saveQuality(480);
  assert.equal(storage.get('aioStream.quality'), '480');
  assert.deepEqual({ ...ctx.planFor(film(1920, 1080, 12e6), 'a.mp4', 0) }, { mode: 'transcode', quality: 480, bitrate: 1.5e6 });
  assert.equal(ctx.planFor(film(854, 480, 2e6), 'a.mp4', 0).mode, 'direct', 'already that small');
  assert.equal(ctx.planFor(film(0, 0, 2e6), 'a.mp4', 0).mode, 'direct', 'size unknown: as is');
  assert.equal(ctx.aboveQuality({ resolution: '1080p' }), true);
  assert.equal(ctx.aboveQuality({}), true, 'unknown: don\'t start the full file early');
  assert.equal(ctx.aboveQuality({ resolution: '480p' }), false);
  ctx.saveQuality(1080);
  ctx.CONFIG.maxHeight = 720;
  assert.equal(ctx.planFor(film(3840, 2160, 40e6), 'a.mp4', 0).quality, 720, 'the server\'s size was lowered since');
  ctx.saveQuality(0);
  assert.equal(storage.has('aioStream.quality'), false);
  assert.equal(ctx.aboveQuality({ resolution: '2160p' }), false);
  for (const bad of ['abc', '9999', '-1', '']) {
    storage.set('aioStream.quality', bad);
    assert.equal(ctx.savedQuality(), 0, 'saved ' + bad);
  }
  const blocked = () => { throw new Error('blocked'); };
  const none = player({ localStorage: { getItem: blocked, setItem: blocked, removeItem: blocked } }).ctx;
  none.P = {};
  none.saveQuality(480);
  assert.equal(none.savedQuality(), 0);
  assert.equal(none.planFor(film(1920, 1080, 12e6), 'a.mp4', 0).mode, 'direct');
}

// The menu.
{
  const { ctx } = player();
  ctx.P = { probe: film(1920, 800, 12.4e6), plan: { mode: 'transcode', quality: 480 } };
  assert.deepEqual(Array.from(ctx.qualityItems(), i => [i.label, i.aside, i.selected, i.value]), [
    ['Auto', undefined, false, 'auto'], ['Original (1080p)', '12.4 Mbps', false, 0], ['720p', '~3 Mbps', false, 720], ['480p', '~1.5 Mbps', true, 480], ['360p', '~0.8 Mbps', false, 360]
  ]);
  for (const [w, h, name] of [[1024, 576, '576p'], [960, 544, '544p'], [3840, 1600, '2160p'], [4096, 2160, '2160p'], [1916, 1036, '1080p'], [640, 360, '360p']]) {
    assert.equal(ctx.sizeName({ width: w, height: h }), name);
  }
  ctx.P = { probe: film(1920, 1080, 0), plan: { mode: 'direct' } };
  assert.deepEqual([ctx.qualityItems()[1].aside, ctx.qualityItems()[1].selected], ['', true]);
}

// What the server is asked for.
for (const apple of [false, true]) {
  const { ctx, calls } = player({ apple });
  ctx.saveQuality(480);
  await ctx.start(film(1920, 1080, 12e6));
  const url = apple ? calls.fetched[0] : calls.sources[0].url;
  assert.match(url, apple ? /\/HlsStart\// : /\/Remux\//);
  assert.match(url, /[?&]q=480(&|$)/);
  assert.match(url, /[?&]b=1500000(&|$)/);
  assert.match(url, /[?&]vt=1(&|$)/);
}
{
  const { ctx, calls } = player();
  ctx.CONFIG.maxBitrate = 8e6;
  await ctx.start(film(1920, 1080, 12e6));
  assert.doesNotMatch(calls.sources[0].url, /[?&]q=/, 'converted for the limit alone: as before');
  assert.match(calls.sources[0].url, /[?&]b=8000000(&|$)/);
}

// Converting fails: the original plays, once, and a message says so.
{
  const { ctx, calls, storage } = player();
  ctx.saveQuality(480);
  await ctx.start(film(1920, 1080, 12e6));
  ctx.onMediaError('no picture');
  await settle();
  assert.equal(calls.sources.at(-1).mode, 'direct');
  assert.deepEqual(calls.toasts, ['Couldn\'t convert to 480p, so the original is playing.']);
  assert.equal(storage.get('aioStream.quality'), '480', 'the choice stays for the next video');
  ctx.onMediaError('no picture'); await settle();
  assert.equal(calls.sources.at(-1).mode, 'remux');
  ctx.onMediaError('no picture'); await settle();
  assert.equal(calls.sources.at(-1).mode, 'transcode', 'the original has its own steps still');
  assert.doesNotMatch(calls.sources.at(-1).url, /[?&]q=/);
  ctx.onMediaError('no picture'); await settle();
  assert.equal(calls.failed.length, 1);
  assert.equal(calls.toasts.length, 1);
}

// Picking one.
{
  const { ctx, calls, storage } = player();
  await ctx.start(film(1920, 1080, 12e6));
  assert.equal(calls.sources.length, 1);
  ctx.P.switchedFrom = { audio: 0, url: 'the full-size file' };
  ctx.pickQuality(480);
  await settle();
  assert.equal(ctx.video.paused, true, 'the picture holds while the new one is prepared');
  assert.equal(ctx.P.switchedFrom, null, 'a stall must not go back to the full-size file');
  assert.match(calls.sources.at(-1).url, /[?&]t=100\.000&.*q=480/, 'from the same spot');
  ctx.pickQuality(480);
  await settle();
  assert.equal(calls.sources.length, 2, 'already playing: nothing restarts');
  ctx.pickQuality(0);
  await settle();
  assert.equal(calls.sources.at(-1).mode, 'direct');
  assert.equal(storage.has('aioStream.quality'), false);
}
// After an error: the panel goes, also when the same quality is picked again.
{
  const { ctx, calls } = player();
  await ctx.start(film(1920, 1080, 12e6));
  const panel = { remove() { ctx.panels = []; } };
  for (const height of [480, 480]) {
    ctx.panels = [panel];
    const before = calls.sources.length;
    ctx.pickQuality(height);
    await settle();
    assert.deepEqual([ctx.panels.length, calls.sources.length], [0, before + 1]);
  }
}
// The server is converting as much as it may for others.
for (const apple of [false, true]) {
  const busy = { yes: true };
  const make = () => {
    const p = player({ apple });
    p.ctx.api = async path => { assert.match(path, /^\/AioStream\/Busy\?p=test$/); return { busy: busy.yes }; };
    if (apple) p.ctx.fetchWithin = async url => /vt=1/.test(url) && busy.yes ? { ok: false, status: 503, json: async () => ({}) } : { ok: true, json: async () => ({ id: 'mock' }) };
    return p;
  };
  const who = apple ? 'iPhone: ' : '';
  busy.yes = true;
  {
    const { ctx, calls, storage } = make();
    ctx.saveQuality(480);
    await ctx.start(film(1920, 1080, 12e6)); await settle();
    assert.equal(calls.sources.length, 1);
    assert.notEqual(calls.sources[0].mode, 'transcode', who + 'a picked quality: the original meanwhile');
    assert.deepEqual(calls.toasts, ['The server is busy converting for others, so the original is playing.']);
    assert.equal(storage.get('aioStream.quality'), '480');
  }
  {
    const { ctx, calls } = make();
    await ctx.start({ ...film(1920, 1080, 12e6), video: { codec: 'h264', bitDepth: 10, width: 1920, height: 1080 } }); await settle();
    assert.equal(calls.sources.length, 0);
    assert.match(calls.failed[0], /busy converting for others.*try again.*another source/i, who + 'a video that has to be converted: says so');
  }
  {
    const { ctx, calls } = make();
    ctx.CONFIG.maxBitrate = 8e6;
    await ctx.start(film(1920, 1080, 12e6)); await settle();
    assert.equal(calls.sources[0]?.mode, 'remux', who + 'over the bitrate limit: playing beats not playing, as when converting fails');
  }
  busy.yes = false;
  {
    const { ctx, calls } = make();
    ctx.saveQuality(480);
    await ctx.start(film(1920, 1080, 12e6)); await settle();
    assert.equal(calls.sources[0].mode, 'transcode', who + 'not busy');
  }
}
{
  const { ctx, calls } = player();
  ctx.api = async () => { throw new Error('404'); };
  ctx.saveQuality(480);
  await ctx.start(film(1920, 1080, 12e6)); await settle();
  assert.equal(calls.sources[0].mode, 'transcode', 'an older server, or no answer: try');
}
{
  // Another start (a seek) while the first is asking: only the newest plays.
  const { ctx, calls } = player();
  const asked = [];
  ctx.api = () => new Promise(ok => asked.push(ok));
  ctx.saveQuality(480);
  await ctx.start(film(1920, 1080, 12e6));
  ctx.begin(50); await settle();
  asked.forEach(ok => ok({ busy: false })); await settle();
  assert.equal(calls.sources.length, 1);
  assert.match(calls.sources[0].url, /t=50\.000/);
}
// Home and away each keep their own.
{
  const { ctx, storage } = player();
  ctx.P = {};
  const at = (place, network) => Object.assign(ctx.CONFIG, { place, network });
  at('home', null);
  ctx.saveQuality(1080);
  at('away', 'mobile');
  assert.equal(ctx.savedQuality(), 1080, 'nothing picked away yet: as at home');
  ctx.saveQuality(480);
  assert.equal(ctx.savedQuality(), 480);
  at('home', null);
  assert.equal(ctx.savedQuality(), 1080);
  at('away', 'mobile');
  ctx.saveQuality(0);
  assert.equal(ctx.savedQuality(), 0, 'Original away, though home has 1080p');
  storage.set('aioStream.quality.away', 'abc');
  assert.equal(ctx.savedQuality(), 1080, 'garbage: as at home');
  storage.delete('aioStream.quality.away');
  ctx.saveQuality(360);
  at('unknown', null);
  assert.equal(ctx.savedQuality(), 1080, 'can\'t be told: one quality, as before');
  assert.equal(ctx.qualityTitle(), 'Quality');
  at(undefined, undefined);
  assert.equal(ctx.savedQuality(), 1080, 'an older server');

  // Home behind a proxy or tunnel looks like any other network until the viewer says so.
  at('away', 'home-network');
  assert.equal(ctx.qualityTitle(), 'Quality away from home');
  assert.equal(ctx.savedQuality(), 360);
  ctx.markHome(true);
  assert.equal(ctx.qualityTitle(), 'Quality at home');
  assert.equal(ctx.savedQuality(), 1080);
  at('away', 'mobile');
  assert.equal(ctx.savedQuality(), 360, 'only that network');
  at('away', 'home-network');
  ctx.markHome(false);
  assert.equal(ctx.savedQuality(), 360);
  for (let i = 0; i < 12; i++) { at('away', 'n' + i); ctx.markHome(true); }
  assert.ok(JSON.parse(storage.get('aioStream.homeNetworks')).length <= 6, 'the oldest go');
  assert.equal(ctx.atHome(), true);
  storage.set('aioStream.homeNetworks', '{"not":"a list"}');
  assert.equal(ctx.atHome(), false);
}
// The menu says where, and lets a network be marked; the video then follows that place's quality.
{
  const { ctx, calls } = player();
  Object.assign(ctx.CONFIG, { place: 'home', network: null });
  await ctx.start(film(1920, 1080, 12e6));
  assert.equal(ctx.qualityItems().some(i => i.value === 'home'), false, 'at home already');
  Object.assign(ctx.CONFIG, { place: 'away', network: 'n' });
  ctx.saveQuality(480);
  assert.equal(ctx.qualityItems().at(-1).label, 'This is my home network');
  await ctx.start(film(1920, 1080, 12e6));
  assert.equal(calls.sources.at(-1).mode, 'transcode');
  ctx.pickQuality('home');
  await settle();
  assert.equal(calls.sources.at(-1).mode, 'direct', 'home\'s quality is the original');
  assert.equal(ctx.qualityItems().at(-1).label, 'This isn\'t my home network');
  const n = calls.sources.length;
  ctx.saveQuality(480);
  ctx.pickQuality('home');
  await settle();
  assert.equal(calls.sources.length, n + 1);
  assert.equal(ctx.savedQuality(), 480, 'away again, with its own');
}
// Where the viewer is is asked as playback starts, and playback doesn't wait long for it.
{
  const { ctx } = player();
  Object.assign(ctx.CONFIG, { place: 'home', network: null, remote: false, maxBitrate: 0 });
  let answer;
  ctx.api = path => { assert.equal(path, '/AioStream/Where'); return new Promise((ok, no) => { answer = { ok, no }; }); };
  const wait = ctx.askWhere();
  answer.ok({ place: 'away', network: 'n', remote: true, maxBitrate: 8e6 });
  await wait;
  assert.deepEqual([ctx.CONFIG.place, ctx.CONFIG.network, ctx.CONFIG.remote, ctx.CONFIG.maxBitrate], ['away', 'n', true, 8e6]);
  const failed = ctx.askWhere();
  answer.no(new Error('404'));
  await failed;
  assert.equal(ctx.CONFIG.place, 'away', 'no answer: as it was');
  const t = Date.now();
  await ctx.askWhere();
  assert.ok(Date.now() - t < 2000, 'no answer at all');
}
console.log('PASS quality options, saved choice, requests, fallback and switching');
