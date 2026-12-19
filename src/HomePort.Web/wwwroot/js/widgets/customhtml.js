// HomePort custom HTML blocks: each block's frame fits its content's height, up to the block's height setting (the
// frame's height attribute, from the card's data). A block whose scripts may run reports its height from inside its
// sandboxed frame; for one whose scripts may not, a hidden measuring copy beside it does (CustomHtmlFrame.cs), and the
// block's own frame is sized. The frames' origin is opaque, so a message is matched by the window that sent it, never
// by its origin, and only a number is read from it, clamped.
(() => {
  'use strict';

  if (window.hpCustomHtmlReady) {
    return;
  }

  window.hpCustomHtmlReady = true;
  const minimum = 24;
  const maximum = 4000;

  const fit = (frame, height) => {
    const limit = Number(frame.getAttribute('height')) || maximum;
    frame.style.height = `${Math.min(limit, maximum, Math.max(minimum, Math.round(height)))}px`;
  };

  window.addEventListener('message', event => {
    const height = event.data && typeof event.data === 'object' ? event.data.homeportCustomHtmlHeight : undefined;
    if (typeof height !== 'number' || !Number.isFinite(height)) {
      return;
    }

    for (const frame of document.querySelectorAll('iframe[data-hp-customhtml][data-hp-autosize]')) {
      if (frame.contentWindow === event.source) {
        fit(frame, height);
      }
    }

    for (const sizer of document.querySelectorAll('iframe[data-hp-sizer]')) {
      const frame = sizer.parentElement?.querySelector('iframe[data-hp-customhtml]');
      if (sizer.contentWindow === event.source && frame) {
        fit(frame, height);
      }
    }
  });
})();