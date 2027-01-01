// The window with SHIP's card on Admin > Users and Admin > Groups (Components/Admin/ShipCardWindow.razor): opens and closes it, and
// says when to have the card's frame ready, so that a click finds it: once the page is quiet, and only while somebody is there.

const SETTLED_MS = 300;
const AWAY_MS = 5 * 60 * 1000;
const HIDDEN_MS = 60 * 1000;

/** Starts for the window `dialog`; `page` is the component. */
export function start(dialog, page) {
  let away = 0;
  let gone = false;
  let shown = 0;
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
  // Only a press and a release that are both outside the window's edges. Its own padding isn't, and neither is marking text
  // that ends, or began, beside it. (A click on the backdrop has the dialog as its target too.)
  let beside = false;
  const isOutside = event => {
    const edge = dialog.getBoundingClientRect();
    return event.target === dialog &&
      (event.clientX < edge.left || event.clientX > edge.right || event.clientY < edge.top || event.clientY > edge.bottom);
  };
  const press = event => {
    beside = isOutside(event);
  };
  const click = event => {
    if (beside && isOutside(event)) {
      dialog.close();
    }
    beside = false;
  };
  // Closed, the card in it is loaded already, but neither the keyboard, a screen reader nor the card itself gets in.
  const shut = () => {
    dialog.inert = true;
  };
  if (!dialog.open) {
    shut();
  }
  const closed = () => {
    // It may be open again already, for somebody else.
    if (!dialog.open) {
      shut();
      tell('ClosedAsync', shown);
    }
  };
  dialog.addEventListener('close', closed);
  dialog.addEventListener('pointerdown', press);
  dialog.addEventListener('click', click);
  document.addEventListener('visibilitychange', visibility);
  document.addEventListener('pointermove', here, { passive: true });
  document.addEventListener('keydown', here);
  return {
    // `opened` counts who it was opened for: ClosedAsync gets it back.
    show: opened => {
      shown = opened;
      if (!dialog.open) {
        dialog.inert = false;
        dialog.showModal();
      }
    },
    close: () => dialog.close(),
    stop: () => {
      clearTimeout(settled);
      clearTimeout(away);
      dialog.removeEventListener('close', closed);
      dialog.removeEventListener('pointerdown', press);
      dialog.removeEventListener('click', click);
      document.removeEventListener('visibilitychange', visibility);
      document.removeEventListener('pointermove', here);
      document.removeEventListener('keydown', here);
    },
  };
}
