// Installs HomePort's service worker (/sw.js, Pwa/PwaEndpoints.cs) or, when an admin turned the installable app off,
// removes it and its caches. App.razor loads it on every page; data-pwa says which, and data-origin (when
// HomePort__PublicUrl is set) is the only address the worker is installed on.
(function () {
  'use strict';

  var script = document.currentScript;
  if (!script || !('serviceWorker' in navigator) || window.top !== window.self) {
    return;
  }

  var origin = script.getAttribute('data-origin');
  if (script.getAttribute('data-pwa') === 'on' && (!origin || origin === location.origin)) {
    // updateViaCache 'none': the browser always asks the server for /sw.js, so a new version or "off" arrives promptly.
    navigator.serviceWorker.register('/sw.js', { scope: '/', updateViaCache: 'none' }).catch(function () { });
    return;
  }

  navigator.serviceWorker.getRegistrations().then(function (registrations) {
    registrations.forEach(function (registration) {
      var worker = registration.active || registration.waiting || registration.installing;
      if (worker && new URL(worker.scriptURL).pathname === '/sw.js') {
        registration.unregister();
      }
    });
  }).catch(function () { });

  if (window.caches) {
    caches.keys().then(function (keys) {
      keys.forEach(function (key) {
        if (key.indexOf('homeport-static-') === 0) {
          caches.delete(key);
        }
      });
    }).catch(function () { });
  }
})();
