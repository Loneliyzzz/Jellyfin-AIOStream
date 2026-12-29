import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

// Preferring low or high bitrate sources: the order, what plays by itself, what's tried next, and the lists.
const page = readFileSync(new URL('../Jellyfin.Plugin.AioStream/Configuration/streamPage.html', import.meta.url), 'utf8');
const section = (start, end) => {
  const i = page.indexOf(start), j = page.indexOf(end, i);
  assert.ok(i >= 0 && j > i, start);
  return page.slice(i, j);
};
const storage = new Map();
let watched = null, sheet, side, picked = [];
/** Enough of an element for the lists: its HTML, what was put before it, and its click handlers. */
function element() {
  const handlers = [];
  return {
    innerHTML: '', before: '', isConnected: true,
    insertAdjacentHTML(where, html) { assert.equal(where, 'beforebegin'); this.before += html; },
    addEventListener(name, fn) { if (name === 'click') handlers.push(fn); },
    querySelectorAll: () => [], querySelector: () => null,
    /** Clicks the element that has this attribute and value. */
    click(attribute, value) {
      const target = { closest: sel => sel === '[' + attribute + ']' ? { getAttribute: () => String(value) } : null };
      handlers.forEach(fn => fn({ target }));
    }
  };
}
const ctx = vm.createContext({
  CONFIG: { proxy: true, transcode: true, maxBitrate: 0 }, USER: null, P: null,
  localStorage: { getItem: k => storage.get(k) ?? null, setItem: (k, v) => storage.set(k, v), removeItem: k => storage.delete(k) },
  esc: s => String(s), icon: n => '<' + n + '>', watchEntry: () => watched, isSeries: m => m.type === 'series', closeSheet() {},
  openSheet() {
    const scroller = element();
    sheet = Object.assign(element(), { scroller, querySelector: () => scroller });
    return sheet;
  },
  $: id => id === 'wSide' ? side : element(), markSource() { ctx.marked = ctx.P.streamIndex; },
  switchSource: i => picked.push(i), episodesOf: () => [], document: { querySelectorAll: () => [] },
  streamCache: {}, qs: q => JSON.stringify(q), api: async () => ({ streams: ctx.answer })
});
side = element();
vm.runInContext([
  section('  function fmtSize(', '  function clockAt('),
  section('  function runtimeMinutes(', '  var toastTimer;'),
  section('  function loadStreams(', '  // ---- which source first'),
  section('  // ---- which source first', '  // ------------------------------------------------------------------ action sheet'),
  section('  function bitrateLimit()', '  function videoClass('),
  section('  function mbps(', '  /** The qualities below'),
  section('  function bestStreamIndex(', '  /** Starts (or switches to) stream'),
  section('  function renderWatchSide()', '  function seasonMenu('),
  section("  $('wSide').addEventListener('click'", "  $('oAudio')")
].join('\n'), ctx);

const s = (name, gb, more) => ({ filename: name, size: gb * 1e9, resolution: '1080p', quality: 'WEB-DL', cached: true, languages: ['Japanese'], ...more });
const list = [s('mid', 3), s('big', 9), s('small', 1), s('uncached', 0.5, { cached: false }), s('cam', 0.7, { quality: 'CAM' }),
  s('dub', 0.8, { languages: ['Russian'] }), s('tiny', 0.2, { resolution: '360p' }), s('unknown', 0, { size: null })];
const order = (streams, pref, seconds = 1440) => Array.from(ctx.orderSources(streams, pref, seconds), i => streams[i].filename);

