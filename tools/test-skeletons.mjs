import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const page = readFileSync(new URL('../Jellyfin.Plugin.AioStream/Configuration/streamPage.html', import.meta.url), 'utf8');
new vm.Script(page.split('<script>')[1].split('</script>')[0]);
const functions = ['skeletonPosters', 'skeletonCards', 'spotlightSkeleton', 'startupSkeleton',
  'detailSkeleton', 'sourceSkeleton', 'sourceSheet'].map(name => {
  const start = page.indexOf('  function ' + name + '(');
  assert.ok(start >= 0, name);
  return page.slice(start, page.indexOf('\n  }', start) + 4);
});
const list = { addEventListener() {} };
const ui = vm.createContext({
  esc: text => text.replaceAll('<', '&lt;'),
  posterCard: m => m.poster,
  sourceItemHtml: s => s.filename,
  orderSources: streams => streams.map((_, i) => i), sourcePref: () => '',
  openSheet(title, html) {
    list.innerHTML = html;
    return { isConnected: true, querySelector: () => list };
  }
});
vm.runInContext(functions.join('\n'), ui);
assert.match(ui.startupSkeleton('#/'), /hero skeleton/);
assert.match(ui.startupSkeleton('#/browse?id=123'), /grid skeleton/);
assert.match(ui.startupSkeleton('#/item?id=123'), /skPoster/);
assert.match(ui.detailSkeleton({ name: '<Title>', poster: 'poster.jpg' }), /poster.jpg.*&lt;Title>/);
for (const [result, expected] of [
  [{ streams: [{ filename: 'movie.mkv' }] }, 'movie.mkv'],
  [{ streams: [] }, 'No sources found'],
  [new Error('Unavailable'), 'Unavailable']
]) {
  ui.sourceSheet(result instanceof Error ? Promise.reject(result) : Promise.resolve(result));
  assert.match(list.innerHTML, /skSources/);
  assert.doesNotMatch(list.innerHTML, /<button|data-i=/);
  await Promise.resolve();
  assert.ok(list.innerHTML.includes(expected));
  assert.doesNotMatch(list.innerHTML, /skSources/);
}
console.log('PASS startup, cached details and source loading states');
