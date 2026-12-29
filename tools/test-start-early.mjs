import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

// What's done before Play is pressed: a title's file opened while its page is read, and the next episode's stream made
// while this one ends. Time is simulated.
const page = readFileSync(new URL('../Jellyfin.Plugin.AioStream/Configuration/streamPage.html', import.meta.url), 'utf8');
const section = (start, end) => {
  const i = page.indexOf(start), j = page.indexOf(end, i);
  assert.ok(i >= 0 && j > i, start);
  return page.slice(i, j);
};
const source = [
  section('  function sourcePref()', '  function saveSourcePref('),
  section('  var ANDROID_APP =', '  var playerOpen ='),
  section('  function baseInfo(', '  // Both episode lists'),
  section('  function play(info, opts)', '  /** The source to try when'),
  section('  function startStream(', '  /** Empties the player'),
  section('  function stopLoading()', '  /**\n   * An HLS stream the server no longer has'),
  section('  var HEVC_HLS_KEY =', '  /** The keyframe at or before'),
  section('  function cancelStart()', '  function absTimeAfter('),
  section('  function stopMedia()', '  var watchdog;'),
  section('  function playEpisode(', '  // ---- the watch page around'),
  section('  function pickAudio(', '  function pickSubtitle('),
  section('  function closePlayer(', '  function removeOverlays()')
].join('\n');
const settle = async () => { for (let i = 0; i < 8; i++) await new Promise(r => setImmediate(r)); };
const film = (bitrate = 8e6, codec = 'h264') => ({ container: 'matroska', bitrate, duration: 1440, video: { codec, bitDepth: 8, width: 1920, height: 1080 }, audio: [{ index: 0, codec: 'aac', channels: 2, isDefault: true }, { index: 1, codec: 'ac3', channels: 6 }], subs: [] });
const show = { id: 'show', type: 'series', videos: [1, 2, 3].map(n => ({ id: 'show:' + n, season: 1, episode: n })) };

