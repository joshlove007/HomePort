// HomePort's service worker, served at /sw.js by Pwa/PwaEndpoints.cs with its version filled in. It only ever keeps
// static files whose address carries a content fingerprint (app.<hash>.css), which never change, plus the offline
// page. It never stores pages, API answers, sign-in or gate traffic, or anything sent with credentials, and it leaves
// every request it doesn't recognise to the browser. See docs/development.md, "Installable app".
'use strict';

const VERSION = '__HOMEPORT_SW_VERSION__';
const PREFIX = 'homeport-static-';
const CACHE = PREFIX + VERSION;
const OFFLINE_URL = '/pwa/offline.html';

// Never answered by this worker, not even passed through it: the API, forward auth and sign-in, the gate's own paths
// and handshake, Blazor's live connection and framework files, and sign-out.
const BYPASS = ['/api/', '/auth/', '/.homeport/', '/gate/', '/_blazor', '/_framework/', '/signin', '/signout', '/sso/'];

// MapStaticAssets names fingerprinted files <name>.<10 letters and digits>.<ext> and serves them as immutable.
const FINGERPRINTED = /\.[a-z0-9]{10}\.(?:css|js|mjs|woff2?|ttf|otf|png|svg|webp|gif|jpe?g|ico)$/;
const STATIC_DESTINATIONS = ['style', 'script', 'font', 'image'];

self.addEventListener('install', (event) => {
  event.waitUntil(
    caches.open(CACHE)
      .then((cache) => cache.add(new Request(OFFLINE_URL, { cache: 'reload', credentials: 'omit' })))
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
  if (url.origin !== self.location.origin || BYPASS.some((path) => url.pathname.startsWith(path))) {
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

async function fromCache(event, request) {
  const cache = await caches.open(CACHE);
  const stored = await cache.match(request);
  if (stored) {
    return stored;
  }

  const response = await fetch(request);
  if (storable(response)) {
    event.waitUntil(cache.put(request, response.clone()));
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
