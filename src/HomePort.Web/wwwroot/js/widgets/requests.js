// Request widgets (Seerr and Ombi): the search box and the approve, decline and delete buttons. homepage.js fills in
// the list; this only talks to the card's own routes (/homepage/<type>/search, /request, /manage) with the homepage
// header, and only ever sets text, never HTML. The server decides who may do what and checks it again on every call.
(() => {
  'use strict';

  const types = new Set(['overseerr', 'ombi']);
  const confirmations = {
    deny: 'Decline this request?',
    delete: 'Delete this request?',
  };
  const done = {
    approve: 'Approved',
    deny: 'Declined',
  };

  const cardOf = element => {
    const card = element instanceof Element ? element.closest('[data-hp-widget]') : null;
    return card && types.has(card.dataset.hpWidget) ? card : null;
  };

  const say = (card, text) => {
    const message = card.querySelector('.hp-requests-message');
    if (message) {
      message.textContent = text || '';
      message.hidden = !text;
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

  const text = value => (typeof value === 'string' ? value : '');

  const resultItem = (card, result) => {
    const item = document.createElement('li');
    item.className = 'hp-requests-item';
    const row = document.createElement('div');
    row.className = 'hp-requests-row';
    const title = document.createElement('span');
    title.className = 'hp-requests-title';
    title.textContent = text(result.title);
    title.title = text(result.title);
    const year = document.createElement('span');
    year.className = 'hp-requests-year';
    year.textContent = text(result.year);
    row.append(title, year);

    const meta = document.createElement('div');
    meta.className = 'hp-requests-meta';
    const kind = document.createElement('span');
    kind.textContent = text(result.typeLabel);
    const status = document.createElement('span');
    status.className = 'hp-requests-status';
    status.textContent = text(result.status);
    meta.append(status, kind);
    item.append(row, meta);

    if (result.canRequest === true) {
      const actions = document.createElement('div');
      actions.className = 'hp-requests-actions';
      const button = document.createElement('button');
      button.type = 'button';
      button.textContent = 'Request';
      button.addEventListener('click', async () => {
        button.disabled = true;
        try {
          const answer = await call(card, 'request', { method: 'POST', body: JSON.stringify({ type: text(result.type), id: text(result.id) }) });
          status.textContent = text(answer.message) || 'Requested';
          button.remove();
          say(card, `Requested ${text(result.title)}.`);
        } catch (error) {
          button.disabled = false;
          say(card, error.message);
        }
      });
      actions.append(button);
      item.append(actions);
    }

    return item;
  };

  document.addEventListener('submit', async event => {
    const form = event.target;
    const card = cardOf(form);
    if (!card || !form.matches('.hp-requests-search')) {
      return;
    }

    event.preventDefault();
    const list = card.querySelector('.hp-requests-results');
    const button = form.querySelector('button');
    const query = (form.elements.q?.value || '').trim();
    button.disabled = true;
    say(card, 'Searching…');
    try {
      const data = await call(card, `search?q=${encodeURIComponent(query)}`);
      const results = Array.isArray(data.results) ? data.results : [];
      list.replaceChildren(...results.map(result => resultItem(card, result)));
      list.hidden = results.length === 0;
      say(card, results.length === 0 ? 'Nothing found.' : '');
    } catch (error) {
      list.hidden = true;
      say(card, error.message);
    } finally {
      button.disabled = false;
    }
  });

  document.addEventListener('click', async event => {
    const button = event.target instanceof Element ? event.target.closest('[data-rq-action]') : null;
    const card = button && cardOf(button);
    const item = button?.closest('[data-rq-id]');
    if (!card || !item) {
      return;
    }

    const action = button.dataset.rqAction;
    if (confirmations[action] && !window.confirm(confirmations[action])) {
      return;
    }

    const buttons = [...item.querySelectorAll('[data-rq-action]')];
    buttons.forEach(b => (b.disabled = true));
    try {
      await call(card, 'manage', { method: 'POST', body: JSON.stringify({ action, id: item.dataset.rqId, type: item.dataset.rqType }) });
      if (action === 'delete') {
        item.remove();
      } else {
        const status = item.querySelector('.hp-requests-status');
        if (status) {
          status.textContent = done[action] || '';
        }

        item.classList.remove('hp-requests-pending');
        buttons.filter(b => b.dataset.rqAction !== 'delete').forEach(b => (b.hidden = true));
      }

      say(card, '');
    } catch (error) {
      say(card, error.message);
    } finally {
      buttons.forEach(b => (b.disabled = false));
    }
  });
})();
