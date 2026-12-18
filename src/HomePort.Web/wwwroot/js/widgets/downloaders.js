// Download client cards (Homepage/Widgets/Downloaders): the pause and resume buttons, which only those allowed to use
// them get. A click POSTs to homepage/<type>/queue/<action> with the header homepage.js sends, then shows the new
// state; the card's next refresh brings the rest. Only text and the hidden flag are set, never HTML.
(() => {
  'use strict';

  const actions = new Set(['pause', 'resume']);

  document.addEventListener('click', async event => {
    const button = event.target instanceof Element ? event.target.closest('[data-dl-action]') : null;
    const card = button ? button.closest('[data-hp-widget]') : null;
    const action = button ? button.getAttribute('data-dl-action') : null;
    const type = card ? card.getAttribute('data-hp-widget') : null;
    if (!button || !card || !actions.has(action) || !/^[a-z0-9-]+$/.test(type || '')) {
      return;
    }

    const message = card.querySelector('[data-dl-message]');
    button.disabled = true;
    try {
      const response = await fetch(new URL(`homepage/${type}/queue/${action}`, document.baseURI), {
        method: 'POST',
        credentials: 'same-origin',
        cache: 'no-store',
        headers: { Accept: 'application/json', 'X-HomePort-Homepage': '1' },
      });
      const data = await response.json().catch(() => null);
      if (!response.ok || !data || typeof data.paused !== 'boolean') {
        throw new Error(data && typeof data.error === 'string' ? data.error : `Couldn't ${action} the queue (${response.status}).`);
      }

      card.querySelectorAll('[data-dl-action="pause"]').forEach(element => (element.hidden = data.paused));
      card.querySelectorAll('[data-dl-action="resume"]').forEach(element => (element.hidden = !data.paused));
      card.querySelectorAll('[data-dl-paused]').forEach(element => (element.hidden = !data.paused));
      if (message) {
        message.textContent = '';
        message.hidden = true;
      }
    } catch (error) {
      if (message) {
        message.textContent = error instanceof Error && error.message ? error.message : `Couldn't ${action} the queue.`;
        message.hidden = false;
      }
    } finally {
      button.disabled = false;
    }
  });
})();
