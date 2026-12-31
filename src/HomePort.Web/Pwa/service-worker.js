// HomePort's service worker, served at /sw.js by Pwa/PwaEndpoints.cs with its version filled in. It only ever keeps
// static files whose address carries a content fingerprint (app.<hash>.css), which never change, plus the offline
// page and its theme script. It never stores pages, API answers, sign-in or gate traffic, or anything sent with
// credentials, and it leaves every request it doesn't recognise to the browser. It only handles HomePort's own paths
// (OWN below): anything else on this address, such as an app the gate serves under a path, never reaches its fetch
// handler's answers. See docs/development.md, "Installable app".
'use strict';

const VERSION = '__HOMEPORT_SW_VERSION__';
const PREFIX = 'homeport-static-';
const CACHE = PREFIX + VERSION;
const OFFLINE_URL = '/pwa/offline.html';
// The offline page's one script (light or dark from the homeport_theme cookie) and its font, kept with it.
const OFFLINE_THEME_URL = '/pwa/offline-theme.js';
const OFFLINE_FONT_URL = '/_content/OwnWaters.UI/fonts/InterVariable.woff2';

// Never answered by this worker, not even passed through it: the API, forward auth and sign-in, the gate's own paths
// and handshake, Blazor's live connection and framework files, and sign-out. Each is a whole first path segment,
// compared without case (bypassed below), as the server routes them.
const BYPASS = ['/api', '/auth', '/.homeport', '/gate', '/_blazor', '/_framework', '/signin', '/signout', '/sso'];
// HomePort's own first path segments (its pages, static files and framework paths, lower case), filled in when /sw.js
// is served; the root page is HomePort's too. Everything else is left to the browser: the built-in gate serves apps
// under paths of this address (path mode, docs/gate.md), never under these, and their pages are the app's, not
// HomePort's. An allow-list, so the worker needs no list of apps and a copy from before an app was added can't answer
// for it.
const OWN = __HOMEPORT_SW_OWN__;

// MapStaticAssets names fingerprinted files <name>.<10 letters and digits>.<ext> and serves them as immutable.
const FINGERPRINTED = /\.[a-z0-9]{10}\.(?:css|js|mjs|woff2?|ttf|otf|png|svg|webp|gif|jpe?g|ico)$/;
const STATIC_DESTINATIONS = ['style', 'script', 'font', 'image'];
// A fingerprint in a file name at the top (app.<hash>.css is app.css).
const FINGERPRINT = /\.[a-z0-9]{10}(?=\.[a-z0-9]+$)/;

self.addEventListener('install', (event) => {
  event.waitUntil(
    caches.open(CACHE)
      .then((cache) => cache.addAll([OFFLINE_URL, OFFLINE_THEME_URL, OFFLINE_FONT_URL].map((url) => new Request(url, { cache: 'reload', credentials: 'omit' }))))
      // Safe to take over at once: the worker never answers with a page from its cache (only the offline page when
      // the network is gone), and fingerprinted files are the same bytes under any version, so an open page never
      // gets a mix of old and new files from it.
      .then(() => self.skipWaiting()));
});

self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches.keys()
      .then((keys) => Promise.all(keys.filter((key) => key.startsWith(PREFIX) && key !== CACHE).map((key) => caches.delete(key))))
      .then(() => self.clients.claim()));
});

self.addEventListener('fetch', (event) => {
  const request = event.request;
  if (request.method !== 'GET' || request.headers.has('Authorization')) {
    return;
  }

  const url = new URL(request.url);
  if (url.origin !== self.location.origin || !ours(url.pathname) || bypassed(url.pathname)) {
    return;
  }

  // Asked for by the offline page, which only shows when the network is gone.
  if ((url.pathname === OFFLINE_THEME_URL || url.pathname === OFFLINE_FONT_URL) && url.search === '') {
    event.respondWith(caches.match(url.pathname, { cacheName: CACHE }).then((stored) => stored || fetch(request)));
    return;
  }

  if (request.mode === 'navigate') {
    // Only the portal window itself: a tab's iframe always goes to the network untouched.
    if (request.destination === 'document') {
      event.respondWith(fetch(request).catch(() => offline()));
    }

    return;
  }

  if (url.search === '' && FINGERPRINTED.test(url.pathname) && STATIC_DESTINATIONS.includes(request.destination)) {
    event.respondWith(fromCache(event, request));
  }
});

// The server decodes and ignores case in paths, so /API/..., /%61pi/... and /api?x all reach the API: compare the
// decoded, lower-case path with each root, whole segments only. A path that can't be decoded is left alone too.
function bypassed(pathname) {
  let path;
  try {
    path = decodeURIComponent(pathname).toLowerCase();
  } catch {
    return true;
  }

  return BYPASS.some((root) => path === root || path.startsWith(root + '/'));
}

// The root, or a path whose first segment is one of HomePort's own, decoded and without case as the server routes it.
// A first segment that can't be decoded, or hides a slash or a dot segment, isn't.
function ours(pathname) {
  if (pathname === '/') {
    return true;
  }

  const raw = pathname.slice(1).split('/')[0];
  let first;
  try {
    first = decodeURIComponent(raw).toLowerCase();
  } catch {
    return false;
  }

  if (first === '' || first === '.' || first === '..' || first.includes('/') || first.includes('\\')) {
    return false;
  }

  const topFile = !pathname.slice(1).includes('/');
  return OWN.includes(first) || (topFile && OWN.includes(first.replace(FINGERPRINT, '')));
}

async function fromCache(event, request) {
  // Only for the portal window itself. A tab showing a same-origin page in an iframe (or a requester the worker can't
  // identify) gets its files straight from the network, never from or into this cache.
  const client = event.clientId ? await self.clients.get(event.clientId) : null;
  if (!client || client.frameType !== 'top-level') {
    return fetch(request);
  }

  const cache = await caches.open(CACHE);
  const stored = await cache.match(request.url);
  if (stored) {
    return stored;
  }

  // Asked again without cookies, so what's stored can't depend on who is signed in.
  const response = await fetch(new Request(request.url, { credentials: 'omit', redirect: 'error' }));
  if (storable(response)) {
    event.waitUntil(cache.put(request.url, response.clone()));
  }

  return response;
}

// Only a whole, public, immutable answer from HomePort itself that doesn't vary by who asks.
function storable(response) {
  if (response.status !== 200 || response.type !== 'basic' || response.headers.has('Set-Cookie')) {
    return false;
  }

  const cacheControl = (response.headers.get('Cache-Control') || '').toLowerCase();
  const vary = (response.headers.get('Vary') || '').toLowerCase();
  return cacheControl.includes('immutable') &&
    !/no-store|private|no-cache/.test(cacheControl) &&
    !/cookie|authorization|\*/.test(vary);
}

async function offline() {
  const page = await caches.match(OFFLINE_URL, { cacheName: CACHE });
  return page || new Response('HomePort is offline.', { status: 503, headers: { 'Content-Type': 'text/plain; charset=utf-8' } });
}
