// The offline page (pwa/offline.html) in HomePort's own light or dark: the shared homeport_theme cookie, as header.js
// writes it ("light" or "dark"; none follows the system). A file rather than inline script because the page is served
// under script-src 'self'; the service worker caches it with the page. Runs in <head>, before the first paint.
(function () {
  'use strict';

  var match = /(?:^|;\s*)homeport_theme=(light|dark)(?:;|$)/.exec(document.cookie);
  if (!match) {
    return;
  }

  var root = document.documentElement;
  root.setAttribute('data-theme', match[1]);
  var metas = document.querySelectorAll('meta[name="theme-color"]');
  for (var i = 0; i < metas.length; i++) {
    if (metas[i].getAttribute('data-theme-for') === match[1]) {
      metas[i].removeAttribute('media');
    } else {
      metas[i].parentNode.removeChild(metas[i]);
    }
  }
})();
