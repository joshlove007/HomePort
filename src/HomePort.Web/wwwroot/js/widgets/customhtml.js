// HomePort custom HTML blocks: a block whose scripts may run reports its content's height from inside its sandboxed
// frame (CustomHtmlFrame.cs), and its frame is resized to fit. The frame's origin is opaque, so the message is matched by
// the window that sent it, never by its origin, and only a number is read from it, clamped.
(() => {
  'use strict';

  if (window.hpCustomHtmlReady) {
    return;
  }

  window.hpCustomHtmlReady = true;
  const minimum = 40;
  const maximum = 4000;

  window.addEventListener('message', event => {
    const height = event.data && typeof event.data === 'object' ? event.data.homeportCustomHtmlHeight : undefined;
    if (typeof height !== 'number' || !Number.isFinite(height)) {
      return;
    }

    for (const frame of document.querySelectorAll('iframe[data-hp-customhtml][data-hp-autosize]')) {
      if (frame.contentWindow === event.source) {
        frame.style.height = `${Math.min(maximum, Math.max(minimum, Math.round(height)))}px`;
      }
    }
  });
})();
