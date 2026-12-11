/* AIO Stream: the "Stream (ALPHA)" button. Served at /AioStream/Button.js, loaded by File Transformation
   (index.html patch) or a JavaScript Injector snippet.
   Where it goes, first match wins:
   1. a row of home-screen pill buttons (#customHomeActionButtons, e.g. "Discover Anime" / "Calendar"),
      joining it with the same look and slide-in;
   2. the header, next to search;
   3. its own pill row above the first home section;
   4. a floating button in the corner. */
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
    // In another script's pill row: that row's own .homeActionBtn styles apply; only the label needs ours.
    '.aioStreamButton small{font-size:.78em;opacity:.8;font-weight:600;letter-spacing:.03em;}' +
    '.aioStreamButton svg{width:1.15em;height:1.15em;fill:currentColor;flex:none;}' +
    // Our own pill row, styled like those pills.
    '#aioStreamActionRow{order:-1;width:100%;display:flex;gap:.6em;flex-wrap:wrap;padding:0 3.3% .4em;box-sizing:border-box;overflow:hidden;}' +
    '.aioStreamButton.aioPill{display:inline-flex;align-items:center;gap:.5em;padding:.55em 1.4em;border:0;border-radius:999px;cursor:pointer;' +
    'font-family:inherit;font-size:1em;font-weight:600;color:#fff;background:rgba(255,255,255,.14);backdrop-filter:blur(6px);-webkit-backdrop-filter:blur(6px);' +
    'box-shadow:0 2px 10px rgba(0,0,0,.35);transform:translateX(80px);opacity:0;' +
    'transition:transform 500ms cubic-bezier(.22,.8,.3,1),opacity 500ms ease,background-color .15s ease;}' +
    '.aioStreamButton.aioPill.in{transform:none;opacity:1;}' +
    '.aioStreamButton.aioPill:hover,.aioStreamButton.aioPill:focus-visible{background:rgba(255,255,255,.26);outline:none;}' +
    '@media (prefers-reduced-motion:reduce){.aioStreamButton.aioPill,.homeActionBtn.aioStreamButton{transition:none;transform:none;opacity:1;}}' +
    '.aioStreamButton.aioHeader{display:inline-flex;align-items:center;gap:.4em;height:2.3em;padding:0 .95em 0 .7em;margin:0 .35em;border-radius:1.15em;' +
    'background:rgba(0,164,220,.16);border:1px solid rgba(0,164,220,.55);color:#fff;font:inherit;font-size:.92em;cursor:pointer;white-space:nowrap;' +
    'transition:background .15s,border-color .15s,transform .15s;}' +
    '.aioStreamButton.aioHeader:hover,.aioStreamButton.aioHeader:focus-visible{background:#00a4dc;border-color:#00a4dc;outline:none;}' +
    '.aioStreamButton.aioHeader:active{transform:scale(.96);}' +
    '.aioStreamButton.aioHeader svg{width:1.35em;height:1.35em;}' +
    '.aioStreamButton.aioHeader.floating{position:fixed;right:1.2em;bottom:1.2em;z-index:1000;height:2.8em;box-shadow:0 .3em 1em rgba(0,0,0,.5);background:#00a4dc;}' +
    '@media (max-width:600px){.aioStreamButton.aioHeader{padding:0 .7em 0 .55em;margin:0 .15em;font-size:.82em;}}' +
    '@media (max-width:380px){.aioStreamButton.aioHeader small{display:none;}}';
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
    location.href = BASE + '/AioStream/Watch';
  }

  /** kind: 'row' (someone else's pill row), 'pill' (our own row), 'header' or 'floating'. */
  function makeButton(kind) {
    var b = document.createElement('button');
    b.type = 'button';
    b.className = 'aioStreamButton ' + (kind === 'row' ? 'homeActionBtn' : kind === 'pill' ? 'aioPill' : kind === 'floating' ? 'aioHeader floating' : 'aioHeader');
    b.setAttribute('data-kind', kind);
    b.title = 'Stream (ALPHA)';
    b.setAttribute('aria-label', 'Stream (ALPHA)');
    b.innerHTML = '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="' + ICON + '"/></svg><span>Stream</span><small>(ALPHA)</small>';
    b.addEventListener('click', function (e) { e.preventDefault(); e.stopPropagation(); open(); });
    if (kind === 'pill') {
      setTimeout(function () { requestAnimationFrame(function () { b.classList.add('in'); }); }, 250 + 90 * (b.parentNode ? b.parentNode.children.length : 2));
    } else if (kind === 'row') {
      // Hidden from the start, so it doesn't show before the row's own buttons have come in. Its class is the row's,
      // so the row's own entrance would run on it too, undelayed (keyframes beat inline styles): it gets ours instead.
      b.style.animation = 'none';
      b.style.opacity = '0';
      b.style.transform = 'translateX(80px)';
    }
    return b;
  }
  var REDUCED = window.matchMedia && matchMedia('(prefers-reduced-motion: reduce)').matches;
  function settled(n) {
    var cs = getComputedStyle(n);
    return parseFloat(cs.opacity) > 0.98 && (cs.transform === 'none' || cs.transform === 'matrix(1, 0, 0, 1, 0, 0)');
  }
  /**
   * In someone else's row: come in one stagger after its last button starts to (shown even a little), however that
   * row animates them; at most 4 s. A row that brings its buttons in by giving them a class (a transition, like
   * "in") does the same for ours: it takes their classes and its inline hiding goes, so the row's own transition
   * runs once. Anything else (no transition, keyframes) gets our slide, and our inline styles stay.
   */
  var STAGGER = 90;
  function enterAfterRow(b) {
    var start = performance.now();
    (function wait(now) {
      if (!b.isConnected) return;
      var others = [].filter.call(b.parentNode.children, function (n) { return n !== b && n.offsetParent !== null; });
      var started = others.length && others.every(function (n) { return parseFloat(getComputedStyle(n).opacity) > 0.02; });
      if (!started && now - start < 4000) { requestAnimationFrame(wait); return; }
      setTimeout(function () { reveal(b, others[others.length - 1]); }, REDUCED ? 0 : STAGGER);
    })(start);
  }
  function reveal(b, like) {
    if (!b.isConnected) return;
    var cs = like ? getComputedStyle(like) : null;
    var rowTransition = !!cs && /opacity|all/.test(cs.transitionProperty) && cs.transitionDuration.split(',').some(function (d) { return parseFloat(d) > 0; });
    if (like) like.classList.forEach(function (c) { b.classList.add(c); });
    if (REDUCED) { b.style.transition = 'none'; b.style.opacity = '1'; b.style.transform = 'none'; return; }
    if (rowTransition) {
      // From our inline hidden state to the row's shown one, by the row's transition.
      b.style.opacity = '';
      b.style.transform = '';
      setTimeout(function () { if (b.isConnected && !settled(b)) { b.style.opacity = '1'; b.style.transform = 'none'; } }, 1500);
      return;
    }
    b.style.transition = 'transform 500ms cubic-bezier(.22,.8,.3,1), opacity 500ms ease';
    requestAnimationFrame(function () { b.style.opacity = '1'; b.style.transform = 'none'; });
  }
  function visible(el) { return !!el && el.offsetParent !== null; }
  function place(container, kind, before) {
    var mine = container.querySelector(':scope > .aioStreamButton');
    if (mine && mine.getAttribute('data-kind') === kind) {
      // Keep it last in someone else's row, even if they add buttons later.
      if (kind === 'row' && mine.nextElementSibling) container.appendChild(mine);
      return mine;
    }
    document.querySelectorAll('.aioStreamButton').forEach(function (n) { n.remove(); });
    var b = makeButton(kind);
    container.insertBefore(b, before || null);
    if (kind === 'row') enterAfterRow(b);
    return b;
  }

  var pending = false;
  function ensure() {
    pending = false;
    var show = wanted();
    var existing = document.querySelectorAll('.aioStreamButton');
    if (!show) {
      existing.forEach(function (n) { n.remove(); });
      var r = document.getElementById('aioStreamActionRow');
      if (r) r.remove();
      return;
    }
    var row = document.getElementById('customHomeActionButtons');
    var ownRow = document.getElementById('aioStreamActionRow');
    if (row && isHome() && row.parentNode) {
      place(row, 'row');
      if (ownRow) ownRow.remove();
      return;
    }
    var headerRight = null;
    document.querySelectorAll('.skinHeader .headerRight').forEach(function (h) {
      if (!headerRight && visible(h)) headerRight = h;
    });
    if (headerRight) {
      place(headerRight, 'header', headerRight.querySelector('.headerSearchButton') || headerRight.firstChild);
      if (ownRow) ownRow.remove();
      return;
    }
    var sections = isHome() && (document.querySelector('.homeSectionsContainer') || document.querySelector('.sections'));
    if (visible(sections) && sections.children.length) {
      if (!ownRow || ownRow.parentNode !== sections) {
        if (ownRow) ownRow.remove();
        ownRow = document.createElement('div');
        ownRow.id = 'aioStreamActionRow';
        sections.insertBefore(ownRow, sections.firstChild);
      }
      place(ownRow, 'pill');
      return;
    }
    if (ownRow) ownRow.remove();
    if (!document.querySelector('.aioStreamButton.floating')) place(document.body, 'floating');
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
