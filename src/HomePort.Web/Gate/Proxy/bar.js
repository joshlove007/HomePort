// The HomePort bar the built-in gate adds to the pages of an app that opted in (docs/gate.md, "HomePort bar"): a pill
// in a bottom corner or a bar across the top, both with HomePort's app launcher. It runs inside the app's page and under
// the app's control. The script itself carries only HomePort's address, the app's host and its bar settings. The
// launcher's tiles, HomePort's light/dark choice and the profile picture come from one request to HomePort
// (<portal>/api/bar/apps), sent with the browser's HomePort cookie when the page loads; the script never reads cookies,
// holds no tokens and reads nothing from the page but the layout it makes room in (the top bar). Everything it shows is
// drawn in a closed shadow root with its own inline SVG icons, no fonts and none of the page's CSS. Styles go through
// CSSOM (a constructed style sheet and style objects), which a CSP without 'unsafe-inline' allows; markup is built with
// DOM calls only, so Trusted Types pages accept it too. BarScript.cs fills in the configuration.
(config => {
  'use strict';
  if (window.top !== window || !document.documentElement) {
    return;
  }

  const svgNs = 'http://www.w3.org/2000/svg';
  const maxReattach = 20;
  const maxFights = 200;
  const barHeight = 56;
  const filterFrom = 12;
  const refreshAfter = 30000;
  // The gate leaves the launcher out where the page's CSP wouldn't let it fetch from HomePort (connect-src).
  // The small profile still comes from this app's own origin, so a strict CSP doesn't lose the picture or settings link.
  const launcherOn = document.currentScript?.dataset.homeportLauncher !== 'off';
  const topStyle = config.style === 'top';

  // HomePort's dark colours, for its "Dark" choice and for "System" on a dark system.
  const darkColors = `
    color-scheme: dark;
    --bg: #0b1220; --surface: #111a2e; --text: #e2e8f0; --muted: #94a3b8; --border: #1e293b; --pill-border: #334155;
    --hover: rgba(226, 232, 240, .08); --selected-bg: rgba(96, 165, 250, .18); --selected-text: #bfdbfe; --focus: #60a5fa;
    --tile: #1c2740; --tile-border: transparent; --warn: #fbbf24; --warn-bg: #2e2410;
    --shadow: 0 12px 32px rgba(0, 0, 0, .55), 0 2px 6px rgba(0, 0, 0, .3);`;

  const css = `
    .root {
      color-scheme: light;
      --bg: #ffffff; --surface: #ffffff; --text: #0f172a; --muted: #475569; --border: #e2e8f0; --pill-border: #cbd5e1;
      --hover: rgba(15, 23, 42, .06); --selected-bg: rgba(37, 99, 235, .12); --selected-text: #1d4ed8; --focus: #2563eb;
      --tile: #f1f5f9; --tile-border: #e2e8f0; --warn: #b45309; --warn-bg: #fffbeb;
      --shadow: 0 12px 32px rgba(15, 23, 42, .18), 0 2px 6px rgba(15, 23, 42, .08);
      --action: linear-gradient(135deg, #2563eb, #0f766e);
      font: 400 14px/1.4 "Segoe UI Variable Text", "Segoe UI", system-ui, -apple-system, Roboto, "Helvetica Neue", Arial, sans-serif;
      color: var(--text); -webkit-font-smoothing: antialiased; text-align: left; letter-spacing: normal;
    }
    .root.dark { ${darkColors} }
    @media (prefers-color-scheme: dark) {
      .root.system { ${darkColors} }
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
      background: color-mix(in srgb, var(--bg) 90%, transparent); -webkit-backdrop-filter: blur(8px); backdrop-filter: blur(8px);
      border: 1px solid var(--pill-border); border-radius: 999px;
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
    @media (pointer: coarse) {
      .pill > a { min-height: 40px; }
      .pill > button { width: 40px; height: 40px; }
    }

    /* The top bar: HomePort's header (64px there, 56px here), the launcher button, the logo, the app's name. */
    .top {
      position: relative; display: flex; align-items: center; gap: 4px; height: ${barHeight}px; padding: 0 8px;
      background: var(--bg); border-bottom: 1px solid var(--border); font-size: 16px;
    }
    .top > button, .top > .account, .top > .settings { justify-content: center; width: 40px; height: 40px; padding: 0; border-radius: 50%; }
    .top > button .icon, .top > .account .icon, .top > .settings .icon { width: 24px; height: 24px; }
    .avatar { width: 32px; height: 32px; border-radius: 50%; object-fit: cover; background: var(--tile); }
    .footer .avatar { width: 24px; height: 24px; }
    .top > a:hover, .top > button:hover, .top > button[aria-expanded="true"] { background: var(--hover); }
    .brand { flex: none; gap: 10px; padding: 4px 6px; border-radius: 8px; font-weight: 700; font-size: 18px; letter-spacing: .02em; }
    .brand .mark { width: 28px; height: 28px; }
    .app {
      display: flex; align-items: center; gap: 8px; min-width: 0; margin-left: 4px; padding-left: 12px;
      border-left: 1px solid var(--border); font-weight: 600;
    }
    .app-name { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
    .app-icon { flex: none; width: 22px; height: 22px; object-fit: contain; fill: currentColor; }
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
    .tile-icon .glyph { width: 28px; height: 28px; fill: currentColor; }
    .tile-icon .mark { width: 32px; height: 32px; }
    .footer {
      display: flex; flex: none; flex-wrap: wrap; align-items: center; gap: 4px 8px; padding: 8px 12px;
      border-top: 1px solid var(--border); color: var(--muted); font-size: 13px;
    }
    .footer > a { gap: 6px; padding: 6px 10px; border-radius: 999px; color: var(--text); font-weight: 600; }
    .footer > a:hover { background: var(--hover); }
    .footer .icon { width: 20px; height: 20px; }
    .theme { display: flex; align-items: center; gap: 8px; margin-left: auto; }
    .segmented { display: inline-flex; padding: 2px; border: 1px solid var(--border); border-radius: 999px; }
    .segmented button { padding: 4px 10px; border-radius: 999px; font-size: 12.5px; font-weight: 600; color: var(--muted); }
    .segmented button:hover { background: var(--hover); }
    .segmented button[aria-pressed="true"] { background: var(--selected-bg); color: var(--selected-text); }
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
    /* The top bar's account menu: the person's HomePort links, the theme and signing out. */
    .menu {
      position: absolute; top: calc(100% + 4px); right: 8px; z-index: 1; display: flex; flex-direction: column; width: 264px;
      max-width: calc(100vw - 16px); padding: 6px 0; border: 1px solid var(--border); border-radius: 16px;
      background: var(--surface); color: var(--text); box-shadow: var(--shadow); font-weight: 400; font-size: 14px; line-height: 1.4;
      transform-origin: top right; animation: open .14s ease-out;
    }
    .menu[hidden] { display: none; }
    .menu > a { gap: 12px; min-height: 40px; padding: 8px 16px; color: var(--text); }
    .menu > a:hover { background: var(--hover); }
    .menu > a:focus-visible { outline-offset: -2px; }
    .menu .icon { width: 20px; height: 20px; color: var(--muted); }
    .menu .theme { justify-content: space-between; margin: 0; padding: 8px 16px; }
    .menu hr { width: 100%; margin: 6px 0; border: 0; border-top: 1px solid var(--border); }
    .secondary { padding: 8px 16px; border: 1px solid var(--border); border-radius: 999px; font-weight: 600; color: var(--text); }
    .secondary:hover { background: var(--hover); }
    .skeleton { display: grid; grid-template-columns: repeat(4, 1fr); gap: 12px; padding: 16px; }
    .skeleton span { height: 76px; border-radius: 12px; background: var(--tile); animation: pulse 1.2s ease-in-out infinite; }
    @keyframes pulse { 50% { opacity: .5; } }
    @media (max-width: 420px) {
      ul, .skeleton { grid-template-columns: repeat(3, minmax(0, 1fr)); }
    }
    @media (prefers-reduced-motion: reduce) {
      a, button, .icon, .panel, .menu, .skeleton span { transition: none; animation: none; }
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
    home: 'M10 20v-6h4v6h5v-8h3L12 3 2 12h3v8z',
    signOut: 'M17 7l-1.41 1.41L18.17 11H8v2h10.17l-2.58 2.58L17 17l5-5zM4 5h8V3H4c-1.1 0-2 .9-2 2v14c0 1.1.9 2 2 2h8v-2H4V5z',
    settings: 'M19.43 12.98c.04-.32.07-.64.07-.98 0-.34-.03-.66-.07-.98l2.11-1.65c.19-.15.24-.42.12-.64l-2-3.46c-.09-.16-.26-.25-.44-.25-.06 0-.12.01-.17.03l-2.49 1c-.52-.4-1.08-.73-1.69-.98l-.38-2.65C14.46 2.18 14.25 2 14 2h-4c-.25 0-.46.18-.49.42l-.38 2.65c-.61.25-1.17.59-1.69.98l-2.49-1c-.06-.02-.12-.03-.18-.03-.17 0-.34.09-.43.25l-2 3.46c-.13.22-.07.49.12.64l2.11 1.65c-.04.32-.07.65-.07.98 0 .33.03.66.07.98l-2.11 1.65c-.19.15-.24.42-.12.64l2 3.46c.09.16.26.25.44.25.06 0 .12-.01.17-.03l2.49-1c.52.4 1.08.73 1.69.98l.38 2.65c.03.24.24.42.49.42h4c.25 0 .46-.18.49-.42l.38-2.65c.61-.25 1.17-.59 1.69-.98l2.49 1c.06.02.12.03.18.03.17 0 .34-.09.43-.25l2-3.46c.12-.22.07-.49-.12-.64l-2.11-1.65zm-1.98-1.71c.04.31.05.52.05.73 0 .21-.02.43-.05.73l-.14 1.13.89.7 1.08.84-.7 1.21-1.27-.51-1.04-.42-.9.68c-.43.32-.84.56-1.25.73l-1.06.43-.16 1.13-.2 1.35h-1.4l-.19-1.35-.16-1.13-1.06-.43c-.43-.18-.83-.41-1.23-.71l-.91-.7-1.06.43-1.27.51-.7-1.21 1.08-.84.89-.7-.14-1.13c-.03-.31-.05-.54-.05-.74s.02-.43.05-.73l.14-1.13-.89-.7-1.08-.84.7-1.21 1.27.51 1.04.42.9-.68c.43-.32.84-.56 1.25-.73l1.06-.43.16-1.13.2-1.35h1.39l.19 1.35.16 1.13 1.06.43c.43.18.83.41 1.23.71l.91.7 1.06-.43 1.27-.51.7 1.21-1.07.85-.89.7.14 1.13zM12 8c-2.21 0-4 1.79-4 4s1.79 4 4 4 4-1.79 4-4-1.79-4-4-4zm0 6c-1.1 0-2-.9-2-2s.9-2 2-2 2 .9 2 2-.9 2-2 2z',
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

  // HomePort's light/dark choice, the person's picture and the settings page (Co-Admins and Admins), as HomePort last
  // said, so the next page shows them before HomePort answers again: the theme in the app's local storage, the rest only
  // for this browser tab (session storage), so it never outlives the tab for the next person on the computer.
  const themes = ['system', 'light', 'dark'];
  const read = (storage, key) => {
    try {
      return window[storage].getItem('homeport.bar.' + key);
    } catch {
      return null;
    }
  };
  const write = (storage, key, value) => {
    try {
      if (value) {
        window[storage].setItem('homeport.bar.' + key, value);
      } else {
        window[storage].removeItem('homeport.bar.' + key);
      }
    } catch {
      // Without storage each page starts from the system's light or dark until HomePort answers.
    }
  };
  // The tab this app is, as the launcher lists it (its name and icon), for the top bar's title; kept per app, since
  // path-mode apps share an origin and so a session storage.
  const appKey = 'app:' + config.apps;
  const appOf = value => value && typeof value.name === 'string' && value.name
    ? { name: value.name, icon: value.icon ? safeUrl(value.icon) : null, glyph: typeof value.glyph === 'string' && value.glyph ? value.glyph : null }
    : null;
  const profile = {
    theme: themes.includes(read('localStorage', 'theme')) ? read('localStorage', 'theme') : 'system',
    avatar: safeUrl(read('sessionStorage', 'avatar')),
    admin: safeUrl(read('sessionStorage', 'admin')),
    app: (() => {
      try {
        return appOf(JSON.parse(read('sessionStorage', appKey) || 'null'));
      } catch {
        return null;
      }
    })(),
  };
  const remember = () => {
    write('localStorage', 'theme', profile.theme === 'system' ? null : profile.theme);
    write('sessionStorage', 'avatar', profile.avatar);
    write('sessionStorage', 'admin', profile.admin);
    write('sessionStorage', appKey, profile.app ? JSON.stringify(profile.app) : null);
  };

  // --- Making room for the top bar ---------------------------------------------------------------------------------
  // A margin on <html> moves the page down by the bar's height. That alone leaves what the app pins to the top of the
  // window (Jellyfin's header, its drawer) under the bar, and pushes the bottom of a page sized to the window out of
  // sight. So the bar also looks for those, after every change to the page (a few times a second at most), and moves
  // them: a fixed or sticky element held within the bar's height of the top gets the bar's height added to its top; <html> and an element exactly as high as the window (100vh, 100% of <html>) lose it. Everything goes back
  // when the bar folds into the pill. A page that keeps undoing it gets the pill instead (docs/gate.md).
  const html = document.documentElement;
  const room = { on: false, changed: new Map(), timer: 0, fights: 0 };
  let fallback = false;

  // Sets a style property with !important, remembering the page's own value; what's stored is what the browser read back.
  const override = (target, property, value) => {
    const key = room.changed.get(target) || {};
    // First time, or the page set its own value since: that's the one to give back.
    if (!key[property] || target.style.getPropertyValue(property) !== key[property].set) {
      key[property] = { value: target.style.getPropertyValue(property), priority: target.style.getPropertyPriority(property),
        computed: property === 'top' ? getComputedStyle(target).top : null };
    }
    target.style.setProperty(property, value, 'important');
    key[property].set = target.style.getPropertyValue(property);
    room.changed.set(target, key);
  };

  const restore = (target, properties) => {
    for (const [property, saved] of Object.entries(properties)) {
      if (target.style.getPropertyValue(property) === saved.set) {
        target.style.setProperty(property, saved.value, saved.priority);
      }
    }
  };

  const restoreAll = () => {
    for (const [target, properties] of room.changed) {
      restore(target, properties);
    }
    room.changed.clear();
  };

  // A sticky element moves with the window's scrolling only when no ancestor scrolls by itself.
  // <body> counts too when <html> doesn't scroll (overflow hidden on <html>, a scrolling <body>): then the body's own
  // scrolling doesn't belong to the window, and a sticky header in it already moves with the shifted body.
  const sticksToWindow = target => {
    const bodyScrollsAlone = !/^(visible|clip)$/.test(getComputedStyle(html).overflowY);
    for (let parent = target.parentElement; parent && parent !== html && (bodyScrollsAlone || parent !== document.body); parent = parent.parentElement) {
      const style = getComputedStyle(parent);
      if (!/^(visible|clip)$/.test(style.overflowY) || !/^(visible|clip)$/.test(style.overflowX)) {
        return false;
      }
    }
    return true;
  };

  const translated = style => /^matrix(3d)?\(/.test(style.transform) &&
    style.transform.slice(style.transform.indexOf('(') + 1, -1).split(',').map(Number)
      .some((value, index, all) => (all.length === 6 ? index >= 4 : index >= 12 && index <= 13) && Math.abs(value) > 0.5);

  // A fixed element is held by the window unless an ancestor makes itself its containing block (a transform, a filter,
  // containment...): then it already moves with that ancestor, page margin included.
  const heldByWindow = target => {
    for (let parent = target.parentElement; parent && parent !== html; parent = parent.parentElement) {
      const style = getComputedStyle(parent);
      if (style.transform !== 'none' || style.filter !== 'none' || style.perspective !== 'none' ||
          (style.backdropFilter && style.backdropFilter !== 'none') || /paint|layout|strict|content/.test(style.contain) ||
          /transform|filter|perspective/.test(style.willChange)) {
        return false;
      }
    }
    return true;
  };

  const ours = (target, property) => room.changed.get(target)?.[property]?.set === target.style.getPropertyValue(property);

  const fitPage = () => {
    room.timer = 0;
    if (!room.on || !document.body) {
      return;
    }
    const windowHeight = window.innerHeight;
    // Views a single-page app took out: given back their own values and forgotten, so they can be collected, and a view
    // the app puts back later (a cached one) is looked at afresh.
    for (const [target, properties] of room.changed) {
      if (!target.isConnected) {
        restore(target, properties);
        room.changed.delete(target);
      }
    }
    if (!ours(html, 'margin-top')) {
      override(html, 'margin-top', `${barHeight}px`);
      override(html, 'scroll-padding-top', `${barHeight}px`);
    }
    // Pages sized to the window: <html> at 100% (Sonarr, qBittorrent) and shells at 100vh (Tailwind's h-screen). A shell
    // that's only at least the window high (min-height) keeps growing with its content: only its minimum changes.
    const fitHeight = (target, property) => {
      const value = getComputedStyle(target)[property === 'height' ? 'height' : 'minHeight'];
      if (!ours(target, property) && Math.abs(parseFloat(value) - windowHeight) < 1) {
        override(target, property, `calc(100vh - ${barHeight}px)`);
      }
    };
    // Every minimum first, so a shell that's only at least the window high, and the children it stretches, no longer
    // measure as the window's height; then the heights, innermost first, so a window-high child doesn't hold its parent.
    const shells = [document.body, ...document.body.getElementsByTagName('*')]
      .filter(target => target !== host && target instanceof HTMLElement && !/^(fixed|absolute|sticky)$/.test(getComputedStyle(target).position))
      .reverse();
    for (const target of [...shells, html]) {
      fitHeight(target, 'min-height');
    }
    const scrollShells = new Set();
    for (const target of shells) {
      const style = getComputedStyle(target);
      if (Math.abs(parseFloat(style.height) - windowHeight) < 1 && /^(auto|scroll|hidden)$/.test(style.overflowY)) {
        for (let parent = target.parentElement; parent && parent !== html; parent = parent.parentElement) {
          scrollShells.add(parent);
        }
      }
    }
    for (const target of [...shells, html]) {
      if (!scrollShells.has(target)) {
        fitHeight(target, 'height');
      }
    }
    // A drawer as high as the window (top 0, height 100vh) that moved down would end below it: it ends at the bottom.
    // Fixed elements only: a sticky one's place depends on the scrolling, and it stays in the page's flow.
    const fitDrawer = target => {
      const style = getComputedStyle(target);
      const top = parseFloat(style.top);
      const box = target.getBoundingClientRect();
      if (style.position === 'fixed' && !Number.isNaN(top) && !ours(target, 'height') && top < windowHeight && box.bottom > windowHeight + 1) {
        const inset = style.boxSizing === 'content-box'
          ? [style.paddingTop, style.paddingBottom, style.borderTopWidth, style.borderBottomWidth].reduce((total, value) => total + (parseFloat(value) || 0), 0)
          : 0;
        override(target, 'height', `calc(100vh - ${Math.round(top)}px${inset ? ` - ${Number(inset.toFixed(2))}px` : ''})`);
      }
    };
    const elements = [...document.body.getElementsByTagName('*')];
    // A clipped drawer can start below a fixed header (MudBlazor: top 64px) rather than at the window's top. Treat
    // that as the same layout anchor, but never move popups, menus or floating tooltips that happen to be nearby.
    const anchors = elements.filter(target => {
      if (target === host || !(target instanceof HTMLElement)) {
        return false;
      }
      const style = getComputedStyle(target);
      const box = target.getBoundingClientRect();
      const saved = ours(target, 'top') ? room.changed.get(target).top : null;
      const top = parseFloat(saved?.computed || saved?.value || (saved ? '0' : style.top));
      return /^(fixed|sticky)$/.test(style.position) && !translated(style) && top === 0 && box.width >= window.innerWidth * .6 &&
        box.height >= 24 && box.height <= 120 && (style.position === 'sticky' ? sticksToWindow(target) : heldByWindow(target));
    }).map(target => target.getBoundingClientRect().height);
    for (const target of elements) {
      if (target === host || !(target instanceof HTMLElement)) {
        continue;
      }
      if (ours(target, 'top')) {
        fitDrawer(target);
        continue;
      }
      const style = getComputedStyle(target);
      if (style.position !== 'fixed' && style.position !== 'sticky') {
        continue;
      }
      // Only what's held at the very top: a header, a drawer, a banner. A menu or tooltip a script placed under its
      // anchor is lower (and already follows the moved page), and one placed with a transform (Floating UI) is left alone.
      // A box covering the whole window, or one without a size of its own, is an overlay container (Angular CDK's,
      // MUI's) whose popups are already placed by their anchors; a header or a drawer is narrower or shorter.
      const top = parseFloat(style.top);
      const box = target.getBoundingClientRect();
      const coversWindow = box.width >= window.innerWidth * 0.9 && box.height >= windowHeight * 0.9;
      const belowHeader = style.position === 'fixed' && (parseFloat(style.left) === 0 || parseFloat(style.right) === 0) &&
        box.width <= Math.min(window.innerWidth * .9, 480) && box.height >= windowHeight * .3 &&
        box.bottom >= windowHeight - 2 && anchors.some(height => Math.abs(top - height) <= 2);
      if (style.top === 'auto' || Number.isNaN(top) || top < 0 || (top >= barHeight && !belowHeader) || translated(style) ||
          box.width === 0 || box.height === 0 || coversWindow ||
          (style.position === 'sticky' ? !sticksToWindow(target) : !heldByWindow(target))) {
        continue;
      }
      override(target, 'top', `${top + barHeight}px`);
      fitDrawer(target);
    }
  };

  const refit = () => {
    if (room.on && !room.timer) {
      room.timer = window.setTimeout(fitPage, 150);
    }
  };

  const setRoom = on => {
    if (on === room.on) {
      return;
    }
    room.on = on;
    if (on) {
      fitPage();
      pageWatcher.observe(html, { childList: true, subtree: true, attributes: true, attributeFilter: ['class', 'style'] });
    } else {
      pageWatcher.disconnect();
      window.clearTimeout(room.timer);
      room.timer = 0;
      restoreAll();
    }
  };

  // The page changes (a single-page app draws a new view, opens a drawer) or the window resizes: look again. An element
  // whose top the app set again since gets moved again; one the page keeps resetting every time is given up on.
  const pageWatcher = new MutationObserver(records => {
    if (!room.on) {
      return;
    }
    const undone = records.some(record => record.type === 'attributes' && record.target instanceof HTMLElement && room.changed.has(record.target) &&
      Object.keys(room.changed.get(record.target)).some(property => !ours(record.target, property)));
    if (undone && ++room.fights > maxFights) {
      // The app keeps putting its header back: the pill fits it, the top bar doesn't.
      fallback = true;
      render(false);
      return;
    }
    refit();
  });
  // A drawer or header sliding in with a transition is still translated when the page changes: look again once it's in.
  document.addEventListener('transitionend', refit, true);
  document.addEventListener('animationend', refit, true);

  // A resize can change what's window-sized (a shell at 100vh on a wide screen, auto on a narrow one) and what's held at
  // the top (a toolbar that moves to the bottom on a phone): everything is given back and measured again from the app's
  // own styles, in the same frame, so nothing jumps.
  let resizing = 0;
  window.addEventListener('resize', () => {
    if (!room.on || resizing) {
      return;
    }
    resizing = window.requestAnimationFrame(() => {
      resizing = 0;
      restoreAll();
      window.clearTimeout(room.timer);
      fitPage();
    });
  });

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
    panel.replaceChildren(...[box, footer()].filter(Boolean));
  };

  const link = (className, href, text) => {
    const created = element('a', className, text);
    created.href = href;
    return created;
  };

  // The person's picture when HomePort has one, else the generic icon (also if it can't load).
  const avatar = () => {
    if (!profile.avatar) {
      return icon(paths.account);
    }
    const picture = element('img', 'avatar');
    picture.alt = '';
    picture.decoding = 'async';
    picture.referrerPolicy = 'no-referrer';
    picture.addEventListener('error', () => picture.replaceWith(icon(paths.account)), { once: true });
    picture.src = profile.avatar;
    return picture;
  };

  // The account page, as a link in the pill's launcher footer.
  const accountLink = (className, text) => {
    const created = element('a', className);
    created.href = safeUrl(config.account) || config.portal;
    created.append(avatar());
    if (text) {
      created.append(element('span', '', text));
    }
    label(created, 'Your HomePort account');
    return created;
  };

  // HomePort's settings (Admin), for the people HomePort's own header shows the gear to.
  const settingsLink = (className, text) => {
    if (!profile.admin) {
      return null;
    }
    const created = element('a', className);
    created.href = profile.admin;
    created.append(icon(paths.settings));
    if (text) {
      created.append(element('span', '', text));
    }
    label(created, 'HomePort settings');
    return created;
  };

  // HomePort's sign-out page: it asks once and signs out with the portal's own form, then shows HomePort's sign-in page.
  // Left out when HomePort said the person isn't signed in.
  const signOutLink = (className, withIcon) => {
    if (answer?.signedIn === false) {
      return null;
    }
    const created = element('a', className);
    created.href = safeUrl(config.signOut) || config.portal;
    if (withIcon) {
      created.append(icon(paths.signOut));
    }
    created.append(element('span', '', 'Sign out'));
    return created;
  };

  const applyTheme = () => {
    container.classList.remove(...themes);
    container.classList.add(profile.theme);
    root.querySelectorAll('[data-theme]').forEach(choice => choice.setAttribute('aria-pressed', String(choice.dataset.theme === profile.theme)));
  };

  // The choice is HomePort's own (its theme cookie, through HomePort), so HomePort and every app's bar follow it. An
  // answer to a request sent before the latest choice doesn't get to undo it.
  // Writes go one after another, so the last choice is the one HomePort keeps.
  let themeChoices = 0;
  let themeWrites = Promise.resolve();
  const chooseTheme = choice => {
    themeChoices++;
    profile.theme = choice;
    remember();
    applyTheme();
    themeWrites = themeWrites.then(() =>
      fetch(`${config.theme}&theme=${choice}`, { method: 'POST', credentials: 'include', mode: 'cors', cache: 'no-store', redirect: 'error' })
        .catch(() => {
          // The choice still holds for this app; HomePort keeps its own until the next try.
        }));
  };

  // Light or dark: three buttons, in the launcher's footer (pill) or the account menu (top bar).
  const themeChoice = () => {
    const group = element('div', 'theme');
    group.setAttribute('role', 'group');
    label(group, 'Theme');
    group.removeAttribute('title');
    const choices = element('div', 'segmented');
    for (const [value, text] of [['system', 'System'], ['light', 'Light'], ['dark', 'Dark']]) {
      const choice = element('button', '', text);
      choice.type = 'button';
      choice.dataset.theme = value;
      choice.setAttribute('aria-pressed', String(profile.theme === value));
      choice.addEventListener('click', () => chooseTheme(value));
      choices.append(choice);
    }
    group.append(element('span', '', 'Theme'), choices);
    return group;
  };

  // In the pill, which has no room for an account menu, the launcher's footer holds what the menu would: the account,
  // settings and sign-out links and the theme. The top bar has its account menu instead, so no footer.
  const inPill = () => !topStyle || state.mini || fallback;
  const footer = () => {
    if (!inPill()) {
      return null;
    }
    const box = element('div', 'footer');
    if (answer?.signedIn === true) {
      box.append(...[accountLink('', 'Account'), settingsLink('', 'Settings'), signOutLink('', true)].filter(Boolean));
    }
    box.append(themeChoice());
    return box;
  };

  // What HomePort says about the person: kept for the next page, and the bar redrawn when it changed.
  const learn = (data, themeFresh) => {
    const signedIn = data.signedIn === true;
    const known = data.signedIn === true || data.signedIn === false;
    // The app's own tab when HomePort knows it (an app made from a tab), else the first tile on this app's address.
    const here = !signedIn ? null
      : data.here && typeof data.here === 'object' ? data.here
      : Array.isArray(data.groups)
        ? data.groups.flatMap(group => (Array.isArray(group?.apps) ? group.apps : [])).find(app => app?.current === true)
        : null;
    const next = {
      theme: !launcherOn || !themeFresh ? profile.theme : themes.includes(data.theme) ? data.theme : 'system',
      avatar: !known ? profile.avatar : signedIn ? safeUrl(data.avatar) : null,
      admin: !known ? profile.admin : signedIn ? safeUrl(data.admin) : null,
      app: !known || (signedIn && !launcherOn && !('here' in data) && !Array.isArray(data.groups)) ? profile.app : appOf(here),
    };
    const redraw = next.avatar !== profile.avatar || next.admin !== profile.admin || JSON.stringify(next.app) !== JSON.stringify(profile.app);
    Object.assign(profile, next);
    remember();
    applyTheme();
    if (redraw) {
      render(true);
    } else if (isMenuOpen()) {
      fillMenu();
    }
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
    } else if (typeof app.glyph === 'string' && app.glyph) {
      // An icon-font icon, drawn from its outline: the app's page has none of HomePort's fonts.
      box.append(svg('svg', { class: 'glyph', viewBox: '0 0 48 48', 'aria-hidden': 'true', focusable: 'false' }, [svg('path', { d: app.glyph })]));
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

  // The first tile: back to HomePort itself.
  const homeTile = () => {
    const item = element('li');
    const anchor = element('a', 'tile');
    anchor.href = config.portal;
    anchor.title = 'HomePort';
    const box = element('span', 'tile-icon');
    box.setAttribute('aria-hidden', 'true');
    box.append(mark());
    anchor.append(box, element('span', 'name', 'HomePort'));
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
    // HomePort comes first: in the first group, or in a group of its own when that one has a heading.
    const first = body.querySelector('.group');
    if (first.dataset.heading) {
      const own = element('section', 'group');
      label(own, 'HomePort');
      own.removeAttribute('title');
      own.append(element('ul'));
      first.before(own);
    }
    body.querySelector('.group ul').prepend(homeTile());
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
    parts.push(...[body, footer()].filter(Boolean));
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

  // On each page (for the theme, the picture and the settings link) and again when the launcher opens after a while.
  const load = retrying => {
    const source = launcherOn ? config.apps : config.profile;
    if (!source) {
      return;
    }
    if (isOpen() && (!answer || retrying)) {
      showLoading();
      panel.focus();
    }
    if (loading) {
      return;
    }
    loading = true;
    // After any theme write under way, so the answer carries the choice just made.
    const asked = themeChoices;
    themeWrites.then(() => fetch(source, { credentials: 'include', cache: 'no-store', mode: launcherOn ? 'cors' : 'same-origin', redirect: 'error' })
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
        learn(data, asked === themeChoices);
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
      }));
  };

  const setOpen = (open, returnFocus) => {
    if (!launcherButton || isOpen() === open) {
      return;
    }
    if (open) {
      setMenuOpen(false, false);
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

  // --- The account menu (top bar) ------------------------------------------------------------------------------------
  const menu = element('div', 'menu');
  menu.id = 'homeport-account';
  menu.hidden = true;
  let accountButton = null;
  const isMenuOpen = () => !menu.hidden;

  const menuLink = (href, path, text) => {
    const created = element('a');
    created.href = href;
    created.append(icon(path), element('span', '', text));
    return created;
  };

  const focusMenu = (href, theme) => {
    const again = [...menu.querySelectorAll('a, button')].find(item =>
      href ? item.getAttribute('href') === href : theme && item.getAttribute('data-theme') === theme);
    (again || accountButton)?.focus();
  };

  // Filled when it opens, so it says what HomePort said last (signed in or not, the settings link).
  const fillMenu = () => {
    const active = menu.contains(root.activeElement) ? root.activeElement : null;
    const activeHref = active?.getAttribute('href');
    const activeTheme = active?.getAttribute('data-theme');
    const items = [];
    if (answer?.signedIn === false) {
      items.push(menuLink(safeUrl(answer.signInUrl) || config.portal, paths.account, 'Sign in to HomePort'));
    } else {
      if (answer?.signedIn === null && answer.signInUrl) {
        items.push(menuLink(safeUrl(answer.signInUrl) || config.portal, paths.account, 'Sign in to HomePort'));
      }
      items.push(menuLink(safeUrl(config.account) || config.portal, paths.account, 'Account'));
      if (profile.admin) {
        items.push(menuLink(profile.admin, paths.settings, 'Settings'));
      }
    }
    items.push(element('hr'), themeChoice(), element('hr'), menuLink(config.portal, paths.home, 'Back to HomePort'));
    items.push(...[signOutLink('', true)].filter(Boolean));
    menu.replaceChildren(...items);
    if (active) {
      focusMenu(activeHref, activeTheme);
    }
  };

  const setMenuOpen = (open, returnFocus) => {
    if (!accountButton || isMenuOpen() === open) {
      return;
    }
    if (open) {
      setOpen(false, false);
      fillMenu();
    }
    menu.hidden = !open;
    accountButton.setAttribute('aria-expanded', String(open));
    if (open) {
      menu.querySelector('a, button')?.focus();
    } else if (returnFocus) {
      accountButton.focus();
    }
  };

  const makeAccountButton = () => {
    const created = element('button', 'account');
    created.type = 'button';
    created.append(avatar());
    label(created, 'Your HomePort account');
    created.setAttribute('aria-controls', menu.id);
    created.setAttribute('aria-expanded', String(isMenuOpen()));
    created.addEventListener('click', () => setMenuOpen(!isMenuOpen(), true));
    return created;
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
    const appName = profile.app?.name || config.name;
    created.title = appName ? `Leave ${appName} and go back to HomePort` : 'Back to HomePort';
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
    // The tab's own name and icon once HomePort said which tab this is; until then, the host's name.
    const name = element('span', 'app');
    if (profile.app?.icon) {
      const picture = element('img', 'app-icon');
      picture.alt = '';
      picture.referrerPolicy = 'no-referrer';
      picture.addEventListener('error', () => picture.remove(), { once: true });
      picture.src = profile.app.icon;
      name.append(picture);
    } else if (profile.app?.glyph) {
      name.append(svg('svg', { class: 'app-icon glyph', viewBox: '0 0 48 48', 'aria-hidden': 'true', focusable: 'false' }, [svg('path', { d: profile.app.glyph })]));
    }
    name.append(element('span', 'app-name', profile.app?.name || config.name || config.app || ''));
    const shrink = button('shrink', paths.shrink, 'Make the HomePort bar smaller');
    shrink.addEventListener('click', () => {
      toggleState('mini');
      render(true);
    });
    accountButton = makeAccountButton();
    bar.append(...[homeLink('brand', true), name, element('span', 'spacer'), settingsLink('settings'), accountButton, shrink].filter(Boolean));
    if (launcherOn) {
      bar.append(panel);
    }
    if (isMenuOpen()) {
      fillMenu();
    }
    bar.append(menu);
    return bar;
  };

  const buildPill = () => {
    const bar = element('div', 'pill');
    bar.classList.toggle('right', state.right);
    bar.classList.toggle('collapsed', state.collapsed && (!topStyle || fallback));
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
    if (topStyle && !fallback) {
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
  applyTheme();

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
    const menuFocus = keepFocus && menu.contains(root.activeElement) ? root.activeElement : null;
    const menuHref = menuFocus?.getAttribute('href');
    const menuTheme = menuFocus?.getAttribute('data-theme');
    const asTop = topStyle && !state.mini && !fallback;
    if (!asTop) {
      // The pill has no account menu: its launcher's footer holds those links.
      menu.hidden = true;
      accountButton = null;
    }
    place(asTop);
    container.replaceChildren(asTop ? buildTop() : buildPill());
    setRoom(asTop && config.pushDown === true);
    if (menuFocus && isMenuOpen()) {
      focusMenu(menuHref, menuTheme);
    } else if (active) {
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
    if (event.key === 'Escape' && isMenuOpen()) {
      event.stopPropagation();
      setMenuOpen(false, true);
      return;
    }
    if (isOpen() && panel.contains(root.activeElement)) {
      move(event);
    }
  });

  // Focus leaving the bar (Tab past the last tile) and a click anywhere else close the launcher and the account menu.
  root.addEventListener('focusout', event => {
    if (event.relatedTarget && !root.contains(event.relatedTarget)) {
      setOpen(false, false);
      setMenuOpen(false, false);
    }
  });
  document.addEventListener('pointerdown', event => {
    if ((isOpen() || isMenuOpen()) && !event.composedPath().includes(host)) {
      setOpen(false, false);
      setMenuOpen(false, false);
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

  // Put it back if the page removes it, but give up on a page that keeps doing so rather than fight it.
  let reattached = 0;
  const observer = new MutationObserver(() => {
    if (host.isConnected) {
      return;
    }
    if (++reattached > maxReattach) {
      observer.disconnect();
      return;
    }
    html.append(host);
  });
  observer.observe(html, { childList: true });
  if (launcherOn || config.profile) {
    load(false);
  }
})(__HOMEPORT_BAR_CONFIG__);
