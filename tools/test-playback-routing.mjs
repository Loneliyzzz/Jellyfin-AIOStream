import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

// Exercise the embedded player's decision and request paths. No device decoder is involved.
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
  section('  function backToDirect(', "  video.addEventListener('error'")
].join('\n');

const profiles = [
  { name: 'iOS Safari', apple: true, hevc: true },
  { name: 'iOS without HEVC', apple: true },
  { name: 'Android Chrome with MKV', mkv: true, hevc: true },
  { name: 'Android WebView', app: true },
  { name: 'macOS Safari', apple: true, hevc: true },
  { name: 'macOS Firefox', firefox: true, hevc: true },
  { name: 'macOS Firefox without HEVC', firefox: true },
  { name: 'macOS Chrome without MKV', hevc: true }
];
let count = 0;
for (const profile of profiles) {
  const { name, apple, hevc, mkv, app, firefox } = profile;
  const storage = new Map();
  const canPlayType = mime => {
    if (mime.startsWith('audio/mp4') && mime.includes('mp4a.40.2')) return 'probably';
    if (mime.startsWith('video/mp4') && mime.includes('avc1')) return 'probably';
    if (mime.includes('mpegurl')) return apple ? 'maybe' : '';
    if (mime.includes('matroska')) return mkv ? 'probably' : '';
    return hevc && /hvc1|hev1/.test(mime) ? 'probably' : '';
  };
  const noop = () => {};
  const ctx = vm.createContext({
    navigator: { vendor: apple ? 'Apple Computer, Inc.' : 'Google Inc.', userAgent: firefox ? 'Macintosh Firefox/123' : name },
    window: app ? { NativeInterface: { enableFullscreen: noop } } : {},
    document: { createElement: () => ({ canPlayType }) },
    localStorage: { getItem: key => storage.get(key) },
    setTimeout, clearTimeout, BASE: '', PLAYER_ID: 'test', startGeneration: 0, video: {},
    CONFIG: { proxy: true, remux: true, transcode: true },
    qs: q => new URLSearchParams(q).toString(), log: noop, absTime: () => 0,
    setStatus: noop, cancelStart: noop, fail: assert.fail, api: async () => ({ busy: false }),
    fetchWithin: async url => {
      assert.match(url, /\/HlsStart\//);
      return { ok: true, json: async () => ({ id: 'mock' }) };
    }
  });
  vm.runInContext(source, ctx);
  assert.equal(ctx.ANDROID_APP, !!app);
  const copy = mkv ? 'direct' : 'remux';
  async function check(label, expected, options = {}) {
    const { codec = 'h264', container = 'matroska', depth = 8, audio = 'aac', retry } = options;
    const probe = { container, bitrate: 20000000, video: { codec, bitDepth: depth, ...options.video }, audio: [{ index: 0, codec: audio, profile: options.audioProfile }] };
    if (!retry) await ctx.checkVideoCapabilities(probe);
    if (!retry) ctx.P = { stream: { ticket: 'test', filename: options.filename || 'test.mkv' }, probe, audioIndex: 0, tries: {}, seq: 1 };
    let result;
    ctx.setSource = (url, mode) => { result = { url, mode }; };
    if (retry) ctx.onMediaError('simulated decoder error');
    else ctx.begin(0);
    await new Promise(setImmediate);
    assert.equal(result?.mode, expected, name + ' ' + label);
    assert.match(result.url, expected === 'direct' ? /\/Play\// : apple ? /\/Hls\/mock\/index.m3u8/ : /\/Remux\//);
    count++;
  }
  await check('MP4', 'direct', { container: 'mp4' });
  await check('direct failed', 'remux', { retry: true });
  await check('remux failed', 'transcode', { retry: true });
  await check('MKV', copy);
  await check('DTS audio', 'remux', { audio: 'dts' });
  await check('H264 High 10', 'transcode', { depth: 10 });
  await check('HEVC', hevc ? copy : 'transcode', { codec: 'hevc' });
  if (firefox) {
    await check('HEVC MP4', hevc ? 'direct' : 'transcode', { codec: 'hevc', container: 'mp4' });
    await check('HEVC Main 10 MKV', hevc ? 'remux' : 'transcode', { codec: 'hevc', depth: 10 });
  }
  await check('unsupported AV1', 'transcode', { codec: 'av1' });
  if (apple) {
    storage.set(ctx.hevcFailureKey({ codec: 'hevc' }), '1');
    await check('previous HLS failure', 'transcode', { codec: 'hevc' });
  }
  await check('unsupported chroma', 'transcode', { video: { pixFmt: 'yuv422p' } });
  await check('12-bit HEVC', 'transcode', { codec: 'hevc', depth: 12 });
  if (apple && hevc) {
    await check('8-bit failure does not block Main 10', 'remux', { codec: 'hevc', depth: 10 });
    storage.clear();
    storage.set(ctx.hevcFailureKey({ codec: 'hevc', bitDepth: 10, range: 'PQ' }), '1');
    await check('PQ failure does not block 8-bit', 'remux', { codec: 'hevc' });
    await check('PQ failure does not block HLG', 'remux', { codec: 'hevc', depth: 10, video: { range: 'HLG' } });
    await check('PQ failure remembered', 'transcode', { codec: 'hevc', depth: 10, video: { range: 'PQ' } });
  }
  if (app) {
    const h265 = { codec: 'hevc', depth: 10, video: { profile: 'Main 10', width: 3840, height: 2160,
      level: 153, frameRate: 59.94, hdr: true, range: 'PQ', primaries: 'bt2020' } };
    ctx.probeVideo.canPlayType = mime => mime.startsWith('video/mp4') && /hvc1\.1\.6\./.test(mime) ? 'probably' : canPlayType(mime);
    await check('AAC LC does not imply HE-AAC', 'remux', { container: 'mp4', audioProfile: 'HE-AAC' });
    await check('Main only', 'remux', { codec: 'hevc' });
    await check('Main does not imply Main 10', 'transcode', h265);
    ctx.probeVideo.canPlayType = mime => mime.startsWith('video/mp4') && /hvc1\.2\.4\.L153\./.test(mime) ? 'probably' : canPlayType(mime);
    await check('Main 10 level 5.1', 'remux', h265);
    await check('hev1 source repackaged as hvc1', 'remux',
      { ...h265, container: 'mp4', video: { ...h265.video, tag: 'hev1' } });
    let queries = 0;
    ctx.navigator.mediaCapabilities = { decodingInfo: async ({ video }) => {
      queries++;
      return { supported: video.transferFunction === 'hlg' && video.colorGamut === 'rec2020' &&
        video.width === 3840 && video.height === 2160 && video.framerate === 59.94 && video.bitrate === 20000000 };
    } };
    await check('PQ decoder rejected', 'transcode', h265);
    await ctx.checkVideoCapabilities(ctx.P.probe);
    assert.equal(queries, 1, 'reuse capability result');
    await check('HLG decoder accepted', 'remux', { ...h265, video: { ...h265.video, range: 'HLG' } });
    ctx.navigator.mediaCapabilities.decodingInfo = () => { throw new TypeError(); };
    await check('unsupported API parameters', 'remux', h265);
    ctx.navigator.mediaCapabilities.decodingInfo = () => new Promise(() => {});
    await check('decoder query timeout', 'remux', h265);
    delete ctx.navigator.mediaCapabilities;
    ctx.probeVideo.canPlayType = mime => !mime.includes('matroska') && /av01\.0\.12M\.08|vp09\.00\.|audio.*opus/.test(mime) ? 'probably' : canPlayType(mime);
    await check('AV1 8 bit', 'remux', { codec: 'av1', video: { level: 12 } });
    await check('AV1 10 bit', 'transcode', { codec: 'av1', depth: 10, video: { level: 12 } });
    await check('VP9 WebM', 'direct', { codec: 'vp9', audio: 'opus', container: 'matroska,webm', filename: 'demo.webm' });
    await check('VP9 in unsupported MKV', 'remux', { codec: 'vp9', audio: 'opus' });
    await check('VP9 profile 2', 'transcode', { codec: 'vp9', audio: 'opus', depth: 10 });
    await check('VP9 does not imply VP8', 'transcode', { container: 'webm', codec: 'vp8', audio: 'opus' });
    ctx.probeVideo.canPlayType = mime => mime.includes('matroska') ? 'maybe' : canPlayType(mime);
    await check('ambiguous MKV support', 'remux');
  }
  ctx.CONFIG.maxBitrate = 8000000;
  await check('remote cap', 'transcode', { container: 'mp4' });
  console.log('PASS', name);
}
console.log(count, 'simulated routing cases passed');

// Record the order of media operations while the browser or server completes a jump.
{
  const events = [], listeners = {};
  const noop = () => {};
  let timer, position = 180;
  const video = {
    buffered: { length: 1, start: () => 0, end: () => 50 },
    addEventListener(name, fn) { listeners[name] = fn; },
    pause() { this.paused = true; events.push('pause'); },
    play() { this.paused = false; events.push('play'); },
    set currentTime(t) { events.push(t); this.seeking = true; },
    set src(url) { events.push(url); }
  };
  const P = { stream: {}, mode: 'remux', offset: 100, plan: { mode: 'remux' } };
  const player = vm.createContext({
    absTime: () => position, log: noop,
    setTimeout(fn, ms) { assert.equal(ms, 3000); return timer = fn; },
    clearTimeout(id) { if (id === timer) timer = null; },
    feedState: () => 'ready',
    P, video, totalDuration: () => 500, updateSlider: noop, clearStall: noop,
    begin: t => events.push('start ' + t), cancelStart: noop,
    BASE: '', ix: null, armWatchdog: noop
  });
  vm.runInContext([
    section('  var resumeTimer;', '  // Stuck buffering'),
    section('  function pauseVideo()', '  function togglePlay()'),
    section('  function seekTo(t)', '  function skip(by)'),
    section('  function skip(by)', '\n'),
    section('  function setSource(', '  function absTimeAfter(')
  ].join('\n'), player);
  player.seekTo(120);
  assert.deepEqual(events.splice(0), ['pause', 20]);
  video.seeking = false;
  listeners.seeked();
  assert.deepEqual(events.splice(0), ['play']);

  player.seekTo(130);
  player.seekTo(180);
  player.skip(-10);
  video.seeking = false;
  listeners.seeked();
  assert.deepEqual(events.splice(0), ['pause', 30, 'pause', 'start 180', 'pause', 'start 170']);
  player.setSource('replacement', 'remux', 170);
  assert.deepEqual(events.splice(0), ['replacement', 'play']);

  P.userPaused = true;
  player.seekTo(180);
  video.seeking = false;
  listeners.seeked();
  player.seekTo(300);
  player.setSource('paused', 'remux', 300);
  assert.deepEqual(events.splice(0), ['pause', 10, 'pause', 'start 300', 'paused']);
  player.setSource('episode', 'remux', 170);
  P.gotData = true;
  events.length = 0;
  player.resumeVideo();
  position += 3;
  timer();
  assert.deepEqual(events.splice(0), ['play']);
  player.pauseVideo();
  player.resumeVideo();
  player.pauseVideo();
  assert.equal(timer, null);
  events.length = 0;
  player.resumeVideo();
  timer();
  // Even a position inside the old buffer must get a fresh stream on a frozen resume.
  assert.deepEqual(events.splice(0), ['play', 'pause', 'start 183']);
  player.setSource('recovered', 'remux', 182);
  assert.deepEqual(events.splice(0), ['recovered', 'play']);
  assert.equal(timer, null);
  P.mode = 'direct';
  P.gotData = true;
  player.resumeVideo();
  assert.equal(timer, null);
  player.seekTo(30);
  assert.deepEqual(events, ['play', 30]);
  console.log('PASS remux seek order, pause state and frozen resume recovery');
}
