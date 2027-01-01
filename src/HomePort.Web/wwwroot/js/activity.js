// Tells HomePort that a person is using it, so their SHIP sign-in doesn't end for being idle (Auth/ShipDirectory/
// ShipActivityEndpoints.cs). Only real clicks and keys count: never a script's own click, a timer, a redraw or a docked
// app's frame. An open page that nobody touches says nothing. It only listens, and no click ever waits for it.
(function () {
  'use strict';

  var every = 15000;
  var afterTrouble = 60000;
  var stopped = false;
  var sentAt = -Infinity;
  var wait = every;
  var usedAt = null;
  var timer = null;
  var pressedAt = -Infinity;

  function trouble() {
    wait = afterTrouble;
    // What was noted meanwhile waits as long.
    if (timer !== null) {
      clearTimeout(timer);
      timer = setTimeout(send, sentAt + wait - performance.now());
    }
  }

  function send() {
    if (timer !== null) {
      clearTimeout(timer);
      timer = null;
    }
    if (usedAt === null || stopped) {
      return;
    }
    var now = performance.now();
    var ago = Math.round((now - usedAt) / 1000);
    usedAt = null;
    sentAt = now;
    wait = every;
    // keepalive: a click that opens another page counts too.
    fetch('/api/activity', {
      method: 'POST',
      credentials: 'same-origin',
      keepalive: true,
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ ago: ago })
    }).then(function (response) {
      if (response.status === 200) {
        stop();
      } else if (!response.ok) {
        trouble();
      }
    }).catch(trouble);
  }

  function used(event) {
    if (!event.isTrusted) {
      return;
    }
    var now = performance.now();
    if (event.type === 'keyup') {
      // The space bar makes its click only when it comes up, however long it was held.
      pressedAt = now;
      return;
    }
    if (event.type === 'click') {
      // The press or key that made this click has counted. One without either comes from a screen reader, say.
      if (event.detail > 0 || now - pressedAt < 1000) {
        return;
      }
    } else {
      pressedAt = now;
      if (event.repeat) {
        return;
      }
    }
    usedAt = now;
    var left = sentAt + wait - usedAt;
    if (left <= 0) {
      send();
    } else if (timer === null) {
      timer = setTimeout(send, left);
    }
  }

  function stop() {
    stopped = true;
    ['pointerdown', 'click', 'keydown', 'keyup'].forEach(function (type) {
      window.removeEventListener(type, used, true);
    });
    window.removeEventListener('pagehide', send);
  }

  // On the window and before anything else, so a page that handles a click itself doesn't hide it.
  ['pointerdown', 'click', 'keydown', 'keyup'].forEach(function (type) {
    window.addEventListener(type, used, { capture: true, passive: true });
  });
  window.addEventListener('pagehide', send);
})();
