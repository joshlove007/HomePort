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
(() => {
  'use strict';

  // Each region is set up once, even if this script ends up on the page more than once.
  const regions = [...document.querySelectorAll('[data-hp-src]:not([data-hp-ready])')];
  if (regions.length === 0) {
    return;
  }

  regions.forEach(region => region.setAttribute('data-hp-ready', ''));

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

  const showError = (region, message) => {
    region.dataset.hpState = message ? 'error' : 'ready';
    const target = [...region.querySelectorAll('[data-hp-error]')].find(element => scopeOf(element) === region);
    if (target) {
      target.textContent = message || '';
      target.hidden = !message;
    }
  };

  // --- Loading and refreshing ---------------------------------------------------------------------------------
  // A card only refreshes while it can be seen (its tab is open and the browser tab is in front); one that came due
  // while hidden loads as soon as it's visible again.
  const state = new Map(regions.map(region => [region, { timer: 0, busy: false, stale: false }]));
  const visible = region => !document.hidden && region.getClientRects().length > 0;

  const schedule = region => {
    const interval = Number(region.dataset.hpInterval);
    const entry = state.get(region);
    clearTimeout(entry.timer);
    if (interval > 0) {
      entry.timer = setTimeout(() => (visible(region) ? load(region) : (entry.stale = true)), Math.max(interval, minimumInterval));
    }
  };

  const load = async region => {
    const entry = state.get(region);
    if (entry.busy) {
      return;
    }

    entry.busy = true;
    entry.stale = false;
    try {
      const response = await fetch(region.dataset.hpSrc, { credentials: 'same-origin', cache: 'no-store', headers: { Accept: 'application/json', 'X-HomePort-Homepage': '1' } });
      const data = await response.json().catch(() => null);
      if (!response.ok) {
        throw new Error(data && typeof data.error === 'string' ? data.error : `Couldn't load this (${response.status}).`);
      }

      bind(region, data);
      showError(region, null);
      region.dispatchEvent(new CustomEvent('hp:data', { bubbles: true, detail: data }));
    } catch (error) {
      showError(region, error instanceof Error && error.message ? error.message : "Couldn't load this.");
    } finally {
      entry.busy = false;
      schedule(region);
    }
  };

  const loadStale = () => regions.filter(region => state.get(region).stale && visible(region)).forEach(load);

  document.addEventListener('visibilitychange', loadStale);
  if ('IntersectionObserver' in window) {
    const observer = new IntersectionObserver(entries => {
      if (entries.some(entry => entry.isIntersecting)) {
        loadStale();
      }
    });
    regions.forEach(region => observer.observe(region));
  }

  regions.forEach(region => (visible(region) ? load(region) : (state.get(region).stale = true)));
})();
