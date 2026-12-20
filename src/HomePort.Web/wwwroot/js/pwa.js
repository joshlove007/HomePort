// Installs HomePort's service worker (/sw.js, Pwa/PwaEndpoints.cs) or, when an admin turned the installable app off,
// removes it and its caches. App.razor loads it on every page; data-pwa says which, and data-origin (when
// HomePort__PublicUrl is set) is the only address the worker is installed on. While the app is on it also offers
// "Install HomePort" in the account menu (HomePortHeader.razor): when the browser says it can install it
// (beforeinstallprompt, until appinstalled), and once on iOS, where Safari only installs through Share.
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
    offerInstall();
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

  // --- "Install HomePort" in the account menu ------------------------------------------------------------------------
  // <html data-hp-installable="prompt"|"ios"> shows the menu item (app.css); data-hp-install-hint shows the iOS steps.
  function offerInstall() {
    var root = document.documentElement;
    var hintKey = 'homeport.installHint';
    var deferred = null;

    var standalone = navigator.standalone === true ||
      (window.matchMedia && window.matchMedia('(display-mode: standalone)').matches);
    // iPadOS reports itself as a Mac, but a Mac has no touch screen.
    var ios = /iPhone|iPad|iPod/.test(navigator.userAgent) ||
      (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1);
    var hintShown = function () {
      try {
        return localStorage.getItem(hintKey) === 'shown';
      } catch (e) {
        return true;
      }
    };

    var withdraw = function () {
      deferred = null;
      root.removeAttribute('data-hp-installable');
    };

    if (standalone) {
      return;
    }

    if (ios && !hintShown()) {
      root.setAttribute('data-hp-installable', 'ios');
    }

    window.addEventListener('beforeinstallprompt', function (event) {
      event.preventDefault();
      deferred = event;
      root.setAttribute('data-hp-installable', 'prompt');
    });
    window.addEventListener('appinstalled', withdraw);

    document.addEventListener('click', function (event) {
      var button = event.target instanceof Element ? event.target.closest('button[data-hp-install]') : null;
      if (!button) {
        return;
      }

      if (root.getAttribute('data-hp-installable') === 'ios') {
        // Shown once: the steps stay open in the menu for now, and the item doesn't come back.
        try {
          localStorage.setItem(hintKey, 'shown');
        } catch (e) { }
        withdraw();
        root.setAttribute('data-hp-install-hint', '');
        var hint = button.parentNode && button.parentNode.querySelector('[data-hp-install-hint]');
        if (hint) {
          hint.focus();
        }
        return;
      }

      var prompt = deferred;
      if (!prompt) {
        return;
      }

      // The browser's own dialog takes over; a prompt can only be shown once, and a new one arrives if it's declined.
      withdraw();
      var menu = button.closest('details[open]');
      if (menu) {
        menu.open = false;
        var summary = menu.querySelector('summary');
        if (summary) {
          summary.focus();
        }
      }
      prompt.prompt();
      if (prompt.userChoice) {
        prompt.userChoice.catch(function () { });
      }
    });
  }
})();
