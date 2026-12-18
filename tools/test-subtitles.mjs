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
console.log('Subtitle startup, paused fallback, progressive ASS and font reuse passed.');
