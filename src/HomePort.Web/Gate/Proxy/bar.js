// The HomePort bar the built-in gate adds to the pages of an app that opted in (docs/gate.md, "HomePort bar"): a pill
// in a bottom corner or a bar across the top, both with HomePort's app launcher. It runs inside the app's page and under
// the app's control. The script itself carries only HomePort's address, the app's host and its bar settings. The
// launcher's tiles come from one request to HomePort (<portal>/api/bar/apps), sent with the browser's HomePort cookie
// when the launcher first opens; the script never reads cookies, holds no tokens and reads nothing from the page.
// Styles go through CSSOM (a constructed style sheet and style objects), which a CSP without 'unsafe-inline' allows;
// markup is built with DOM calls only, so Trusted Types pages accept it too. BarScript.cs fills in the configuration.
(config => {
  'use strict';
  if (window.top !== window || !document.documentElement) {
    return;
  }

  const svgNs = 'http://www.w3.org/2000/svg';
  const maxReattach = 20;
  const barHeight = 56;
  const filterFrom = 12;
  const refreshAfter = 30000;
  // The gate leaves the launcher out where the page's CSP wouldn't let it fetch from HomePort (connect-src).
  const launcherOn = document.currentScript?.dataset.homeportLauncher !== 'off';
  const topStyle = config.style === 'top';

  const css = `
    :host { color-scheme: light dark; }
    .root {
      --bg: #ffffff; --surface: #ffffff; --text: #0f172a; --muted: #475569; --border: #e2e8f0; --pill-border: #cbd5e1;
      --hover: rgba(15, 23, 42, .06); --selected-bg: rgba(37, 99, 235, .12); --selected-text: #1d4ed8; --focus: #2563eb;
      --tile: #f1f5f9; --tile-border: #e2e8f0; --warn: #b45309; --warn-bg: #fffbeb;
      --shadow: 0 12px 32px rgba(15, 23, 42, .18), 0 2px 6px rgba(15, 23, 42, .08);
      --action: linear-gradient(135deg, #2563eb, #0f766e);
      font: 400 14px/1.4 "Inter", "Segoe UI Variable Text", "Segoe UI", system-ui, -apple-system, Roboto, Arial, sans-serif;
      color: var(--text); -webkit-font-smoothing: antialiased; text-align: left; letter-spacing: normal;
    }
    @media (prefers-color-scheme: dark) {
      .root {
        --bg: #0b1220; --surface: #111a2e; --text: #e2e8f0; --muted: #94a3b8; --border: #1e293b; --pill-border: #334155;
        --hover: rgba(226, 232, 240, .08); --selected-bg: rgba(96, 165, 250, .18); --selected-text: #bfdbfe; --focus: #60a5fa;
        --tile: #1c2740; --tile-border: transparent; --warn: #fbbf24; --warn-bg: #2e2410;
        --shadow: 0 12px 32px rgba(0, 0, 0, .55), 0 2px 6px rgba(0, 0, 0, .3);
      }
    }
    *, *::before, *::after { box-sizing: border-box; }
    a, button, input { font: inherit; color: inherit; margin: 0; }
    a, button {
      display: inline-flex; align-items: center; gap: 8px; border: 0; background: transparent; text-decoration: none;
      cursor: pointer; transition: background-color .15s ease;
    }
    a:focus-visible, button:focus-visible { outline: 2px solid var(--focus); outline-offset: 2px; }
    svg { flex: none; }
    .icon { width: 16px; height: 16px; fill: currentColor; transition: transform .15s ease; }
    .mark { width: 24px; height: 24px; }

    /* The pill: bottom-left (or right), the logo and "HomePort", and buttons to open the launcher, move and shrink it. */
    .pill {
      position: relative; display: inline-flex; align-items: center; gap: 2px; padding: 3px;
      background: var(--bg); border: 1px solid var(--pill-border); border-radius: 999px;
      box-shadow: 0 6px 18px rgba(15, 23, 42, .18), 0 1px 3px rgba(15, 23, 42, .12); font-weight: 600; font-size: 13px; line-height: 1;
    }
    .pill > a, .pill > button { border-radius: 999px; }
    .pill > a { padding: 4px 12px 4px 4px; min-height: 32px; }
    .pill > button { justify-content: center; width: 28px; height: 28px; padding: 0; }
    .pill > a:hover, .pill > button:hover, .pill > button[aria-expanded="true"] { background: var(--hover); }
    .pill.right { flex-direction: row-reverse; }
    .pill.right .collapse .icon { transform: rotate(180deg); }
    .pill.collapsed a { padding: 4px; }
    .pill.collapsed .label, .pill.collapsed .move { display: none; }
    .pill.collapsed .collapse .icon { transform: rotate(180deg); }
    .pill.right.collapsed .collapse .icon { transform: none; }
    .pill .launch .icon { width: 18px; height: 18px; }

    /* The top bar: HomePort's header (64px there, 56px here), the launcher button, the logo, the app's name. */
    .top {
      position: relative; display: flex; align-items: center; gap: 4px; height: ${barHeight}px; padding: 0 8px;
      background: var(--bg); border-bottom: 1px solid var(--border); font-size: 16px;
    }
    .top > button, .top > .account { justify-content: center; width: 40px; height: 40px; padding: 0; border-radius: 50%; }
    .top > button .icon, .top > .account .icon { width: 24px; height: 24px; }
    .top > a:hover, .top > button:hover, .top > button[aria-expanded="true"] { background: var(--hover); }
    .brand { flex: none; gap: 10px; padding: 4px 6px; border-radius: 8px; font-weight: 700; font-size: 18px; letter-spacing: .02em; }
    .brand .mark { width: 28px; height: 28px; }
    .app {
      min-width: 0; margin-left: 4px; padding-left: 12px; border-left: 1px solid var(--border);
      overflow: hidden; font-weight: 600; text-overflow: ellipsis; white-space: nowrap;
    }
    .spacer { flex: 1; }
    @media (max-width: 480px) {
      .top .brand .label { display: none; }
    }

    /* The launcher: a popover of tiles, grouped by category, with a filter field once there are more than 12. */
    .panel {
      position: absolute; z-index: 1; display: flex; flex-direction: column; width: 472px;
      max-width: calc(100vw - 24px); max-height: min(70vh, 560px); overflow: hidden;
      border: 1px solid var(--border); border-radius: 20px; background: var(--surface); color: var(--text);
      box-shadow: var(--shadow); font-weight: 400; font-size: 14px; line-height: 1.4;
      transform-origin: var(--origin); animation: open .14s ease-out;
    }
    .panel[hidden] { display: none; }
    .panel:focus { outline: none; }
    .pill .panel { bottom: calc(100% + 8px); left: -4px; --origin: bottom left; }
    .pill.right .panel { left: auto; right: -4px; --origin: bottom right; }
    .top .panel { top: calc(100% + 4px); left: 4px; --origin: top left; }
    @keyframes open { from { opacity: 0; transform: scale(.97); } }
    .filter {
      display: flex; flex: none; align-items: center; gap: 8px; margin: 12px 12px 4px; padding: 0 12px;
      border: 1px solid var(--border); border-radius: 999px; color: var(--muted);
    }
    .filter:focus-within { outline: 2px solid var(--focus); outline-offset: 1px; }
    .filter .icon { width: 20px; height: 20px; }
    .filter input {
      flex: 1; min-width: 0; height: 40px; padding: 0; border: 0; outline: 0; background: none; color: var(--text); font-size: 16px;
    }
    .filter input::placeholder { color: var(--muted); opacity: 1; }
    .body { flex: 1; min-height: 0; overflow-y: auto; overscroll-behavior: contain; padding: 12px 8px 12px 12px; scrollbar-width: thin; }
    .group + .group { margin-top: 8px; padding-top: 8px; border-top: 1px solid var(--border); }
    .group[hidden], li[hidden] { display: none; }
    h2 {
      margin: 6px 10px 4px; color: var(--muted); font-size: 11.5px; font-weight: 600; letter-spacing: .06em; text-transform: uppercase;
    }
    ul { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 4px; margin: 0; padding: 0; list-style: none; }
    .tile {
      position: relative; display: flex; flex-direction: column; align-items: center; gap: 8px; min-width: 0;
      padding: 13px 4px 10px; border-radius: 12px; color: var(--text);
    }
    .tile:hover { background: var(--hover); }
    .tile[aria-current="page"] { background: var(--selected-bg); color: var(--selected-text); font-weight: 600; }
    .tile:focus-visible { outline-offset: -2px; }
    .tile-icon {
      display: flex; align-items: center; justify-content: center; width: 48px; height: 48px; overflow: hidden;
      border: 1px solid var(--tile-border); border-radius: 12px; background: var(--tile); font-weight: 700; font-size: 16px;
    }
    .tile-icon img { width: 36px; height: 36px; object-fit: contain; }
    .tile .external { position: absolute; top: 7px; right: 9px; width: 14px; height: 14px; fill: currentColor; color: var(--muted); }
    .name {
      display: -webkit-box; max-width: 100%; overflow: hidden; font-size: 12.8px; line-height: 1.3; text-align: center;
      overflow-wrap: anywhere; -webkit-box-orient: vertical; -webkit-line-clamp: 2;
    }
    .hidden-text { position: absolute; width: 1px; height: 1px; overflow: hidden; clip-path: inset(50%); white-space: nowrap; }
    .state { padding: 24px 20px; text-align: center; color: var(--muted); }
    .state p { margin: 0 0 14px; }
    .state.warn { color: var(--warn); }
    .state .actions { display: flex; flex-wrap: wrap; justify-content: center; gap: 8px; }
    .action {
      padding: 8px 16px; border-radius: 999px; background: var(--action); color: #fff; font-weight: 600;
    }
    .secondary { padding: 8px 16px; border: 1px solid var(--border); border-radius: 999px; font-weight: 600; color: var(--text); }
    .secondary:hover { background: var(--hover); }
    .skeleton { display: grid; grid-template-columns: repeat(4, 1fr); gap: 12px; padding: 16px; }
    .skeleton span { height: 76px; border-radius: 12px; background: var(--tile); animation: pulse 1.2s ease-in-out infinite; }
    @keyframes pulse { 50% { opacity: .5; } }
    @media (max-width: 420px) {
      ul, .skeleton { grid-template-columns: repeat(3, minmax(0, 1fr)); }
    }
    @media (prefers-reduced-motion: reduce) {
      a, button, .icon, .panel, .skeleton span { transition: none; animation: none; }
    }
    @media print {
      .root { display: none; }
    }`;

  const svg = (name, attributes, children = []) => {
    const element = document.createElementNS(svgNs, name);
    for (const [key, value] of Object.entries(attributes)) {
      element.setAttribute(key, value);
    }
    element.append(...children);
    return element;
  };

  const icon = (path, className = 'icon') =>
    svg('svg', { class: className, viewBox: '0 0 24 24', 'aria-hidden': 'true', focusable: 'false' }, [svg('path', { d: path })]);

  // Material icons (Apache-2.0), the set HomePort's header uses.
  const paths = {
    apps: 'M4 8h4V4H4v4zm6 12h4v-4h-4v4zm-6 0h4v-4H4v4zm0-6h4v-4H4v4zm6 0h4v-4h-4v4zm6-10v4h4V4h-4zm-6 4h4V4h-4v4zm6 6h4v-4h-4v4zm0 6h4v-4h-4v4z',
    account: 'M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10 10-4.48 10-10S17.52 2 12 2zm0 3c1.66 0 3 1.34 3 3s-1.34 3-3 3-3-1.34-3-3 1.34-3 3-3zm0 14.2c-2.5 0-4.71-1.28-6-3.22.03-1.99 4-3.08 6-3.08 1.99 0 5.97 1.09 6 3.08-1.29 1.94-3.5 3.22-6 3.22z',
    shrink: 'M22 3.41 16.71 8.7 20 12h-8V4l3.29 3.29L20.59 2 22 3.41zM3.41 22l5.29-5.29L12 20v-8H4l3.29 3.29L2 20.59 3.41 22z',
    grow: 'M21 11V3h-8l3.29 3.29-10 10L3 13v8h8l-3.29-3.29 10-10z',
    move: 'M6.99 11 3 15l3.99 4v-3H14v-2H6.99v-3zM21 9l-3.99-4v3H10v2h7.01v3L21 9z',
    collapse: 'M15.41 7.41 14 6l-6 6 6 6 1.41-1.41L10.83 12z',
    search: 'M15.5 14h-.79l-.28-.27C15.41 12.59 16 11.11 16 9.5 16 5.91 13.09 3 9.5 3S3 5.91 3 9.5 5.91 16 9.5 16c1.61 0 3.09-.59 4.23-1.57l.27.28v.79l5 4.99L20.49 19l-4.99-5zm-6 0C7.01 14 5 11.99 5 9.5S7.01 5 9.5 5 14 7.01 14 9.5 11.99 14 9.5 14z',
    external: 'M9 5v2h6.59L4 18.59 5.41 20 17 8.41V15h2V5z',
  };

  // HomePort's mark (wwwroot/homeport-logo.svg). Ids are numbered: the shadow root may hold more than one mark over time.
  let marks = 0;
  const mark = () => {
    const id = `homeport-bar-${++marks}`;
    const house = 'M32 6 58 28.5H53V57H11V28.5H6Z';
    return svg('svg', { class: 'mark', viewBox: '0 0 64 64', 'aria-hidden': 'true', focusable: 'false' }, [
      svg('defs', {}, [
        svg('linearGradient', { id: `${id}-gradient`, x1: '0', y1: '0', x2: '1', y2: '1' }, [
          svg('stop', { offset: '0', 'stop-color': '#2563eb' }),
          svg('stop', { offset: '1', 'stop-color': '#0d9488' }),
        ]),
        svg('clipPath', { id: `${id}-right` }, [svg('rect', { x: '32', width: '32', height: '64' })]),
      ]),
      svg('path', { fill: `url(#${id}-gradient)`, stroke: `url(#${id}-gradient)`, 'stroke-width': '4', 'stroke-linejoin': 'round', d: house }),
      svg('g', { opacity: '.14', 'clip-path': `url(#${id}-right)` }, [
        svg('path', { fill: '#0f172a', stroke: '#0f172a', 'stroke-width': '4', 'stroke-linejoin': 'round', d: house }),
      ]),
      svg('g', { fill: 'none', stroke: '#fff', 'stroke-linecap': 'round' }, [
        svg('circle', { cx: '32', cy: '19', r: '3.4', 'stroke-width': '3' }),
        svg('path', { 'stroke-width': '3.6', d: 'M32 22.4V51.5M25 28.5H39M19 40.5C20 47.5 25.5 51.5 32 51.5S44 47.5 45 40.5' }),
      ]),
      svg('path', { fill: '#fff', stroke: '#fff', 'stroke-width': '1.2', 'stroke-linejoin': 'round', d: 'M18.7 34.6 14.4 42.6 22.9 41.9ZM45.3 34.6 49.6 42.6 41.1 41.9Z' }),
    ]);
  };

  const element = (name, className, text) => {
    const created = document.createElement(name);
    if (className) {
      created.className = className;
    }
    if (text !== undefined) {
      created.textContent = text;
    }
    return created;
  };

  const label = (target, text) => {
    target.setAttribute('aria-label', text);
    target.title = text;
  };

  const button = (className, path, text) => {
    const created = element('button', className);
    created.type = 'button';
    created.append(icon(path));
    label(created, text);
    return created;
  };

  // Only http(s) addresses become links, whatever the answer says.
  const safeUrl = value => {
    try {
      const url = new URL(String(value));
      return url.protocol === 'https:' || url.protocol === 'http:' ? url.href : null;
    } catch {
      return null;
    }
  };

  // Where the person put it (pill corner, shrunk, top bar folded into the pill). The app's session storage carries it
  // to the next page of this tab, when it's available.
  const stored = name => {
    try {
      return window.sessionStorage.getItem('homeport.bar.' + name) === '1';
    } catch {
      return false;
    }
  };
  const state = { right: stored('right'), collapsed: stored('collapsed'), mini: stored('mini') };
  const toggleState = name => {
    state[name] = !state[name];
    try {
      if (state[name]) {
        window.sessionStorage.setItem('homeport.bar.' + name, '1');
      } else {
        window.sessionStorage.removeItem('homeport.bar.' + name);
      }
    } catch {
      // Storage may be off: the choice still applies, it just starts as before on the next page.
    }
  };

  const sheet = (() => {
    try {
      const constructed = new CSSStyleSheet();
      constructed.replaceSync(css);
      return constructed;
    } catch {
      return null;
    }
  })();

  // --- Pushing the page down (top bar) -------------------------------------------------------------------------------
  // A margin on <html> moves every normal-flow page down by the bar's height; the page's own value comes back when the
  // bar folds into the pill. Elements the app fixes to the top of the window don't move (docs/gate.md).
  const html = document.documentElement;
  const pushed = { on: false, margin: '', marginPriority: '', padding: '', paddingPriority: '' };
  const applyPush = () => {
    html.style.setProperty('margin-top', `${barHeight}px`, 'important');
    html.style.setProperty('scroll-padding-top', `${barHeight}px`, 'important');
  };
  const setPushed = on => {
    if (on === pushed.on) {
      return;
    }
    if (on) {
      pushed.margin = html.style.getPropertyValue('margin-top');
      pushed.marginPriority = html.style.getPropertyPriority('margin-top');
      pushed.padding = html.style.getPropertyValue('scroll-padding-top');
      pushed.paddingPriority = html.style.getPropertyPriority('scroll-padding-top');
      applyPush();
    } else {
      html.style.setProperty('margin-top', pushed.margin, pushed.marginPriority);
      html.style.setProperty('scroll-padding-top', pushed.padding, pushed.paddingPriority);
    }
    pushed.on = on;
  };

  // --- The launcher ------------------------------------------------------------------------------------------------
  let answer = null;
  let fetchedAt = 0;
  let loading = false;
  const panel = element('div', 'panel');
  panel.id = 'homeport-launcher';
  panel.hidden = true;
  panel.tabIndex = -1;
  panel.setAttribute('role', 'dialog');
  label(panel, 'Apps');
  let launcherButton = null;

  const tiles = () => [...panel.querySelectorAll('.tile')].filter(tile => !tile.closest('[hidden]'));
  const filterField = () => panel.querySelector('.filter input');
  const isOpen = () => !panel.hidden;
  const fold = text => (text || '').toLowerCase().normalize('NFD').replace(/[\u0300-\u036f]/g, '');

  const showState = (className, text, actions = []) => {
    const box = element('div', `state ${className}`);
    box.setAttribute('role', 'status');
    box.append(element('p', '', text));
    if (actions.length > 0) {
      const row = element('div', 'actions');
      row.append(...actions);
      box.append(row);
    }
    panel.replaceChildren(box);
  };

  const link = (className, href, text) => {
    const created = element('a', className, text);
    created.href = href;
    return created;
  };

  const showLoading = () => {
    const skeleton = element('div', 'skeleton');
    skeleton.setAttribute('aria-hidden', 'true');
    for (let i = 0; i < 8; i++) {
      skeleton.append(element('span'));
    }
    const status = element('p', 'hidden-text', 'Loading your apps');
    status.setAttribute('role', 'status');
    panel.replaceChildren(status, skeleton);
  };

  const showError = () => {
    const retry = element('button', 'secondary', 'Retry');
    retry.type = 'button';
    retry.addEventListener('click', () => load(true));
    showState('warn', "Couldn't load your apps from HomePort.", [retry, link('action', config.portal, 'Open HomePort')]);
  };

  const tileIcon = app => {
    const box = element('span', 'tile-icon');
    const letters = () => box.replaceChildren(document.createTextNode(String(app.text || '?').slice(0, 2)));
    const source = app.icon ? safeUrl(app.icon) : null;
    if (source) {
      const image = element('img');
      image.alt = '';
      image.loading = 'lazy';
      image.referrerPolicy = 'no-referrer';
      image.addEventListener('error', letters, { once: true });
      image.src = source;
      box.append(image);
    } else {
      letters();
    }
    box.setAttribute('aria-hidden', 'true');
    return box;
  };

  const tile = app => {
    const href = safeUrl(app.url);
    if (!href || typeof app.name !== 'string') {
      return null;
    }
    const item = element('li');
    const anchor = element('a', 'tile');
    anchor.href = href;
    anchor.title = app.name;
    anchor.append(tileIcon(app), element('span', 'name', app.name));
    if (app.opens === 'new-window') {
      anchor.target = '_blank';
      anchor.rel = 'noopener';
      anchor.append(icon(paths.external, 'external'), element('span', 'hidden-text', '(opens in a new window)'));
    }
    if (app.current === true) {
      anchor.setAttribute('aria-current', 'page');
    }
    item.append(anchor);
    return item;
  };

  const showApps = data => {
    if (data.signedIn !== true) {
      const signIn = safeUrl(data.signInUrl) || config.portal;
      showState('', 'Sign in to HomePort to see your apps.', [link('action', signIn, 'Sign in to HomePort')]);
      return;
    }
    const groups = Array.isArray(data.groups) ? data.groups : [];
    const body = element('div', 'body');
    let count = 0;
    for (const group of groups) {
      const items = (Array.isArray(group?.apps) ? group.apps : []).map(tile).filter(Boolean);
      if (items.length === 0) {
        continue;
      }
      count += items.length;
      const section = element('section', 'group');
      const heading = typeof group.heading === 'string' ? group.heading : '';
      section.dataset.heading = heading;
      label(section, heading || 'Apps');
      section.removeAttribute('title');
      if (heading) {
        section.append(element('h2', '', heading));
      }
      const list = element('ul');
      list.append(...items);
      section.append(list);
      body.append(section);
    }
    if (count === 0) {
      showState('', 'No apps to show yet.', [link('action', config.portal, 'Open HomePort')]);
      return;
    }
    const empty = element('p', 'state');
    empty.setAttribute('role', 'status');
    empty.hidden = true;
    body.append(empty);
    const parts = [];
    if (count > filterFrom) {
      const box = element('div', 'filter');
      const field = element('input');
      field.type = 'search';
      field.placeholder = 'Filter apps';
      field.autocomplete = 'off';
      field.spellcheck = false;
      label(field, 'Filter apps');
      field.removeAttribute('title');
      field.addEventListener('input', () => {
        const query = fold(field.value.trim());
        let shown = 0;
        body.querySelectorAll('.group').forEach(section => {
          const inHeading = fold(section.dataset.heading).includes(query);
          let inGroup = 0;
          section.querySelectorAll('.tile').forEach(anchor => {
            const match = !query || inHeading || fold(anchor.title).includes(query);
            anchor.parentElement.hidden = !match;
            inGroup += match ? 1 : 0;
          });
          section.hidden = inGroup === 0;
          shown += inGroup;
        });
        empty.hidden = shown > 0;
        empty.textContent = shown > 0 ? '' : 'No apps match';
        body.scrollTop = 0;
      });
      box.append(icon(paths.search), field);
      parts.push(box);
    }
    parts.push(body);
    panel.replaceChildren(...parts);
  };

  const focusFirst = () => {
    const field = filterField();
    const all = tiles();
    // A phone's on-screen keyboard would cover the tiles, so the field only takes focus on wide screens.
    const target = field && window.matchMedia('(min-width: 701px)').matches
      ? field
      : all.find(anchor => anchor.getAttribute('aria-current') === 'page') || all[0];
    (target || panel.querySelector('a, button') || panel).focus();
  };

  const load = retrying => {
    if (loading) {
      return;
    }
    if (!answer || retrying) {
      showLoading();
      panel.focus();
    }
    loading = true;
    fetch(config.apps, { credentials: 'include', cache: 'no-store', mode: 'cors', redirect: 'error' })
      .then(response => {
        if (!response.ok) {
          throw new Error('HomePort answered ' + response.status);
        }
        return response.json();
      })
      .then(data => {
        if (!data || typeof data !== 'object') {
          throw new Error('Not an app list');
        }
        const hadAnswer = Boolean(answer);
        answer = data;
        fetchedAt = Date.now();
        // A refresh of a list already shown waits for the next opening, so the tiles never jump under the pointer.
        if (isOpen() && !hadAnswer) {
          showApps(data);
          if (panel.contains(root.activeElement) || root.activeElement === panel || !root.activeElement) {
            focusFirst();
          }
        }
      })
      .catch(() => {
        if (isOpen() && !answer) {
          showError();
          panel.querySelector('button')?.focus();
        }
      })
      .finally(() => {
        loading = false;
      });
  };

  const setOpen = (open, returnFocus) => {
    if (!launcherButton || isOpen() === open) {
      return;
    }
    panel.hidden = !open;
    launcherButton.setAttribute('aria-expanded', String(open));
    if (open) {
      if (answer) {
        showApps(answer);
        focusFirst();
      }
      if (!answer || Date.now() - fetchedAt > refreshAfter) {
        load(false);
      }
    } else if (returnFocus) {
      launcherButton.focus();
    }
  };

  // Arrow keys move between tiles by where they are on screen; up from the top row goes to the filter field, and
  // typing on a tile types into it.
  const move = event => {
    const field = filterField();
    const all = tiles();
    const active = panel.getRootNode().activeElement;
    if (field && active === field) {
      if (event.key === 'ArrowDown' && all.length > 0) {
        event.preventDefault();
        all[0].focus();
      } else if (event.key === 'Enter' && all.length > 0) {
        event.preventDefault();
        all[0].click();
      }
      return;
    }
    const index = all.indexOf(active);
    if (index < 0) {
      return;
    }
    if (field && event.key.length === 1 && event.key !== ' ' && !event.ctrlKey && !event.metaKey && !event.altKey) {
      field.focus();
      return;
    }
    let next = null;
    if (event.key === 'ArrowRight') {
      next = all[index + 1];
    } else if (event.key === 'ArrowLeft') {
      next = all[index - 1];
    } else if (event.key === 'Home') {
      next = all[0];
    } else if (event.key === 'End') {
      next = all[all.length - 1];
    } else if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      const down = event.key === 'ArrowDown';
      const from = all[index].getBoundingClientRect();
      let best = Infinity;
      all.forEach(candidate => {
        const rect = candidate.getBoundingClientRect();
        const rows = down ? rect.top - from.top : from.top - rect.top;
        if (rows > 1) {
          const score = rows * 10 + Math.abs(rect.left - from.left);
          if (score < best) {
            best = score;
            next = candidate;
          }
        }
      });
      if (!next && !down) {
        next = field;
      }
    } else {
      return;
    }
    event.preventDefault();
    next?.focus();
  };

  // --- The bar itself ------------------------------------------------------------------------------------------------
  const makeLauncherButton = () => {
    const created = button('launch', paths.apps, 'Apps');
    created.setAttribute('aria-haspopup', 'dialog');
    created.setAttribute('aria-controls', panel.id);
    created.setAttribute('aria-expanded', String(isOpen()));
    created.addEventListener('click', () => setOpen(!isOpen(), true));
    return created;
  };

  const homeLink = (className, withLabel) => {
    const created = element('a', className);
    created.href = config.portal;
    created.append(mark());
    if (withLabel) {
      created.append(element('span', 'label', 'HomePort'));
    }
    label(created, launcherOn ? 'HomePort home' : 'Open HomePort');
    created.title = config.name ? `Leave ${config.name} and go back to HomePort` : 'Back to HomePort';
    return created;
  };

  const buildTop = () => {
    const bar = element('nav', 'top');
    label(bar, 'HomePort');
    bar.removeAttribute('title');
    if (launcherOn) {
      launcherButton = makeLauncherButton();
      bar.append(launcherButton);
    }
    const name = element('span', 'app', config.name || config.app || '');
    const account = element('a', 'account');
    account.href = safeUrl(config.account) || config.portal;
    account.append(icon(paths.account));
    label(account, 'Your HomePort account');
    const shrink = button('shrink', paths.shrink, 'Make the HomePort bar smaller');
    shrink.addEventListener('click', () => {
      toggleState('mini');
      render(true);
    });
    bar.append(homeLink('brand', true), name, element('span', 'spacer'), account, shrink);
    if (launcherOn) {
      bar.append(panel);
    }
    return bar;
  };

  const buildPill = () => {
    const bar = element('div', 'pill');
    bar.classList.toggle('right', state.right);
    bar.classList.toggle('collapsed', state.collapsed && !topStyle);
    const parts = [];
    if (launcherOn) {
      launcherButton = makeLauncherButton();
      parts.push(launcherButton);
    }
    parts.push(homeLink('home', true));
    const moveButton = button('move', paths.move, state.right ? 'Move the HomePort bar to the left' : 'Move the HomePort bar to the right');
    moveButton.addEventListener('click', () => {
      toggleState('right');
      render(true);
    });
    parts.push(moveButton);
    if (topStyle) {
      // The top bar folded into the pill: this button brings it back.
      const grow = button('grow', paths.grow, 'Show the HomePort bar across the top');
      grow.addEventListener('click', () => {
        toggleState('mini');
        render(true);
      });
      parts.push(grow);
    } else {
      const collapse = button('collapse', paths.collapse, state.collapsed ? 'Show the HomePort label' : 'Make the HomePort button smaller');
      collapse.setAttribute('aria-expanded', String(!state.collapsed));
      collapse.addEventListener('click', () => {
        toggleState('collapsed');
        render(true);
      });
      parts.push(collapse);
    }
    bar.append(...parts);
    if (launcherOn) {
      bar.append(panel);
    }
    return bar;
  };

  const host = document.createElement('homeport-bar');
  const root = host.attachShadow({ mode: 'closed' });
  if (sheet && 'adoptedStyleSheets' in root) {
    root.adoptedStyleSheets = [sheet];
  } else {
    // Older browsers: a style element, which a strict CSP may refuse (the bar then shows unstyled).
    const fallback = document.createElement('style');
    fallback.textContent = css;
    root.append(fallback);
  }
  const container = element('div', 'root');
  root.append(container);

  const place = asTop => {
    const style = host.style;
    // Inline and important, so the app's own CSS (a "* { ... }" reset, say) can't move or restyle it by accident.
    style.setProperty('all', 'initial', 'important');
    // "all" doesn't take away the edges set by the last layout (they're later declarations): clear them first.
    for (const edge of ['top', 'right', 'bottom', 'left']) {
      style.removeProperty(edge);
    }
    style.setProperty('position', 'fixed', 'important');
    style.setProperty('z-index', '2147483647', 'important');
    style.setProperty('display', 'block', 'important');
    if (asTop) {
      style.setProperty('top', '0', 'important');
      style.setProperty('left', '0', 'important');
      style.setProperty('right', '0', 'important');
    } else {
      style.setProperty('bottom', 'max(12px, env(safe-area-inset-bottom))', 'important');
      const side = state.right ? 'right' : 'left';
      style.setProperty(side, `max(12px, env(safe-area-inset-${side}))`, 'important');
    }
  };

  // Draws the bar for the current state; the open launcher stays open, and focus goes back to the control just used.
  const render = keepFocus => {
    const active = keepFocus ? root.activeElement?.className : null;
    const asTop = topStyle && !state.mini;
    place(asTop);
    container.replaceChildren(asTop ? buildTop() : buildPill());
    setPushed(asTop && config.pushDown === true);
    if (active) {
      const again = container.querySelector(`.${active.split(' ')[0]}`) || container.querySelector('button, a');
      again?.focus();
    }
  };

  root.addEventListener('keydown', event => {
    if (event.isComposing || event.keyCode === 229) {
      return;
    }
    if (event.key === 'Escape' && isOpen()) {
      event.stopPropagation();
      setOpen(false, true);
      return;
    }
    if (isOpen() && panel.contains(root.activeElement)) {
      move(event);
    }
  });

  // Focus leaving the bar (Tab past the last tile) and a click anywhere else close the launcher.
  root.addEventListener('focusout', event => {
    if (isOpen() && event.relatedTarget && !root.contains(event.relatedTarget)) {
      setOpen(false, false);
    }
  });
  document.addEventListener('pointerdown', event => {
    if (isOpen() && !event.composedPath().includes(host)) {
      setOpen(false, false);
    }
  }, true);
  // A tile that opens a new window closes the launcher; focus waits on the Apps button.
  panel.addEventListener('click', event => {
    if (event.target instanceof Element && event.target.closest('.tile[target="_blank"]')) {
      setOpen(false, true);
    }
  });

  render(false);
  // Under <html>, not <body>: single-page apps replace their body, which would take the bar with it.
  html.append(host);

  // Put it back if the page removes it (or its push-down margin), but give up on a page that keeps doing so rather than
  // fight it.
  let reattached = 0;
  const observer = new MutationObserver(() => {
    const lostMargin = pushed.on && html.style.getPropertyValue('margin-top') !== `${barHeight}px`;
    if (host.isConnected && !lostMargin) {
      return;
    }
    if (++reattached > maxReattach) {
      observer.disconnect();
      return;
    }
    if (!host.isConnected) {
      html.append(host);
    }
    if (lostMargin) {
      applyPush();
    }
  });
  observer.observe(html, { childList: true, attributes: true, attributeFilter: ['style'] });
})(__HOMEPORT_BAR_CONFIG__);
