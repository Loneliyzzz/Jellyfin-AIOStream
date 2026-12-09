/* AIO Stream: the "Stream (ALPHA)" button in Jellyfin's header. Served at /AioStream/Button.js,
   loaded by File Transformation (index.html patch) or a JavaScript Injector snippet. */
(function () {
  'use strict';
  if (window.__aioStreamButton) return;
  window.__aioStreamButton = true;

  var S = window.__aioStreamSettings || {};
  var BASE = location.pathname.indexOf('/web/') >= 0 ? location.pathname.split('/web/')[0] : location.pathname.replace(/\/web\/?$|\/$/, '');
  var ICON = 'M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10 10-4.48 10-10S17.52 2 12 2zm-2 14.5v-9l6 4.5-6 4.5z';
  var adminState = null; // null unknown, true / false once asked

  var css = document.createElement('style');
  css.textContent =
    '.aioStreamButton{display:inline-flex;align-items:center;gap:.4em;height:2.3em;padding:0 .95em 0 .7em;margin:0 .35em;border-radius:1.15em;' +
    'background:rgba(0,164,220,.16);border:1px solid rgba(0,164,220,.55);color:#fff;font:inherit;font-size:.92em;cursor:pointer;white-space:nowrap;' +
    'transition:background .15s,border-color .15s,transform .15s;}' +
    '.aioStreamButton:hover,.aioStreamButton:focus-visible{background:#00a4dc;border-color:#00a4dc;outline:none;}' +
    '.aioStreamButton:active{transform:scale(.96);}' +
    '.aioStreamButton svg{width:1.35em;height:1.35em;fill:currentColor;flex:none;}' +
    '.aioStreamButton small{font-size:.78em;opacity:.8;font-weight:600;letter-spacing:.03em;}' +
    '.aioStreamButton.floating{position:fixed;right:1.2em;bottom:1.2em;z-index:1000;height:2.8em;box-shadow:0 .3em 1em rgba(0,0,0,.5);background:#00a4dc;}' +
    '@media (max-width:600px){.aioStreamButton{padding:0 .7em 0 .55em;margin:0 .15em;font-size:.82em;}}' +
    '@media (max-width:380px){.aioStreamButton small{display:none;}}';
  document.head.appendChild(css);

  function apiClient() { return window.ApiClient || null; }
  function signedIn() {
    var api = apiClient();
    try { return !!(api && api.accessToken && api.accessToken() && api.getCurrentUserId()); } catch (e) { return false; }
  }
  function isHome() {
    var h = location.hash || '';
    return h === '' || h === '#' || /^#!?\/(home|home\.html)?(\?|$)/i.test(h);
  }
  function blockedRoute() {
    return /^#!?\/(login|selectserver|startup|wizard|forgotpassword|video|nowplaying)/i.test(location.hash || '');
  }
  function wanted() {
    if (!signedIn() || blockedRoute()) return false;
    if (S.adminOnly || !S.configured) {
      // Admin-only, or not set up yet (admins see it so they can find the settings).
      if (adminState === null) { checkAdmin(); return false; }
      if (!adminState) return false;
    }
    return S.everywhere ? true : isHome();
  }
  function checkAdmin() {
    if (checkAdmin.busy) return;
    var api = apiClient();
    if (!api || !api.getCurrentUser) return;
    checkAdmin.busy = true;
    api.getCurrentUser().then(function (u) {
      adminState = !!(u && u.Policy && u.Policy.IsAdministrator);
      checkAdmin.busy = false;
      ensure();
    }, function () { checkAdmin.busy = false; });
  }

  function open() {
    var api = apiClient();
    var call = function (name, fallback) {
      try { return api && typeof api[name] === 'function' ? api[name]() : fallback; } catch (e) { return fallback; }
    };
    try {
      sessionStorage.setItem('aioStream.auth', JSON.stringify({
        token: call('accessToken', ''), userId: call('getCurrentUserId', ''),
        deviceId: call('deviceId', ''), device: call('deviceName', 'Browser'),
        client: call('appName', 'Jellyfin Web'), version: call('appVersion', '10.11.0')
      }));
    } catch (e) { /* private mode: the page falls back to Jellyfin's saved sign-in */ }
    location.href = BASE + '/AioStream/Web';
  }

  function makeButton(floating) {
    var b = document.createElement('button');
    b.type = 'button';
    b.className = 'aioStreamButton' + (floating ? ' floating' : '');
    b.title = 'Stream (ALPHA)';
    b.setAttribute('aria-label', 'Stream (ALPHA)');
    b.innerHTML = '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="' + ICON + '"/></svg><span>Stream</span><small>(ALPHA)</small>';
    b.addEventListener('click', function (e) { e.preventDefault(); e.stopPropagation(); open(); });
    return b;
  }

  var pending = false;
  function ensure() {
    pending = false;
    var show = wanted();
    var existing = document.querySelectorAll('.aioStreamButton');
    if (!show) {
      existing.forEach(function (n) { n.remove(); });
      return;
    }
    var headerRight = null;
    document.querySelectorAll('.skinHeader .headerRight').forEach(function (h) {
      if (!headerRight && h.offsetParent !== null) headerRight = h;
    });
    if (headerRight) {
      if (headerRight.querySelector('.aioStreamButton')) return;
      existing.forEach(function (n) { n.remove(); });
      var before = headerRight.querySelector('.headerSearchButton') || headerRight.firstChild;
      headerRight.insertBefore(makeButton(false), before);
    } else if (!existing.length) {
      document.body.appendChild(makeButton(true));
    }
  }
  function later() {
    if (pending) return;
    pending = true;
    setTimeout(ensure, 150);
  }

  window.addEventListener('hashchange', later);
  window.addEventListener('popstate', later);
  document.addEventListener('viewshow', later);
  new MutationObserver(later).observe(document.documentElement, { childList: true, subtree: true });
  later();
})();
