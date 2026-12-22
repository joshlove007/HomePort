// The strip a live (Blazor) page shows when its connection drops: App.razor's #components-reconnect-modal, which Blazor
// uses instead of its own dimming modal and tells what happens through "components-reconnect-state-changed". Blazor
// keeps retrying by itself; this shows "lost" at first, "stuck" after a few tries or once Blazor gives up, and offers
// Reload. When the server says the page's session is gone ("rejected"), only a reload can help, so it reloads.
(() => {
  'use strict';

  const strip = document.getElementById('components-reconnect-modal');
  if (!strip) {
    return;
  }

  // After this many tries it's more likely a restart or a blocked connection than a blip.
  const patience = 3;

  const show = mode => {
    if (mode) {
      strip.dataset.state = mode;
    } else {
      delete strip.dataset.state;
    }
  };

  strip.addEventListener('components-reconnect-state-changed', event => {
    const { state, currentAttempt } = event.detail || {};
    console.info(`HomePort connection: ${state}${currentAttempt ? ` (try ${currentAttempt})` : ''}`);
    switch (state) {
      case 'rejected':
        location.reload();
        break;
      case 'show':
        show('lost');
        break;
      case 'retrying':
        show(currentAttempt > patience ? 'stuck' : 'lost');
        break;
      case 'paused':
        show('paused');
        break;
      case 'failed':
      case 'resume-failed':
        show('stuck');
        break;
      default:
        show(null);
    }
  });

  strip.querySelector('[data-hp-reload]')?.addEventListener('click', () => location.reload());
  // Resume: only a definite "can't resume" reloads; if the connection is still down, the page stays as it is.
  strip.querySelector('[data-hp-resume]')?.addEventListener('click', async () => {
    try {
      if (!(await window.Blazor?.resumeCircuit?.())) {
        location.reload();
      }
    } catch {
      show('stuck');
    }
  });
})();