// The order.
assert.deepEqual(order(list, ''), list.map(x => x.filename), 'AIOStreams\' own');
assert.deepEqual(order(list, 'low').slice(0, 3), ['small', 'mid', 'big']);
assert.deepEqual(order(list, 'high').slice(0, 4), ['big', 'mid', 'small', 'tiny'], 'under 480p is only held back for low');
assert.equal(order(list, 'low').length, list.length, 'none is left out');
ctx.CONFIG.maxBitrate = 20e6; // 'big' is 50 Mbps over 24 minutes
assert.equal(order(list, 'high')[0], 'mid', 'over the viewer\'s limit it would be converted');
assert.equal(order(list, 'high', 0)[0], 'big', 'length unknown: so is the bitrate');
ctx.CONFIG.maxBitrate = 0;
assert.deepEqual(order([s('ja', 3), s('multi', 2, { languages: ['Multi'] }), s('dual', 1, { languages: ['Dual Audio', 'English'] }), s('ru', 0.5, { languages: ['Russian'] })], 'low'),
  ['dual', 'multi', 'ja', 'ru'], 'Multi and Dual Audio can be any language');
for (const first of [undefined, [], ['Unknown'], ['Multi']]) {
  assert.deepEqual(order([s('a', 3, { languages: first }), s('b', 1, { languages: ['Russian'] })], 'low'), ['b', 'a'], 'first source\'s languages: ' + first);
}
assert.deepEqual(order([s('a', 3), s('b', 1, { languages: [] })], 'low'), ['b', 'a'], 'a source without languages isn\'t held back');
assert.deepEqual(order([s('two reasons', 1, { cached: false, quality: 'TS' }), s('large', 5, { cached: false }), s('less', 4, { cached: false })], 'low'),
  ['less', 'large', 'two reasons'], 'all held back: fewest reasons first, then size');
assert.deepEqual(order([s('x', 2), s('y', 2), s('z', 2)], 'high'), ['x', 'y', 'z'], 'equal: AIOStreams\' order');
assert.deepEqual(order([], 'low'), []);

// Bitrates.
assert.equal(ctx.sourceRate({ size: 9e9 }, 1440), 50e6);
assert.equal(ctx.sourceRate({ size: 9e9, duration: 7200000 }, 1440), 10e6, 'the file\'s own length, in ms, first');
assert.equal(ctx.sourceRate({ size: 9e9 }, 0), 0);
assert.equal(ctx.sourceRate({ size: null }, 1440), 0);
assert.equal(ctx.infoSeconds({ runtime: 100, video: { runtime: '24 min' } }), 1440);
assert.equal(ctx.infoSeconds({ runtime: 100, video: {} }), 6000);
assert.equal(ctx.infoSeconds({}), 0);

// What's saved.
assert.equal(ctx.sourcePref(), '');
ctx.saveSourcePref('low');
assert.equal(storage.get('aioStream.sourcePref'), 'low');
assert.equal(ctx.sourcePref(), 'low');
storage.set('aioStream.sourcePref', 'abc');
assert.equal(ctx.sourcePref(), '');
ctx.saveSourcePref('');
assert.equal(storage.has('aioStream.sourcePref'), false);
const works = ctx.localStorage;
ctx.localStorage = { getItem() { throw new Error('blocked'); }, setItem() { throw new Error('blocked'); }, removeItem() { throw new Error('blocked'); } };
ctx.saveSourcePref('low');
assert.equal(ctx.sourcePref(), '');
ctx.localStorage = works;

// What plays by itself.
const info = { type: 'movie', metaId: 'm', runtime: 24 };
assert.equal(ctx.bestStreamIndex(list, info), 0);
ctx.saveSourcePref('low');
assert.equal(list[ctx.bestStreamIndex(list, info)].filename, 'small');
ctx.saveSourcePref('high');
assert.equal(list[ctx.bestStreamIndex(list, info)].filename, 'big');
watched = { source: 'mid', pos: 600 };
assert.equal(list[ctx.bestStreamIndex(list, info)].filename, 'mid', 'resuming keeps its file');
for (const nothing of [{ pos: 12 }, { pos: 0, played: true }]) {
  watched = { source: 'mid', ...nothing };
  assert.equal(list[ctx.bestStreamIndex(list, info)].filename, 'big', 'nothing to resume: the preference');
  ctx.saveSourcePref('');
  assert.equal(list[ctx.bestStreamIndex(list, info)].filename, 'mid', 'no preference: the same file, as before');
  ctx.saveSourcePref('high');
}
watched = { source: 'gone', pos: 600 };
assert.equal(list[ctx.bestStreamIndex(list, info)].filename, 'big');
watched = null;

