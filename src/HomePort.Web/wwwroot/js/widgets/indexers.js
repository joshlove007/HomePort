// Indexer search cards (Jackett and Prowlarr): the search box and each result's "send" button. homepage.js fills in the
// rest of the card; this only talks to the card's own routes (/homepage/<type>/search and /download) with the homepage
// header, and only ever sets text and checked http(s) links, never HTML. The server decides who may send a result on and
// checks it again on every call.
(() => {
  'use strict';

  const types = new Set(['jackett', 'prowlarr']);

  const cardOf = element => {
    const card = element instanceof Element ? element.closest('[data-hp-widget]') : null;
    return card && types.has(card.dataset.hpWidget) ? card : null;
  };

  const text = value => (typeof value === 'string' ? value : '');

  const say = (card, message, failed = false) => {
    const line = card.querySelector('[data-hp-idx-message]');
    if (line) {
      line.textContent = message || '';
      line.hidden = !message;
      line.classList.toggle('hp-idx-failed', Boolean(message) && failed);
    }
  };

  const call = async (card, route, init = {}) => {
    const url = new URL(`homepage/${card.dataset.hpWidget}/${route}`, document.baseURI);
    const headers = { Accept: 'application/json', 'X-HomePort-Homepage': '1' };
    if (init.body) {
      headers['Content-Type'] = 'application/json';
    }

    const response = await fetch(url, { ...init, credentials: 'same-origin', cache: 'no-store', headers });
    const data = await response.json().catch(() => null);
    if (!response.ok) {
      throw new Error(data && typeof data.error === 'string' ? data.error : `That didn't work (${response.status}).`);
    }

    return data || {};
  };

  const resultItem = (card, result, sendLabel) => {
    const item = document.createElement('li');
    item.className = 'hp-idx-item';
    const title = document.createElement('p');
    title.className = 'hp-idx-title';
    title.textContent = text(result.title);
    title.title = text(result.title);

    const source = document.createElement('p');
    source.className = 'hp-idx-meta';
    source.textContent = [text(result.indexer), text(result.category)].filter(Boolean).join(' · ');
    const meta = document.createElement('p');
    meta.className = 'hp-idx-meta';
    meta.textContent = text(result.meta);
    item.append(title, source, meta);

    const actions = document.createElement('div');
    actions.className = 'hp-idx-actions';
    const details = text(result.details);
    if (/^https?:\/\//i.test(details)) {
      const link = document.createElement('a');
      link.className = 'hp-idx-link';
      link.href = details;
      link.target = '_blank';
      link.rel = 'noopener noreferrer';
      link.referrerPolicy = 'no-referrer';
      link.textContent = 'Details';
      link.setAttribute('aria-label', `Details for ${text(result.title)} (opens in a new tab)`);
      actions.append(link);
    }

    const key = text(result.send);
    if (key && sendLabel) {
      const button = document.createElement('button');
      button.type = 'button';
      button.textContent = sendLabel;
      button.setAttribute('aria-label', `${sendLabel}: ${text(result.title)}`);
      button.addEventListener('click', async () => {
        button.disabled = true;
        try {
          const answer = await call(card, 'download', { method: 'POST', body: JSON.stringify({ send: key }) });
          const done = document.createElement('span');
          done.className = 'hp-idx-sent';
          done.textContent = 'Sent';
          button.replaceWith(done);
          say(card, text(answer.message) || 'Sent.');
        } catch (error) {
          button.disabled = false;
          say(card, error.message, true);
        }
      });
      actions.append(button);
    }

    if (actions.childElementCount > 0) {
      item.append(actions);
    }

    return item;
  };

  document.addEventListener('submit', async event => {
    const form = event.target;
    const card = cardOf(form);
    if (!card || !(form instanceof HTMLFormElement) || !form.matches('[data-hp-idx-search]')) {
      return;
    }

    event.preventDefault();
    const list = card.querySelector('[data-hp-idx-results]');
    const more = card.querySelector('[data-hp-idx-more]');
    const button = form.querySelector('button');
    const query = (form.elements.q?.value || '').trim();
    button.disabled = true;
    say(card, 'Searching…');
    try {
      const data = await call(card, `search?q=${encodeURIComponent(query)}`);
      const results = Array.isArray(data.results) ? data.results : [];
      list.replaceChildren(...results.map(result => resultItem(card, result, text(data.sendLabel))));
      list.hidden = results.length === 0;
      more.textContent = text(data.more);
      more.hidden = !data.more;
      const found = results.length === 0 ? 'Nothing found.' : `${results.length} result${results.length === 1 ? '' : 's'}.`;
      say(card, [found, text(data.note)].filter(Boolean).join(' '));
    } catch (error) {
      list.hidden = true;
      more.hidden = true;
      say(card, error.message, true);
    } finally {
      button.disabled = false;
    }
  });
})();
