// Plex homepage card: the search box (PlexWidget.razor). It asks the search route, which checks the media search switch,
// the caller's group and their Plex blocks itself, and shows what it found as a row of posters. Text is only ever set
// with textContent, and a link is only followed when it's http(s).
(() => {
  'use strict';

  const searchPath = '/api/v2/homepage/plex/search/';
  // Each homepage tab has its own card: a new search only cancels the one running in the same box.
  const running = new WeakMap();

  const safeLink = address => {
    try {
      const url = new URL(address, location.href);
      return url.protocol === 'http:' || url.protocol === 'https:' ? url.href : null;
    } catch {
      return null;
    }
  };

  const poster = item => {
    const href = typeof item.address === 'string' ? safeLink(item.address) : null;
    const tile = document.createElement(href ? 'a' : 'span');
    tile.className = 'hp-plex-poster';
    if (href) {
      tile.href = href;
      tile.target = '_blank';
      tile.rel = 'noopener noreferrer';
    }

    const title = typeof item.title === 'string' ? item.title : '';
    tile.title = title;
    if (typeof item.imageURL === 'string' && item.imageURL !== '') {
      const image = document.createElement('img');
      image.alt = '';
      image.loading = 'lazy';
      image.decoding = 'async';
      image.src = item.imageURL;
      tile.append(image);
    }

    for (const [className, text] of [['hp-plex-poster-title', title], ['hp-plex-poster-sub', item.secondaryTitle]]) {
      const line = document.createElement('span');
      line.className = className;
      line.textContent = typeof text === 'string' ? text : '';
      tile.append(line);
    }

    return tile;
  };

  // Plain words from the status code; whatever the server or Plex said is never shown.
  const problem = status => {
    switch (status) {
      case 401:
      case 403: return "You can't search Plex here. Sign in again, or ask an admin.";
      case 409: return 'Search is switched off.';
      case 429: return 'HomePort is busy. Try again in a moment.';
      default: return "Search didn't work. Check what you typed, then try again.";
    }
  };

  const search = async (form, results) => {
    const input = form.elements.namedItem('q');
    const status = results.querySelector('[data-hp-plex-status]');
    const list = results.querySelector('[data-hp-plex-list]');
    const query = input.value.trim();
    running.get(form)?.abort();
    if (query === '') {
      results.hidden = true;
      list.replaceChildren();
      return;
    }

    const controller = new AbortController();
    running.set(form, controller);
    results.hidden = false;
    results.setAttribute('aria-busy', 'true');
    status.textContent = 'Searching…';
    try {
      const segment = query === '.' || query === '..' ? query + ' ' : query;
      const response = await fetch(searchPath + encodeURIComponent(segment), {
        credentials: 'same-origin',
        cache: 'no-store',
        headers: { Accept: 'application/json' },
        signal: controller.signal,
      });
      if (!response.ok) {
        response.body?.cancel().catch(() => {});
        list.replaceChildren();
        status.textContent = problem(response.status);
        return;
      }

      const content = (await response.json())?.response?.data?.content;
      const items = Array.isArray(content) ? content.filter(item => item && typeof item === 'object') : [];
      list.replaceChildren(...items.map(poster));
      status.textContent = items.length === 0
        ? `Nothing in Plex matches “${query}”.`
        : `${items.length} ${items.length === 1 ? 'result' : 'results'} for “${query}”`;
    } catch (error) {
      if (error?.name !== 'AbortError') {
        list.replaceChildren();
        status.textContent = problem(0);
      }
    } finally {
      if (running.get(form) === controller) {
        running.delete(form);
        results.removeAttribute('aria-busy');
      }
    }
  };

  document.addEventListener('submit', event => {
    const form = event.target instanceof HTMLFormElement && event.target.matches('[data-hp-plex-search]') ? event.target : null;
    const results = form?.parentElement?.querySelector('[data-hp-plex-results]');
    if (form && results) {
      event.preventDefault();
      search(form, results);
    }
  });

  // Escape in the box clears it and the results.
  document.addEventListener('keydown', event => {
    const input = event.key === 'Escape' && event.target instanceof HTMLInputElement ? event.target : null;
    const form = input?.closest('[data-hp-plex-search]');
    const results = form?.parentElement?.querySelector('[data-hp-plex-results]');
    if (results && !results.hidden) {
      event.preventDefault();
      input.value = '';
      search(form, results);
    }
  });
})();
