// Served at /sw.js while an admin has the installable app turned off (Admin > Portal > Portal settings): a browser
// that still has HomePort's worker picks this one up on its next update check, and it deletes HomePort's caches and
// unregisters itself. It answers no requests.
'use strict';

self.addEventListener('install', () => self.skipWaiting());

self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches.keys()
      .then((keys) => Promise.all(keys.filter((key) => key.startsWith('homeport-static-')).map((key) => caches.delete(key))))
      .then(() => self.registration.unregister()));
});