function scene({ config = {}, apple = true, storage = new Map(), files = {}, watch = {}, sources } = {}) {
  const noop = () => {}, timers = new Map(), calls = { probes: [], starts: [], stopped: [], played: [], logs: [], failed: [], searches: [] };
  let now = 1e9, ids = 0, streamIds = 0, position = 0;
  const server = { ahead: null, busy: false, wait: null, delay: 0 };
  const el = () => new Proxy({ classList: { toggle: noop, add: noop, remove: noop, contains: () => false }, querySelectorAll: () => [], querySelector: () => null, focus: noop, appendChild: noop, addEventListener: noop }, { set: () => true, get: (t, k) => k in t ? t[k] : undefined });
  const video = { paused: false, networkState: 1, buffered: { length: 0 }, getAttribute: () => 'x', removeAttribute: noop, load: noop, play: noop, pause: noop, set src(u) { calls.played.push(u); }, get currentTime() { return position; } };
  const answer = (status, body) => ({ ok: status < 300, status, json: async () => body });
  const ctx = vm.createContext({
    navigator: { vendor: apple ? 'Apple Computer, Inc.' : 'Google Inc.', userAgent: 'test' }, window: {}, video, URLSearchParams, encodeURIComponent, AbortController, history: { pushState: noop, back: noop }, location: { href: '' },
    document: { createElement: t => t === 'video' ? { canPlayType: m => /matroska/.test(m) ? '' : 'probably' } : el(), body: el(), querySelectorAll: () => [] },
    localStorage: { getItem: k => storage.get(k) ?? null, setItem: (k, v) => storage.set(k, String(v)), removeItem: k => storage.delete(k) },
    Date: { now: () => now }, setTimeout: (fn, ms) => { timers.set(++ids, { at: now + ms, fn }); return ids; }, clearTimeout: id => timers.delete(id), requestAnimationFrame: noop,
    BASE: '', PLAYER_ID: 'me', USER: null, authHeader: () => '', sheetEl: null, watchdog: 0, resumeTimer: 0, stallTimer: 0, ix: null, routeSeq: 1, playerOpen: false, playbackSeq: 0, startGeneration: 0, videoUnlocked: true, quietRoute: false, measuring: null,
    P: null, playerEl: el(), watchEl: el(), $: el, WATCH_MIN: 60,
    CONFIG: { proxy: false, remux: true, transcode: true, probe: true, maxHeight: 1080, place: 'home', network: null, resources: [], ...config },
    qs: q => new URLSearchParams(Object.entries(q).filter(([, v]) => v != null && v !== '')).toString(),
    log: (...a) => calls.logs.push(a.join(' ')), fail: r => calls.failed.push(r), toast: noop, setStatus: noop,
    ...Object.fromEntries(['closeSheet', 'showWatch', 'hideWatch', 'saveProgress', 'reportPlayback', 'updateMediaSession', 'renderWatch', 'renderWatchSide', 'removeOverlays', 'showOsd', 'updateSlider', 'markSource', 'renderSubs', 'stopExtraction', 'stopIndexed', 'pgsStop', 'loadAniSkip', 'autoSubtitles', 'clearStall', 'watchHlsStart', 'showBigPlay', 'ensureExtraction', 'armWatchdog', 'warmLibass', 'setPseudoFullscreen', 'route', 'setTrackPref', 'onMediaError'].map(n => [n, noop])),
    isSeries: m => m.type !== 'movie', episodesOf: m => m.videos || [], aired: v => !v.later, premiere: m => m.soon || null, showProgress: () => watch.show || null, runtimeMinutes: x => x || 24, safeUrl: x => x,
    epLabel: v => 'E' + v.episode, epTitle: v => 'Episode ' + v.episode, askWhere: async () => {}, subWarmQuery: at => '?t=' + at, inContinue: () => false, infoSeconds: () => 1440, sourceRate: () => 0,
    orderSources: list => list.map((_, i) => i), watchEntry: (type, id, video) => watch[video || id] || null, lang3: l => l, trackPrefs: () => ({}), userPrefs: () => ({}), chooseAudio: () => watch.audio || 0,
    totalDuration: () => 1440, absTime: () => position, keyframeAt: async (_, at) => at, api: async () => ({}), nextSource: () => -1,
    loadStreams: (type, id) => { calls.searches.push(id); return ctx.found[id] = ctx.found[id] || Promise.resolve({ streams: sources ? sources(id) : [{ ticket: 't-' + id, filename: id + '.mkv' }] }); }, found: {},
    fetchWithin: async url => {
      const u = new URL(url, 'http://x'), ticket = decodeURIComponent(u.pathname.split('/').pop()), q = Object.fromEntries(u.searchParams);
      if (/\/Probe\//.test(u.pathname)) { calls.probes.push(ticket + (q.t ? '@' + q.t : '')); return answer(200, files[ticket] || film()); }
      assert.match(u.pathname, /\/HlsStart\//);
      const { p, g, next, ...rest } = q, wanted = ticket + '?' + JSON.stringify(rest);
      assert.equal(p, 'me');
      assert.ok(+g > (server.g || 0), 'numbered in order');
      server.g = +g;
      calls.starts.push({ ticket, next: next === '1', ...rest });
      if (server.busy && (next || server.busy === 'all')) return answer(503, {});
      // As the server does: the page's own start gets the stream made ahead when it's the same.
      if (!next && server.ahead?.wanted === wanted) { const id = server.ahead.id; server.ahead = null; return answer(200, { id }); }
      const id = 's' + ++streamIds;
      if (next) server.ahead = { wanted, id };
      if (next && server.wait) await server.wait;
      return answer(200, { id });
    },
    fetch: async url => { const m = /\/Hls\/(\w+)\/Stop$/.exec(url); if (m) calls.stopped.push(m[1]); return answer(200, {}); }
  });
  vm.runInContext(source, ctx);
  const s = {
    ctx, calls, server, storage, watch,
    async pass(ms) { for (const until = now + ms; now < until;) { now += 100; for (const [id, t] of [...timers]) if (t.at <= now && timers.delete(id)) t.fn(); await settle(); } },
    /** Plays an episode of the show and takes it to `left` seconds before its end. */
    async watchUntil(left, n = 1) {
      ctx.play({ ...ctx.baseInfo(show), ...ctx.episodeInfo(show, show.videos[n - 1]) });
      await settle();
      ctx.P.progressed = true;
      await s.at(left);
    },
    /** The player's clock ticks there for some seconds. */
    async at(left, seconds = 1) { position = 1440 - left; for (let i = 0; i < seconds * 5; i++) { ctx.prepareNext(); await s.pass(200); } },
    ahead: () => calls.starts.filter(x => x.next),
    async next(n = 2) { calls.starts.length = 0; position = 0; ctx.playEpisode(show.videos[n - 1]); await settle(); return calls.starts.slice(); }
  };
  return s;
}

// A movie's file is opened while its page is read.
const movie = { id: 'tt1', type: 'movie', name: 'Film' };
{
  const s = scene();
  s.ctx.preloadTitle(movie, 1);
  await s.pass(500);
  assert.deepEqual(s.calls.probes, [], 'not for a page that\'s only passed through');
  await s.pass(500);
  assert.deepEqual(s.calls.probes, ['t-tt1@0'], 'its best source, from the start');
  s.ctx.play({ ...s.ctx.baseInfo(movie), videoId: '', streamId: 'tt1' }, { streamsPromise: s.ctx.found.tt1 });
  await settle();
  assert.equal(s.calls.probes.length, 1, 'playing it asks for nothing twice');
  assert.equal(s.calls.played.length, 1);
}
{
  const s = scene({ watch: { tt1: { pos: 600 } } });
  s.ctx.preloadTitle(movie, 1);
  await s.pass(1000);
  assert.deepEqual(s.calls.probes, ['t-tt1@600'], 'where it was left');
}
for (const [what, options, meta, change] of [
  ['the viewer moved on', {}, movie, s => { s.ctx.routeSeq = 2; }],
  ['something plays already', {}, movie, s => { s.ctx.playerOpen = true; }],
  ['file details are off', { config: { probe: false } }, movie, () => {}],
  ['it isn\'t out yet', {}, { ...show, soon: {} }, () => {}]
]) {
  const s = scene(options);
  s.ctx.preloadTitle(meta, 1);
  change(s);
  await s.pass(2000);
  assert.deepEqual(s.calls.probes, [], what);
  assert.deepEqual(s.calls.searches, [], what + ': nor looked for');
}
{
  const s = scene({ watch: { tt1: { pos: 5000, played: true } } });
  s.ctx.preloadTitle({ ...movie, behaviorHints: { defaultVideoId: 'other' } }, 1);
  await s.pass(1000);
  assert.deepEqual(s.calls.probes, ['t-other@0'], 'watched: from the start; and under the ID its page finds sources with');
}
// A source the debrid service doesn't have yet isn't opened: that would make it download something only looked at.
{
  const s = scene({ sources: id => [{ ticket: 't-' + id, filename: id, cached: false }] });
  s.ctx.preloadTitle(movie, 1);
  s.ctx.preloadTitle(show, 1);
  await s.pass(2000);
  assert.deepEqual(s.calls.probes, []);
  await s.watchUntil(170);
  await s.at(170, 4);
  assert.ok(s.calls.probes.includes('t-show:2@0'), 'the next episode is: it will be needed in a moment');
}
// Episodes as before: the first two, or where the viewer is.
{
  const s = scene();
  s.ctx.preloadTitle(show, 1);
  await s.pass(1000);
  assert.deepEqual(s.calls.probes, ['t-show:1@0', 't-show:2@0']);
  const c = scene({ watch: { show: { kind: 'continue', video: show.videos[1], resume: 300 } } });
  c.ctx.preloadTitle(show, 1);
  await c.pass(1000);
  assert.deepEqual(c.calls.probes, ['t-show:2@300', 't-show:3@0']);
}

// The next episode's stream.
{
  const s = scene();
  await s.watchUntil(300);
  assert.deepEqual(s.calls.probes.length, 1, 'nothing yet, five minutes before the end');
  await s.at(170, 4);
  assert.deepEqual(s.calls.probes, ['t-show:1@0', 't-show:2@0'], 'opened');
  assert.deepEqual(s.ahead(), [{ ticket: 't-show:2', next: true, t: '0.000', a: '0', vt: '0' }], 'and its stream made, once');
  await s.at(100, 60);
  assert.equal(s.ahead().length, 1, 'however long this one still plays');
  assert.deepEqual(s.calls.stopped, []);
  const made = s.server.ahead.id, own = await s.next();
  assert.deepEqual(own, [{ ticket: 't-show:2', next: false, t: '0.000', a: '0', vt: '0' }]);
  assert.match(s.calls.played.at(-1), new RegExp('/Hls/' + made + '/'), 'played');
  assert.deepEqual(s.calls.stopped, ['s1'], 'only the last episode\'s is stopped');
  assert.ok(s.calls.logs.some(l => /made ahead/.test(l)));
  s.ctx.closePlayer();
  assert.deepEqual(s.calls.stopped, ['s1', made]);
}
// Not where it's of no use.
for (const [what, options, change] of [
  ['other players get no HLS', { apple: false }, null],
  ['one left half way starts from there', { watch: { 'show:2': { pos: 400 } } }, null],
  ['its details couldn\'t be read', { files: { 't-show:2': { video: null } } }, null],
  ['there is none', {}, s => { s.ctx.P.nextEp = null; }]
]) {
  const s = scene(options);
  await s.watchUntil(300);
  change?.(s);
  await s.at(170, 8);
  assert.deepEqual(s.ahead(), [], what);
}
{
  const s = scene({ watch: { 'show:2': { pos: 1400, played: true } } });
  await s.watchUntil(170);
  await s.at(170, 4);
  assert.equal(s.ahead().length, 1, 'watched before: it starts at its beginning');
}
// The very request that playing it makes, whatever that depends on.
for (const [what, options, asked] of [
  ['a file this device could play, but whose link the page doesn\'t have', { files: { 't-show:2': { ...film(), container: 'mov,mp4' } } }, { vt: '0' }],
  ['a limit on the server\'s upload', { config: { proxy: true, maxBitrate: 20e6 } }, { vt: '0', b: '20000000' }],
  ['a file over it', { config: { proxy: true, maxBitrate: 4e6 } }, { vt: '1', b: '4000000' }],
  ['no converting allowed', { config: { transcode: false }, files: { 't-show:2': film(8e6, 'vp9') } }, { vt: '0' }]
]) {
  const s = scene(options);
  await s.watchUntil(170);
  await s.at(170, 4);
  assert.deepEqual(s.ahead(), [{ ticket: 't-show:2', next: true, t: '0.000', a: '0', ...asked }], what);
  const made = s.server.ahead.id;
  await s.next();
  assert.ok(s.calls.played.at(-1).includes(made), what);
}
{
  const s = scene({ files: { 't-show:2': { ...film(), container: 'mov,mp4' } }, sources: id => [{ ticket: 't-' + id, filename: id + '.mp4', url: 'https://debrid/' + id }] });
  await s.watchUntil(170);
  await s.at(170, 8);
  assert.deepEqual(s.ahead(), [], 'one the device plays from the debrid service itself needs nothing from the server');
  let worked = 0;
  s.ctx.chooseAudio = () => { worked++; return 0; };
  await s.at(160, 9);
  assert.ok(worked <= 4, 'worked out every few seconds, not at every tick: ' + worked);
}
// Left before it began to play.
for (const leave of [s => s.ctx.closePlayer(), s => s.ctx.play({ ...s.ctx.baseInfo(movie), videoId: '', streamId: 'tt1' })]) {
  const s = scene();
  await s.watchUntil(170);
  await s.at(170, 4);
  const made = s.server.ahead.id;
  s.ctx.playEpisode(show.videos[1]);
  leave(s);
  await settle();
  assert.ok(s.calls.stopped.includes(made));
}
// Left without the next one: nothing stays behind.
{
  const s = scene();
  await s.watchUntil(170);
  await s.at(170, 4);
  const made = s.server.ahead.id;
  s.ctx.closePlayer();
  assert.deepEqual(s.calls.stopped.sort(), ['s1', made].sort(), 'closed');
  const o = scene();
  await o.watchUntil(170);
  await o.at(170, 4);
  const unused = o.server.ahead.id;
  await o.next(3);
  assert.ok(o.calls.stopped.includes(unused), 'another episode');
  assert.ok(!o.calls.played.at(-1).includes(unused));
}
// Closed or moved on while it's still being made.
for (const leave of [s => s.ctx.closePlayer(), s => s.next(3)]) {
  const s = scene();
  let done;
  s.server.wait = new Promise(r => { done = r; });
  await s.watchUntil(170);
  await s.at(170, 4);
  const made = s.server.ahead.id;
  await leave(s);
  assert.ok(!s.calls.stopped.includes(made));
  done();
  await settle();
  assert.ok(s.calls.stopped.includes(made), 'stopped as soon as its id is known');
}
// Pressed while it's still being made: the server hands it over, and its first request's answer must not stop it.
{
  const s = scene();
  let done;
  s.server.wait = new Promise(r => { done = r; });
  await s.watchUntil(170);
  await s.at(170, 4);
  const made = s.server.ahead.id;
  await s.next();
  assert.match(s.calls.played.at(-1), new RegExp('/Hls/' + made + '/'));
  done();
  await settle();
  assert.ok(!s.calls.stopped.includes(made), 'it is playing');
}
// It turns out differently: what was made is stopped, and the right one made in time or started as usual.
{
  const s = scene();
  await s.watchUntil(170);
  await s.at(170, 4);
  const first = s.server.ahead.id;
  s.watch.audio = 1;
  await s.at(150, 4);
  assert.deepEqual(s.ahead().map(x => x.a), ['0', '1'], 'another audio track picked meanwhile');
  assert.ok(s.calls.stopped.includes(first));
  const second = s.server.ahead.id;
  s.watch.audio = 0;
  await s.next();
  assert.ok(s.calls.stopped.includes(second) && !s.calls.played.at(-1).includes(second), 'and at the last moment');
}
// Near the end once, then back: nothing is made for an episode that's a long way off. And what the server has dropped
// meanwhile (it keeps an unwatched stream for ten minutes) is made again.
{
  const s = scene();
  await s.watchUntil(170);
  await s.at(170, 4);
  s.watch.audio = 1;
  await s.at(1200, 20);
  assert.equal(s.ahead().length, 1, 'not 20 minutes before the end');
  s.watch.audio = 0;
  await s.at(170, 4);
  assert.equal(s.ahead().length, 1, 'still there');
  await s.pass(9.5 * 60000);
  await s.at(160, 4);
  assert.equal(s.ahead().length, 2, 'made anew after a long pause');
  const made = s.server.ahead.id;
  await s.next();
  assert.ok(s.calls.played.at(-1).includes(made));
}
// A smaller quality is made in that quality; while the server is busy it's asked again later, without a word to the viewer.
{
  const storage = new Map([['aioStream.quality', '720']]);
  const s = scene({ storage });
  s.server.busy = true;
  await s.watchUntil(170);
  const before = s.calls.starts.length;
  await s.at(170, 8);
  assert.equal(s.ahead().length, 1);
  await s.at(160, 6);
  assert.equal(s.ahead().length, 2, 'now and then');
  s.server.busy = false;
  await s.at(100, 14);
  assert.equal(s.ahead().length, 3);
  assert.deepEqual(s.ahead().at(-1), { ticket: 't-show:2', next: true, t: '0.000', a: '0', vt: '1', b: '3000000', q: '720' });
  const made = s.server.ahead.id;
  await s.next();
  assert.ok(s.calls.played.at(-1).includes(made));
  assert.ok(before >= 1 && !s.calls.failed.length);
}
// It can't be made: once is enough, and the episode starts as usual.
{
  const s = scene();
  await s.watchUntil(300);
  const works = s.ctx.fetchWithin;
  let tries = 0;
  s.ctx.fetchWithin = async url => /next=1/.test(url) ? (tries++, { ok: false, status: 502, json: async () => ({}) }) : works(url);
  await s.at(170, 30);
  assert.equal(tries, 1);
  await s.next();
  assert.match(s.calls.played.at(-1), /\/Hls\/s\d+\//);
  const offline = scene();
  await offline.watchUntil(300);
  const online = offline.ctx.fetchWithin;
  offline.ctx.fetchWithin = async url => { if (/next=1/.test(url)) throw new Error('offline'); return online(url); };
  await offline.at(170, 4);
  await offline.next();
  assert.match(offline.calls.played.at(-1), /\/Hls\/s\d+\//);
}
// Auto: in the size the connection takes, known from this episode or measured as it ends.
{
  const away = { config: { place: 'away', network: 'mobile' }, files: { 't-show:2': film(34e6) } };
  const s = scene({ ...away, storage: new Map([['aioStream.speed', JSON.stringify({ network: 'mobile', at: 1e9 - 24 * 60000, speed: 9e6 })]]) });
  await s.watchUntil(170);
  await s.at(170, 4);
  assert.deepEqual(s.ahead().map(x => x.q), ['1080'], 'measured 24 minutes ago');
  s.storage.set('aioStream.speed', JSON.stringify({ network: 'mobile', at: s.ctx.Date.now(), speed: 5e6 }));
  await s.at(30, 4);
  assert.deepEqual(s.ahead().map(x => x.q), ['1080', '720'], 'measured again');
  const made = s.server.ahead.id;
  await s.next();
  assert.ok(s.calls.played.at(-1).includes(made));
  const unknown = scene(away);
  await unknown.watchUntil(170);
  await unknown.at(170, 8);
  assert.deepEqual(unknown.ahead(), [], 'not before the speed is known');
}
// What plays is left alone by working out what the next one needs.
{
  const s = scene({ files: { 't-show:2': film(8e6, 'hevc') } });
  await s.watchUntil(170);
  const P = s.ctx.P, before = { stream: P.stream, probe: P.probe, audio: P.audioIndex, plan: P.plan, speed: P.speed };
  s.watch.audio = 1;
  await s.at(170, 4);
  assert.equal(s.ctx.P, P);
  assert.deepEqual({ stream: P.stream, probe: P.probe, audio: P.audioIndex, plan: P.plan, speed: P.speed }, before);
  s.ctx.chooseAudio = () => { throw new Error('broken'); };
  try { await s.at(160, 4); } catch { /* the error itself isn't the point */ }
  assert.equal(s.ctx.P, P, 'even when that fails');
}
console.log('PASS files opened from the title page, and the next episode\'s stream made ahead');
