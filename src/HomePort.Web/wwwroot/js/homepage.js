// HomePort homepage: every widget card (and any element with data-hp-src) fetches its JSON data, fills in the elements
// marked with data-hp-* attributes, and repeats on its own interval while it's on screen. Plain JavaScript, no build
// step. Only text and checked attribute values are set, never HTML, so data from an app can't inject markup.
//
//   data-hp-text="path"         text content (dot paths into the JSON; "." is the value itself)
//   data-hp-datetime="path"     an ISO date shown in the visitor's locale
//   data-hp-attr="name:path"    attributes, "; " separated; href/src only take http(s) URLs, on* and style are refused
//   data-hp-show / data-hp-hide="path"   shown or hidden by truthiness (an empty list is false)
//   data-hp-class="name:path"   classes toggled by truthiness
//   data-hp-percent="path"      a bar: width as a percentage (0 to 100)
//   data-hp-list="path"         one copy of the child <template>'s first element per item, bound to that item
//
// After each load the region gets an "hp:data" event (detail = the JSON) for widgets with their own script.
//
// Cards (.hp-widget, drawn by HomepageView) also get the shared chrome: the status dot, "Updated 2m ago", the refresh
// button, the skeleton until the first load and a problem panel with Retry. The panel says what went wrong in plain
// words chosen here from the status code; it never shows text from the response, so nothing an app said (or a URL
// with a token in it) can end up on the page. The page header's greeting uses the browser's own clock.
(() => {
  'use strict';

  // The greeting: "Good afternoon, Josh" and today's date, in the visitor's local time and language.
  document.querySelectorAll('[data-hp-greeting]:not([data-hp-ready])').forEach(heading => {
    heading.setAttribute('data-hp-ready', '');
    const now = new Date();
    const hour = now.getHours();
    const part = hour >= 5 && hour < 12 ? 'Good morning' : hour >= 12 && hour < 18 ? 'Good afternoon' : 'Good evening';
    const name = heading.dataset.hpName;
    heading.textContent = name ? `${part}, ${name}` : part;
    const date = heading.parentElement?.querySelector('[data-hp-today]');
    if (date) {
      date.textContent = now.toLocaleDateString(undefined, { weekday: 'long', day: 'numeric', month: 'long', year: 'numeric' });
      date.setAttribute('datetime', `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, '0')}-${String(now.getDate()).padStart(2, '0')}`);
    }
  });

  // Each region is set up once, even if this script ends up on the page more than once.
  const regions = [...document.querySelectorAll('[data-hp-src]:not([data-hp-ready])')];
  if (regions.length === 0) {
    return;
  }

  regions.forEach(region => region.setAttribute('data-hp-ready', ''));

  // Cards with refreshing regions inside keep their body visible (homepage.css), whatever the card's own load does,
  // so those regions load and refresh on their own.
  regions
    .filter(region => region.classList.contains('hp-widget') && regions.some(other => other !== region && region.contains(other)))
    .forEach(card => card.setAttribute('data-hp-regions', ''));

  const minimumInterval = 5000;
  const maximumListItems = 500;
  const bindings = '[data-hp-text], [data-hp-datetime], [data-hp-attr], [data-hp-show], [data-hp-hide], [data-hp-class], [data-hp-percent], [data-hp-list]';
  const urlAttributes = new Set(['href', 'src', 'action', 'formaction', 'poster', 'cite', 'xlink:href']);

  const valueAt = (data, path) => {
    const trimmed = (path || '').trim();
    if (trimmed === '' || trimmed === '.') {
      return data;
    }

    return trimmed.split('.').reduce((value, key) => (value === null || value === undefined ? undefined : value[key]), data);
  };

  const truthy = value => (Array.isArray(value) ? value.length > 0 : Boolean(value) && value !== '0' && value !== 'false');

  const pairs = text => (text || '').split(';')
    .map(part => part.split(':'))
    .filter(part => part.length >= 2)
    .map(([name, ...path]) => [name.trim(), path.join(':').trim()])
    .filter(([name]) => name !== '');

  const safeUrl = value => {
    try {
      // Relative to the page's <base href="/">, so links work the same on /tab/<name> deep links.
      const url = new URL(String(value).trim(), document.baseURI);
      return url.protocol === 'http:' || url.protocol === 'https:' ? url.href : null;
    } catch {
      return null;
    }
  };

  const setAttribute = (element, rawName, value) => {
    const name = rawName.toLowerCase();
    if (name.startsWith('on') || name === 'style' || name === 'srcdoc' || name.startsWith('data-hp-')) {
      return;
    }

    const text = value === null || value === undefined || value === false ? null
      : urlAttributes.has(name) ? safeUrl(value)
      : value === true ? '' : String(value);
    if (text === null) {
      element.removeAttribute(name);
    } else {
      element.setAttribute(name, text);
    }
  };

  // Each element is filled from the nearest data region or list item around it (itself included).
  const scopeOf = element => element.closest('[data-hp-src], [data-hp-item]');

  const renderList = (container, items) => {
    const template = container.querySelector(':scope > template');
    container.querySelectorAll(':scope > [data-hp-item]').forEach(item => item.remove());
    const list = Array.isArray(items) ? items : items && typeof items === 'object' ? Object.values(items) : [];
    container.toggleAttribute('data-hp-empty', list.length === 0);
    if (!template) {
      return;
    }

    for (const item of list.slice(0, maximumListItems)) {
      const element = template.content.firstElementChild?.cloneNode(true);
      if (element) {
        element.setAttribute('data-hp-item', '');
        container.appendChild(element);
        bind(element, item);
      }
    }
  };

  const bind = (root, data) => {
    for (const element of [root, ...root.querySelectorAll(bindings)]) {
      if (scopeOf(element) !== root) {
        continue;
      }

      const set = element.dataset;
      if (set.hpText !== undefined) {
        const value = valueAt(data, set.hpText);
        element.textContent = value === null || value === undefined || typeof value === 'object' ? '' : String(value);
      }

      if (set.hpDatetime !== undefined) {
        const date = new Date(valueAt(data, set.hpDatetime));
        element.textContent = Number.isNaN(date.getTime()) ? '' : date.toLocaleString();
      }

      if (set.hpAttr !== undefined) {
        pairs(set.hpAttr).forEach(([name, path]) => setAttribute(element, name, valueAt(data, path)));
      }

      if (set.hpShow !== undefined) {
        element.hidden = !truthy(valueAt(data, set.hpShow));
      }

      if (set.hpHide !== undefined) {
        element.hidden = truthy(valueAt(data, set.hpHide));
      }

      if (set.hpClass !== undefined) {
        pairs(set.hpClass).forEach(([name, path]) => element.classList.toggle(name, truthy(valueAt(data, path))));
      }

      if (set.hpPercent !== undefined) {
        const percent = Math.min(100, Math.max(0, Number(valueAt(data, set.hpPercent)) || 0));
        element.style.width = `${percent}%`;
      }

      if (set.hpList !== undefined) {
        renderList(element, valueAt(data, set.hpList));
      }
    }
  };

  // --- Card chrome ------------------------------------------------------------------------------------------------
  const requestTimeout = 45000;
  const statusLabels = { loading: 'Loading', ok: 'Up to date', warn: "Couldn't refresh", error: 'Needs attention' };

  class LoadError extends Error {
    constructor(status) {
      super(`HTTP ${status}`);
      this.status = status;
    }
  }

  const isCard = region => region.classList.contains('hp-widget');

  // A chrome element of this card, not one inside a nested card.
  const part = (card, name) => [...card.querySelectorAll(`[data-hp-${name}]`)].find(element => element.closest('.hp-widget') === card);

  const titleOf = region => {
    const card = region.closest('.hp-widget');
    return (card && (part(card, 'name')?.textContent.trim() || card.dataset.hpTitle)) || 'This app';
  };

  // Plain words for what went wrong. "warn" is temporary (the app is down, the network blipped): amber, and the card
  // keeps trying. "error" needs someone to act (switched off, not set up, no access): red, and it stops retrying.
  const cause = (status, title) => {
    switch (true) {
      case status === -1: return { severity: 'warn', text: `${title} is taking too long to answer. It may be busy.` };
      case status === 0: return { severity: 'warn', text: "Can't reach HomePort right now. Check your connection, then try again." };
      case status === 401: return { severity: 'error', text: 'Your session has ended. Sign in again to see this.' };
      case status === 403: return { severity: 'error', text: "You don't have access to this widget any more." };
      case status === 409: return { severity: 'error', text: `${title} has been switched off.` };
      case status === 422: return { severity: 'error', text: `${title} isn't set up yet.` };
      case status === 429: return { severity: 'warn', text: 'HomePort is busy. It will try again shortly.' };
      case status >= 500: return { severity: 'warn', text: `Can't reach ${title} right now. It may be offline or restarting.` };
      default: return { severity: 'warn', text: `${title} couldn't load.` };
    }
  };

  const setStatus = (card, status) => {
    const dot = part(card, 'status');
    if (dot) {
      dot.dataset.status = status;
      dot.setAttribute('aria-label', statusLabels[status]);
      dot.title = statusLabels[status];
    }
  };

  const relative = ms => {
    const seconds = Math.round(ms / 1000);
    if (seconds < 45) {
      return 'just now';
    }

    const minutes = Math.round(seconds / 60);
    if (minutes < 60) {
      return `${minutes}m ago`;
    }

    const hours = Math.round(minutes / 60);
    return hours < 24 ? `${hours}h ago` : `${Math.round(hours / 24)}d ago`;
  };

  const showUpdated = card => {
    const element = part(card, 'updated');
    const at = Number(card.dataset.hpUpdatedAt);
    if (element && at > 0) {
      element.textContent = `Updated ${relative(Date.now() - at)}`;
      element.title = new Date(at).toLocaleString();
      element.setAttribute('datetime', new Date(at).toISOString());
    }
  };

  // A widget's own heading (which may carry a custom title from its settings) becomes the header row's name.
  const syncTitle = card => {
    const own = [...card.querySelectorAll('.hp-widget-title')].find(element => element.closest('.hp-widget') === card);
    const text = own && !own.hidden ? own.textContent.trim() : '';
    const name = part(card, 'name');
    const title = text || card.dataset.hpTitle || '';
    if (name && title) {
      name.textContent = title;
      card.setAttribute('aria-label', title);
      part(card, 'refresh')?.setAttribute('aria-label', `Refresh ${title}`);
    }
  };

  const showProblem = (card, problem) => {
    const panel = part(card, 'problem');
    if (!panel) {
      return;
    }

    panel.hidden = !problem;
    if (problem) {
      panel.dataset.severity = problem.severity;
      const text = part(card, 'problem-text');
      if (text) {
        text.textContent = problem.text;
      }
    }
  };

  // Inline error line of a region inside a card (Plex's now playing...): plain words too.
  const showError = (region, message) => {
    region.dataset.hpState = message ? 'error' : 'ready';
    const target = [...region.querySelectorAll('[data-hp-error]')].find(element => scopeOf(element) === region);
    if (target) {
      target.textContent = message || '';
      target.hidden = !message;
    }
  };

  const loaded = card => {
    const first = !card.hasAttribute('data-hp-loaded');
    card.setAttribute('data-hp-loaded', '');
    card.dataset.hpState = 'ready';
    card.dataset.hpUpdatedAt = String(Date.now());
    setStatus(card, 'ok');
    showUpdated(card);
    showProblem(card, null);
    syncTitle(card);
    if (first) {
      // Regions inside the card were hidden behind the skeleton until now.
      loadStale();
    }
  };

  const failed = (card, problem) => {
    card.dataset.hpState = 'error';
    setStatus(card, problem.severity);
    showProblem(card, problem);
  };

  // --- Loading and refreshing ---------------------------------------------------------------------------------
  // A card only refreshes while it can be seen (its tab is open and the browser tab is in front); one that came due
  // while hidden loads as soon as it's visible again. After a temporary failure it tries again sooner or later,
  // whatever its interval (even "load once"): after 5 s, then twice as long each time up to 5 minutes, back to its
  // own interval once it works. A card with a problem someone has to fix waits for Retry.
  const maximumRetryDelay = 300000;
  const state = new Map(regions.map(region => [region, { timer: 0, busy: false, stale: false, blocked: false, failures: 0 }]));
  const visible = region => !document.hidden && region.getClientRects().length > 0;

  const schedule = region => {
    const interval = Number(region.dataset.hpInterval);
    const entry = state.get(region);
    clearTimeout(entry.timer);
    const delay = entry.blocked ? 0
      : entry.failures > 0 ? Math.min(minimumInterval * 2 ** (entry.failures - 1), maximumRetryDelay)
      : interval > 0 ? Math.max(interval, minimumInterval) : 0;
    if (delay > 0) {
      entry.timer = setTimeout(() => (visible(region) ? load(region) : (entry.stale = true)), delay);
    }
  };

  const load = async region => {
    const entry = state.get(region);
    if (entry.busy) {
      return;
    }

    entry.busy = true;
    entry.stale = false;
    const card = isCard(region);
    region.setAttribute('aria-busy', 'true');
    if (card && !region.hasAttribute('data-hp-loaded')) {
      region.dataset.hpState = 'loading';
      setStatus(region, 'loading');
    }

    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), requestTimeout);
    try {
      const response = await fetch(region.dataset.hpSrc, {
        credentials: 'same-origin',
        cache: 'no-store',
        headers: { Accept: 'application/json', 'X-HomePort-Homepage': '1' },
        signal: controller.signal,
      });
      const data = await response.json().catch(() => null);
      if (!response.ok) {
        throw new LoadError(response.status);
      }

      entry.blocked = false;
      entry.failures = 0;
      bind(region, data);
      if (card) {
        loaded(region);
      } else {
        showError(region, null);
      }

      region.dispatchEvent(new CustomEvent('hp:data', { bubbles: true, detail: data }));
    } catch (error) {
      const status = error instanceof LoadError ? error.status : error?.name === 'AbortError' ? -1 : 0;
      const problem = cause(status, titleOf(region));
      entry.blocked = problem.severity === 'error';
      entry.failures = entry.blocked ? 0 : Math.min(entry.failures + 1, 32);
      if (card) {
        failed(region, problem);
      } else {
        showError(region, problem.text);
      }
    } finally {
      clearTimeout(timeout);
      region.removeAttribute('aria-busy');
      entry.busy = false;
      schedule(region);
    }
  };

  const loadStale = () => regions.filter(region => state.get(region).stale && visible(region)).forEach(load);

  // Refresh and Retry: the card and every region inside it, now.
  document.addEventListener('click', event => {
    const button = event.target instanceof Element ? event.target.closest('[data-hp-refresh], [data-hp-retry]') : null;
    const card = button?.closest('.hp-widget[data-hp-src]');
    if (!card || !state.has(card)) {
      return;
    }

    load(card);
    regions.filter(region => region !== card && card.contains(region) && visible(region)).forEach(load);
  });

  document.addEventListener('visibilitychange', loadStale);
  if ('IntersectionObserver' in window) {
    const observer = new IntersectionObserver(entries => {
      if (entries.some(entry => entry.isIntersecting)) {
        loadStale();
      }
    });
    regions.forEach(region => observer.observe(region));
  }

  const cards = regions.filter(isCard);
  setInterval(() => cards.forEach(showUpdated), 30000);

  regions.forEach(region => (visible(region) ? load(region) : (state.get(region).stale = true)));
})();
