import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const page = readFileSync(new URL('../Jellyfin.Plugin.AioStream/Configuration/streamPage.html', import.meta.url), 'utf8');
const source = page.slice(page.indexOf("  video.addEventListener('ended'"), page.indexOf('  function saveProgress(ended)'));

for (const tracking of [null, 'session']) {
  const requests = [];
  let ended, upNext = false, position = 0;
  const player = {
    mode: 'direct', nextEp: true, stream: { ticket: 'ticket' },
    info: { type: 'series', metaId: 'series', videoId: 'episode', video: { season: 1, episode: 2 } }
  };
  const context = vm.createContext({
    P: player, BASE: '', AUTH: {}, authHeader: () => 'auth', qs: () => '',
    video: { addEventListener: (_, handler) => { ended = handler; } },
    totalDuration: () => 120, absTime: () => position, seasonNo: v => v.season,
    clearStall() {}, saveProgress() {}, autoNext: () => false, showUpNext() { upNext = true; },
    api: async () => ({ item: 'item', series: 'series', tracking }),
    fetch: async (path, opts) => { requests.push({ path, ...JSON.parse(opts.body) }); }
  });
  vm.runInContext(source, context);
  context.reportPlayback('');
  position = 4;
  context.reportPlayback('Progress');
  position = 120;
  ended();
  assert.ok(upNext);
  context.reportPlayback('Stopped'); // closing Up Next must not send a second stop
  context.P = null; // the pending callbacks must use the original playback
  await new Promise(resolve => setImmediate(resolve));
  const reports = requests.filter(r => r.path === '/AioStream/Playback');
  assert.equal(reports.length, tracking ? 3 : 0);
  if (tracking) {
    assert.deepEqual(reports.map(r => r.position), [0, 4e7, 120e7]);
    assert.deepEqual(reports.map(r => r.stopped), [false, false, true]);
    assert.ok(reports.every(r => r.session === tracking && r.runtime === 120e7 &&
      r.ticket === 'ticket' && r.season === 1 && r.episode === 2));
  }
  assert.deepEqual(requests.filter(r => r.path.startsWith('/Sessions')).map(r => r.path),
    ['/Sessions/Playing', '/Sessions/Playing/Progress', '/Sessions/Playing/Stopped']);
}
console.log('PASS optional achievement reporting and Up Next stop');
