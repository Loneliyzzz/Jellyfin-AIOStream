import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const page = readFileSync(new URL('../Jellyfin.Plugin.AioStream/Configuration/streamPage.html', import.meta.url), 'utf8');
const script = page.split('<script>')[1].split('</script>')[0];
new vm.Script(script);
let now = 0, timer;
const noop = () => {};
const sel = { kind: 'embedded', index: 1 };
const P = { subSel: sel, mode: 'direct', stream: { ticket: 'test' }, cues: [] };
const ctx = vm.createContext({
  P, ix: null, extraction: null, subPieces: false, IX_SPAN: 10,
  Date: { now: () => now }, performance, AbortController,
  video: { paused: true, pause: noop, play() { this.paused = false; } },
  setTimeout(fn, ms) { timer = { fn, ms }; }, clearTimeout: noop,
  absTime: () => 0, log: noop, setStatus: noop, pictureSel: () => false,
  BASE: '', PLAYER_ID: 'test', qs: obj => new URLSearchParams(obj).toString(),
  ixPump: noop, cueHtml: s => s
});
function include(start, end = '\n  }') {
  const i = script.indexOf('  ' + start);
  assert.ok(i >= 0, start);
  const j = script.indexOf(end, i);
  assert.ok(j > i);
  vm.runInContext(script.slice(i, j + (end.startsWith('\n') ? end.length : 0)), ctx);
}
include('var SUB_WAIT_LINES', '  function holdForSubtitles');
include('var fontCache', '  function startAssLayer');
for (const name of ['subtitleState','holdForSubtitles','fetchSubtitles','stopExtraction','checkSubtitles','ixLoad','ixAdd','addPlainCues']) include('function ' + name + '(');

ctx.holdForSubtitles();
while (ctx.video.paused && now < 3000) { now += timer.ms; timer.fn(); }
assert.equal(now, 2000);
ctx.video.paused = true;
ctx.fetch = () => new Promise(noop);
P.pendingSeek = 100;
ctx.fetchSubtitles(92, 30);
now += timer.ms;
timer.fn();
assert.equal(ctx.extraction.pieces, true);
assert.equal(ctx.extraction.from, 97);

const requests = [];
ctx.fetch = url => new Promise(resolve => requests.push({ url, resolve }));
const x = ctx.ix = { sel, state: 'ready', last: 10, styled: true, st: {}, tries: {}, loading: 0,
  inflight: {}, seen: {}, all: [], info: { kind: 'ass' } };
ctx.ixLoad(x, 0, false, 0);
assert.equal(requests.length, 2);
assert.match(requests[0].url, /from=0&to=3000/);
assert.match(requests[1].url, /from=3000&to=10000/);
const answer = async (i, lines) => {
  requests[i].resolve({ ok: true, json: () => ({ lines }) });
  await new Promise(setImmediate);
};
await answer(0, [[0, 1000, '0,0,Default,,0,0,0,,Hello']]);
assert.equal(P.cues[0].html, 'Hello');
assert.equal(ctx.subtitleState(0), 1);
P.subGate = false;
assert.equal(ctx.holdForSubtitles(), false);
assert.equal(x.loading, 1);
await answer(1, []);
assert.equal(x.loading, 0);
assert.equal(x.st[0], 2);

let downloads = 0;
ctx.fetch = async () => { downloads++; return { ok: true, arrayBuffer: () => Uint8Array.of(7).buffer }; };
const first = await ctx.fontData('episode1', 'same');
first[0] = 0;
assert.equal((await ctx.fontData('episode2', 'same'))[0], 7);
assert.equal(downloads, 1);

