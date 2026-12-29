import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

// Jumping past what the player has loaded, in an HLS stream: the server is often further along, and what it has ready
// needs no new stream. Anything else starts one, also when the player doesn't get there. Time is simulated.
const page = readFileSync(new URL('../Jellyfin.Plugin.AioStream/Configuration/streamPage.html', import.meta.url), 'utf8');
const section = (start, end) => {
  const i = page.indexOf(start), j = page.indexOf(end, i);
  assert.ok(i >= 0 && j > i, start);
  return page.slice(i, j);
};
const settle = () => new Promise(r => setImmediate(r));

/** A stream that starts at 100 s of the file, plays at 110 and has 23 s loaded; the server has 82 s ready. */
function scene({ state = {}, seekable = [[0, 82]], hls = 'one', lands = t => t, offline = false } = {}) {
  const noop = () => {}, listeners = {}, timers = new Map(), events = [], asked = [];
  let now = 1e6, ids = 0, position = 10;
  const server = { from: 0, until: 82, segments: 4, sending: false, ...state };
  const ranges = list => ({ get length() { return list.length; }, start: i => list[i][0], end: i => list[i][1] });
  const video = {
    seeking: false, paused: false, buffered: ranges([[0, 23]]), seekable: ranges(seekable),
    addEventListener(name, fn) { listeners[name] = fn; },
    pause() { this.paused = true; }, play() { this.paused = false; events.push('play'); },
    get currentTime() { return position; },
    set currentTime(t) { events.push('move ' + t); position = lands(t); this.seeking = position === t; }
  };
  const ctx = vm.createContext({
    video, BASE: '', encodeURIComponent, log: noop, updateSlider: noop, clearStall: noop, resumeTimer: 0, showBigPlay: noop, setStatus: (text, spinning) => { ctx.spinning = spinning; },
    Date: { now: () => now }, setTimeout: (fn, ms) => { timers.set(++ids, { at: now + ms, fn }); return ids; }, clearTimeout: id => timers.delete(id),
    rangesText: r => r.length + ' ranges', totalDuration: () => 1440, absTime: () => ctx.P.offset + position,
    fetchWithin: async url => { asked.push(url); if (offline) throw new Error('offline'); return server.gone ? { ok: false, status: 404 } : { ok: true, json: async () => ({ ...server }) }; },
    begin: t => { events.push('new stream ' + t); ctx.P.beginToken = {}; }
  });
  ctx.P = { stream: {}, mode: 'remux', offset: 100, plan: { mode: 'remux' }, hls, beginToken: {} };
  vm.runInContext(section('  function seekTo(t)', '  // ---- OSD visibility'), ctx);
  return {
    ctx, video, events, asked, server, settle,
    arrive() { video.seeking = false; listeners.seeked(); },
    async pass(seconds) {
      for (let s = 0; s < seconds; s++) {
        now += 1000;
        for (const [id, t] of [...timers]) if (t.at <= now && timers.delete(id)) t.fn();
        await settle();
      }
    }
  };
}

