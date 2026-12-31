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

  // Most fields hand on what was typed when they're left, and some wait for a pause. Escape closes a dialog from inside
  // the field, so the server would compare the form without the last edit and drop it unasked (UnsavedDialogs.cs). The
  // field is left and entered again first, as Cancel does: the server gets the text before the key.
  let typing = null;

  document.addEventListener('input', event => {
    typing = event.target;
  }, true);

  document.addEventListener('focusout', event => {
    if (event.target === typing) {
      typing = null;
    }
  }, true);

  document.addEventListener('keydown', event => {
    const field = event.target;
    if (event.key === 'Escape' && !event.isComposing && field === typing && field.closest('.mud-dialog')) {
      field.blur();
      field.focus({ preventScroll: true });
    }
  }, true);

  // Blazor's error bar (#blazor-error-ui): the page is broken and its live connection may be gone, so this has to work in
  // the browser alone. An open dialog can't close any more, but still keeps Tab inside and, being modal, hides the bar
  // from screen readers. So focus goes to the bar, and back again if someone closes it to copy what they typed. Not to
  // Reload: somebody may still be typing, and their next Enter would reload the page and lose it. One Tab gets there.
  let errorShown = false;
  let beforeError = null;
  let modals = [];

  const errorBarChanged = bar => {
    const shown = bar.getClientRects().length > 0;
    if (shown === errorShown) {
      return;
    }
    errorShown = shown;
    if (shown) {
      beforeError = usable(document.activeElement) && document.activeElement !== document.body ? document.activeElement : lastFocused;
      modals = [...document.querySelectorAll('[aria-modal="true"]')].filter(modal => modal.getClientRects().length > 0);
      modals.forEach(modal => modal.removeAttribute('aria-modal'));
      focus(bar);
    } else {
      modals.forEach(modal => modal.setAttribute('aria-modal', 'true'));
      focus(beforeError);
      modals = [];
      beforeError = null;
    }
  };

  // The open dialog would take the focus back for good, so Tab stays on the bar until it's closed or the page reloads.
  // Without one only the first Tab is ours: Safari's own would pass over the Reload link.
  document.addEventListener('keydown', event => {
    const bar = event.target instanceof Element && event.key === 'Tab' && errorShown ? event.target.closest('#blazor-error-ui') : null;
    if (bar && (modals.length > 0 || (event.target === bar && !event.shiftKey))) {
      const controls = [...bar.querySelectorAll(fields)];
      event.preventDefault();
      // On the bar itself: Tab to the first, Shift+Tab to the last.
      const at = controls.indexOf(event.target);
      controls.at(event.shiftKey ? Math.max(at, 0) - 1 : (at + 1) % controls.length).focus();
    }
  });

  // Blazor only sets its style. The whole page is watched, because the bar is drawn anew when the page goes live.
  new MutationObserver(changes => {
    const change = changes.find(({ target: element }) => element.id === 'blazor-error-ui');
    if (change) {
      errorBarChanged(change.target);
    }
  }).observe(document.documentElement, { attributes: true, attributeFilter: ['style'], subtree: true });
})();