// One that's unavailable: the next in the preferred order that hasn't been tried.
ctx.P = { streams: list, info, triedSources: [] };
const next = i => { ctx.P.triedSources[i] = true; return ctx.nextSource(i); };
assert.equal(next(1), 0);        // big, then mid
assert.equal(next(0), 2);        // then small
ctx.saveSourcePref('');
ctx.P.triedSources = [];
assert.equal(next(6), 7, 'AIOStreams\' order');
assert.equal(next(7), 0, 'round to those before it');
ctx.P.triedSources = list.map(() => true);
assert.equal(ctx.nextSource(3), -1, 'all tried');

// The source sheet.
const rows = html => [...html.matchAll(/data-(?:i|src)="(\d+)"/g)].map(m => list[+m[1]].filename);
{
  let preferred = 0;
  ctx.sourceSheet(Promise.resolve({ streams: list }), 0, i => picked.push(i), 1440, () => preferred++);
  await new Promise(setImmediate);
  assert.match(sheet.scroller.before, /Prefer.*Recommended.*Low bitrate.*High bitrate/);
  assert.match(sheet.scroller.before, /class="on"[^>]*>Recommended/);
  assert.deepEqual(rows(sheet.scroller.innerHTML), list.map(x => x.filename));
  assert.match(sheet.scroller.innerHTML.replace(/<[^>]*>/g, ''), /8\.4 GB · ~50 Mbps/);
  sheet.click('data-prefer', 'low');
  assert.equal(ctx.sourcePref(), 'low');
  assert.equal(preferred, 1);
  assert.deepEqual(rows(sheet.scroller.innerHTML).slice(0, 3), ['small', 'mid', 'big']);
  const ticked = sheet.scroller.innerHTML.split('<button').filter(b => b.includes('<check>'));
  assert.equal(ticked.length, 1);
  assert.match(ticked[0], /data-i="0"/, 'the tick stays on the one playing');
  sheet.scroller.click('data-i', 2);
  assert.deepEqual(picked.splice(0), [2], 'a row plays its own source');
  // On a title's page nothing plays yet: the tick is on what Play would start, which the preference changes.
  ctx.saveSourcePref('');
  ctx.sourceSheet(Promise.resolve({ streams: list }), 0, () => {}, 1440, streams => ctx.bestStreamIndex(streams, info));
  await new Promise(setImmediate);
  sheet.click('data-prefer', 'low');
  assert.match(sheet.scroller.innerHTML.split('<button').find(b => b.includes('<check>')), /data-i="2"/, 'the tick follows');
  ctx.sourceSheet(Promise.resolve({ streams: list.slice(0, 1) }), 0, () => {});
  await new Promise(setImmediate);
  assert.equal(sheet.scroller.before, '', 'one source: nothing to prefer');
}

// A movie's sources beside the player.
{
  ctx.saveSourcePref('');
  ctx.P = { streams: list, streamIndex: 1, info: { ...info, meta: { type: 'movie' } } };
  ctx.renderWatchSide();
  assert.match(side.innerHTML, /Prefer.*Recommended/);
  assert.deepEqual(rows(side.innerHTML), list.map(x => x.filename));
  side.click('data-prefer', 'high');
  assert.equal(ctx.sourcePref(), 'high');
  assert.deepEqual(rows(side.innerHTML).slice(0, 3), ['big', 'mid', 'small']);
  assert.equal(ctx.marked, 1);
  assert.deepEqual(picked, [], 'what\'s playing carries on');
  side.click('data-src', 2);
  assert.deepEqual(picked, [2]);
}