// How much of a track is read: about five minutes ahead, since each line is a request to the source.
{
  let t = 0;
  const asked = [];
  include('function qs(');
  include('function ixPump(');
  Object.assign(ctx, { absTime: () => t, fetch: async url => { asked.push(new URL(url, 'http://x').searchParams); return { ok: true, json: () => ({ lines: [] }) }; } });
  P.mode = 'direct'; P.pendingSeek = null;
  const start = (info, pgs) => {
    asked.length = 0;
    return ctx.ix = { sel, state: 'ready', last: 143, st: {}, tries: {}, retry: {}, loading: 0, inflight: {}, seen: {}, all: [], info, pgs: pgs ? { sets: [] } : null, latency: 100 };
  };
  const read = async () => { for (let i = 0; i < 400; i++) { ctx.ixPump(); await new Promise(setImmediate); } return [...new Set(asked.map(q => Math.floor(q.get('from') / 10000)))].sort((a, b) => a - b); };
  const range = (a, b) => Array.from({ length: b - a + 1 }, (_, i) => a + i);

  t = 0; start({ kind: 'ass', spans: true });
  assert.deepEqual(await read(), range(0, 30), 'from the start: five minutes, not the whole episode');
  t = 60;
  assert.deepEqual(await read(), range(0, 36), 'more as it plays');
  t = 1200; start({ kind: 'ass', spans: true });
  assert.deepEqual(await read(), range(118, 143), 'after a jump: from a little before, to the end');
  // Lines that began long before and are still showing come with the first request there, and only that one.
  assert.equal(asked[0].get('from'), '1200000');
  assert.deepEqual(asked.map(q => q.get('over')).filter(Boolean), ['1']);
  assert.equal(asked[0].get('over'), '1');
  t = 1200; start({ kind: 'ass', spans: false });
  assert.deepEqual(await read(), range(0, 143), 'an index without durations: everything before too, since a line may still be showing');
  assert.equal(asked.some(q => q.has('over')), false);
  t = 600; start({ kind: 'pgs' }, true);
  assert.deepEqual(await read(), range(58, 78), 'pictures as before');
}
// Styled lines are drawn as the video reports its frames. Apple's players report few: then as often as there are frames.
{
  include('function lineShows(');
  include('function driveAss(');
  let clock = 0;
  /** Draws in `seconds`, on a 60 Hz screen, from second `from` of the video. `reports`: ms between the frames it reports. */
  const draws = ({ lines = [[0, 60000, '']], fps = 24000 / 1001, reports = 0, from = 5, seconds = 10, video = {}, busy = false, drawing = true, x = null, slow = 0, offset = 0 } = {}) => {
    const drawn = [];
    let done = 0;
    x = ctx.ix = x || { all: lines, layerReady: true, drawing, driven: 0, layer: { manualRender: async f => { drawn.push(f.mediaTime); done = clock + slow; } } };
    Object.assign(ctx, { performance: { now: () => clock }, video: { paused: false, videoWidth: 1920, videoHeight: 1080, currentTime: from, ...video } });
    Object.assign(ctx.P, { offset, probe: { video: { frameRate: fps } } });
    const begun = clock;
    let reported = clock;
    while (clock < begun + seconds * 1000) {
      clock += 1000 / 60;
      if (!ctx.video.paused && !video.stalled) ctx.video.currentTime = from + (clock - begun) / 1000;
      if (reports && clock - reported >= reports) x.frameAt = reported = clock;
      x.layer.busy = busy || clock < done;
      ctx.driveAss();
    }
    return { x, drawn, rate: drawn.length / seconds };
  };
  const near = (a, b, what) => assert.ok(Math.abs(a - b) <= 1.5, what + ': ' + a + ' a second, not ' + b);
  near(draws().rate, 24, 'every frame of a film');
  near(draws({ fps: 25 }).rate, 25, 'PAL');
  near(draws({ fps: 59.94 }).rate, 30, 'no more than 30: a phone has other things to do');
  near(draws({ fps: 0 }).rate, 24, 'frame rate unknown');
  near(draws({ fps: 12 }).rate, 12, 'a slow one');
  assert.ok(draws({ reports: 42 }).drawn.length <= 1, 'a player that reports its frames needs no help');
  assert.ok(draws({ reports: 300 }).rate > 18, 'one that reports now and then does');
  assert.equal(draws({ video: { paused: true } }).drawn.length, 0, 'paused');
  assert.ok(draws({ video: { stalled: true } }).drawn.length <= 1, 'waiting for data: the same picture');
  assert.equal(draws({ busy: true }).drawn.length, 0, 'still drawing the last one');
  assert.equal(draws({ video: { videoWidth: 0 } }).drawn.length, 0, 'no picture yet');
  near(draws({ slow: 60 }).rate, 15, 'one that takes long to draw isn\'t asked for more than it can do');
  // Reports that come rarely and late: what's drawn for them must not be older than what was drawn meanwhile.
  include('function reportedFrame(');
  {
    const shown = [], due = [];
    clock += 1000;
    const x = ctx.ix = { all: [[0, 60000, '']], layerReady: true, drawing: true, driven: 0, layer: { busy: false, manualRender: async f => { shown.push(f.mediaTime); } } };
    Object.assign(ctx, { video: { paused: false, videoWidth: 1920, videoHeight: 1080, currentTime: 5 } });
    const begun = clock;
    let last = clock;
    const frame = report => { const f = ctx.reportedFrame(x, report); assert.equal(f.width, 1920); shown.push(f.mediaTime); };
    while (clock < begun + 5000) {
      clock += 1000 / 60;
      ctx.video.currentTime = 5 + (clock - begun) / 1000;
      if (clock - last >= 100) { last = clock; due.push({ at: clock + 150, mediaTime: ctx.video.currentTime, width: 1920 }); }
      while (due.length && due[0].at <= clock) frame(due.shift());
      ctx.driveAss();
    }
    assert.ok(shown.length > 90 && shown.every((t, i) => !i || t >= shown[i - 1]), 'time only goes forward');
    // A jump back is not an old frame.
    ctx.video.currentTime = 2;
    frame({ mediaTime: 2, width: 1920 });
    assert.equal(shown.at(-1), 2);
    clock += 5000;
    ctx.video.currentTime = 7.04;
    frame({ mediaTime: 7, width: 1920 });
    assert.equal(shown.at(-1), 7, 'one that\'s on time is taken as it is');
    assert.equal(x.frameAt, clock, 'and noted, so that driveAss leaves it to the video');
  }
  // Nothing on screen, nothing to draw: but a line that ends has to go, and one that starts to show at once.
  assert.equal(draws({ lines: [] }).drawn.length, 0);
  near(draws({ lines: [[605000, 60000, '']], offset: 600 }).rate, 24, 'a repackaged stream begins somewhere in the file');
  assert.equal(draws({ lines: [[5000, 60000, '']], offset: 600 }).drawn.length, 0);
  const one = draws({ lines: [[7000, 2000, '']] });
  assert.ok(one.drawn[0] >= 7 && one.drawn[0] < 7.06, 'on time: ' + one.drawn[0]);
  assert.ok(one.drawn.at(-1) >= 9 && one.drawn.at(-1) < 9.1, 'and off again: ' + one.drawn.at(-1));
  near(one.drawn.length / 2, 24, 'while it shows');
  const left = draws({ lines: [[4000, 3000, '']], from: 6, seconds: 0.5 });
  draws({ x: left.x, from: 300, seconds: 5 });
  assert.equal(left.drawn.filter(t => t >= 300).length, 1, 'a jump away from a line clears it, once');
  const other = draws({ lines: [], seconds: 0.1 });
  other.x.shows = true;
  draws({ x: other.x, from: 20 });
  assert.equal(other.drawn.length, 1, 'drawn some other way (a frame it did report, a resize): gone too');
  assert.ok(draws({ lines: [], drawing: false }).drawn.length > 0, 'until the first picture is drawn, whatever there is');
}
console.log('Subtitle startup, paused fallback, progressive ASS and font reuse, and how often styled lines are drawn passed.');
