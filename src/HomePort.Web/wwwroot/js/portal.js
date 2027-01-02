// HomePort portal: the sidebar and its menu button and the tab shell (icon fallbacks are in header.js). Plain JavaScript, no build step.
// The shell keeps one iframe per opened tab and only hides it when another tab is shown, so apps aren't reloaded.
(() => {
  'use strict';

  const portal = document.querySelector('.hp-portal');
  if (!portal) {
    return;
  }

  const dockSignIn = document.querySelector('[data-dock-signed-in]')?.dataset.dockSignedIn;
  if (dockSignIn) {
    try {
      if ('BroadcastChannel' in window) {
        const channel = new BroadcastChannel(dockSignIn);
        channel.postMessage({ signedIn: true });
        channel.close();
      }
    } catch { /* Storage is the fallback. */ }
    try { localStorage.setItem(dockSignIn, String(Date.now())); } catch { /* No channel or storage: the frame offers Reload. */ }
  }

  // --- Up/down dots (TabLink.razor) ---------------------------------------------------------------------------
  // The gate checks its apps once a minute, so ask that often, but only while the page is looked at, and at once when it's
  // looked at again. Without an answer (HomePort down, signed out) an old "up" would be a guess, so it's unknown.
  const healthLinks = [...document.querySelectorAll('a[data-hp-health]')];
  if (healthLinks.length > 0) {
    const every = 60000;
    let asked = Date.now();
    const askHealth = async () => {
      if (document.visibilityState === 'hidden' || Date.now() - asked < every - 1000) {
        return;
      }
      asked = Date.now();
      const states = await fetch('/api/tabs/health', {
        credentials: 'same-origin',
        headers: { Accept: 'application/json' },
        signal: AbortSignal.timeout(10000),
      }).then(response => (response.ok ? response.json() : null)).catch(() => null);
      healthLinks.forEach(link => {
        const said = states?.[link.dataset.hpHealth];
        const text = link.querySelector('[data-hp-health-text]');
        // A tab that doesn't ask for the dot only has one while its app is off on purpose, so no answer means none.
        if (!said && 'hpHealthOffOnly' in link.dataset) {
          delete link.dataset.health;
          text.textContent = '';
          return;
        }
        const state = ['up', 'down', 'off', 'disabled'].includes(said) ? said : 'unknown';
        link.dataset.health = state;
        text.textContent = text.dataset[state];
      });
    };
    setInterval(askHealth, every);
    document.addEventListener('visibilitychange', askHealth);
  }

  // --- Sidebar and its menu button ----------------------------------------------------------------------------
  // Wide screens: the menu button hides and shows the sidebar, remembered per account in local storage (the same hash
  // of the user id as the categories below; js/portal-start.js applies it before the first paint). Narrow screens:
  // the sidebar slides over the content. While out of sight it's inert, so keyboard and screen reader users don't tab
  // through links they can't see. The breakpoint matches app.css. The header (js/header.js) does the launcher, the
  // account menu and light/dark.
  const root = document.documentElement;
  const menuButton = document.querySelector('.hp-menu-button');
  const sidebar = document.getElementById('hp-sidebar');
  const narrow = window.matchMedia('(max-width: 700px)');
  const hiddenKey = sidebar?.dataset.hpStore ? `homeport.sidebar.${sidebar.dataset.hpStore}` : null;
  const syncSidebar = () => {
    if (sidebar) {
      const shown = narrow.matches ? portal.classList.contains('hp-menu-open') : !root.classList.contains('hp-sidebar-hidden');
      sidebar.inert = !shown;
      menuButton?.setAttribute('aria-expanded', String(shown));
    }
  };
  const setMenuOpen = open => {
    portal.classList.toggle('hp-menu-open', open);
    syncSidebar();
  };
  const setSidebarHidden = hidden => {
    root.classList.toggle('hp-sidebar-hidden', hidden);
    try {
      if (hidden) {
        localStorage.setItem(hiddenKey, 'hidden');
      } else {
        localStorage.removeItem(hiddenKey);
      }
    } catch {
      // Storage off: it just isn't remembered.
    }
    syncSidebar();
  };
  document.querySelectorAll('[data-hp-menu-toggle]').forEach(toggle => {
    toggle.addEventListener('click', () => {
      if (narrow.matches) {
        setMenuOpen(!portal.classList.contains('hp-menu-open'));
      } else if (hiddenKey) {
        setSidebarHidden(!root.classList.contains('hp-sidebar-hidden'));
      }
    });
  });
  document.addEventListener('keydown', event => {
    if (event.key === 'Escape') {
      setMenuOpen(false);
    }
  });
  document.addEventListener('hp:launcheropen', () => setMenuOpen(false));
  narrow.addEventListener('change', syncSidebar);
  syncSidebar();

  // --- Skip to content -----------------------------------------------------------------------------------------
  // Focus moves to the content without touching the address: a #fragment would read as a tab name below.
  document.querySelector('[data-hp-skip]')?.addEventListener('click', event => {
    const main = document.getElementById('hp-main');
    if (main) {
      event.preventDefault();
      main.focus();
    }
  });

  // --- Categories: optionally only one open at a time -----------------------------------------------------------
  const autoCollapse = sidebar?.dataset.autoCollapse === 'true';
  if (autoCollapse) {
    sidebar.addEventListener('toggle', event => {
      const opened = event.target;
      if (opened.matches('details.hp-category') && opened.open) {
        sidebar.querySelectorAll('details.hp-category[open]').forEach(other => {
          if (other !== opened) {
            other.open = false;
          }
        });
      }
    }, true);
  }

  // --- Categories remember being opened or closed, per account ---------------------------------------------------
  // In this browser's local storage, under a hash of the user id (data-hp-store), by category name. Only what people
  // open or close themselves counts, so the admin's "expanded by default" still applies to the rest.
  const storeKey = sidebar?.dataset.hpStore ? `homeport.menu.${sidebar.dataset.hpStore}` : null;
  const savedCategories = () => {
    try {
      const saved = JSON.parse(localStorage.getItem(storeKey) || '{}');
      return saved && typeof saved === 'object' ? saved : {};
    } catch {
      return {};
    }
  };
  if (storeKey) {
    const saved = savedCategories();
    sidebar.querySelectorAll('details.hp-category[data-hp-category]').forEach(category => {
      if (typeof saved[category.dataset.hpCategory] === 'boolean') {
        category.open = saved[category.dataset.hpCategory];
      }
    });
    sidebar.addEventListener('click', event => {
      const summary = event.target instanceof Element ? event.target.closest('details.hp-category > summary') : null;
      const category = summary?.parentElement;
      if (!category?.dataset.hpCategory) {
        return;
      }
      const state = savedCategories();
      const opening = !category.open;
      if (opening && autoCollapse) {
        sidebar.querySelectorAll('details.hp-category[data-hp-category]').forEach(other => {
          state[other.dataset.hpCategory] = false;
        });
      }
      state[category.dataset.hpCategory] = opening;
      try {
        localStorage.setItem(storeKey, JSON.stringify(state));
      } catch {
        // Storage off or full: the menu just doesn't remember.
      }
    });
  }


  // --- Tab shell ------------------------------------------------------------------------------------------------
  const decode = raw => {
    try {
      return decodeURIComponent(raw);
    } catch {
      return raw;
    }
  };

  // The hash is the tab's name, percent-encoded, then for a docked app the page in it: #SHIP/people?q=ann. The name's
  // first literal "/" starts the page; a whole hash that is a tab's name (an old #AC/DC link) is just the name.
  const hashTarget = (isName = () => false) => {
    const raw = location.hash.slice(1);
    const whole = decode(raw);
    const slash = raw.indexOf('/');
    return !raw || slash < 0 || isName(whole) ? { name: whole, path: null } : { name: decode(raw.slice(0, slash)), path: raw.slice(slash) };
  };
  const hashName = () => hashTarget().name;

  // A #<name> this page has no pane for (a new-window tab, one that needs signing in, or no tabs shown here at all):
  // /tab/<name> knows what to do with it, and ?at= keeps a docked app's page (with hash=1: split from a hash here, so
  // a tab named like the whole hash still wins). Only on the portal start page, so other pages keep ordinary #anchors.
  const onPortalPage = location.pathname === '/' || location.pathname.startsWith('/tab/');
  const openOnServer = (name, path) => {
    if (onPortalPage) {
      location.assign('/tab/' + encodeURIComponent(name) + (path ? '?at=' + encodeURIComponent(path) + '&hash=1' : ''));
    }
  };

  const shell = document.querySelector('[data-hp-shell]');
  if (!shell) {
    const openFromHash = () => {
      const { name, path } = hashTarget();
      if (name) {
        openOnServer(name, path);
      }
    };
    window.addEventListener('hashchange', openFromHash);
    openFromHash();
    // A guest with no tabs at /: a #<name> went to /tab/<name> above (which asks them to sign in and comes back);
    // otherwise on to the sign-in page. Only a site-relative path is followed.
    const signIn = document.querySelector('[data-hp-signin-redirect]')?.dataset.hpSigninRedirect;
    if (!hashName() && signIn && signIn.startsWith('/') && !signIn.startsWith('//')) {
      location.replace(signIn);
    }
    return;
  }

  const panes = new Map();
  shell.querySelectorAll('.hp-pane[data-tab]').forEach(pane => panes.set(pane.dataset.tab.toLowerCase(), pane));
  const initialName = shell.dataset.hpInitial;
  const baseTitle = 'HomePort';
  let current = panes.get((initialName || '').toLowerCase()) || null;

  const frameOf = pane => pane.querySelector('iframe.hp-frame');

  // --- Loading and failure states (FramePaneStatus.razor) -----------------------------------------------------------
  // data-state on the pane: "pending" (the first 300ms, only the page colour covers the app), "loading" (logo and
  // progress bar), "loaded", or "failed" with data-reason. A browser can't see into another site's frame, so an app
  // that refuses to be framed looks loaded; what can be told is an app the server says is down, an http:// app inside
  // an https:// portal, or a hint from the server (data-frame-hint="blocked" on the pane). An app that is only slow
  // is shown as far as it got, with the "Not loading?" bar, never covered by a card.
  const loadingDelay = 300;
  const loadTimeout = 8000;
  const watches = new Map();

  const stopWatch = pane => {
    (watches.get(pane) || []).forEach(clearTimeout);
    watches.delete(pane);
  };

  const fail = (pane, reason) => {
    stopWatch(pane);
    clearHint(pane);
    pane.dataset.reason = reason;
    pane.querySelectorAll('.hp-pane-failed [data-hp-reason]').forEach(element => {
      element.hidden = !element.dataset.hpReason.split(' ').includes(reason);
    });
    pane.dataset.state = 'failed';
  };

  // --- Is the app answering? ---------------------------------------------------------------------------------------
  // Chromium fires load for its own error page inside a cross-origin frame, so an app that is down would look loaded.
  // After load (and when a tab times out) the server is asked whether the tab's app answers (Tabs/TabReachability.cs,
  // by tab id only): "up", "down", or "unknown" for an app it won't contact (on this computer, say). Only a clear
  // "down" shows the failure card; "unknown" (and "up" after a timeout) leaves the app showing and, 8 seconds after it
  // started loading, adds a bar with the ways out unless someone has clicked into the app by then. No answer from
  // HomePort, or too many questions (null), changes nothing. Each navigation gets a number, so an answer about an
  // earlier one is dropped.
  const askGrace = 1500;
  const navigations = new WeakMap();
  const fresh = new WeakSet();
  const askServer = pane => {
    const id = pane.dataset.tabId;
    if (!id) {
      return Promise.resolve('up');
    }
    const again = fresh.has(pane);
    fresh.delete(pane);
    // Someone asked to see it whatever HomePort thinks, and the server can't reach all that a browser can.
    if (navigations.get(pane)?.anyway) {
      return Promise.resolve('unknown');
    }
    return fetch(`/api/tabs/${encodeURIComponent(id)}/reachable${again ? '?fresh=1' : ''}`, {
      credentials: 'same-origin',
      headers: { Accept: 'application/json' },
    })
      .then(response => (response.ok ? response.json() : null))
      .then(body => (['up', 'down', 'unknown'].includes(body?.state) ? body.state : null))
      .catch(() => null);
  };

  // --- Apps on this computer's own address (loopback) ------------------------------------------------------------
  // The server never contacts them ("unknown"), and Chromium paints its own white error page into the frame when
  // nothing answers there, which can't be told from the app. So instead of showing whatever loaded, the pane keeps a
  // placeholder in the portal's colour with the ways out (reason "local"); "Show the page" reveals it and is remembered
  // for the tab for this browser session, so an app that does run here shows straight away after that.
  const localKey = pane => `homeport.local.${pane.dataset.tabId}`;
  const localShown = pane => {
    try {
      return sessionStorage.getItem(localKey(pane)) === 'shown';
    } catch {
      return false;
    }
  };
  const coverLocal = (pane, frame) => {
    try {
      return loopback(new URL(frame.dataset.src, location.href).hostname) && !localShown(pane) && !navigations.get(pane)?.anyway;
    } catch {
      return false;
    }
  };
  // An unknown answer: the placeholder for a loopback app, otherwise the app with the "Not loading?" bar later.
  const showUnknown = (pane, frame) => {
    if (coverLocal(pane, frame)) {
      fail(pane, 'local');
      return;
    }
    pane.dataset.state = 'loaded';
    offerHint(pane);
  };

  // --- "Not loading?" bar (unknown apps) ---------------------------------------------------------------------------
  const hints = new Map();
  const clearHint = pane => {
    clearTimeout(hints.get(pane));
    hints.delete(pane);
    delete pane.dataset.hint;
  };
  // Try again loads an app that is known to refuse being shown here; the browser then leaves the frame empty, which looks
  // like any other page from here. So nothing calls it fine while that is still known, and the bar comes at once.
  const blockedStill = pane => window.HomePortDock?.refusal(pane) === 'blocked';
  // Never after a docked app's hello: that proves it's working (protocol §7.6).
  const offerHint = pane => {
    const navigation = navigations.get(pane);
    if (!navigation || navigation.touched || navigation.hello || hints.has(pane) || pane.dataset.hint) {
      return;
    }
    hints.set(pane, setTimeout(() => {
      hints.delete(pane);
      if (navigations.get(pane) === navigation && !navigation.touched && !navigation.hello && pane.dataset.state === 'loaded') {
        pane.dataset.hint = 'unknown';
      }
    }, blockedStill(pane) ? 0 : Math.max(0, navigation.started + loadTimeout - Date.now())));
  };
  // A click into an app takes focus away from this page: it's working, so no bar for this load.
  window.addEventListener('blur', () => {
    setTimeout(() => {
      const pane = document.activeElement instanceof HTMLIFrameElement ? document.activeElement.closest('.hp-pane') : null;
      const navigation = pane ? navigations.get(pane) : null;
      if (navigation) {
        navigation.touched = true;
        clearHint(pane);
      }
    }, 0);
  });

  // Another site's page (or a sandboxed one) can't be looked into: contentDocument is null.
  const crossOrigin = frame => {
    try {
      return !frame.contentDocument;
    } catch {
      return true;
    }
  };

  // No load in time: the app may be down, or only slow (a busy server, a big app that keeps loading). The server is
  // asked: a clear "down" shows that card; anything else, or no answer within the grace period, shows the page as far
  // as it got with the "Not loading?" bar, rather than covering an app that may already be working. The bar goes once
  // the page has loaded and the server has said the app is up; a late load alone may be the browser's error page.
  const timedOut = pane => {
    const navigation = navigations.get(pane);
    const frame = frameOf(pane);
    navigation.timedOut = true;
    // A docked app's hello since then answers the question better than the server can.
    const current = () => navigations.get(pane) === navigation && pane.dataset.state !== 'failed' && !navigation.hello;
    const showSoFar = () => {
      if (current() && !navigation.loadSeen && pane.dataset.state !== 'loaded') {
        showUnknown(pane, frame);
      }
    };
    watches.set(pane, [setTimeout(showSoFar, askGrace)]);
    askServer(pane).then(state => {
      navigation.answer = state;
      if (state === 'down' && current()) {
        fail(pane, 'down');
      } else if (state === 'up' && navigation.loadSeen && !blockedStill(pane) && current()) {
        clearHint(pane);
      } else {
        showSoFar();
      }
    });
  };

  const watch = pane => {
    stopWatch(pane);
    clearHint(pane);
    navigations.set(pane, { started: Date.now() });
    pane.dataset.state = 'pending';
    watches.set(pane, [
      setTimeout(() => {
        if (pane.dataset.state === 'pending') {
          pane.dataset.state = 'loading';
        }
      }, loadingDelay),
      setTimeout(() => timedOut(pane), loadTimeout),
    ]);
  };

  // Browsers refuse http:// frames in an https:// page, except from this computer's own addresses, which they trust:
  // localhost and *.localhost, 127.0.0.0/8 and [::1]. URL() has already put the host in its canonical form.
  const loopback = host => host === 'localhost' || host.endsWith('.localhost') || host === '[::1]' ||
    /^127\.\d{1,3}\.\d{1,3}\.\d{1,3}$/.test(host);
  const insecure = url => {
    try {
      const target = new URL(url, location.href);
      return location.protocol === 'https:' && target.protocol === 'http:' && !loopback(target.hostname);
    } catch {
      return false;
    }
  };

  // The one answer to "can this pane be shown?". What a check or the app itself said is dock-host.js's to set and clear.
  const knownFailure = (pane, frame) =>
    pane.dataset.dockPause ? 'paused' : insecure(frame.dataset.src) ? 'insecure' : window.HomePortDock?.refusal(pane) ?? null;

  // A server hint stays until the tab editor checks the app again, so an app that has since started allowing HomePort
  // would keep its card. A docked app that forgot HomePort is asked again for everybody, once per page. For co-admins (data-frame-recheck) the pane runs the same check once per page when it's first
  // opened (limited and audited like the editor's); an app that now allows HomePort loads as usual, and the server
  // drops the hint for everyone.
  const rechecked = new WeakSet();
  const loadAllowed = pane => {
    if (pane.dataset.state === 'failed' && (pane.dataset.reason === 'blocked' || pane.dataset.reason === 'forgotten')) {
      navigate(pane, false);
    }
  };
  // "allowed" (the hint is gone then), "blocked", "unknown", or null without an answer.
  const checkFraming = pane => fetch('/api/tabs/frame-check', {
    method: 'POST',
    credentials: 'same-origin',
    headers: { Accept: 'application/json', 'Content-Type': 'application/json' },
    body: JSON.stringify({ url: frameOf(pane).dataset.src, tabId: Number(pane.dataset.tabId) }),
  })
    .then(response => (response.ok ? response.json() : null))
    .then(body => {
      if (body?.verdict === 'allowed' && blockedStill(pane)) {
        window.HomePortDock.clearRefusal(pane);
      }
      return body?.verdict ?? null;
    })
    .catch(() => null);
  // Try again on a blocked app, for co-admins: does it still refuse? Then the card comes back.
  const checkAgain = pane => {
    const navigation = navigations.get(pane);
    navigation.check = checkFraming(pane).then(verdict => {
      if (verdict === 'blocked' && blockedStill(pane) && navigations.get(pane) === navigation && !navigation.hello) {
        fail(pane, 'blocked');
      }
    });
  };
  const recheckHint = pane => {
    if (window.HomePortDock?.refusal(pane) === 'forgotten') {
      if (!rechecked.has(pane)) {
        rechecked.add(pane);
        window.HomePortDock.recheck(pane);
      }
      return;
    }
    if (pane.dataset.frameRecheck !== 'true' || rechecked.has(pane)) {
      return;
    }
    rechecked.add(pane);
    checkFraming(pane).then(verdict => {
      if (verdict === 'allowed') {
        loadAllowed(pane);
      }
    });
  };

  // Only a page from this site can be looked into; one left blank didn't load.
  const leftBlank = frame => {
    try {
      return frame.contentDocument?.URL === 'about:blank';
    } catch {
      return false;
    }
  };

  // HomePort itself came back instead of an app: the tab's address is a page of HomePort's, or one it doesn't have.
  const showsHomePort = frame => {
    try {
      return !!frame.contentDocument?.querySelector('.hp-portal, .hp-admin');
    } catch {
      return false;
    }
  };

  // A docked app stays covered until it says which page it's on, for 1.5 seconds at most from its hello or its frame's
  // load, whichever came first, so neither the wrong theme nor its own menu flashes (protocol §7.6). Its hello proves
  // it loaded, so the usual loading timers stop.
  const revealDocked = (pane, navigation) => {
    navigation.coverSince ??= Date.now();
    stopWatch(pane);
    watches.set(pane, [setTimeout(() => {
      if (navigations.get(pane) === navigation && pane.dataset.state !== 'failed') {
        pane.dataset.state = 'loaded';
        // Any other app gets its bar when no hello comes.
        if (blockedStill(pane)) {
          offerHint(pane);
        }
      }
    }, Math.max(0, askGrace - (Date.now() - navigation.coverSince)))]);
  };

  const loaded = (pane, frame) => {
    const src = frame.getAttribute('src');
    if (!src || src === 'about:blank') {
      return;
    }
    const navigation = navigations.get(pane);
    if (navigation) {
      navigation.loadSeen = true;
    }
    stopWatch(pane);
    if (leftBlank(frame)) {
      fail(pane, 'blocked');
      return;
    }
    // Emptied, so the HomePort inside doesn't go on running (and loading its own tabs) behind the card.
    if (showsHomePort(frame)) {
      fail(pane, 'homeport');
      frame.src = 'about:blank';
      return;
    }
    // A failure stays: a late page from an app the server called down may well be the browser's error page. A page
    // from this site is real, and for another site's a fresh "up" from the server shows it after all.
    if (pane.dataset.state === 'failed') {
      if (pane.dataset.reason === 'down' && !crossOrigin(frame)) {
        pane.dataset.state = 'loaded';
      } else if (pane.dataset.reason === 'down' && pane.dataset.tabId) {
        // The server keeps answers for a while (5 seconds for a fresh question, 30 otherwise), so a "down" may be an
        // old one: it asks again once each of those has run out, then leaves it to Try again. An app that only answers
        // on a later question came back after this page arrived, which may have been the browser's error page, so it's
        // loaded again rather than shown.
        const stillDown = () => navigations.get(pane) === navigation && pane.dataset.state === 'failed' && pane.dataset.reason === 'down';
        const recheck = (waits, first) => {
          fresh.add(pane);
          askServer(pane).then(state => {
            if (!stillDown()) {
              return;
            }
            if ((state === 'up' || state === 'unknown') && !first) {
              // A pane with a known failure only got here through Try again, so it's loaded the same way.
              navigate(pane, knownFailure(pane, frame) !== null);
            } else if (state === 'up') {
              pane.dataset.state = 'loaded';
            } else if (state === 'unknown') {
              showUnknown(pane, frame);
            } else if (waits.length) {
              setTimeout(() => stillDown() && recheck(waits.slice(1), false), waits[0]);
            }
          });
        };
        recheck([6000, 31000], true);
      }
      return;
    }
    // A docked app needs no question to the server: its hello proves it loaded.
    if (pane.dataset.dockOrigin && pane.dataset.state !== 'loaded') {
      if (window.HomePortDock?.state(pane).location || !navigation) {
        pane.dataset.state = 'loaded';
        return;
      }
      revealDocked(pane, navigation);
      return;
    }
    // Later loads are the app's own navigation; a page from this site has already been looked into. A slow app the
    // server has called up and that got there in the end no longer needs the "Not loading?" bar.
    if (pane.dataset.state === 'loaded' || !pane.dataset.tabId || !crossOrigin(frame)) {
      if (navigation?.timedOut && ((navigation.answer === 'up' && !blockedStill(pane)) || !crossOrigin(frame))) {
        clearHint(pane);
      }
      pane.dataset.state = 'loaded';
      return;
    }
    // The first load of another site's page: it stays covered while the server is asked, but not for long. After a
    // timeout, a page the server hasn't called up gets the "Not loading?" bar, since it may be the browser's error page.
    // Without a usable answer of its own, it goes by what the timeout's question found.
    const doubtful = state => {
      const known = state ?? navigation?.answer;
      return known === 'unknown' || (coverLocal(pane, frame) && !known) || (navigation?.timedOut && known !== 'up') || blockedStill(pane);
    };
    const stillAsking = () => navigations.get(pane) === navigation && pane.dataset.state !== 'failed';
    watches.set(pane, [
      setTimeout(() => {
        if (stillAsking() && pane.dataset.state === 'pending') {
          pane.dataset.state = 'loading';
        }
      }, loadingDelay),
      setTimeout(() => {
        // A loopback app waits for the answer (it may be the browser's error page), but not for ever: once the grace
        // period is over it gets the local card, whose Try again and Show the page anyway still work.
        if (!stillAsking()) {
          return;
        }
        if (coverLocal(pane, frame)) {
          fail(pane, 'local');
        } else if (doubtful(null)) {
          showUnknown(pane, frame);
        } else {
          pane.dataset.state = 'loaded';
        }
      }, askGrace),
    ]);
    Promise.all([askServer(pane), navigation?.check]).then(([state]) => {
      if (!stillAsking()) {
        return;
      }
      if (state === 'down') {
        fail(pane, 'down');
      } else {
        stopWatch(pane);
        if (doubtful(state)) {
          showUnknown(pane, frame);
        } else {
          clearHint(pane);
          pane.dataset.state = 'loaded';
        }
      }
    });
  };

  // Loads (or reloads) a pane's app. "force" is Try again: it loads even what is known to fail, and asks the server
  // afresh. "anyway" shows the app whatever HomePort's own checks would say (still refusing, or down): they can be wrong.
  const navigate = (pane, force, anyway = false) => {
    const frame = frameOf(pane);
    if (pane.dataset.dockPause) {
      fail(pane, 'paused');
      return;
    }
    frame.dataset.loaded = 'true';
    // A docked app reloads at the page it was on, the one the address shows.
    const page = pane.dataset.dockOrigin && window.HomePortDock?.state(pane).location;
    if (page) {
      frame.dataset.src = pane.dataset.dockOrigin + page.path;
    }
    const failure = knownFailure(pane, frame);
    if (failure && !force) {
      fail(pane, failure);
      return;
    }
    if (force) {
      fresh.add(pane);
    }
    watch(pane);
    navigations.get(pane).anyway = anyway;
    if (failure === 'blocked' && !anyway && pane.dataset.frameRecheck === 'true') {
      checkAgain(pane);
    }
    if (frame.getAttribute('src') && frame.dataset.src.includes('#') && window.HomePortDock) {
      // The same address again would only jump to its # part.
      window.HomePortDock.loadAgain(frame, frame.dataset.src);
    } else {
      frame.src = frame.dataset.src;
    }
  };

  // timeout "reload": reload a tab every timeout-ms, counted from when its iframe first loads.
  const reloadTimers = new Map();
  const startReloadTimer = pane => {
    if (pane.dataset.timeout !== 'reload' || reloadTimers.has(pane)) {
      return;
    }
    reloadTimers.set(pane, setInterval(() => {
      const frame = frameOf(pane);
      if (frame && frame.dataset.loaded === 'true') {
        navigate(pane, false);
      }
    }, Number(pane.dataset.timeoutMs)));
  };

  const load = pane => {
    const frame = frameOf(pane);
    if (frame && frame.dataset.loaded !== 'true') {
      navigate(pane, false);
    }
    if (frame) {
      startReloadTimer(pane);
    }
  };

  const unload = pane => {
    const frame = frameOf(pane);
    if (frame && frame.dataset.loaded === 'true') {
      stopWatch(pane);
      clearHint(pane);
      navigations.set(pane, {});
      delete pane.dataset.state;
      frame.src = 'about:blank';
      frame.dataset.loaded = 'false';
    }
  };

  panes.forEach(pane => {
    const frame = frameOf(pane);
    if (!frame) {
      return;
    }
    frame.addEventListener('load', () => loaded(pane, frame));
    // The selected tab's iframe came with its address and may be loading (or done: frame-watch.js saw it).
    if (frame.dataset.loaded === 'true') {
      const failure = knownFailure(pane, frame);
      if (failure) {
        fail(pane, failure);
      } else if (frame.dataset.hpLoadSeen === 'true') {
        watch(pane);
        loaded(pane, frame);
      } else {
        watch(pane);
      }
    }
  });

  shell.addEventListener('click', event => {
    const target = event.target instanceof Element ? event.target : null;
    const pane = target?.closest('.hp-pane');
    // Only an app's pane: a homepage card's Retry is homepage.js's.
    if (!pane || !frameOf(pane)) {
      return;
    }
    if (target.closest('[data-hp-retry]')) {
      navigate(pane, true);
    } else if (target.closest('[data-hp-show-anyway]') && pane.dataset.reason === 'blocked') {
      // For this time only, and with the "Not loading?" bar: what HomePort knows about the app stays as it is.
      navigate(pane, true, true);
    } else if (target.closest('[data-hp-show-anyway]')) {
      if (pane.dataset.reason === 'local') {
        try {
          sessionStorage.setItem(localKey(pane), 'shown');
        } catch {
          // Without storage it's covered again next time.
        }
      }
      stopWatch(pane);
      navigations.set(pane, { touched: true });
      pane.dataset.state = 'loaded';
    } else if (target.closest('[data-hp-hint-close]')) {
      const navigation = navigations.get(pane);
      if (navigation) {
        navigation.touched = true;
        navigation.dismissed = true;
      }
      clearHint(pane);
      if (pane.dataset.dockOrigin) {
        window.HomePortDock?.leaveAlone(pane);
      }
      frameOf(pane).focus();
    }
  });

  // The header's reload button (header.js).
  document.addEventListener('hp:tabreload', () => {
    if (current && frameOf(current)) {
      navigate(current, true);
    }
  });

  // timeout "close": a tab left in the background for timeout-ms is closed (it loads again when next opened).
  const closeTimers = new Map();
  const startCloseTimer = pane => {
    if (pane.dataset.timeout !== 'close') {
      return;
    }
    clearTimeout(closeTimers.get(pane));
    closeTimers.set(pane, setTimeout(() => {
      if (pane !== current) {
        unload(pane);
      }
    }, Number(pane.dataset.timeoutMs)));
  };

  // Hash links (#Tab Name) match case-insensitively. An exact name wins, also when it belongs to a tab without a pane
  // (new window, admin), which then goes through /tab/<name>. Only after that may spaces come as %20, '_' or '-'.
  const visibleNames = new Set(JSON.parse(shell.dataset.hpNames || '[]').map(name => name.toLowerCase()));
  const findPane = name => {
    if (!name) {
      return null;
    }
    const wanted = name.toLowerCase();
    if (panes.has(wanted)) {
      return panes.get(wanted);
    }
    if (visibleNames.has(wanted)) {
      return null;
    }
    const loose = value => value.replace(/[\s_-]+/g, '');
    for (const [key, pane] of panes) {
      if (loose(key) === loose(wanted)) {
        return pane;
      }
    }
    return null;
  };

  // The open tab's category opens to show it, except on page load when the user closed that category themselves.
  let firstMark = true;
  const markLinks = name => {
    const keepClosed = firstMark && storeKey ? savedCategories() : {};
    firstMark = false;
    document.querySelectorAll('a[data-hp-tab]').forEach(link => {
      if (link.dataset.hpTab.toLowerCase() === (name || '').toLowerCase()) {
        link.setAttribute('aria-current', 'page');
        const category = link.closest('details.hp-category');
        if (category && keepClosed[category.dataset.hpCategory] !== false) {
          category.open = true;
        }
      } else {
        link.removeAttribute('aria-current');
      }
    });
  };

  const show = pane => {
    if (!pane) {
      return;
    }
    if (current && current !== pane) {
      current.hidden = true;
      startCloseTimer(current);
    }
    clearTimeout(closeTimers.get(pane));
    pane.hidden = false;
    load(pane);
    // Only when a pane is shown, not when it's preloaded out of sight.
    if (window.HomePortDock?.refusal(pane)) {
      recheckHint(pane);
    }
    current = pane;
    markLinks(pane.dataset.tab);
    setTitle(pane);
    setMenuOpen(false);
    document.dispatchEvent(new CustomEvent('hp:tabshown', { detail: { name: pane.dataset.tab, url: frameUrl(pane) } }));
  };

  // --- Docked apps (dock-host.js) ------------------------------------------------------------------------------------
  // The address shows the app's page (#SHIP/people), always by replacing the current entry: the frame's own navigation
  // already added one to the browser's history. The window title and Open in a new window follow the page too.
  const dockPage = pane => (pane.dataset.dockOrigin && window.HomePortDock?.state(pane).location) || null;
  // Where a pane's app opens outside its tab. A docked app is told so, or it may send the person straight back here.
  const outside = (pane, url) => (url && (pane.dataset.dockOrigin || pane.dataset.dockPause) && window.HomePortDock ? window.HomePortDock.standalone(url) : url);
  const frameUrl = pane => {
    const page = dockPage(pane);
    return outside(pane, page ? pane.dataset.dockOrigin + page.path : frameOf(pane)?.dataset.src ?? null);
  };
  const setTitle = pane => {
    const page = dockPage(pane);
    document.title = [page?.title, pane.dataset.tab, baseTitle].filter(Boolean).join(' \u00b7 ');
  };
  const tabHash = pane => '/#' + encodeURIComponent(pane.dataset.tab) + (dockPage(pane)?.path ?? '');

  // The pane's own "Open in a new window" links (FramePaneStatus.razor) follow the app's page too.
  const paneLinks = (pane, url) => pane.querySelectorAll('[data-hp-pane-newwindow]').forEach(link => {
    link.href = outside(pane, url);
  });

  const reportLocation = (pane, detail) => {
    frameOf(pane).dataset.src = pane.dataset.dockOrigin + detail.path;
    paneLinks(pane, frameOf(pane).dataset.src);
    if (pane.dataset.state === 'pending' || pane.dataset.state === 'loading') {
      stopWatch(pane);
      pane.dataset.state = 'loaded';
    }
    if (pane === current) {
      history.replaceState(history.state, '', tabHash(pane));
      setTitle(pane);
      document.querySelectorAll('[data-hp-tab-newwindow]').forEach(link => {
        link.href = frameUrl(pane);
      });
    }
  };

  // A docked app's page from the address: loaded with the pane when it hasn't loaded yet, otherwise asked for. Back
  // and Forward raise both popstate and hashchange, so the same page asked for within a second goes once.
  const asked = new WeakMap();
  const forgetAsked = pane => {
    const last = asked.get(pane);
    if (last) {
      clearTimeout(last.timer);
      asked.delete(pane);
    }
  };
  const openAt = (pane, path) => {
    const dock = window.HomePortDock;
    const frame = frameOf(pane);
    if (pane.dataset.dockPause) {
      return;
    }
    const clean = dock?.cleanPath(path, pane.dataset.dockOrigin);
    const last = asked.get(pane);
    if (!frame || clean === null || clean === undefined || (dockPage(pane)?.path === clean && (!last || last.path === clean)) ||
        (last?.path === clean && Date.now() - last.at < 1000)) {
      return;
    }
    paneLinks(pane, pane.dataset.dockOrigin + clean);
    if (frame.dataset.loaded === 'true') {
      if (dock.navigate(pane, clean)) {
        forgetAsked(pane);
        const next = { path: clean, at: Date.now(), timer: 0 };
        next.timer = setTimeout(() => {
          if (asked.get(pane) === next) {
            forgetAsked(pane);
            if (next.deferred) {
              reportLocation(pane, next.deferred);
            }
          }
        }, 4000);
        asked.set(pane, next);
      } else {
        forgetAsked(pane);
      }
    } else {
      frame.dataset.src = pane.dataset.dockOrigin + clean;
    }
  };

  document.addEventListener('hp:dock', event => {
    const { pane, kind } = event.detail;
    if (!pane || !frameOf(pane)) {
      return;
    }
    if (kind === 'location') {
      // Kept on the frame, so a pane that's closed after a while (timeout "close") opens again at the same page.
      const last = asked.get(pane);
      if (last && last.path !== event.detail.path && Date.now() - last.at < 4000) {
        last.deferred = event.detail;
        return;
      }
      forgetAsked(pane);
      reportLocation(pane, event.detail);
    } else if (kind === 'ready') {
      forgetAsked(pane);
      // Its hello proves it works: neither "Not loading?" nor the no-hello bar applies.
      clearHint(pane);
      // Said hello before its frame's load (a slow image, say): no need to wait for that load.
      const navigation = navigations.get(pane);
      if (navigation) {
        navigation.hello = true;
      }
      // The server may have called it down or blocked (it doesn't always see what the browser does): the hello says otherwise.
      if (navigation && pane.dataset.state === 'failed' && ['down', 'blocked', 'forgotten'].includes(pane.dataset.reason)) {
        delete pane.dataset.reason;
        pane.dataset.state = 'loading';
      }
      if (navigation && (pane.dataset.state === 'pending' || pane.dataset.state === 'loading')) {
        revealDocked(pane, navigation);
      }
    } else if (kind === 'nohello') {
      forgetAsked(pane);
      if (pane.dataset.state === 'loaded' && !pane.dataset.hint && !navigations.get(pane)?.dismissed) {
        pane.dataset.hint = 'dock';
      }
    } else if (kind === 'forgotten') {
      // What the frame shows is an error page. An app that can't be shown for another reason keeps that card.
      fail(pane, knownFailure(pane, frameOf(pane)));
    } else if (kind === 'known') {
      loadAllowed(pane);
    }
  });

  // A row in Ctrl+K for a page of a docked app (dock-ui.js): its tab, at that page.
  document.addEventListener('hp:dockopen', event => {
    const pane = findPane(event.detail?.tab);
    const path = pane?.dataset.dockOrigin ? window.HomePortDock?.cleanPath(event.detail.path, pane.dataset.dockOrigin) : null;
    if (!pane || path === null || path === undefined) {
      return;
    }
    openAt(pane, path);
    if (pane !== current) {
      history.pushState(null, '', '/#' + encodeURIComponent(pane.dataset.tab) + path);
    }
    show(pane);
  });

  const showFromLocation = () => {
    const { name, path } = hashTarget(value => panes.has(value.toLowerCase()) || visibleNames.has(value.toLowerCase()));
    const pane = findPane(name);
    if (name && !pane) {
      openOnServer(name, path);
      return;
    }
    const target = pane || panes.get((initialName || '').toLowerCase());
    if (target && path && target.dataset.dockOrigin) {
      openAt(target, path);
    }
    show(target);
  };

  document.querySelectorAll('a[data-hp-tab]').forEach(link => {
    link.addEventListener('click', event => {
      if (event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) {
        return;
      }
      const pane = findPane(link.dataset.hpTab);
      if (!pane) {
        return;
      }
      event.preventDefault();
      // A tab HomePort knows can't be shown inside it (a frame hint, or an http:// app in an https:// portal) opens in
      // its own window, since that's what the click asked for. Only from a click: never on start-up, a deep link or a
      // preload. Its pane keeps the card.
      const frame = frameOf(pane);
      if (frame && knownFailure(pane, frame)) {
        window.open(outside(pane, frame.dataset.src), '_blank', 'noopener');
      }
      if (pane !== current) {
        history.pushState(null, '', tabHash(pane));
      }
      show(pane);
    });
  });

  window.addEventListener('popstate', showFromLocation);
  window.addEventListener('hashchange', showFromLocation);

  showFromLocation();
  // A docked app that said where it is before this script ran: the address and title catch up now, unless the address
  // asks for another page.
  if (current && dockPage(current) && !hashTarget().path) {
    history.replaceState(history.state, '', tabHash(current));
    setTitle(current);
  }
  // A docked app that said hello before this script ran: uncovered as above.
  panes.forEach(pane => {
    const navigation = navigations.get(pane);
    if (!navigation || !window.HomePortDock?.state(pane).welcomed) {
      return;
    }
    navigation.hello = true;
    if (pane.dataset.state === 'pending' || pane.dataset.state === 'loading') {
      if (dockPage(pane)) {
        stopWatch(pane);
        pane.dataset.state = 'loaded';
      } else {
        revealDocked(pane, navigation);
      }
    }
  });
  panes.forEach(pane => {
    if (pane.dataset.preload === 'true') {
      load(pane);
      if (pane !== current) {
        startCloseTimer(pane);
      }
    }
  });
})();
