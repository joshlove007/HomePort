// HomePort homepage: every widget card (and any element with data-hp-src) fetches its JSON data, fills in the elements
// marked with data-hp-* attributes, and repeats on its own interval while it's on screen. Plain JavaScript, no build
// step. Only text and checked attribute values are set, never HTML, so data from an app can't inject markup.
//
//   data-hp-text="path"         text content (dot paths into the JSON; "." is the value itself)
//   data-hp-datetime="path"     an ISO date shown in the visitor's locale
//   data-hp-date="path"         an ISO date as a short date in the visitor's locale (22 Dec)
//   data-hp-attr="name:path"    attributes, "; " separated; href/src only take http(s) URLs, on* and style are refused
//   data-hp-show / data-hp-hide="path"   shown or hidden by truthiness (an empty list is false)
//   data-hp-class="name:path"   classes toggled by truthiness
//   data-hp-percent="path"      a bar: width as a percentage (0 to 100)
//   data-hp-list="path"         one copy of the child <template>'s first element per item, bound to that item
//
// After each load the region gets an "hp:data" event (detail = the JSON) for widgets with their own script.
//
// Cards (.hp-widget, drawn by HomepageView) also get the shared chrome: the status dot, "Updated 2m ago", the refresh
// button, the skeleton until the first load and a problem panel with Retry. A refresh never brings the skeleton back:
// the card keeps its data or its problem and the refresh icon spins. After three temporary failures in a row the card
// collapses to a "not answering since" chip in the "Not answering" strip under the grid. The panel says what went wrong in plain
// words chosen here from the status code, or from a 200 answer's `failure` field (HomepageCardFailure.cs, with the
// names of the parts that failed when the card gives them, as the calendar does); it never
// shows other text from the response, so nothing an app said (or a URL with a token in it) can end up on the page. The page header's greeting uses the browser's own clock.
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

  // The "widgets need setup" strip (Co-Admins and up): shown unless this person hid it while it named these same
  // widgets. It's kept per account (HomepageView hashes the id) and comes back once the list changes.
  const setupKey = strip => `homeport.homepage.setup.${strip.dataset.hpStore}`;
  document.querySelectorAll('[data-hp-setup]:not([data-hp-ready])').forEach(strip => {
    strip.setAttribute('data-hp-ready', '');
    let hidden = null;
    try {
      hidden = localStorage.getItem(setupKey(strip));
    } catch {
      // Storage off: the strip just shows.
    }

    strip.hidden = hidden === strip.dataset.hpSetup;
    strip.querySelector('[data-hp-setup-dismiss]')?.addEventListener('click', () => {
      try {
        localStorage.setItem(setupKey(strip), strip.dataset.hpSetup);
      } catch {
        // Hidden for this visit only.
      }

      document.querySelectorAll('[data-hp-setup]').forEach(other => {
        if (setupKey(other) === setupKey(strip) && other.dataset.hpSetup === strip.dataset.hpSetup) {
          other.hidden = true;
        }
      });
      // The button is gone: keep the keyboard on the homepage rather than back at the top of the page.
      const home = strip.closest('.hp-home');
      if (home) {
        home.tabIndex = -1;
        home.focus({ preventScroll: true });
      }
    });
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
  const bindings = '[data-hp-text], [data-hp-datetime], [data-hp-date], [data-hp-attr], [data-hp-show], [data-hp-hide], [data-hp-class], [data-hp-percent], [data-hp-list]';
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

      if (set.hpDate !== undefined) {
        const date = new Date(valueAt(data, set.hpDate));
        element.textContent = Number.isNaN(date.getTime()) ? '' : date.toLocaleDateString(undefined, { day: 'numeric', month: 'short' });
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

  // A 200 answer whose "failure" field says the card has nothing to show (HomepageCardFailure.cs); "failureNames" can
  // name the parts of a card that failed (the calendar's sources), by the names HomePort gave them. "explained": the
  // card's own fields say what's wrong, so they show instead of the problem panel.
  class CardFailure extends Error {
    constructor(kind, names, explained = false) {
      super(`Card failure ${kind}`);
      this.kind = kind;
      this.names = names;
      this.explained = explained;
    }
  }

  // A 200 answer whose body couldn't be read as JSON.
  class UnreadableError extends Error {
  }

  const isCard = region => region.classList.contains('hp-widget');

  // A chrome element of this card, not one inside a nested card.
  const part = (card, name) => [...card.querySelectorAll(`[data-hp-${name}]`)].find(element => element.closest('.hp-widget') === card);

  const titleOf = region => {
    const card = region.closest('.hp-widget');
    return (card && (part(card, 'name')?.textContent.trim() || card.dataset.hpTitle)) || 'This app';
  };

  // Plain words for what went wrong. "warn" is temporary (the app is down, the network blipped): amber, and the card
  // keeps trying. "error" needs someone to act (switched off, not set up, no access, a refused password): red, and it
  // stops retrying.
  const cause = (status, title) => {
    switch (true) {
      case status === -2: return { severity: 'warn', text: `HomePort got an answer about ${title} it couldn't read.` };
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

  // "Sonarr", "Sonarr and Holidays", "Sonarr, Radarr and Holidays", "Sonarr, Radarr and 3 more"; null without names.
  const namesOf = names => {
    const list = (Array.isArray(names) ? names : [])
      .filter(name => typeof name === 'string' && name.trim() !== '')
      .map(name => name.trim().slice(0, 60));
    if (list.length === 0) {
      return null;
    }

    if (list.length > 3) {
      return `${list.slice(0, 2).join(', ')} and ${list.length - 2} more`;
    }

    return list.length === 1 ? list[0] : `${list.slice(0, -1).join(', ')} and ${list[list.length - 1]}`;
  };

  const failureCause = (kind, title, names) => {
    const who = namesOf(names);
    switch (kind) {
      case 'credentials': return { severity: 'error', text: `${who ?? title} didn't accept the sign-in details saved in HomePort.` };
      case 'settings': return { severity: 'error', text: who ? `The settings for ${who} in HomePort need a look.` : `${title}'s settings in HomePort need a look.` };
      case 'unavailable': return { severity: 'warn', text: who ? `${who} didn't answer.` : `${title} isn't ready to answer right now.` };
      default: return { severity: 'warn', text: `${title} couldn't load.` };
    }
  };

  const problemOf = (error, title) =>
    error instanceof CardFailure ? failureCause(error.kind, title, error.names)
    : cause(error instanceof LoadError ? error.status : error instanceof UnreadableError ? -2 : error?.name === 'AbortError' ? -1 : 0, title);

  const setStatus = (card, status, label = statusLabels[status]) => {
    const dot = part(card, 'status');
    if (dot) {
      dot.dataset.status = status;
      dot.setAttribute('aria-label', label);
      dot.title = label;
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

  const fullTime = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'medium' });

  // "Updated 2m ago", the exact local time shown on hover and focus (homepage.css) and read out with it. In a narrow card
  // only "2m ago" shows; the word stays for screen readers.
  const showUpdated = card => {
    const element = part(card, 'updated');
    const at = Number(card.dataset.hpUpdatedAt);
    if (element && at > 0) {
      const full = fullTime.format(new Date(at));
      const word = document.createElement('span');
      word.className = 'hp-widget-updated-word';
      word.textContent = 'Updated ';
      const exact = document.createElement('span');
      exact.className = 'hp-visually-hidden';
      exact.textContent = ` (${full})`;
      element.replaceChildren(word, relative(Date.now() - at), exact);
      element.dataset.hpFull = full;
      element.setAttribute('datetime', new Date(at).toISOString());
    }
  };

  // Escape hides the exact-time tooltip without moving focus or the pointer; the next hover or focus shows it again.
  document.addEventListener('keydown', event => {
    if (event.key === 'Escape') {
      document.querySelectorAll('[data-hp-updated][data-hp-full]').forEach(element => {
        if (element.matches(':hover, :focus')) {
          element.setAttribute('data-hp-tip-off', '');
        }
      });
    }
  });
  const showTipAgain = event => {
    const element = event.target instanceof Element ? event.target.closest('[data-hp-updated]') : null;
    if (element && !(event.relatedTarget instanceof Node && element.contains(event.relatedTarget))) {
      element.removeAttribute('data-hp-tip-off');
    }
  };
  document.addEventListener('mouseover', showTipAgain);
  document.addEventListener('focusin', showTipAgain);

  // --- Collapsed cards ------------------------------------------------------------------------------------------
  // A card whose app hasn't answered three times in a row shrinks to one 56px row: Sonarr, "not answering since 14:02"
  // under it, Retry, and a toggle that shows the whole card again. It keeps retrying and opens up once anything works.
  const collapseAfter = 3;

  const collapsedRetry = card => card.querySelector(':scope > .hp-widget-head .hp-widget-collapsed-retry');

  const setExpanded = (card, open) => {
    card.toggleAttribute('data-hp-expanded', open);
    const toggle = part(card, 'expand');
    if (toggle) {
      toggle.setAttribute('aria-expanded', String(open));
      toggle.setAttribute('aria-label', `${open ? 'Hide' : 'Show'} details about ${titleOf(card)}`);
      toggle.title = open ? 'Hide details' : 'Show details';
    }

    const details = chips.get(card)?.querySelector('[data-hp-chip-details]');
    if (details) {
      details.setAttribute('aria-expanded', String(open));
      details.setAttribute('aria-label', `${open ? 'Hide' : 'Show'} details about ${titleOf(card)}`);
      details.title = open ? 'Hide details' : 'Show details';
    }
  };

  // --- "Not answering" strip -----------------------------------------------------------------------------------
  // A collapsed card leaves the grid, so it leaves no hole, for a chip in one strip under it (HomepageView): its logo,
  // name, "since 14:02", Retry and a toggle that brings the whole card back into the grid. Chips keep the cards' order.
  const chips = new Map();
  const chipCards = new WeakMap();
  let observer = null;

  const syncStrip = strip => {
    const count = strip.querySelectorAll('[data-hp-chip]').length;
    strip.hidden = count === 0;
    const counter = strip.querySelector('[data-hp-down-count]');
    if (counter) {
      counter.textContent = String(count);
    }
  };

  const svgOf = card => part(card, 'expand')?.querySelector('svg')?.cloneNode(true) ?? null;

  const addChip = card => {
    if (chips.has(card)) {
      return chips.get(card);
    }

    const strip = card.closest('.hp-home')?.querySelector('[data-hp-down]');
    const list = strip?.querySelector('[data-hp-down-list]');
    if (!list) {
      return null;
    }

    const title = titleOf(card);
    const chip = document.createElement('li');
    chip.className = 'hp-down-chip';
    chip.setAttribute('data-hp-chip', '');
    const logo = card.querySelector(':scope > .hp-widget-head > .hp-icon-tile')?.cloneNode(true);
    const text = document.createElement('span');
    text.className = 'hp-down-text';
    const name = document.createElement('span');
    name.className = 'hp-down-name';
    name.textContent = title;
    const since = document.createElement('span');
    since.className = 'hp-down-since';
    since.setAttribute('data-hp-chip-since', '');
    text.append(name, since);
    const retry = document.createElement('button');
    retry.type = 'button';
    retry.className = 'hp-widget-action hp-down-retry';
    retry.setAttribute('data-hp-chip-retry', '');
    retry.setAttribute('aria-label', `Retry ${title}`);
    const retryIcon = collapsedRetry(card)?.querySelector('svg')?.cloneNode(true);
    retry.append(...(retryIcon ? [retryIcon] : []), 'Retry');
    const details = document.createElement('button');
    details.type = 'button';
    details.className = 'hp-icon-button hp-widget-icon-button hp-down-details';
    details.setAttribute('data-hp-chip-details', '');
    const controls = part(card, 'expand')?.getAttribute('aria-controls');
    if (controls) {
      details.setAttribute('aria-controls', controls);
    }
    details.append(...[svgOf(card)].filter(Boolean));
    chip.append(...[logo, text, retry, details].filter(Boolean));

    const next = [...list.children].find(other => chipCards.get(other) && (card.compareDocumentPosition(chipCards.get(other)) & Node.DOCUMENT_POSITION_FOLLOWING));
    list.insertBefore(chip, next ?? null);
    chips.set(card, chip);
    chipCards.set(chip, card);
    card.setAttribute('data-hp-chipped', '');
    observer?.observe(chip);
    syncStrip(strip);
    setExpanded(card, card.hasAttribute('data-hp-expanded'));
    // Its regions may still be loading when the card folds.
    syncChipBusy(card);
    return chip;
  };

  // Whether the chip had the keyboard focus, so the caller can move it once the card is back.
  const removeChip = card => {
    const chip = chips.get(card);
    if (!chip) {
      return false;
    }

    const hadFocus = chip.contains(document.activeElement);
    const strip = chip.closest('[data-hp-down]');
    observer?.unobserve(chip);
    chip.remove();
    chips.delete(card);
    card.removeAttribute('data-hp-chipped');
    if (strip) {
      syncStrip(strip);
    }

    return hadFocus;
  };

  const sinceText = at => {
    const date = new Date(at);
    return date.toDateString() === new Date().toDateString()
      ? date.toLocaleTimeString(undefined, { hour: 'numeric', minute: '2-digit' })
      : date.toLocaleString(undefined, { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' });
  };

  const setCollapsed = (card, since) => {
    const row = part(card, 'since');
    if (!since) {
      if (card.hasAttribute('data-hp-collapsed')) {
        const chipHadFocus = removeChip(card);
        card.removeAttribute('data-hp-collapsed');
        setExpanded(card, false);
        row?.replaceChildren();
        if (chipHadFocus) {
          part(card, 'refresh')?.focus();
        }
        // Which regions count as visible just changed (see visible); any that came due meanwhile load now.
        queueMicrotask(loadStale);
      }

      return;
    }

    if (!card.hasAttribute('data-hp-collapsed')) {
      card.setAttribute('data-hp-collapsed', '');
      queueMicrotask(loadStale);
    }

    const chip = addChip(card);
    const time = () => {
      const element = document.createElement('time');
      element.dateTime = new Date(since).toISOString();
      element.textContent = sinceText(since);
      return element;
    };
    row?.replaceChildren('not answering since ', time());
    chip?.querySelector('[data-hp-chip-since]')?.replaceChildren('since ', time());
  };

  // When what had the keyboard focus disappears (a panel's Retry as the card collapses or recovers), move it to the
  // card's own refresh or Retry, or its chip's Retry, instead of losing it to the top of the page.
  const keepFocus = (card, focused) => {
    if (focused instanceof HTMLElement && focused !== document.body && card.contains(focused) && focused.getClientRects().length === 0) {
      [part(card, 'refresh'), collapsedRetry(card), chips.get(card)?.querySelector('[data-hp-chip-retry]')]
        .find(element => element && element.getClientRects().length > 0)?.focus();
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
      setExpanded(card, card.hasAttribute('data-hp-expanded'));
    }
  };

  const announcementFor = card => [...(card.closest('.hp-home')?.querySelectorAll('[data-hp-announcement]') ?? [])]
    .find(element => element.dataset.hpAnnouncement === card.dataset.hpWidget);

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
    const announcement = announcementFor(card);
    if (announcement) {
      const message = problem?.text ?? '';
      if (announcement.textContent !== message) {
        announcement.textContent = message;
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

  const isEmpty = data => data === null || data === undefined ||
    (typeof data === 'object' && !Array.isArray(data) && Object.keys(data).length === 0);

  // The card's status, "Updated" time and problem panel come from the regions that carry its data: the card's own
  // answer, and each refreshing region inside it. A card whose own answer is empty only frames its regions (Emby,
  // Jellyfin, Plex with now playing off), so that answer counts only when it fails. Results are kept per region, so one region's success never
  // hides another's failure.
  const cardRegions = card => regions.filter(region => region === card || (card.contains(region) && region.closest('.hp-widget') === card));

  const refreshCard = card => {
    const focused = document.activeElement;
    const results = cardRegions(card).map(region => state.get(region).result).filter(Boolean);
    if (results.length === 0) {
      // Only an empty frame so far: still waiting for the regions that carry the data.
      card.dataset.hpState = 'loading';
      setStatus(card, 'loading');
      showProblem(card, null);
      setCollapsed(card, 0);
      keepFocus(card, focused);
      return;
    }

    const good = results.filter(result => result.ok);
    const bad = results.filter(result => !result.ok);
    const blocking = bad.find(result => result.problem.severity === 'error');
    if (good.length > 0) {
      const first = !card.hasAttribute('data-hp-loaded');
      card.setAttribute('data-hp-loaded', '');
      // The latest success of any region, so the time never goes back when the region that loaded last then fails.
      card.dataset.hpUpdatedAt = String(Math.max(Number(card.dataset.hpUpdatedAt) || 0, ...good.map(result => result.at)));
      showUpdated(card);
      syncTitle(card);
      if (first) {
        // Regions inside the card were hidden behind the skeleton until now.
        loadStale();
      }
    }

    if (bad.length === 0) {
      card.dataset.hpState = 'ready';
      setStatus(card, 'ok');
      showProblem(card, null);
    } else if (good.length === 0) {
      const shown = blocking ?? bad[0];
      card.dataset.hpState = 'error';
      setStatus(card, blocking ? 'error' : 'warn');
      if (shown.explained) {
        // The card's own fields say what's wrong (HomepageCardFailure.cs, failureExplained).
        card.setAttribute('data-hp-loaded', '');
      }

      showProblem(card, shown.explained ? null : shown.problem);
    } else {
      // Some of it worked: the regions that failed say so in their own line, the card's own failure in its panel.
      const own = state.get(card).result;
      card.dataset.hpState = 'partial';
      setStatus(card, blocking ? 'error' : 'warn', 'Part of this couldn\'t refresh');
      showProblem(card, own && !own.ok ? own.problem : null);
    }

    // Nothing worked, it's the temporary kind, and every failing part has failed three times running: one row.
    const failing = cardRegions(card).map(region => state.get(region)).filter(entry => entry.result && !entry.result.ok);
    const collapse = good.length === 0 && !blocking && failing.length > 0 && failing.every(entry => entry.failures >= collapseAfter);
    setCollapsed(card, collapse ? Math.min(...failing.map(entry => entry.since)) : 0);
    keepFocus(card, focused);
  };

  // --- Loading and refreshing ---------------------------------------------------------------------------------
  // A card only refreshes while it can be seen (its tab is open and the browser tab is in front); one that came due
  // while hidden loads as soon as it's visible again. After a temporary failure it tries again sooner or later,
  // whatever its interval (even "load once"): after 5 s, then twice as long each time up to 5 minutes, back to its
  // own interval once it works. A card with a problem someone has to fix waits for Retry.
  const maximumRetryDelay = 300000;
  const state = new Map(regions.map(region => [region, { timer: 0, busy: false, stale: false, blocked: false, failures: 0, since: 0, result: null }]));
  // A region inside a collapsed card is hidden with the card's body, but it's what the card waits on: it counts as
  // visible whenever the card itself is (or, once the card has left the grid, its chip in the strip), so it keeps
  // retrying and its success can reopen the card.
  const visible = region => {
    if (document.hidden) {
      return false;
    }

    const folded = region.closest('.hp-widget[data-hp-src][data-hp-collapsed]:not([data-hp-expanded])');
    return (folded ? chips.get(folded) ?? folded : region).getClientRects().length > 0;
  };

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

  // A chip's Retry spins while its card or any region the card owns is loading (Jellyfin and Emby load through their
  // regions), automatic retries and Retry alike, and stops only once all of them are done.
  const syncChipBusy = region => {
    const owner = region.closest('.hp-widget[data-hp-src]');
    const chip = owner ? chips.get(owner) : null;
    if (chip) {
      if (cardRegions(owner).some(other => state.get(other).busy)) {
        chip.setAttribute('aria-busy', 'true');
      } else {
        chip.removeAttribute('aria-busy');
      }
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
    syncChipBusy(region);
    // The skeleton only stands in before anything is known. A card already showing data or a problem keeps it while
    // it refreshes; its refresh icon spins (homepage.css) instead of the card flickering back to grey lines.
    if (card && !region.hasAttribute('data-hp-loaded') && cardRegions(region).every(other => !state.get(other).result)) {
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
      if (!response.ok) {
        // Its text is never shown, so it isn't read.
        response.body?.cancel().catch(() => {});
        throw new LoadError(response.status);
      }

      // Reading the body can still time out (AbortError) or fail; both reach the catch below as failures.
      const data = await response.json().catch(error => {
        throw error?.name === 'AbortError' ? error : new UnreadableError();
      });
      if (data && typeof data === 'object' && typeof data.failure === 'string' && data.failure !== '') {
        const explained = card && data.failureExplained === true;
        if (explained) {
          bind(region, data);
        }

        throw new CardFailure(data.failure, data.failureNames, explained);
      }

      entry.blocked = false;
      entry.failures = 0;
      entry.since = 0;
      // An empty answer from a card that only frames its regions carries no data, so it doesn't count either way.
      entry.result = card && region.hasAttribute('data-hp-regions') && isEmpty(data) ? null : { ok: true, at: Date.now() };
      bind(region, data);
      if (!card) {
        showError(region, null);
      }

      region.dispatchEvent(new CustomEvent('hp:data', { bubbles: true, detail: data }));
    } catch (error) {
      const problem = problemOf(error, titleOf(region));
      // A card that explains its own problem still shows live parts (SHIP's broker line): it keeps its own interval.
      const explained = error instanceof CardFailure && error.explained;
      entry.blocked = problem.severity === 'error' && !explained;
      entry.failures = entry.blocked || explained ? 0 : Math.min(entry.failures + 1, 32);
      entry.since = entry.failures === 0 ? 0 : entry.failures === 1 || !entry.since ? Date.now() : entry.since;
      entry.result = { ok: false, problem, explained };
      if (!card) {
        showError(region, problem.text);
      }
    } finally {
      clearTimeout(timeout);
      region.removeAttribute('aria-busy');
      entry.busy = false;
      syncChipBusy(region);
      const owner = region.closest('.hp-widget[data-hp-src]');
      if (owner && state.has(owner)) {
        refreshCard(owner);
      }

      schedule(region);
    }
  };

  const loadStale = () => regions.filter(region => state.get(region).stale && visible(region)).forEach(load);

  // Refresh and Retry: the card and every region inside it, now. A chip's Retry and details toggle act on its card.
  const retryCard = card => {
    const announcement = announcementFor(card);
    if (announcement) {
      announcement.textContent = '';
    }
    load(card);
    regions.filter(region => region !== card && card.contains(region) && visible(region)).forEach(load);
  };

  document.addEventListener('click', event => {
    const target = event.target instanceof Element ? event.target : null;
    const chip = target?.closest('[data-hp-chip]');
    const chipCard = chip ? chipCards.get(chip) : null;
    if (chipCard && state.has(chipCard)) {
      if (target.closest('[data-hp-chip-retry]')) {
        retryCard(chipCard);
      } else if (target.closest('[data-hp-chip-details]')) {
        const open = !chipCard.hasAttribute('data-hp-expanded');
        setExpanded(chipCard, open);
        loadStale();
        if (open) {
          part(chipCard, 'expand')?.focus({ preventScroll: true });
          chipCard.scrollIntoView({ block: 'nearest', behavior: matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth' });
        }
      }

      return;
    }

    const toggle = target?.closest('[data-hp-expand]');
    const expandable = toggle?.closest('.hp-widget[data-hp-src]');
    if (expandable && state.has(expandable)) {
      const open = !expandable.hasAttribute('data-hp-expanded');
      setExpanded(expandable, open);
      loadStale();
      // Folded back into its chip: the keyboard carries on from there.
      if (!open) {
        chips.get(expandable)?.querySelector('[data-hp-chip-details]')?.focus();
      }

      return;
    }

    const button = target?.closest('[data-hp-refresh], [data-hp-retry]');
    const card = button?.closest('.hp-widget[data-hp-src]');
    if (!card || !state.has(card)) {
      return;
    }

    retryCard(card);
  });

  document.addEventListener('visibilitychange', loadStale);
  if ('IntersectionObserver' in window) {
    observer = new IntersectionObserver(entries => {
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
