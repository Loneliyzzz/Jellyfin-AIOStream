import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const page = readFileSync(new URL('../Jellyfin.Plugin.AioStream/Configuration/streamPage.html', import.meta.url), 'utf8');
function section(from, to) {
  const start = page.indexOf(from), end = page.indexOf(to, start);
  assert.ok(start >= 0 && end > start, from);
  return page.slice(start, end);
}
const tick = () => new Promise(resolve => setImmediate(resolve));
const timers = [], requests = [], handlers = {}, header = {};
const box = {
  isConnected: true, querySelector: () => header,
  addEventListener(name, fn) { handlers[name] = fn; }
};
const elements = {
  wSide: { addEventListener(name, fn) { handlers['side-' + name] = fn; } },
  wList: { querySelector: () => null }, wFilter: {}, wCount: {}, wSeason: { isConnected: true, id: 'wSeason' }
};
const replies = [];
const ui = vm.createContext({
  document: { getElementById: () => box }, $: id => elements[id],
  setTimeout(fn, ms) { timers.push({ fn, ms }); },
  api(path) { requests.push(path); return Promise.resolve(replies.shift()); },
  esc: String, icon: () => '', safeUrl: () => '', qs: obj => new URLSearchParams(obj).toString(),
  upcomingEpisode: () => null, loadWatch: () => ({}), skeletonRows: () => 'Loading',
  playEpisode(v, meta) { ui.selected = [v.id, meta.id]; }
});
vm.runInContext([
  section('  function normalizeSeasonNumbers(', '  function nextUnaired('),
  section('  function seasonsWith(', '  function showProgress('),
  section('  function seasonChoices(', '  function quickPlay('),
  section('  var side = {};', "  $('oAudio').addEventListener")
].join('\n'), ui);

// Local seasons are available immediately, including mixed string and numeric metadata.
const tv = { type: 'series', id: 'tt123', videos: [
  { id: 'tt123:1:1', season: '1', episode: '1' }, { id: 'tt123:2:1' }, { id: 'special', season: 0 }
] };
ui.normalizeSeasonNumbers(tv);
ui.renderSeasons(tv, 2);
assert.match(box.innerHTML, /Season 1.*Season 2.*Specials.*data-video="tt123:2:1"/);
handlers.click({ target: { closest: () => ({ getAttribute: () => '1' }) } });
assert.match(box.innerHTML, /data-video="tt123:1:1"/);
assert.equal(requests.length, 0);

// A temporary outage must not suppress a separately listed season or lose Specials.
const first = { id: 'mal:1', type: 'anime', videos: [{ id: 'one', season: 1 }, { id: 'extra', season: 0 }] };
const second = { id: 'mal:2', type: 'anime', videos: [{ id: 'two', season: 1 }] };
replies.push({ items: [], retryAfter: 30 }, { items: [
  { id: first.id, label: 'Season 1', current: true }, { id: second.id, label: 'Season 2' }
] });
ui.renderSeasons(first, 1);
await tick();
assert.equal(timers[0].ms, 30000);
timers.shift().fn();
await tick();
assert.match(header.outerHTML, /Season 1.*mal%3A2.*Season 2.*Specials/);
ui.renderSeasons(second, 1);
await tick();
assert.match(header.outerHTML, /mal%3A1.*Season 1.*aria-pressed="true".*Season 2/);
assert.equal(requests.length, 2);

// The side list can browse another title without changing the video until a row is picked.
ui.P = { info: { meta: first, video: first.videos[0], videoId: 'one' } };
ui.renderWatchSide();
await tick();
assert.match(elements.wSeason.outerHTML, /Season 1.*Season 2.*Specials/);
function choose(value) {
  elements.wSeason.value = String(value);
  handlers['side-change']({ target: elements.wSeason });
}
let finish;
ui.loadMeta = () => new Promise(resolve => { finish = resolve; });
choose(1);
choose(0);
finish(second);
await tick();
assert.match(elements.wList.innerHTML, /data-video="one"/);
choose(1);
finish(second);
await tick();
assert.match(elements.wList.innerHTML, /data-video="two"/);
assert.equal(ui.P.info.videoId, 'one');
const row = { classList: { contains: () => false }, getAttribute: () => 'two' };
handlers['side-click']({ target: { closest: selector => selector === '.epRow' ? row : null } });
assert.deepEqual(ui.selected, ['two', 'mal:2']);
console.log('PASS local seasons, specials, retry, sibling navigation and player selection');
