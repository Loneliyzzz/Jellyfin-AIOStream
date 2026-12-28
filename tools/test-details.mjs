import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

// "Playback details" in the player's settings: what's needed to find a problem, and nothing private.
const page = readFileSync(new URL('../Jellyfin.Plugin.AioStream/Configuration/streamPage.html', import.meta.url), 'utf8');
const section = (start, end) => {
  const i = page.indexOf(start), j = page.indexOf(end, i);
  assert.ok(i >= 0 && j > i, start);
  return page.slice(i, j);
};
const ctx = vm.createContext({
  console: { info() {} }, navigator: { userAgent: 'iPhone OS 18_7' }, HLS: true, canPlay: () => false, videoOk: () => true, bitrateLimit: () => 8e6,
  absTime: () => 392.4, atHome: () => false, mediaState: () => 'readyState 2', feedState: () => 'stopped', mbps: n => n / 1e6 + ' Mbps', sizeName: () => '1080p',
  CONFIG: { version: '4.2.0.0', place: 'away', proxy: true, hardware: null }, savedQuality: () => 480, sourcePref: () => 'low', P: null
});
vm.runInContext([section('  var LOGS = [];', '  function setStatus('), section('  function detailsText(', '  function showDetails(')].join('\n'), ctx);

for (let i = 0; i < 500; i++) ctx.log('line ' + i);
assert.ok(ctx.LOGS.length >= 300 && ctx.LOGS.length <= 400, 'an episode\'s worth, not without end');
ctx.log('play as remux: https://debrid.example/dl/SECRET-TOKEN/file.mkv', '/AioStream/Hls/0123456789abcdef0123456789abcdef/index.m3u8');
let text = ctx.detailsText();
assert.match(text, /4\.2\.0\.0/);
assert.match(text, /iPhone OS 18_7/);
assert.match(text, /away from home/i);
assert.match(text, /line 499/);
assert.doesNotMatch(text, /SECRET-TOKEN|0123456789abcdef/);

ctx.P = { mode: 'remux', hls: 'abcdef0123', plan: { mode: 'remux' }, stream: { filename: 'Episode 12.mkv', url: 'https://debrid.example/SECRET' }, info: {},
  probe: { container: 'matroska', bitrate: 5e6, video: { codec: 'h264', width: 1920, height: 1080 } } };
text = ctx.detailsText({ made: 43, asked: 'the player asked for the playlist 30 times, segments 30 times (up to #28)' });
assert.match(text, /remux.*HLS/i);
assert.match(text, /392\.4/);
assert.match(text, /43 segments made.*up to #28/);
assert.match(text, /Episode 12\.mkv/);
assert.match(text, /readyState 2/);
assert.doesNotMatch(text, /SECRET|abcdef0123/);
assert.match(page, /label: 'Playback details'/, 'in the player\'s settings');
console.log('PASS playback details');