// Skip intro: past what's loaded, within what's ready.
{
  const s = scene();
  s.ctx.seekTo(160);
  assert.deepEqual(s.events, [], 'asks the server first');
  assert.equal(s.ctx.P.pendingSeek, 160, 'the slider is there already');
  assert.equal(s.ctx.spinning, true);
  await settle();
  assert.match(s.asked[0], /\/Hls\/one\/state$/);
  assert.deepEqual(s.events, ['move 60']);
  assert.equal(s.ctx.P.pendingSeek, null);
  s.arrive();
  assert.deepEqual(s.events, ['move 60', 'play'], 'no new stream');
  assert.equal(s.ctx.spinning, false);
  await s.pass(60);
  assert.deepEqual(s.events, ['move 60', 'play'], 'and none later');
}
// Back to a part the player dropped and the server still has.
{
  const s = scene({ state: { from: 20 } });
  s.video.buffered = { length: 1, start: () => 60, end: () => 80 };
  s.ctx.seekTo(130); await settle();
  assert.deepEqual(s.events, ['move 30']);
  s.ctx.seekTo(110); await settle();
  assert.deepEqual(s.events, ['move 30', 'new stream 110'], 'deleted on the server');
}
// What starts a new stream, as before.
for (const [why, options, to] of [
  ['the server isn\'t that far', {}, 300],
  ['only just: there would be nothing to play on', {}, 180],
  ['before the stream\'s start', {}, 50],
  ['the player can\'t reach it', { seekable: [] }, 160],
  ['nor does it know of it yet', { seekable: [[0, 40]] }, 160],
  ['not HLS', { hls: null }, 160],
  ['the stream is gone', { state: { gone: true } }, 160],
  ['no answer', { offline: true }, 160],
  ['an older server', { state: { from: undefined, until: undefined } }, 160],
  ['the player ended up elsewhere', { lands: () => 40 }, 160]
]) {
  const s = scene(options);
  s.ctx.seekTo(to); await settle();
  assert.deepEqual(s.events.filter(e => !/^move/.test(e)), ['new stream ' + to], why);
  if (/^(the player can't|nor)/.test(why)) assert.equal(s.asked.length, 0, why + ': no need to wait for the server\'s answer');
}
{
  const s = scene({ seekable: [[0, Infinity]] });
  s.ctx.seekTo(160); await settle();
  assert.deepEqual(s.events, ['move 60'], 'a stream that looks live');
}
{
  const s = scene({ state: { until: 1340 }, seekable: [[0, 1340]] });
  s.ctx.seekTo(1438); await settle();
  assert.deepEqual(s.events, ['move 1338'], 'the end of the file: there is no more to wait for');
}
// It doesn't get there: a player that asks for nothing, one that is still loading, and one that never finishes.
{
  const s = scene();
  s.ctx.seekTo(160); await settle();
  await s.pass(3);
  assert.deepEqual(s.events, ['move 60']);
  await s.pass(3);
  assert.deepEqual(s.events, ['move 60', 'new stream 160'], 'asked for nothing');
  await s.pass(60);
  assert.equal(s.events.length, 2, 'once');
}
for (const loading of [{ sending: true }, { segments: 5 }]) {
  const s = scene();
  s.ctx.seekTo(160); await settle();
  Object.assign(s.server, loading);
  await s.pass(15);
  assert.deepEqual(s.events, ['move 60'], 'slow, but coming');
  s.arrive();
  await s.pass(60);
  assert.deepEqual(s.events, ['move 60', 'play']);
}
{
  const s = scene();
  s.ctx.seekTo(160); await settle();
  s.server.sending = true;
  await s.pass(30);
  assert.deepEqual(s.events, ['move 60'], 'a large part on a slow line: what has come would be lost');
  await s.pass(40);
  assert.deepEqual(s.events, ['move 60', 'new stream 160'], 'not for ever');
}
{
  const s = scene();
  s.ctx.seekTo(160); await settle();
  s.server.segments = 5;
  await s.pass(30);
  assert.deepEqual(s.events, ['move 60', 'new stream 160'], 'asked for, but nothing is on its way any more');
}
// While another start is on its way (another audio track, a quality) or waits to reconnect, the stream playing is about
// to go: the jump has to go to the new one, wherever it is.
for (const waiting of [{ starting: true }, { retry: {} }]) {
  for (const [mode, to] of [['remux', 160], ['remux', 115], ['direct', 15]]) {
    const s = scene();
    Object.assign(s.ctx.P, waiting, { mode, plan: { mode: 'transcode', quality: 480 } });
    s.ctx.seekTo(to); await settle();
    assert.deepEqual(s.events, ['new stream ' + to], JSON.stringify(waiting) + ' ' + mode + ' ' + to);
  }
}
// Several jumps in a row: only the last counts.
{
  const s = scene();
  s.ctx.skip(30); s.ctx.skip(30);
  assert.equal(s.ctx.P.pendingSeek, 170, 'they add up');
  await settle();
  assert.deepEqual(s.events, ['move 70']);
  s.ctx.seekTo(115);
  assert.deepEqual(s.events, ['move 70', 'move 15'], 'loaded: at once');
  s.arrive();
  await s.pass(60);
  assert.deepEqual(s.events, ['move 70', 'move 15', 'play']);
}
{
  const s = scene();
  s.ctx.seekTo(160);
  s.ctx.seekTo(115);
  assert.equal(s.ctx.P.pendingSeek, null);
  assert.equal(s.ctx.spinning, false);
  await settle();
  assert.deepEqual(s.events, ['move 15'], 'the answer for the first comes too late');
}
{
  const s = scene();
  s.ctx.seekTo(160);
  s.ctx.begin(200); // another audio track, say
  await settle(); await s.pass(30);
  assert.deepEqual(s.events, ['new stream 200']);
  s.ctx.P.seekWait = 'restart';
  s.ctx.seekTo(160); await settle();
  assert.deepEqual(s.events, ['new stream 200', 'new stream 160'], 'this stream is on its way out');
}
// Paused: it moves, and stays paused.
{
  const s = scene();
  s.ctx.P.userPaused = true;
  s.ctx.seekTo(160); await settle(); s.arrive();
  assert.deepEqual(s.events, ['move 60']);
}
console.log('PASS jumps within what the server has ready');
