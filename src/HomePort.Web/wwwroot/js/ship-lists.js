// Admin > Users and Admin > Groups while HomePort follows SHIP (Components/Admin/ShipChecking.razor): remembers the place
// in the list when a SHIP page opens, puts it back afterwards, and says when to ask SHIP again. The place stays in this
// browser tab, never in an address.
const KEY = 'hp-ship-list:';
const KEEP_MS = 30 * 60 * 1000;

const read = name => {
  try {
    const place = JSON.parse(sessionStorage.getItem(KEY + name) ?? 'null');
    sessionStorage.removeItem(KEY + name);
    return place && Date.now() - place.at < KEEP_MS ? place : null;
  } catch {
    return null;
  }
};

const rowOf = person => document.querySelector(`[data-hp-ship-row="${CSS.escape(person)}"]`)?.closest('tr, li');

// Its Edit or menu. The name comes first in a row of Admin > Users, and opens the person again.
const focusIn = row => row.querySelector('a[data-hp-ship], button:not(.hp-access-open)')?.focus({ preventScroll: true });

// A dialog leaves the page a moment after it says it's closed, and takes the focus with it.
const CLOSING_MS = 2000;

const scroller = () => document.scrollingElement;

// The one in ShipCardWindow.razor is on the page all the time, closed.
const OPEN_CARD = 'dialog[open] .hp-dock-surface, .mud-dialog .hp-dock-surface';

/** Starts for the list `name`. `place` is what start left there earlier, or null when no SHIP page was opened from it. */
export function start(name, page) {
  let filters = { search: null, group: null };
  const save = person => {
    try {
      sessionStorage.setItem(KEY + name, JSON.stringify({ ...filters, person: person ?? null, scroll: Math.round(scroller().scrollTop), at: Date.now() }));
    } catch {
      // Without storage the list just opens at the top.
    }
  };
  const click = event => {
    const link = event.target instanceof Element && event.target.closest('a[data-hp-ship]');
    // One that opens a window leaves this page as it is.
    if (link && !link.target && !event.ctrlKey && !event.metaKey && !event.shiftKey) {
      save(link.dataset.hpShip);
    }
  };
  // A card opens a page of its own accord (dock:open).
  const dock = event => {
    if (event.detail.kind === 'open') {
      save(event.detail.pane.dataset.dockSubject);
    }
  };
  // Not while a card is open: closing it asks anyway, and the focus goes in and out of it all the time.
  const focus = () => {
    if (!document.querySelector(OPEN_CARD)) {
      page.invokeMethodAsync('CameBackAsync').catch(() => {});
    }
  };
  // SHIP's buttons take the place of HomePort's once its pages are known (and the other way round). The one that had the
  // focus is gone then, so its row's new one gets it, unless the person went somewhere else meanwhile.
  let last = null;
  const remember = element => {
    const row = element?.closest('[data-hp-ship-row]') ?? element?.closest('tr, li')?.querySelector('[data-hp-ship-row]');
    last = row?.dataset.hpShipRow ? { element, person: row.dataset.hpShipRow } : null;
  };
  const track = event => remember(event.target);
  const leave = () => {
    last = null;
  };
  const drawn = new MutationObserver(() => {
    if (!last || last.element.isConnected) {
      return;
    }
    const row = document.activeElement === document.body && rowOf(last.person);
    last = null;
    if (row) {
      focusIn(row);
    }
  });
  // Somebody may have been quicker than this script.
  remember(document.activeElement);
  drawn.observe(document.body, { childList: true, subtree: true });
  document.addEventListener('focusin', track);
  document.addEventListener('pointerdown', leave, true);
  document.addEventListener('click', click, true);
  document.addEventListener('hp:dock', dock);
  window.addEventListener('focus', focus);
  return {
    place: () => read(name),
    filters: (search, group) => {
      filters = { search, group };
    },
    // After the list is drawn: where it was, with the person or group that was open standing out for a moment.
    restore: (scroll, person) => {
      scroller().scrollTop = scroll;
      const row = person && rowOf(person);
      if (row) {
        row.scrollIntoView({ block: 'nearest' });
        row.classList.add('hp-ship-returned');
        focusIn(row);
      }
    },
    // After SHIP's card closes: back to the row it was about, unless the browser did that already (to what opened it) or
    // somebody is typing somewhere.
    focus: person => {
      const until = Date.now() + CLOSING_MS;
      const look = () => {
        if (document.querySelector(OPEN_CARD) && Date.now() < until) {
          setTimeout(look, 30);
          return;
        }
        const row = rowOf(person);
        if (row && !document.activeElement?.matches('input, textarea, select')) {
          row.scrollIntoView({ block: 'nearest' });
          if (!row.contains(document.activeElement)) {
            focusIn(row);
          }
        }
      };
      look();
    },
    stop: () => {
      drawn.disconnect();
      document.removeEventListener('focusin', track);
      document.removeEventListener('pointerdown', leave, true);
      document.removeEventListener('click', click, true);
      document.removeEventListener('hp:dock', dock);
      window.removeEventListener('focus', focus);
    },
  };
}
