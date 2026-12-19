// The HomePort button the built-in gate adds to the pages of an app that opted in (docs/gate.md, "HomePort button").
// It runs inside the app's page and under the app's control, so it carries nothing but HomePort's address and the
// app's name: no tokens, no requests, nothing read from the page. Styles go through CSSOM (a constructed style sheet
// and the host's style object), which a CSP without 'unsafe-inline' allows; markup is built with DOM calls only, so
// Trusted Types pages accept it too. BarScript.cs fills in the configuration at the end.
(config => {
  'use strict';
  if (window.top !== window || !document.documentElement) {
    return;
  }

  const svgNs = 'http://www.w3.org/2000/svg';
  const maxReattach = 20;

  const css = `
    .bar {
      --bg: #ffffff; --text: #0f172a; --border: #cbd5e1; --hover: #f1f5f9; --focus: #2563eb;
      display: inline-flex; align-items: center; gap: 2px; padding: 3px; box-sizing: border-box;
      background: var(--bg); color: var(--text); border: 1px solid var(--border); border-radius: 999px;
      box-shadow: 0 6px 18px rgba(15, 23, 42, .18), 0 1px 3px rgba(15, 23, 42, .12);
      font: 600 13px/1 "Inter", "Segoe UI Variable Text", "Segoe UI", system-ui, -apple-system, Roboto, Arial, sans-serif;
      -webkit-font-smoothing: antialiased;
    }
    @media (prefers-color-scheme: dark) {
      .bar { --bg: #111a2e; --text: #e2e8f0; --border: #334155; --hover: #1c2740; --focus: #60a5fa;
             box-shadow: 0 6px 18px rgba(0, 0, 0, .5), 0 1px 3px rgba(0, 0, 0, .4); }
    }
    a, button {
      display: inline-flex; align-items: center; gap: 8px; margin: 0; border: 0; border-radius: 999px;
      background: transparent; color: inherit; font: inherit; text-decoration: none; cursor: pointer;
      transition: background-color .15s ease;
    }
    a { padding: 4px 12px 4px 4px; min-height: 32px; box-sizing: border-box; }
    button { justify-content: center; width: 28px; height: 28px; padding: 0; }
    a:hover, button:hover { background: var(--hover); }
    a:focus-visible, button:focus-visible { outline: 2px solid var(--focus); outline-offset: 2px; }
    svg { flex: none; }
    .mark { width: 24px; height: 24px; }
    .icon { width: 16px; height: 16px; fill: currentColor; transition: transform .15s ease; }
    .right { flex-direction: row-reverse; }
    .right .collapse .icon { transform: rotate(180deg); }
    .collapsed a { padding: 4px; }
    .collapsed .label, .collapsed .move { display: none; }
    .collapsed .collapse .icon { transform: rotate(180deg); }
    .right.collapsed .collapse .icon { transform: none; }
    @media (prefers-reduced-motion: reduce) {
      a, button, .icon { transition: none; }
    }
    @media print {
      .bar { display: none; }
    }`;

  const svg = (name, attributes, children = []) => {
    const element = document.createElementNS(svgNs, name);
    for (const [key, value] of Object.entries(attributes)) {
      element.setAttribute(key, value);
    }
    element.append(...children);
    return element;
  };

  const icon = path => svg('svg', { class: 'icon', viewBox: '0 0 24 24', 'aria-hidden': 'true', focusable: 'false' }, [svg('path', { d: path })]);

  // HomePort's mark (wwwroot/homeport-logo.svg).
  const mark = () => {
    const house = 'M32 6 58 28.5H53V57H11V28.5H6Z';
    return svg('svg', { class: 'mark', viewBox: '0 0 64 64', 'aria-hidden': 'true', focusable: 'false' }, [
      svg('defs', {}, [
        svg('linearGradient', { id: 'homeport-bar-gradient', x1: '0', y1: '0', x2: '1', y2: '1' }, [
          svg('stop', { offset: '0', 'stop-color': '#2563eb' }),
          svg('stop', { offset: '1', 'stop-color': '#0d9488' }),
        ]),
        svg('clipPath', { id: 'homeport-bar-right' }, [svg('rect', { x: '32', width: '32', height: '64' })]),
      ]),
      svg('path', { fill: 'url(#homeport-bar-gradient)', stroke: 'url(#homeport-bar-gradient)', 'stroke-width': '4', 'stroke-linejoin': 'round', d: house }),
      svg('g', { opacity: '.14', 'clip-path': 'url(#homeport-bar-right)' }, [
        svg('path', { fill: '#0f172a', stroke: '#0f172a', 'stroke-width': '4', 'stroke-linejoin': 'round', d: house }),
      ]),
      svg('g', { fill: 'none', stroke: '#fff', 'stroke-linecap': 'round' }, [
        svg('circle', { cx: '32', cy: '19', r: '3.4', 'stroke-width': '3' }),
        svg('path', { 'stroke-width': '3.6', d: 'M32 22.4V51.5M25 28.5H39M19 40.5C20 47.5 25.5 51.5 32 51.5S44 47.5 45 40.5' }),
      ]),
      svg('path', { fill: '#fff', stroke: '#fff', 'stroke-width': '1.2', 'stroke-linejoin': 'round', d: 'M18.7 34.6 14.4 42.6 22.9 41.9ZM45.3 34.6 49.6 42.6 41.1 41.9Z' }),
    ]);
  };

  // Where the person put it (collapsed, other corner). The page keeps it; the app's session storage only carries it to
  // the next page of this tab, when it's available.
  const stored = name => {
    try {
      return window.sessionStorage.getItem('homeport.bar.' + name) === '1';
    } catch {
      return false;
    }
  };
  const state = { right: stored('right'), collapsed: stored('collapsed') };

  const toggleState = name => {
    state[name] = !state[name];
    try {
      if (state[name]) {
        window.sessionStorage.setItem('homeport.bar.' + name, '1');
      } else {
        window.sessionStorage.removeItem('homeport.bar.' + name);
      }
    } catch {
      // Storage may be off: the button still moves, it just starts as before on the next page.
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

  const button = (className, path) => {
    const element = document.createElement('button');
    element.type = 'button';
    element.className = className;
    element.append(icon(path));
    return element;
  };

  const label = (element, text) => {
    element.setAttribute('aria-label', text);
    element.title = text;
  };

  const build = () => {
    const host = document.createElement('homeport-bar');
    const style = host.style;
    // Inline and important, so the app's own CSS (a "* { ... }" reset, say) can't move or restyle it by accident.
    style.setProperty('all', 'initial', 'important');
    style.setProperty('position', 'fixed', 'important');
    style.setProperty('z-index', '2147483647', 'important');
    style.setProperty('bottom', 'max(12px, env(safe-area-inset-bottom))', 'important');
    style.setProperty('display', 'block', 'important');

    const root = host.attachShadow({ mode: 'closed' });
    if (sheet && 'adoptedStyleSheets' in root) {
      root.adoptedStyleSheets = [sheet];
    } else {
      // Older browsers: a style element, which a strict CSP may refuse (the button then shows unstyled).
      const fallback = document.createElement('style');
      fallback.textContent = css;
      root.append(fallback);
    }

    const bar = document.createElement('div');
    bar.className = 'bar';

    const link = document.createElement('a');
    link.href = config.portal;
    link.setAttribute('aria-label', 'Back to HomePort');
    link.title = config.app ? `Leave ${config.app} and go back to HomePort` : 'Back to HomePort';
    const name = document.createElement('span');
    name.className = 'label';
    name.textContent = 'HomePort';
    link.append(mark(), name);

    const move = button('move', 'M6.99 11 3 15l3.99 4v-3H14v-2H6.99v-3zM21 9l-3.99-4v3H10v2h7.01v3L21 9z');
    const collapse = button('collapse', 'M15.41 7.41 14 6l-6 6 6 6 1.41-1.41L10.83 12z');

    const show = () => {
      const { right, collapsed } = state;
      style.setProperty(right ? 'right' : 'left', `max(12px, env(safe-area-inset-${right ? 'right' : 'left'}))`, 'important');
      style.removeProperty(right ? 'left' : 'right');
      bar.classList.toggle('right', right);
      bar.classList.toggle('collapsed', collapsed);
      label(move, right ? 'Move the HomePort button to the left' : 'Move the HomePort button to the right');
      label(collapse, collapsed ? 'Show the HomePort label' : 'Make the HomePort button smaller');
      collapse.setAttribute('aria-expanded', String(!collapsed));
    };
    move.addEventListener('click', () => {
      toggleState('right');
      show();
    });
    collapse.addEventListener('click', () => {
      toggleState('collapsed');
      show();
    });
    show();

    bar.append(link, move, collapse);
    root.append(bar);
    return host;
  };

  // Under <html>, not <body>: single-page apps replace their body, which would take the button with it.
  let host = build();
  document.documentElement.append(host);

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
    host = build();
    document.documentElement.append(host);
  });
  observer.observe(document.documentElement, { childList: true });
})(__HOMEPORT_BAR_CONFIG__);
