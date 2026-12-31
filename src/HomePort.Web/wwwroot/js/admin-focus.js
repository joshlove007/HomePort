// Keyboard focus for forms and panels that open in place on admin pages (Components/Admin/PageFocus.cs). AdminLayout
// loads it on every admin page, so it already knows what last had focus when a button that opens a form disables
// itself (and drops focus on <body>) before the form is drawn.
(() => {
  'use strict';

  if (window.HomePortFocus) {
    return;
  }

  document.addEventListener('click', event => {
    if (event.target instanceof Element && event.target.closest('[data-hp-skip]')) {
      const main = document.getElementById('hp-admin-main');
      if (main) {
        event.preventDefault();
        main.focus();
      }
    }
  });

  let lastFocused = null;
  let opener = null;

  document.addEventListener('focusin', event => {
    if (event.target instanceof HTMLElement && event.target !== document.body) {
      lastFocused = event.target;
    }
  });

  const fields = 'input:not([type="hidden"]):not(:disabled), textarea:not(:disabled), select:not(:disabled), ' +
    'button:not(:disabled), a[href], [tabindex]:not([tabindex="-1"])';

  const usable = element => element instanceof HTMLElement && element.isConnected &&
    !element.matches(':disabled') && element.getClientRects().length > 0;

  // The element itself when it takes focus, otherwise the first field inside it.
  const target = selector => {
    const element = document.querySelector(selector);
    if (!element) {
      return null;
    }
    if (element.matches(fields)) {
      return element;
    }
    return [...element.querySelectorAll(fields)].find(usable) || null;
  };

  const focus = element => {
    if (usable(element)) {
      element.focus();
      return true;
    }
    return false;
  };

  window.HomePortFocus = {
    // A form opened: remember what opened it, then move into the form.
    open(selector) {
      opener = lastFocused;
      focus(target(selector));
    },
    // The next step of the same form (the new token's Copy button): the opener stays remembered.
    move(selector) {
      focus(target(selector));
    },
    // The form closed: back to what opened it, while it's still on the page.
    back() {
      const element = opener;
      opener = null;
      focus(element);
    },
    // Something new on the page (what Test connection found): scrolled into view, clear of the header and the
    // unsaved-changes bar (scroll-margin in admin-pages.css), without moving the focus.
    reveal(element) {
      if (element instanceof HTMLElement && element.isConnected) {
        element.scrollIntoView({ block: 'nearest' });
      }
    },
  };
})();
