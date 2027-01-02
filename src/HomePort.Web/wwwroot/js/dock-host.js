// HomePort as a Dock host (the Dock spec, wire version 1): the message channel with docked apps. Loaded before
// the portal markup (PortalLayout) so an app that says hello early is still heard; panes are looked up when a message
// arrives. Plain JavaScript, no build step, and no string-to-code sinks or HTML: everything an app sends is checked
// (§6, §9) and handed on as plain data in "hp:dock" events, which dock-ui.js and portal.js draw with textContent only.
//
// Events (document), detail { tab, pane, kind, ... }:
//   ready     the app's handshake for this document succeeded (granted: [token...]).
//   location  { path, title }: the app's current page.          sections  { items: [{ id, label, path }], current }.
//   badge     { badge: { count?, tone, label, reason? } | null }.  results   { requestId, query, items: [{ kind, label, detail?, path }], late? }.
//   shortcut  Ctrl+K inside the app, while its frame has focus.  reset     a new document: forget sections and badge.
//   open      { path }: a card is about to open that page in the app's tab.
//   changed   { what, id }: a person or group changed in the app.
//   forgotten the app no longer knows HomePort (Dock/DockKnown.cs), after a nohello.  known  it does (again), it told the server.
//   nohello   no hello within 4 s of the frame's load (again after each try that fails, see "Trying again").
// API (window.HomePortDock): docked(pane), state(pane), granted(pane, token), navigate(pane, path), search(query),
//   refusal(pane), clearRefusal(pane), recheck(pane): see "What is known against showing it".
//   leaveAlone(pane), loadAgain(frame, url), dropQueued(), cancelSearch(), searchPanes(), searchLimits(pane), cleanPath(path, origin), cleanText(text, limit).
(() => {
  'use strict';

  if (window.HomePortDock) {
    return;
  }

  const VERSIONS = [1];
  const CAPABILITIES = ['theme', 'navigate', 'sections', 'badge', 'search', 'shortcuts', 'changes'];
  // What applies in a surface frame (§8.3): its own messages, the theme and dock:changed.
  const SURFACE_CAPABILITIES = ['theme', 'surfaces', 'changes'];
  const NEEDS = {
    'dock:location': 'navigate', 'dock:sections': 'sections', 'dock:badge': 'badge', 'dock:results': 'search', 'dock:shortcut': 'shortcuts',
    'dock:resize': 'surfaces', 'dock:open': 'surfaces', 'dock:dialog': 'surfaces', 'dock:changed': 'changes',
  };
  const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
  const SURFACE_MAX_HEIGHT = 4000;
  // How long a document may keep HomePort's buttons under its card dimmed, all its boxes together (dock:dialog).
  const ASKING_MS = 5 * 60 * 1000;
  const TOKEN = /^[a-z0-9][a-z0-9._-]{0,63}$/;
  const REQUEST_ID = /^[A-Za-z0-9_-]{1,32}$/;
  const TONES = ['info', 'warning', 'danger'];
  const MAX_BYTES = 16 * 1024;
  const NO_HELLO_MS = 4000;
  // A card says hello before it has anything to show, and then reports how tall it is. From DRAWN_PX on that's something to
  // read; a smaller one, such as a line that says no, is shown after DRAWN_MS. That's long enough for an app whose session
  // ended: it first offers to sign in, renews by itself and loads again, and until then HomePort's words stay.
  const DRAWN_PX = 120;
  const DRAWN_MS = 4500;
  // The same for a card that was there already and is told about somebody else: it has had its time to sign in.
  const REDRAWN_MS = 2500;
  // Apps draw in steps (a placeholder, then the real thing): shown once the height has stood still this long.
  const SETTLED_MS = 80;
  // Its height is its real one once it has stood still this long. Until then the page keeps the room it held for the card.
  const AT_REST_MS = 2000;
  // Trying again: the waits before each try, how long a frame may take to load anything at all (an app that's only slow
  // must not be broken off), and the least time between two tries that the window's focus or the network brings on.
  const RETRY_WAITS = [5000, 10000, 20000, 40000];
  const NO_LOAD_MS = 60000;
  // A card's connection that hangs is told like an app that says nothing: after this long that it isn't answering, and that
  // it didn't once the tries of a silent one would be over. Only the words: the frame goes on loading, and still counts.
  const SLOW_MS = 8000;
  const ROUND_MS = 95000;
  // When the page says what a card is waiting for (app.css, hp-dock-late).
  const WAITING_MS = 1000;
  const RETRY_GAP_MS = 5000;
  // Somebody typing in HomePort: no try until they've stopped for this long, and what was typed this recently shows that a
  // frame took the focus and wasn't clicked into.
  const TYPING_MS = 10000;
  const JUST_TYPED_MS = 1500;
  const encoder = new TextEncoder();

  // --- Values (§6, §9) -------------------------------------------------------------------------------------------
  // Tab, LF and CR become a space; other control characters, bidi overrides and isolates, and zero-width characters go;
  // whitespace collapses. Null when nothing is left or it's longer than the limit (in characters, as [...text] counts them).
  const REMOVED = /[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f-\u009f\u202a-\u202e\u2066-\u2069\u200b-\u200f\ufeff]/g;
  const cleanText = (value, limit) => {
    if (typeof value !== 'string') {
      return null;
    }
    const text = value.replace(REMOVED, '').replace(/\s+/g, ' ').trim();
    return text && [...text].length <= limit ? text : null;
  };

  // Apps end their titles with their own name ("Overview \u00b7 Rigging"), and HomePort writes it next to the title already: the
  // title without it, or null when that's all there was. names: what HomePort calls the app, and what it calls itself.
  const withoutAppName = (title, names) => {
    const fold = text => text.toLocaleLowerCase();
    const own = names.filter(Boolean).map(fold);
    if (!title || own.includes(fold(title))) {
      return null;
    }
    const end = /^(.*\S)\s+[\u00b7|\u2022\u2013\u2014-]\s+(\S.*)$/u;
    const parts = end.exec(title);
    return parts && own.includes(fold(parts[2])) ? withoutAppName(parts[1], names) : title;
  };

  // A path on the app's own origin: the resolved path and query, without the fragment, or null.
  const cleanPath = (path, origin) => {
    if (typeof path !== 'string' || path.length < 1 || path.length > 2048 || path[0] !== '/' || path[1] === '/' || path[1] === '\\') {
      return null;
    }
    for (let i = 0; i < path.length; i++) {
      const code = path.charCodeAt(i);
      if (code <= 0x20 || code === 0x7f || code === 0x5c) {
        return null;
      }
    }
    let url;
    try {
      url = new URL(path, origin);
    } catch {
      return null;
    }
    return url.origin === origin && !url.pathname.startsWith('//') ? url.pathname + url.search : null;
  };

  const isToken = value => typeof value === 'string' && TOKEN.test(value);
  const plain = value => value !== null && typeof value === 'object' && !Array.isArray(value);
  const tokens = list => (list || '').split(' ').filter(isToken);
  const validSubject = (kind, id) => {
    if (typeof id !== 'string') return false;
    if (kind === 'user' || kind === 'group') return GUID.test(id);
    if (kind === 'container') return /^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,127}$/.test(id);
    if (kind === 'project') return isToken(id);
    if (kind !== 'hostname' || id.length > 253 || !id.includes('.') || id !== id.toLowerCase() || id.endsWith('.')) return false;
    const labels = id.split('.');
    return !/^\d+$/.test(labels.at(-1)) && labels.every(label => /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(label));
  };

  // --- Rates (§6): a bucket refills `rate` a second up to `burst`; over the limit, messages are dropped. ----------
  const bucket = (rate, burst) => ({ rate, burst, level: burst, at: performance.now() });
  const take = b => {
    const now = performance.now();
    b.level = Math.min(b.burst, b.level + ((now - b.at) / 1000) * b.rate);
    b.at = now;
    if (b.level < 1) {
      return false;
    }
    b.level -= 1;
    return true;
  };

  // --- Panes ------------------------------------------------------------------------------------------------------
  const states = new WeakMap();
  // A search waiting for the one in flight, per pane.
  const queued = new WeakMap();
  // A docked tab's pane, or a surface's box on another HomePort page (§8.3, DockSurfaceFrame.razor): each with its own
  // frame, handshake and state. "pane" below means either.
  const panes = () => [...document.querySelectorAll('.hp-pane[data-dock-origin]')].filter(pane => !pane.dataset.dockPause);
  const surfaces = () => [...document.querySelectorAll('.hp-dock-surface[data-dock-origin]')];
  const hosts = () => [...panes(), ...surfaces()];
  const isSurface = pane => pane.classList.contains('hp-dock-surface');
  const frameOf = pane => pane.querySelector(isSurface(pane) ? 'iframe.hp-dock-surface-frame' : 'iframe.hp-frame');
  const state = pane => {
    let s = states.get(pane);
    if (!s) {
      s = {
        origin: pane.dataset.dockOrigin,
        allowed: tokens(pane.dataset.dockGrants).filter(token => (isSurface(pane) ? SURFACE_CAPABILITIES : CAPABILITIES).includes(token)),
        version: 0,
        granted: [],
        welcomed: false,
        loads: 0,
        // Hellos since the frame's last load event.
        hellos: 0,
        all: bucket(20, 40),
        badgeRate: bucket(1, 1),
        locationRate: bucket(10, 10),
        shortcutRate: bucket(2, 2),
        navigateRate: bucket(4, 4),
        searchRate: bucket(4, 4),
        resizeRate: bucket(10, 10),
        changedRate: bucket(2, 2),
        dialogRate: bucket(2, 2),
        // What the app last said about its boxes, since when the buttons are dimmed, and how long they may still be.
        asking: { open: false, since: null, left: ASKING_MS, timer: 0 },
        location: null,
        // The last sections and badge, for scripts that start after the app sent them (dock-ui.js).
        sections: null,
        badge: null,
        // What the app calls itself (its hello).
        name: null,
        search: null,
        noHello: 0,
        drawing: 0,
        resting: 0,
        height: 0,
        // Try again had the focus: the card gets it once it's there to see.
        focusNext: false,
        noLoad: 0,
        // A card's frame that hasn't loaded anything yet, whether that's for longer than SLOW_MS, and the end of its tries.
        slow: 0,
        isSlow: false,
        round: 0,
        // Saying what a card is waiting for, once for each start.
        waiting: 0,
        saysWaiting: false,
        // The card got small while the other line stood there: that changes once it stays small.
        shrinking: 0,
        // Trying again: null, or { tries, timer, due, over, loading, at, since, late }; late once ROUND_MS are over.
        retry: null,
        // Counts the times somebody gave the frame an address, so an answer about an earlier one is dropped.
        starts: 0,
        // Since the frame got its address: it said hello, or somebody clicked into it.
        spoke: false,
        touched: false,
        // The frame shows what a try loaded, and nobody has gone into it yet.
        byItself: false,
        // The address loadAgain just gave the frame for a try, so it isn't taken for a new start.
        ownSrc: null,
      };
      states.set(pane, s);
    }
    return s;
  };
  const paneFor = source => hosts().find(pane => frameOf(pane)?.contentWindow === source) || null;
  const grantedTo = (pane, capability) => {
    const s = state(pane);
    return s.welcomed && s.granted.includes(capability);
  };

  const emit = (pane, kind, detail) => {
    if (kind === 'reset') {
      const s = state(pane);
      s.sections = null;
      s.badge = null;
      // A search asked of the last page is never sent on, or answered by, the next one.
      clearTimeout(s.search?.timer);
      s.search = null;
      queued.delete(pane);
    }
    document.dispatchEvent(new CustomEvent('hp:dock', { detail: { tab: pane.dataset.tab, pane, kind, ...detail } }));
  };

  // Never "*": a frame that went to another origin just stops receiving.
  const post = (pane, message) => {
    const s = state(pane);
    frameOf(pane)?.contentWindow?.postMessage({ dock: s.version || VERSIONS[VERSIONS.length - 1], ...message }, s.origin);
  };

  // The theme as people see it: their choice, or the system's when they chose System.
  const themeMode = () => {
    // header.js writes the choice on the root element at once; an admin page's own copy follows a render later.
    const chosen = document.documentElement.dataset.theme || document.querySelector('.hp-portal, .hp-admin')?.dataset.theme;
    if (chosen === 'light' || chosen === 'dark') {
      return chosen;
    }
    return window.matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light';
  };

  // HomePort's accent (--hp-blue, which custom CSS may change) as the protocol's #rrggbb (§8.1), or nothing.
  const accent = () => {
    const value = getComputedStyle(document.documentElement).getPropertyValue('--hp-blue').trim().toLowerCase();
    const short = /^#([0-9a-f])([0-9a-f])([0-9a-f])$/.exec(value);
    const color = short ? `#${short[1]}${short[1]}${short[2]}${short[2]}${short[3]}${short[3]}` : value;
    return /^#[0-9a-f]{6}$/.test(color) ? color : null;
  };

  // What dock:theme and the welcome's theme carry: the mode, and the accent when there is one.
  const theme = (mode = themeMode()) => {
    const color = accent();
    return color ? { mode, accent: color } : { mode };
  };

  // --- Handshake (§7) ---------------------------------------------------------------------------------------------
  const hello = (pane, data) => {
    const s = state(pane);
    const versions = data.supportedVersions;
    const app = data.app;
    const offered = data.capabilities;
    if (!Array.isArray(versions) || versions.length < 1 || versions.length > 8 || !versions.every(Number.isInteger) ||
        !plain(app) || !isToken(app.id) || typeof app.name !== 'string' || (app.version !== undefined && typeof app.version !== 'string') ||
        !Array.isArray(offered) || offered.length > 16 || !offered.every(value => typeof value === 'string')) {
      return;
    }
    const common = versions.filter(version => VERSIONS.includes(version));
    if (common.length === 0) {
      return;
    }
    // At most five between two loads (a document repeats its hello only until the welcome arrives).
    if (++s.hellos > 5) {
      return;
    }
    s.spoke = true;
    setAway(pane, false);
    forgetTries(pane);
    forgetAsking(pane);
    // The app itself says it works. The server asks it too before it drops what it kept.
    if (refusal(pane)) {
      clearRefusal(pane);
      questions.delete(pane.dataset.tabId);
      askKnown(pane.dataset.tabId);
    }
    s.version = Math.max(...common);
    s.name = cleanText(app.name, 120);
    s.granted = s.allowed.filter(token => offered.includes(token));
    // Every hello may be a new document (it can come before or after its own load), so the tab forgets the last one's
    // page, sections and badge; the app sends them again after each welcome (§7.4, §7.7).
    s.welcomed = true;
    s.location = null;
    // The new page's first badge always gets through (the limit is for changes within a page).
    s.badgeRate = bucket(1, 1);
    emit(pane, 'reset', {});
    const welcome = { type: 'dock:welcome', version: s.version, host: { name: 'HomePort' }, granted: [...s.granted] };
    // The tab's own path on HomePort, and a template for one of the app's pages in it, so the app can send someone who
    // opened it directly back here (Dock 1.3, §9.1). Paths, never URLs: the app already knows our origin. Left out,
    // never shortened, when it wouldn't pass the rules there: a tab named "." or ".." would open another page, a
    // backslash or control character isn't allowed even encoded, and nothing over 256 characters.
    const tab = pane.dataset.tab;
    if (!isSurface(pane) && tab && !/^\.\.?$|[\\\u0000-\u001f\u007f]/.test(tab)) {
      const link = `/tab/${encodeURIComponent(tab)}`;
      if (link.length <= 256) {
        welcome.host.tab = link;
        if (`${link}?at={path}`.length <= 256) {
          welcome.host.tabPath = `${link}?at={path}`;
        }
      }
    }
    if (s.granted.includes('theme')) {
      welcome.theme = theme();
    }
    post(pane, welcome);
    if (isSurface(pane)) {
      reveal(pane);
      s.signedInBy = performance.now() + DRAWN_MS;
      expectDrawing(pane);
      sendContext(pane);
    }
    emit(pane, 'ready', { granted: [...s.granted] });
  };

  // Until then the page shows what HomePort knows in the card's place (DockSurfaceFrame's Meanwhile).
  const drawn = pane => {
    clearTimeout(state(pane).drawing);
    pane.dataset.drawn = '';
    expectRest(pane);
    const s = state(pane);
    stopWaiting(pane);
    if (s.focusNext && (!document.activeElement || document.activeElement === document.body)) {
      frameOf(pane).focus({ preventScroll: true });
    }
    s.focusNext = false;
  };
  // Growing is followed at once. The room that was held only goes once the card has come to rest, so what's below it moves
  // at most once, and a card that really is short leaves no hole.
  const expectRest = pane => {
    clearTimeout(state(pane).resting);
    state(pane).resting = setTimeout(() => {
      pane.dataset.rested = '';
      remember(pane);
    }, AT_REST_MS);
  };
  // HomePort's own words stand in its place: it's ready but hasn't drawn anything, or a new page is on its way.
  const isCovered = pane => (pane.dataset.drawn === undefined || pane.dataset.state !== 'ready') && pane.querySelector('.hp-dock-meanwhile') !== null;
  // How tall the cards on the account pages were in this browser: next time the page keeps that much room from the start,
  // so what's below doesn't move. (dock-host.js runs before the page is drawn.) Only the height, for these two names.
  const REMEMBERED = ['account.profile', 'account.security'];
  const heightKey = surface => `hp-dock-height:${surface}`;
  const shorterKey = surface => `hp-dock-shorter:${surface}`;
  const ABOUT_PX = 40;
  const remember = pane => {
    const surface = pane.dataset.dockSurface;
    const { height: drawnHeight, touched } = state(pane);
    // Somebody who clicked into it may have a sign-in or a confirmation open, which isn't how it starts next time.
    if (REMEMBERED.includes(surface) && drawnHeight >= DRAWN_PX && !touched) {
      const height = Math.min(drawnHeight, SURFACE_MAX_HEIGHT);
      try {
        // Much shorter than last time may just be an error, so that counts when it's the same twice.
        const [last, shorter] = [heightKey(surface), shorterKey(surface)].map(key => Number(localStorage.getItem(key)));
        if (height < last - ABOUT_PX && Math.abs(height - shorter) > ABOUT_PX) {
          localStorage.setItem(shorterKey(surface), String(height));
        } else {
          localStorage.setItem(heightKey(surface), String(height));
          localStorage.removeItem(shorterKey(surface));
        }
      } catch {
        // Without storage the page keeps its usual room.
      }
    }
  };
  REMEMBERED.forEach(surface => {
    try {
      const height = Number(localStorage.getItem(heightKey(surface)));
      if (Number.isInteger(height) && height >= DRAWN_PX && height <= SURFACE_MAX_HEIGHT) {
        document.documentElement.style.setProperty(`--hp-${surface.replace('.', '-')}-height`, `${height}px`);
      }
    } catch {
      // As above.
    }
  });
  // An app that no longer knows HomePort has no card to keep room for. That's remembered as well, so from the next page on
  // nothing jumps when it turns out again. Once the app says hello, the room is back. Per app, with the pairing it was
  // (data-dock-paired): Profile and Security can come from different ones, and one that's paired again starts anew.
  const AWAY = 'hp-dock-away';
  const AWAY_MAX = 8;
  const awayApps = () => {
    try {
      const saved = JSON.parse(localStorage.getItem(AWAY));
      return Array.isArray(saved) ? saved.filter(app => typeof app?.origin === 'string') : [];
    } catch {
      return [];
    }
  };
  const setAway = (pane, isAway) => {
    if (!REMEMBERED.includes(pane.dataset.dockSurface)) {
      return;
    }
    pane.toggleAttribute('data-dock-away', isAway);
    const { dockOrigin: origin, dockPaired: paired = '' } = pane.dataset;
    const apps = awayApps().filter(app => app.origin !== origin);
    if (isAway) {
      apps.unshift({ origin, paired });
    }
    try {
      if (apps.length > 0) {
        localStorage.setItem(AWAY, JSON.stringify(apps.slice(0, AWAY_MAX)));
      } else {
        localStorage.removeItem(AWAY);
      }
    } catch {
      // As above.
    }
  };
  const wasAway = pane => REMEMBERED.includes(pane.dataset.dockSurface) &&
    awayApps().some(app => app.origin === pane.dataset.dockOrigin && app.paired === (pane.dataset.dockPaired ?? ''));
  const expectDrawing = (pane, wait = DRAWN_MS) => {
    const s = state(pane);
    clearTimeout(s.drawing);
    clearTimeout(s.resting);
    stopShrinking(s);
    // The app's next page while HomePort's words stand there (SHIP may show two in a row for signing in): they stay until it
    // says how tall it is, so nobody hears them twice.
    if (pane.dataset.drawn !== undefined || (!s.saysWaiting && !s.waiting)) {
      setSmall(pane, false);
    }
    delete pane.dataset.drawn;
    delete pane.dataset.rested;
    s.height = 0;
    s.drawnBy = performance.now() + wait;
    s.settling = false;
    s.drawing = setTimeout(() => drawn(pane), wait);
    waitAgain(pane);
  };
  // HomePort's words are back, after a card that was drawn or that gave no answer: they're said again, unless they are
  // already or that second is still running.
  const waitAgain = pane => {
    if (isCovered(pane) && !state(pane).saysWaiting && !state(pane).waiting) {
      expectWaiting(pane);
    }
  };

  // The kinds only one surface takes (§8.3).
  const OWN_SURFACE = { user: 'admin.user', group: 'admin.group' };

  // A surface's context (§8.1): its name and only a complete subject kind the surface takes. Sent after each
  // welcome and whenever data-dock-subject changes; no answer comes back.
  const sendContext = pane => {
    if (!isSurface(pane) || !grantedTo(pane, 'surfaces')) {
      return;
    }
    const surface = pane.dataset.dockSurface;
    const subject = pane.dataset.dockSubject;
    if (!isToken(surface)) {
      return;
    }
    const context = { type: 'dock:context', surface };
    const kind = pane.dataset.dockSubjectKind || Object.keys(OWN_SURFACE).find(own => OWN_SURFACE[own] === surface) || '';
    const kinds = tokens(pane.dataset.dockSubjects);
    if (subject && (Object.hasOwn(OWN_SURFACE, kind) ? surface === OWN_SURFACE[kind] : kinds.includes(kind)) && validSubject(kind, subject)) {
      context.subject = { kind, id: subject };
    }
    post(pane, context);
  };
  if (typeof MutationObserver === 'function') {
    // A tab or card that's drawn, and a frame that gets an address: from then on something should load.
    new MutationObserver(changes => {
      if (changes.some(change => change.addedNodes.length > 0)) {
        hosts().filter(pane => !states.has(pane)).forEach(pane => {
          if (wasAway(pane)) {
            pane.toggleAttribute('data-dock-away', true);
          }
          started(pane);
        });
      }
      changes.forEach(change => {
        const frame = change.type === 'attributes' && change.target instanceof HTMLIFrameElement ? change.target : null;
        const pane = frame && hosts().find(host => frameOf(host) === frame);
        if (pane) {
          started(pane);
        }
      });
    }).observe(document.documentElement, { subtree: true, childList: true, attributes: true, attributeFilter: ['src'] });
    new MutationObserver(changes => {
      // The subject and its kind often change together: the app is told once.
      const changed = new Set(changes.map(change => change.target instanceof Element && change.target.closest('.hp-dock-surface[data-dock-origin]')));
      changed.forEach(pane => {
        if (pane && states.has(pane)) {
          if (grantedTo(pane, 'surfaces')) {
            expectDrawing(pane, Math.max(REDRAWN_MS, state(pane).signedInBy - performance.now()));
          }
          sendContext(pane);
          // The window of a card that was loaded in advance opens now.
          if (pane.dataset.dockSubject && pane.dataset.state !== 'nohello' && !state(pane).saysWaiting) {
            expectWaiting(pane);
          }
          // A card that was loaded in advance and got no answer: now somebody wants it. One whose app no longer knows
          // HomePort says so already, and waits for Try again.
          if (pane.dataset.dockSubject && state(pane).retry && !isForgotten(pane)) {
            askAgain(pane, state(pane).noLoad !== 0);
          }
        }
      });
    }).observe(document.documentElement, { subtree: true, attributes: true, attributeFilter: ['data-dock-subject', 'data-dock-subject-kind'] });
  }

  // dock:dialog (§8.2): the card asks something, such as "Confirm it's you", so HomePort's own buttons under it
  // ([data-dock-actions] beside it) step back. Only their look changes: they work, and a click on one brings them back.
  // The mark is on the card itself, so it goes with it when the card closes. Nothing is answered or sent on.
  const undim = pane => {
    const { asking } = state(pane);
    clearTimeout(asking.timer);
    if (asking.since !== null) {
      asking.left -= performance.now() - asking.since;
      asking.since = null;
    }
    pane.removeAttribute('data-dock-asking');
  };
  const dim = pane => {
    const { asking } = state(pane);
    if (asking.left <= 0) {
      return;
    }
    asking.since = performance.now();
    asking.timer = setTimeout(() => {
      undim(pane);
      asking.left = 0;
    }, asking.left);
    pane.toggleAttribute('data-dock-asking', true);
  };
  // A new document, or a new welcome: nothing is open yet, and its time starts over.
  const forgetAsking = pane => {
    undim(pane);
    Object.assign(state(pane).asking, { open: false, left: ASKING_MS });
  };
  document.addEventListener('click', event => {
    const actions = event.target instanceof Element && event.target.closest('button, a')?.closest('[data-dock-actions]');
    if (actions) {
      surfaces().filter(pane => pane.parentElement === actions.parentElement).forEach(undim);
    }
  }, true);

  // dock:open (§8.2): the app's docked tab, at that page. Two a second for each app.
  const openRates = new Map();

  // --- App to host (§8.2) -----------------------------------------------------------------------------------------
  const handlers = {
    'dock:location': (pane, data, s) => {
      if (data.title !== undefined && typeof data.title !== 'string') {
        return;
      }
      const path = cleanPath(data.path, s.origin);
      if (path === null || !take(s.locationRate)) {
        return;
      }
      s.location = { path, title: withoutAppName(cleanText(data.title, 120), [cleanText(pane.dataset.tab, 120), s.name]) };
      emit(pane, 'location', { ...s.location });
    },
    'dock:sections': (pane, data, s) => {
      if (!Array.isArray(data.items) || data.items.length > 8 ||
          !data.items.every(item => plain(item) && typeof item.id === 'string' && typeof item.label === 'string' && typeof item.path === 'string') ||
          (data.current !== null && data.current !== undefined && typeof data.current !== 'string')) {
        return;
      }
      const items = [];
      for (const item of data.items) {
        const label = cleanText(item.label, 40);
        const path = cleanPath(item.path, s.origin);
        if (isToken(item.id) && label && path !== null) {
          items.push({ id: item.id, label, path });
        }
      }
      const current = items.some(item => item.id === data.current) ? data.current : null;
      s.sections = { items, current };
      emit(pane, 'sections', { items, current });
    },
    'dock:badge': (pane, data, s) => {
      const badge = data.badge;
      if (badge !== null && !plain(badge)) {
        return;
      }
      if (badge !== null && ((badge.count !== undefined && (!Number.isInteger(badge.count) || badge.count < 0 || badge.count > 999)) ||
          !TONES.includes(badge.tone) || (badge.reason !== undefined && !isToken(badge.reason)))) {
        return;
      }
      const label = badge === null ? null : cleanText(badge.label, 60);
      if ((badge !== null && !label) || !take(s.badgeRate)) {
        return;
      }
      s.badge = badge === null ? null : { count: badge.count, tone: badge.tone, label, reason: badge.reason };
      emit(pane, 'badge', { badge: s.badge });
    },
    'dock:results': (pane, data, s) => {
      const pending = s.search;
      if (!pending || data.requestId !== pending.requestId || !Array.isArray(data.items) || data.items.length > pending.max ||
          !data.items.every(item => plain(item) && typeof item.kind === 'string' && typeof item.label === 'string' &&
            typeof item.path === 'string' && (item.detail === undefined || typeof item.detail === 'string'))) {
        return;
      }
      clearTimeout(pending.timer);
      s.search = null;
      const items = [];
      for (const item of data.items) {
        const label = cleanText(item.label, 40);
        const detail = item.detail === undefined ? null : cleanText(item.detail, 80);
        const path = cleanPath(item.path, s.origin);
        // Navigation only: "action" is reserved and never shown.
        if (isToken(item.kind) && item.kind !== 'action' && label && path !== null && (item.detail === undefined || detail)) {
          items.push({ kind: item.kind, label, detail, path });
        }
      }
      emit(pane, 'results', { requestId: data.requestId, query: pending.query, items });
      sendQueued(pane);
    },
    // Height only, within the surface's minHeight and HomePort's own maximum; never width or position.
    'dock:resize': (pane, data, s) => {
      if (!Number.isInteger(data.height) || data.height < 0 || data.height > 100000 || !take(s.resizeRate)) {
        return;
      }
      const min = Number.parseInt(pane.dataset.dockMinHeight, 10) || 0;
      const frame = frameOf(pane);
      if (frame) {
        frame.style.height = `${Math.min(Math.max(data.height, min), SURFACE_MAX_HEIGHT)}px`;
      }
      const changed = s.height !== data.height;
      s.height = data.height;
      if (changed && pane.dataset.drawn !== undefined) {
        expectRest(pane);
      }
      if (data.height >= DRAWN_PX && pane.dataset.drawn === undefined) {
        clearTimeout(s.drawing);
        stopShrinking(s);
        s.drawing = setTimeout(() => drawn(pane), SETTLED_MS);
        s.settling = true;
      } else if (pane.dataset.drawn === undefined) {
        // Small, or small again: that's SHIP's page for signing in, or a line that says no. It waits for what's left.
        if (s.settling) {
          s.settling = false;
          clearTimeout(s.drawing);
          s.drawing = setTimeout(() => drawn(pane), Math.max(0, s.drawnBy - performance.now()));
        }
        if (!s.saysWaiting) {
          setSmall(pane, true);
        } else if (pane.dataset.small === undefined && !s.shrinking) {
          s.shrinking = setTimeout(() => {
            s.shrinking = 0;
            setSmall(pane, true);
          }, SETTLED_MS);
        }
      }
    },
    'dock:open': (pane, data, s) => {
      const path = cleanPath(data.path, s.origin);
      if (!openRates.has(s.origin)) {
        openRates.set(s.origin, bucket(2, 2));
      }
      if (path === null || !pane.dataset.tab || !take(openRates.get(s.origin))) {
        return;
      }
      emit(pane, 'open', { path });
      const back = pane.dataset.dockBack ? `&back=${encodeURIComponent(pane.dataset.dockBack)}` : '';
      window.location.assign(`/tab/${encodeURIComponent(pane.dataset.tab)}?at=${encodeURIComponent(path)}${back}`);
    },
    'dock:dialog': (pane, data, s) => {
      if (typeof data.open !== 'boolean' || !take(s.dialogRate) || data.open === s.asking.open) {
        return;
      }
      s.asking.open = data.open;
      (data.open ? dim : undim)(pane);
    },
    // A hint that a person or group changed (§8.2). The fields are strict here, unlike everywhere else, and go no further:
    // HomePort's server only hears which app it was, and reads that app itself.
    'dock:changed': (pane, data, s) => {
      if (Object.keys(data).length !== 4 || (data.kind !== 'user' && data.kind !== 'group') || typeof data.id !== 'string' || !GUID.test(data.id) ||
          !take(s.changedRate)) {
        return;
      }
      emit(pane, 'changed', { what: data.kind, id: data.id });
      fetch('/api/dock/changed', {
        method: 'POST', credentials: 'same-origin', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ app: s.origin }),
      }).catch(() => {});
    },
    'dock:shortcut': (pane, data, s) => {
      // Only while that frame has focus: an app in the background can't open the palette.
      if (data.name === 'search' && document.activeElement === frameOf(pane) && take(s.shortcutRate)) {
        emit(pane, 'shortcut', {});
      }
    },
  };

  const size = data => {
    try {
      return encoder.encode(JSON.stringify(data)).length;
    } catch {
      return Infinity;
    }
  };

  window.addEventListener('message', event => {
    // Exactly the docked frame's window and exactly its origin: nested frames, other tabs and "null" never match.
    const pane = paneFor(event.source);
    if (!pane) {
      return;
    }
    const s = state(pane);
    const data = event.data;
    if (!s.origin || event.origin === 'null' || event.origin !== s.origin || !plain(data) || !take(s.all) ||
        !Number.isInteger(data.dock) || typeof data.type !== 'string' || !data.type.startsWith('dock:') || size(data) > MAX_BYTES) {
      return;
    }
    if (data.type === 'dock:hello') {
      if (VERSIONS.includes(data.dock)) {
        hello(pane, data);
      }
      return;
    }
    const needs = NEEDS[data.type];
    // Surface messages come only from surface frames, and a surface frame sends nothing else (§8.3) but dock:changed.
    if (!needs || !s.welcomed || data.dock !== s.version || !s.granted.includes(needs) || (needs !== 'changes' && (needs === 'surfaces') !== isSurface(pane))) {
      return;
    }
    handlers[data.type](pane, data, s);
  });

  // --- What is known against showing it ---------------------------------------------------------------------------
  // One mark, data-frame-hint, for a tab's pane and a card: "blocked" (the server's, from a frame check) or "forgotten"
  // (the app no longer knows HomePort; the server's, or setForgotten's). It stays through reloads, closing the tab, and
  // Try again, until clearRefusal: the app says hello, or a check finds it's fine. Everything else, portal.js too, only
  // asks refusal().
  const refusal = pane => pane.dataset.frameHint || null;
  const isForgotten = pane => refusal(pane) === 'forgotten';
  const setForgotten = pane => {
    pane.dataset.frameHint = 'forgotten';
    setAway(pane, true);
    giveUp(pane);
    emit(pane, 'forgotten', {});
  };
  const clearRefusal = pane => {
    delete pane.dataset.frameHint;
  };

  // --- Trying again -----------------------------------------------------------------------------------------------
  // An app that restarts answers nobody for a moment, and the frame keeps whatever came instead. A few tries, further
  // and further apart, load it again: only while the page is looked at, sooner when somebody comes back to it or the
  // network does. Why there was no hello can't be told from here (down, or it refuses to be framed), so nothing says why.
  // A tab's app that has said hello, or that somebody clicked into, is never loaded again by itself: it may hold something
  // they typed, or be a page they went to. A card's frame is hidden until its hello, so there is nothing to lose there.
  const say = (pane, trying) => {
    pane.toggleAttribute('data-dock-trying', trying);
    if (isSurface(pane)) {
      pane.dataset.state = 'nohello';
      setSays(pane, false);
      const said = pane.querySelector('[data-dock-said]');
      const text = trying ? said?.dataset.trying : isForgotten(pane) ? said?.dataset.forgotten : said?.dataset.gaveUp;
      // Only a change is written, so a screen reader hears it once and not at every try.
      if (said && said.textContent !== text) {
        said.textContent = text;
      }
    }
  };

  const forgetTries = pane => {
    const s = state(pane);
    clearTimeout(s.retry?.timer);
    clearTimeout(s.round);
    s.round = 0;
    stopLoad(s);
    s.retry = null;
    pane.removeAttribute('data-dock-trying');
  };

  const reveal = pane => {
    const said = pane.querySelector('[data-dock-said]');
    // The button that had the focus goes, so the card that takes its place gets it.
    const focused = said?.parentElement.contains(document.activeElement);
    pane.dataset.state = 'ready';
    // While HomePort's own words still stand there, they're still true.
    if (said && !state(pane).saysWaiting) {
      said.textContent = '';
    }
    if (focused && pane.querySelector('.hp-dock-meanwhile')) {
      state(pane).focusNext = true;
    } else if (focused) {
      frameOf(pane).focus({ preventScroll: true });
    }
  };

  const mayTry = pane => isSurface(pane) || (!state(pane).spoke && !state(pane).touched);

  // With isLoading the time is up while something still loads: only the words change. That load keeps its NO_LOAD_MS, and
  // until they're over nobody who comes back breaks it off (cameBack).
  const giveUp = (pane, isLoading = false) => {
    const s = state(pane);
    clearTimeout(s.retry.timer);
    clearTimeout(s.round);
    if (!isLoading) {
      stopLoad(s);
    }
    Object.assign(s.retry, { over: true, due: false, loading: isLoading });
    say(pane, false);
  };

  // Nothing loaded at all: browsers differ in whether their own error page counts as a load.
  const expectLoad = pane => {
    const s = state(pane);
    stopLoad(s);
    s.noLoad = setTimeout(() => noHello(pane), NO_LOAD_MS);
    if (isSurface(pane)) {
      s.slow = setTimeout(() => slow(pane), SLOW_MS);
    }
  };
  const stopLoad = s => {
    clearTimeout(s.noLoad);
    clearTimeout(s.slow);
    Object.assign(s, { noLoad: 0, slow: 0, isSlow: false });
  };
  const newRetry = loading => ({ tries: 0, timer: 0, due: false, over: false, loading, at: performance.now(), since: performance.now(), late: false });
  const slow = pane => {
    const s = state(pane);
    s.isSlow = true;
    if (!s.retry) {
      s.retry = newRetry(true);
      say(pane, true);
    } else if (s.retry.late && !s.retry.over) {
      giveUp(pane, true);
    } else if (!s.round && !s.retry.over) {
      // It worked before, and then stopped.
      newRound(pane, Math.max(0, ROUND_MS - (performance.now() - s.retry.since)));
    }
  };
  // An app that does load finishes its tries, also when that takes longer.
  const newRound = (pane, wait = ROUND_MS) => {
    const s = state(pane);
    clearTimeout(s.round);
    s.round = setTimeout(() => {
      if (s.retry && !s.retry.over) {
        s.retry.late = true;
        if (s.isSlow) {
          giveUp(pane, true);
        }
      }
    }, wait);
  };

  // Screen readers hear what's written into the status line, not what the page came with. It's always the line that shows:
  // data-small says which of DockWaiting's two that is (app.css), and setSmall is the only one to change it.
  const sayWaiting = pane => {
    const said = pane.querySelector('[data-dock-said]');
    const text = pane.querySelector(pane.dataset.small === undefined ? '.hp-dock-waiting p' : '.hp-dock-waiting .hp-dock-again')?.textContent;
    if (said && text && pane.dataset.state !== 'nohello' && isCovered(pane)) {
      setSays(pane, true);
      if (said.textContent !== text) {
        said.textContent = text;
      }
    }
  };
  // Only while the status line has the words are they left out where they show, so they're never read twice, nor not at all.
  const setSays = (pane, says) => {
    state(pane).saysWaiting = says;
    pane.querySelectorAll('.hp-dock-waiting p').forEach(line => {
      if (says) {
        line.setAttribute('aria-hidden', 'true');
      } else {
        line.removeAttribute('aria-hidden');
      }
    });
  };
  // Another page is on its way: what was still to happen for the one before doesn't any more. Only the wait for HomePort's
  // words goes on, since those are about the card and not one of its pages.
  const forgetPage = s => {
    clearTimeout(s.drawing);
    clearTimeout(s.resting);
    stopShrinking(s);
    s.settling = false;
  };
  const stopShrinking = s => {
    clearTimeout(s.shrinking);
    s.shrinking = 0;
  };
  const setSmall = (pane, small) => {
    if (small) {
      pane.dataset.small = '';
    } else {
      delete pane.dataset.small;
    }
    if (state(pane).saysWaiting) {
      sayWaiting(pane);
    }
  };
  const expectWaiting = pane => {
    const s = state(pane);
    clearTimeout(s.waiting);
    setSays(pane, false);
    s.waiting = setTimeout(() => {
      s.waiting = 0;
      if (!isShut(pane)) {
        sayWaiting(pane);
      } else if (pane.dataset.dockSubject) {
        // Its window is about to open. Nobody hears what's written before that.
        expectWaiting(pane);
      }
    }, WAITING_MS);
  };
  const stopWaiting = pane => {
    const s = state(pane);
    clearTimeout(s.waiting);
    s.waiting = 0;
    stopShrinking(s);
    if (s.saysWaiting) {
      setSays(pane, false);
      pane.querySelector('[data-dock-said]').textContent = '';
    }
  };

  // --- Whose keyboard it is: an app that puts the cursor in its own field takes it from whoever is typing in HomePort.
  // A try can do that at any moment, so it waits for a pause, and the focus goes back.
  const FIELDS = 'input, textarea, select, [contenteditable]';
  const JUST_LEFT_MS = 300;
  const focus = { last: null, leftAt: null, typedAt: -Infinity, tabAt: -Infinity };
  document.addEventListener('focusin', event => {
    if (event.target instanceof Element && !(event.target instanceof HTMLIFrameElement)) {
      focus.last = event.target;
      focus.leftAt = null;
    }
  });
  document.addEventListener('focusout', event => {
    if (event.target === focus.last) {
      focus.leftAt = performance.now();
    }
  });
  document.addEventListener('keydown', event => {
    focus[event.key === 'Tab' ? 'tabAt' : 'typedAt'] = performance.now();
  }, true);
  const inField = () => Boolean(focus.last?.matches(FIELDS));
  // How long a try still has to wait: a tab's until the field is left, a card's until nothing was typed for a while, since
  // a dialog may keep the cursor in a field beside the card.
  const typingFor = pane => {
    if (!inField() || document.activeElement !== focus.last) {
      return 0;
    }
    return isSurface(pane) ? Math.max(0, focus.typedAt + TYPING_MS - performance.now()) : TYPING_MS;
  };
  // Loaded ahead in a window nobody opened yet (js/ship-card.js, which keeps it inert too).
  const isShut = pane => pane.closest('dialog:not([open])') !== null;
  // Whether the app took the focus. A click into the frame looks the same from here (not even the pointer shows), so only
  // somebody who was typing this very moment counts, and a card nobody can see yet.
  const wasTaken = pane => {
    const now = performance.now();
    if (isSurface(pane) && (pane.dataset.state !== 'ready' || isCovered(pane) || isShut(pane))) {
      return true;
    }
    return state(pane).byItself && inField() && (focus.leftAt === null || now - focus.leftAt < JUST_LEFT_MS) && now - focus.tabAt > JUST_LEFT_MS &&
      now - focus.typedAt < JUST_TYPED_MS;
  };
  const giveBack = frame => {
    if (focus.last?.isConnected && (focus.leftAt === null || performance.now() - focus.leftAt < JUST_LEFT_MS)) {
      focus.last.focus({ preventScroll: true });
    } else {
      frame.blur();
    }
  };

  // Loads url even when the frame has that address already. One with a # would only jump to that part, so the frame is
  // taken out and put back, which starts it anew.
  const loadAgain = (frame, url) => {
    const { parentNode, nextSibling } = frame;
    frame.remove();
    if (frame.getAttribute('src') !== url) {
      frame.src = url;
    }
    parentNode.insertBefore(frame, nextSibling);
  };

  const tryNow = pane => {
    const s = state(pane);
    const frame = frameOf(pane);
    const retry = s.retry;
    clearTimeout(retry.timer);
    if (!frame || pane.isConnected === false) {
      return;
    }
    if (!mayTry(pane)) {
      giveUp(pane);
      return;
    }
    if (document.hidden) {
      retry.due = true;
      return;
    }
    const typing = typingFor(pane);
    if (typing > 0) {
      retry.timer = setTimeout(() => tryNow(pane), typing);
      return;
    }
    Object.assign(retry, { tries: retry.tries + 1, due: false, loading: true, at: performance.now() });
    clearTimeout(s.noHello);
    expectLoad(pane);
    s.byItself = true;
    const url = isSurface(pane) ? frame.getAttribute('src') : frame.dataset.src;
    if (url.includes('#')) {
      s.ownSrc = frame.getAttribute('src') === url ? null : url;
      loadAgain(frame, url);
    } else {
      // Not by its src: each try would add an entry to the browser's history, for Back to go through.
      frame.contentWindow.location.replace(url);
    }
  };

  // HomePort's server can ask the app itself whether it still knows HomePort: "known", "forgotten", or anything else for no
  // clear answer. Several cards of one app share a question.
  const KNOWN_MS = 5000;
  const questions = new Map();
  const askKnown = id => {
    const last = questions.get(id);
    if (last && performance.now() - last.at < KNOWN_MS) {
      return last.answer;
    }
    const answer = fetch(`/api/dock/${encodeURIComponent(id)}/known`, { method: 'GET', credentials: 'same-origin', headers: { Accept: 'application/json' } })
      .then(response => (response?.ok ? response.json() : null))
      .then(body => body?.state)
      .catch(() => null);
    questions.set(id, { at: performance.now(), answer });
    return answer;
  };
  const foundKnown = pane => {
    clearRefusal(pane);
    emit(pane, 'known', {});
  };
  // For a pane that came with the mark: the app may have been paired again since.
  const recheck = pane => askKnown(pane.dataset.tabId).then(known => {
    if (known === 'known' && isForgotten(pane)) {
      foundKnown(pane);
    }
  });
  // Why no hello came. When the app forgot HomePort, trying again won't help, so that ends.
  const askWhy = pane => {
    const s = state(pane);
    const { starts } = s;
    if (!pane.dataset.tabId) {
      return;
    }
    askKnown(pane.dataset.tabId).then(known => {
      // Meanwhile it said hello, or somebody started over.
      if (s.starts !== starts || s.welcomed || !s.retry || s.retry.loading) {
        return;
      }
      if (known === 'forgotten') {
        setForgotten(pane);
      } else if (known === 'known' && isForgotten(pane)) {
        foundKnown(pane);
      }
    });
  };

  const noHello = pane => {
    const s = state(pane);
    clearTimeout(s.noHello);
    stopLoad(s);
    forgetAsking(pane);
    s.welcomed = false;
    s.location = null;
    s.retry ??= newRetry(false);
    const { retry } = s;
    retry.loading = false;
    if (retry.over || retry.tries >= RETRY_WAITS.length || !mayTry(pane)) {
      giveUp(pane);
    } else {
      clearTimeout(retry.timer);
      say(pane, true);
      retry.timer = setTimeout(() => tryNow(pane), RETRY_WAITS[retry.tries]);
    }
    emit(pane, 'reset', {});
    emit(pane, 'nohello', {});
    askWhy(pane);
  };

  // A frame that somebody else gave an address (the tab was opened, reloaded or closed, a card was drawn): a new start.
  const started = pane => {
    const s = state(pane);
    if (s.ownSrc !== null && s.ownSrc === frameOf(pane)?.getAttribute('src')) {
      s.ownSrc = null;
      return;
    }
    forgetTries(pane);
    forgetAsking(pane);
    s.starts += 1;
    s.spoke = false;
    s.touched = false;
    s.byItself = false;
    if (isSurface(pane) && pane.dataset.state === 'nohello') {
      pane.dataset.state = 'pending';
      pane.querySelector('[data-dock-said]')?.replaceChildren();
    }
    const src = frameOf(pane)?.getAttribute('src');
    if (src && src !== 'about:blank') {
      expectLoad(pane);
      if (isSurface(pane)) {
        newRound(pane);
        forgetPage(s);
        expectWaiting(pane);
        setSmall(pane, false);
      }
    }
  };

  // Somebody or the network came back. After the last try, one more each time, without a word unless it works; for a tab
  // only with the network, since what its frame shows may be a page somebody is reading. Not for an app that no longer
  // knows HomePort: that only changes when somebody pairs them again, so it waits for Try again.
  const cameBack = event => hosts().forEach(pane => {
    const { retry } = state(pane);
    if (retry && !(retry.over && isForgotten(pane)) && !retry.loading && (!retry.over || isSurface(pane) || event.type === 'online') && (retry.due || performance.now() - retry.at >= RETRY_GAP_MS) && mayTry(pane)) {
      tryNow(pane);
    }
  });
  window.addEventListener('focus', cameBack);
  window.addEventListener('online', cameBack);
  document.addEventListener('visibilitychange', event => {
    if (!document.hidden) {
      cameBack(event);
    }
  });
  // A click into a frame takes the focus away from this page, and so does an app that helps itself to it.
  window.addEventListener('blur', () => setTimeout(() => {
    const frame = document.activeElement;
    const pane = hosts().find(host => frameOf(host) === frame);
    if (pane && wasTaken(pane)) {
      giveBack(frame);
    } else if (pane) {
      leaveAlone(pane);
    }
  }, 0));
  // Somebody is using what the frame shows: no more tries until they ask for one.
  const leaveAlone = pane => {
    const s = state(pane);
    s.touched = true;
    s.byItself = false;
    if (s.retry && !s.retry.over && !mayTry(pane)) {
      giveUp(pane);
    }
  };

  // Somebody asks for it: the tries start over, the first one now, or with what's still loading.
  const askAgain = (pane, isLoading = false) => {
    const { retry } = state(pane);
    Object.assign(retry, { tries: 0, over: false, late: false });
    newRound(pane);
    say(pane, true);
    // A click may have brought the window's focus back too, and that has just started a try.
    if (isLoading) {
      return;
    }
    if (!retry.loading || performance.now() - retry.at > 1000) {
      tryNow(pane);
    }
  };

  // A card's Try again (a tab's is portal.js's, which gives the frame its address anew).
  document.addEventListener('click', event => {
    const pane = event.target instanceof Element && event.target.closest('[data-dock-try]')?.closest('.hp-dock-surface[data-dock-origin]');
    if (pane && state(pane).retry) {
      askAgain(pane);
    }
  });

  // A frame's load: count documents, and offer "Open in a new window" when no hello follows within 4 s (§7.6).
  document.addEventListener('load', event => {
    const frame = event.target;
    const pane = frame instanceof HTMLIFrameElement ? frame.closest('.hp-pane[data-dock-origin], .hp-dock-surface[data-dock-origin]') : null;
    if (!pane || frameOf(pane) !== frame) {
      return;
    }
    const s = state(pane);
    const between = s.hellos;
    s.loads += 1;
    s.hellos = 0;
    clearTimeout(s.noHello);
    stopLoad(s);
    const src = frame.getAttribute('src');
    // Every load ends the dimming (§8.2), also one without a hello, such as an error page. A box opened before its own
    // page's load loses it too, until the page's next true.
    forgetAsking(pane);
    if (!src || src === 'about:blank') {
      s.welcomed = false;
      s.location = null;
      emit(pane, 'reset', {});
      return;
    }
    // A hello since the last load proves this document: a page says hello as its script runs, usually before its own
    // load. It may instead have been the last page's hello, sent after its load; telling the two apart isn't possible,
    // and wrongly dropping a working app's handshake costs more than a missing "Open in a new window".
    if (between > 0) {
      return;
    }
    if (isSurface(pane)) {
      forgetPage(s);
    }
    // While trying again the card keeps saying so.
    if (isSurface(pane) && !s.retry) {
      pane.dataset.state = 'pending';
      if (pane.dataset.drawn !== undefined) {
        // A short card was there, which says nothing about the page on its way.
        setSmall(pane, false);
      }
      waitAgain(pane);
    }
    // No hello within 4 s: no handshake for this document, so nothing more is sent to it or taken from it, and the
    // tab offers "Open in a new window" (§7.6).
    const loads = s.loads;
    s.noHello = setTimeout(() => {
      if (s.loads === loads && s.hellos === 0) {
        // A card's box gives way to a link to the app's tab (§8.3): never an empty box around a refused frame.
        noHello(pane);
      }
    }, NO_HELLO_MS);
  }, true);

  // --- Host to app (§8.1) -----------------------------------------------------------------------------------------
  document.addEventListener('hp:themechange', event => {
    // The event says which it is now (header.js); the page's attributes may not have caught up yet.
    const dark = event.detail?.dark;
    const current = typeof dark === 'boolean' ? theme(dark ? 'dark' : 'light') : theme();
    hosts().forEach(pane => {
      if (grantedTo(pane, 'theme')) {
        post(pane, { type: 'dock:theme', ...current });
      }
    });
  });

  // Shows a page of the app in its pane: a dock:navigate when the app said hello and granted it, otherwise by loading
  // the page. False when the path doesn't pass §9 or navigation is over its rate.
  const navigate = (pane, rawPath) => {
    const s = state(pane);
    const path = cleanPath(rawPath, s.origin);
    const frame = frameOf(pane);
    if (path === null || !frame) {
      return false;
    }
    if (grantedTo(pane, 'navigate')) {
      if (!take(s.navigateRate)) {
        return false;
      }
      post(pane, { type: 'dock:navigate', path });
      return true;
    }
    frame.dataset.src = s.origin + path;
    if (frame.dataset.loaded === 'true') {
      frame.src = frame.dataset.src;
    }
    return true;
  };

  // --- Search (§8.1, §12.4) -----------------------------------------------------------------------------------------
  // One request per app origin (the first docked tab of that origin that said hello), one in flight per app: a newer
  // query waits for the answer or the time limit, and only the newest waits.
  const searchLimits = pane => {
    try {
      const limits = JSON.parse(pane.dataset.dockSearch || '{}');
      return {
        max: Math.min(Number.isInteger(limits.max) ? limits.max : 10, 20),
        timeout: Math.min(Number.isInteger(limits.timeout) ? limits.timeout : 1000, 1500),
        min: Number.isInteger(limits.min) ? limits.min : 2,
      };
    } catch {
      return { max: 10, timeout: 1000, min: 2 };
    }
  };
  const requestId = () => Array.from(crypto.getRandomValues(new Uint8Array(12)), byte => byte.toString(16).padStart(2, '0')).join('');

  const send = (pane, query) => {
    const s = state(pane);
    const limits = searchLimits(pane);
    if (query.length < limits.min || !take(s.searchRate)) {
      return;
    }
    const id = requestId();
    s.search = {
      requestId: id,
      query,
      max: limits.max,
      timer: setTimeout(() => {
        if (s.search?.requestId === id) {
          s.search = null;
          emit(pane, 'results', { requestId: id, query, items: [], late: true });
          sendQueued(pane);
        }
      }, limits.timeout),
    };
    post(pane, { type: 'dock:search', requestId: id, query });
  };
  const sendQueued = pane => {
    if (queued.has(pane)) {
      const query = queued.get(pane);
      queued.delete(pane);
      send(pane, query);
    }
  };

  // The panes a query goes to, at most one per origin.
  const searchPanes = () => {
    const seen = new Set();
    return panes().filter(pane => {
      const s = state(pane);
      if (!grantedTo(pane, 'search') || seen.has(s.origin)) {
        return false;
      }
      seen.add(s.origin);
      return true;
    });
  };

  const search = rawQuery => {
    // Trimmed, cut to 100 characters and trimmed again, so cutting what's already cut changes nothing (dock-ui.js does the same).
    const query = typeof rawQuery === 'string' ? [...rawQuery.trim()].slice(0, 100).join('').trim() : '';
    const targets = [];
    searchPanes().forEach(pane => {
      const s = state(pane);
      if (query.length < searchLimits(pane).min) {
        // Taken back below the minimum: nothing waiting may go out after all.
        queued.delete(pane);
        return;
      }
      targets.push(pane);
      if (s.search?.query === query) {
        // Already asked (typed and taken back): its answer is the one wanted.
        queued.delete(pane);
      } else if (s.search) {
        queued.set(pane, query);
      } else {
        send(pane, query);
      }
    });
    return targets;
  };

  // The palette closed: nothing in flight is wanted any more, and late answers are dropped.
  const cancelSearch = () => {
    panes().forEach(pane => {
      const s = state(pane);
      if (s.search) {
        clearTimeout(s.search.timer);
        s.search = null;
      }
      queued.delete(pane);
    });
  };

  // The box changed: a query still waiting its turn is no longer what the person wants.
  const dropQueued = () => panes().forEach(pane => queued.delete(pane));

  // An app's address for opening outside its tab: with dock_standalone=1, so an app that sends direct visits back to its
  // tab leaves this one alone (§9.1). DockRules.Standalone has the same.
  const standalone = url => {
    const [, address, query, fragment] = /^([^?#]*)(\?[^#]*)?(#[^]*)?$/.exec(url);
    if (query?.slice(1).split('&').includes('dock_standalone=1')) {
      return url;
    }
    return `${address}${query ? `${query}&` : '?'}dock_standalone=1${fragment ?? ''}`;
  };

  window.HomePortDock = {
    docked: pane => Boolean(pane?.dataset.dockOrigin),
    state: pane => {
      const s = state(pane);
      return {
        welcomed: s.welcomed,
        granted: [...s.granted],
        location: s.location ? { ...s.location } : null,
        sections: s.sections ? { items: s.sections.items.map(item => ({ ...item })), current: s.sections.current } : null,
        badge: s.badge ? { ...s.badge } : null,
        origin: s.origin,
      };
    },
    granted: grantedTo,
    navigate,
    leaveAlone,
    refusal,
    clearRefusal,
    recheck,
    // For any tab's frame. The address may stay the same, which nobody else would notice as a new start.
    loadAgain: (frame, url) => {
      loadAgain(frame, url);
      const pane = hosts().find(host => frameOf(host) === frame);
      if (pane) {
        started(pane);
      }
    },
    search,
    searchPanes,
    searchLimits,
    cancelSearch,
    dropQueued,
    cleanPath,
    cleanText,
    standalone,
  };
})();