// Openings and endings without credits, which some addons list for an episode: last, never by themselves, and labelled.
{
  const load = async (names, type = 'series') => {
    ctx.streamCache = {};
    ctx.answer = names.map(n => typeof n === 'string' ? s(n, 1) : n);
    return (await ctx.loadStreams(type, 'x:1:2')).streams;
  };
  const clips = async (names, type) => Array.from(await load(names, type)).filter(x => x.clip).map(x => x.filename);
  const episode = '[sam] Hunter x Hunter (2011) - 002v2 [BD 1080p FLAC] [EFECE313].mkv', nced = '[sam] Hunter x Hunter (2011) - NCED 02 [BD 1080p FLAC] [67E12FB2].mkv';
  const others = [episode, 'Show - 02.mkv', 'Show.S01E02.mkv', 'Show 1x02.mkv', 'c.mkv', 'd.mkv', 'e.mkv', 'f.mkv', 'g.mkv'];
  for (const name of [nced, 'Show_NCOP1v2_[BD].mkv', 'Show.NCED.mkv', 'show ncop01.mkv', 'Show - Creditless Ending 2.mkv', 'Show - Textless Opening.mkv', 'Show - Clean Opening.mkv', 'Show/Extras/Show NCOP.mkv', 'Show NCOPv2 [BD].mkv', 'Show - NC OP1.mkv', 'Show - Clean OP.mkv', 'Show - Non-Credit OP.mkv', 'Show S00E03 NCED.mkv']) {
    assert.deepEqual(await clips([...others, name]), [name], name);
  }
  for (const name of ['Show (BD) [NCOP+NCED]/Show - 02.mkv', 'Show S01 + NCOP + NCED.mkv', 'Vincent.S01E02.mkv', 'Dance.Danced.mkv', 'The.Menu.2022.mkv', 'Show - Ending.mkv', 'Clean.Slate.mkv', 'Show S01E05 [BD][NCED].mkv', 'Show - S01E02 + NCOP.mkv', 'Show 1x02 NCOP.mkv', 'Film.2019.Textless.2160p.mkv', 'Clean.Operation.mkv', 'NC.Edwards.mkv']) {
    assert.deepEqual(await clips([...others, name]), [], name);
  }
  assert.deepEqual(await clips([...others, s('', 1, { filename: null, name: 'Show NCED' })]), [], 'only a file\'s own name counts');
  assert.deepEqual(await clips([nced, 'Show NCED 03.mkv', episode]), [], 'mostly clips: a clip is what was asked for');
  assert.deepEqual(await clips([nced]), []);

  const streams = await load([s(nced, 0.08), s(episode, 3), s('small.mkv', 1)]);
  for (const [pref, expected] of [['', [episode, 'small.mkv', nced]], ['low', ['small.mkv', episode, nced]], ['high', [episode, 'small.mkv', nced]]]) {
    assert.deepEqual(order(streams, pref), expected, 'preferring ' + (pref || 'nothing'));
  }
  assert.equal(order(await load([s(nced, 9), s('a.mkv', 1, { cached: false, quality: 'CAM', size: null }), s('b.mkv', 2)]), 'high').at(-1), nced, 'after everything else, whatever that has against it');
  ctx.saveSourcePref('');
  assert.equal(ctx.bestStreamIndex(streams, info), 1);
  watched = { source: nced, pos: 600 };
  assert.equal(ctx.bestStreamIndex(streams, info), 1, 'also when it was played by mistake before');
  watched = null;
  ctx.P = { streams, info, triedSources: [true, true, true] };
  ctx.P.triedSources[0] = false;
  assert.equal(ctx.nextSource(1), -1, 'the episode\'s sources can\'t be had: not a clip instead');
  ctx.sourceSheet(Promise.resolve({ streams }), 1, () => {}, 1440);
  await new Promise(setImmediate);
  const labelled = sheet.scroller.innerHTML.split('<button').filter(b => /Not the episode/.test(b));
  assert.equal(labelled.length, 1);
  assert.match(labelled[0], /NCED 02/);
  assert.equal((await load([nced, 'a.mkv', 'b.mkv'], 'movie'))[0].clip, 'Not the movie');
  assert.match(ctx.sourceTitle(streams[0]), /^Not the episode: /, 'in the page\'s own list too');
  assert.doesNotMatch(ctx.sourceTitle(streams[1]), /Not the/);
}
console.log('PASS source order, preference, clips last, next source and both lists');
