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
//   nohello   no hello within 4 s of the frame's load.
// API (window.HomePortDock): docked(pane), state(pane), granted(pane, token), navigate(pane, path), search(query),
//   dropQueued(), cancelSearch(), searchPanes(), searchLimits(pane), cleanPath(path, origin), cleanText(text, limit).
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
    'dock:resize': 'surfaces', 'dock:open': 'surfaces', 'dock:changed': 'changes',
  };
  const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
  const SURFACE_MAX_HEIGHT = 4000;
  const TOKEN = /^[a-z0-9][a-z0-9._-]{0,63}$/;
  const REQUEST_ID = /^[A-Za-z0-9_-]{1,32}$/;
  const TONES = ['info', 'warning', 'danger'];
  const MAX_BYTES = 16 * 1024;
  const NO_HELLO_MS = 4000;
  // A card says hello before it has anything to show, and then reports how tall it is. From DRAWN_PX on that's something to
  // read; a smaller one, such as a line that says no, is shown after DRAWN_MS.
  const DRAWN_PX = 120;
  const DRAWN_MS = 2500;
  // Apps draw in steps (a placeholder, then the real thing): shown once the height has stood still this long.
  const SETTLED_MS = 80;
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
        location: null,
        // The last sections and badge, for scripts that start after the app sent them (dock-ui.js).
        sections: null,
        badge: null,
        // What the app calls itself (its hello).
        name: null,
        search: null,
        noHello: 0,
        drawing: 0,
        height: 0,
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
      pane.dataset.state = 'ready';
      expectDrawing(pane);
      sendContext(pane);
    }
    emit(pane, 'ready', { granted: [...s.granted] });
  };

  // Until then the page shows what HomePort knows in the card's place (DockSurfaceFrame's Meanwhile).
  const drawn = pane => {
    clearTimeout(state(pane).drawing);
    pane.dataset.drawn = '';
    remember(pane);
  };
  // How tall the cards on the account pages were in this browser: next time the page keeps that much room from the start,
  // so what's below doesn't move. (dock-host.js runs before the page is drawn.) Only the height, for these two names.
  const REMEMBERED = ['account.profile', 'account.security'];
  const heightKey = surface => `hp-dock-height:${surface}`;
  const remember = pane => {
    const surface = pane.dataset.dockSurface;
    const { height } = state(pane);
    if (REMEMBERED.includes(surface) && height >= DRAWN_PX) {
      try {
        localStorage.setItem(heightKey(surface), String(Math.min(height, SURFACE_MAX_HEIGHT)));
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
  const expectDrawing = pane => {
    const s = state(pane);
    clearTimeout(s.drawing);
    delete pane.dataset.drawn;
    s.height = 0;
    s.drawing = setTimeout(() => drawn(pane), DRAWN_MS);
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
    new MutationObserver(changes => {
      // The subject and its kind often change together: the app is told once.
      const changed = new Set(changes.map(change => change.target instanceof Element && change.target.closest('.hp-dock-surface[data-dock-origin]')));
      changed.forEach(pane => {
        if (pane && states.has(pane)) {
          if (grantedTo(pane, 'surfaces')) {
            expectDrawing(pane);
          }
          sendContext(pane);
        }
      });
    }).observe(document.documentElement, { subtree: true, attributes: true, attributeFilter: ['data-dock-subject', 'data-dock-subject-kind'] });
  }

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
      s.height = data.height;
      if (data.height >= DRAWN_PX && pane.dataset.drawn === undefined) {
        clearTimeout(s.drawing);
        s.drawing = setTimeout(() => drawn(pane), SETTLED_MS);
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
    // A hint that a person or group changed (§8.2). The fields are strict here, unlike everywhere else, and go no further:
    // HomePort's server only hears which app it was, and reads that app itself.
    'dock:changed': (pane, data, s) => {
      if (Object.keys(data).length !== 4 || (data.kind !== 'user' && data.kind !== 'group') || typeof data.id !== 'string' || !GUID.test(data.id) ||
          !take(s.changedRate)) {
        return;
      }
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
    const src = frame.getAttribute('src');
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
      pane.dataset.state = 'pending';
    }
    // No hello within 4 s: no handshake for this document, so nothing more is sent to it or taken from it, and the
    // tab offers "Open in a new window" (§7.6).
    const loads = s.loads;
    s.noHello = setTimeout(() => {
      if (s.loads === loads && s.hellos === 0) {
        s.welcomed = false;
        s.location = null;
        emit(pane, 'reset', {});
        emit(pane, 'nohello', {});
        if (isSurface(pane)) {
          // The box gives way to a link to the app's tab (§8.3): never an empty box around a refused frame.
          pane.dataset.state = 'nohello';
        }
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
