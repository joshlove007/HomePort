// The window with SHIP's card on Admin > Users and Admin > Groups (Components/Admin/ShipCardWindow.razor): opens and closes it, and
// says when to have the card's frame ready, so that a click finds it: once the page is quiet, and only while somebody is there.

const SETTLED_MS = 300;
const AWAY_MS = 5 * 60 * 1000;
const HIDDEN_MS = 60 * 1000;

/** Starts for the window `dialog`; `page` is the component. */
export function start(dialog, page) {
  let away = 0;
  let gone = false;
  const tell = (what, ...args) => page.invokeMethodAsync(what, ...args).catch(() => {});
  const wait = time => {
    clearTimeout(away);
    away = setTimeout(() => {
      gone = true;
      tell('LetGo');
    }, time);
  };
  // `again`: a new frame even if one is waiting.
  const ready = again => {
    gone = document.hidden;
    if (!gone) {
      wait(AWAY_MS);
      tell('GetReady', again);
    }
  };
  // A sign of life: the wait starts over, and a frame that was let go comes back.
  const here = () => {
    if (gone && !document.hidden) {
      ready(false);
    } else if (!gone) {
      wait(AWAY_MS);
    }
  };
  const visibility = () => {
    if (document.hidden) {
      wait(HIDDEN_MS);
    } else {
      // They may have signed in to SHIP in the other tab, or out: a frame from before wouldn't know.
      ready(true);
    }
  };
  // Never in the way of the list itself.
  const settled = setTimeout(() => {
    if (window.requestIdleCallback) {
      window.requestIdleCallback(() => ready(false), { timeout: 2000 });
    } else {
      ready(false);
    }
  }, SETTLED_MS);
  // Only a press that also started beside the window: one that began in it, such as marking text, isn't meant to close it.
  let beside = false;
  const press = event => {
    beside = event.target === dialog;
  };
  const click = event => {
    if (beside && event.target === dialog) {
      dialog.close();
    }
  };
  dialog.addEventListener('pointerdown', press);
  dialog.addEventListener('click', click);
  document.addEventListener('visibilitychange', visibility);
  document.addEventListener('pointermove', here, { passive: true });
  document.addEventListener('keydown', here);
  return {
    show: () => {
      if (!dialog.open) {
        dialog.showModal();
      }
    },
    close: () => dialog.close(),
    stop: () => {
      clearTimeout(settled);
      clearTimeout(away);
      dialog.removeEventListener('pointerdown', press);
      dialog.removeEventListener('click', click);
      document.removeEventListener('visibilitychange', visibility);
      document.removeEventListener('pointermove', here);
      document.removeEventListener('keydown', here);
    },
  };
}
