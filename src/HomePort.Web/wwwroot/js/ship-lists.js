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

const scroller = () => document.scrollingElement;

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
    if (!document.querySelector('.hp-dock-surface')) {
      page.invokeMethodAsync('CameBackAsync').catch(() => {});
    }
  };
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
      const row = person && document.querySelector(`[data-hp-ship-row="${CSS.escape(person)}"]`)?.closest('tr, li');
      if (row) {
        row.scrollIntoView({ block: 'nearest' });
        row.classList.add('hp-ship-returned');
        row.querySelector('a[data-hp-ship], button')?.focus({ preventScroll: true });
      }
    },
    stop: () => {
      document.removeEventListener('click', click, true);
      document.removeEventListener('hp:dock', dock);
      window.removeEventListener('focus', focus);
    },
  };
}
