// The Chat plugin's page (ChatPage.razor): sends messages, listens for new and deleted ones (server-sent events) and
// lets Co-Admins delete them. Message text is only ever set with textContent, never as HTML.
(() => {
  const root = document.querySelector('[data-chat]');
  if (!root) {
    return;
  }

  const api = root.dataset.api;
  const me = root.dataset.me ? Number(root.dataset.me) : null;
  const canDelete = root.dataset.canDelete === 'true';
  const limit = Number(root.dataset.limit) > 0 ? Number(root.dataset.limit) : 200;
  const log = root.querySelector('[data-chat-log]');
  const empty = root.querySelector('[data-chat-empty]');
  const form = root.querySelector('[data-chat-form]');
  const input = form.querySelector('textarea');
  const status = root.querySelector('[data-chat-status]');
  const headers = { 'X-HomePort-Chat': '1' };
  const smooth = window.matchMedia('(prefers-reduced-motion: no-preference)').matches;
  const deleteIcon = 'M6 19c0 1.1.9 2 2 2h8c1.1 0 2-.9 2-2V7H6v12zM19 4h-3.5l-1-1h-5l-1 1H5v2h14V4z';
  const timeFormat = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' });

  const atBottom = () => log.scrollHeight - log.scrollTop - log.clientHeight < 48;
  // Callers decide whether to follow before they change the log: once a tall message is in, "at the bottom" is false.
  const scrollToEnd = (animate) => log.scrollTo({ top: log.scrollHeight, behavior: smooth && animate ? 'smooth' : 'auto' });
  const setStatus = (text) => { status.textContent = text || ''; };
  const updateEmpty = () => { empty.hidden = log.children.length > 0; };

  function localTime(time) {
    const date = new Date(time.getAttribute('datetime'));
    if (!Number.isNaN(date.getTime())) {
      time.textContent = timeFormat.format(date);
      time.title = date.toString();
    }
  }

  function addDelete(item, author) {
    if (!canDelete || item.querySelector('.hp-chat-delete')) {
      return;
    }

    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'hp-chat-delete';
    button.setAttribute('aria-label', `Delete message from ${author}`);
    button.title = 'Delete message';
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('viewBox', '0 0 24 24');
    svg.setAttribute('aria-hidden', 'true');
    const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
    path.setAttribute('d', deleteIcon);
    svg.appendChild(path);
    button.appendChild(svg);
    button.addEventListener('click', () => remove(item.dataset.id));
    item.appendChild(button);
  }

  function render(message) {
    const item = document.createElement('li');
    item.className = 'hp-chat-message' + (me !== null && message.userId === me ? ' hp-chat-mine' : '');
    item.dataset.id = String(message.id);
    const meta = document.createElement('div');
    meta.className = 'hp-chat-meta';
    const author = document.createElement('span');
    author.className = 'hp-chat-author';
    author.textContent = message.user;
    const time = document.createElement('time');
    time.setAttribute('datetime', message.time);
    localTime(time);
    meta.append(author, time);
    const text = document.createElement('p');
    text.className = 'hp-chat-text';
    text.textContent = message.text;
    item.append(meta, text);
    addDelete(item, message.user);
    return item;
  }

  function append(message) {
    if (log.querySelector(`[data-id="${CSS.escape(String(message.id))}"]`)) {
      return;
    }

    // Messages can arrive out of order (a late event or send answer): keep them in id order, and like the history
    // keep only the newest the settings allow, so a late old one never pushes out newer ones.
    const id = Number(message.id);
    const items = Array.from(log.children);
    if (items.length >= limit && items.every((item) => Number(item.dataset.id) > id)) {
      return;
    }

    const follow = atBottom() || message.userId === me;
    const next = items.find((item) => Number(item.dataset.id) > id);
    log.insertBefore(render(message), next ?? null);
    while (log.children.length > limit) {
      log.firstElementChild.remove();
    }

    updateEmpty();
    if (follow) {
      scrollToEnd(true);
    }
  }

  function removeMessage(id) {
    log.querySelector(`[data-id="${CSS.escape(String(id))}"]`)?.remove();
    updateEmpty();
  }

  // While the history is reloaded, changes from the stream (and our own sends) wait here and are applied on top of
  // it, so the reload can't undo them.
  let reloading = false;
  let pending = [];

  // A message's event can arrive after the delete or clear that removed it (saving and telling aren't one step), so
  // deletes leave tombstones and a clear leaves the newest id it covered; message events they cover are stale.
  const deleted = new Set();
  let clearedUpTo = 0;
  const isStale = (id) => Number(id) <= clearedUpTo || deleted.has(String(id));

  function bury(id) {
    deleted.add(String(id));
    if (deleted.size > 1000) {
      deleted.delete(deleted.values().next().value);
    }
  }

  function apply(type, data) {
    if (reloading) {
      pending.push([type, data]);
    } else if (type === 'message') {
      if (!isStale(data.id)) {
        append(data);
      }
    } else if (type === 'delete') {
      bury(data.id);
      removeMessage(data.id);
    } else if (type === 'clear') {
      const upTo = data && Number.isFinite(data.upTo) ? data.upTo : null;
      if (upTo === null) {
        log.replaceChildren();
      } else {
        clearedUpTo = Math.max(clearedUpTo, upTo);
        log.querySelectorAll('.hp-chat-message').forEach((item) => {
          if (Number(item.dataset.id) <= upTo) {
            item.remove();
          }
        });
      }

      updateEmpty();
    }
  }

  // Runs on every (re)subscription: the stream doesn't replay, so whatever happened before it started (while the
  // page loaded, or while the connection was down) comes from the history. One reload at a time.
  let reloads = Promise.resolve();
  const reload = () => { reloads = reloads.then(reloadOnce); };

  async function reloadOnce() {
    reloading = true;
    pending = [];
    const follow = atBottom();
    try {
      const response = await fetch(`${api}/messages`, { headers, credentials: 'same-origin', cache: 'no-store' });
      if (response.ok) {
        const messages = await response.json();
        log.replaceChildren(...messages.map(render));
      }
    } catch {
      // The stream's reconnect tries again.
    } finally {
      reloading = false;
      const queued = pending;
      pending = [];
      queued.forEach(([type, data]) => apply(type, data));
      updateEmpty();
      if (follow) {
        scrollToEnd(false);
      }
    }
  }

  async function remove(id) {
    if (!window.confirm('Delete this message for everyone?')) {
      return;
    }

    try {
      const response = await fetch(`${api}/messages/${encodeURIComponent(id)}`, { method: 'DELETE', headers, credentials: 'same-origin' });
      if (response.ok || response.status === 404) {
        apply('delete', { id });
        setStatus('');
      } else {
        setStatus('The message couldn\'t be deleted. Try again.');
      }
    } catch {
      setStatus('The message couldn\'t be deleted. Check your connection and try again.');
    }
  }

  // One send at a time: Enter while one is on its way would post the same text twice.
  let sending = false;

  async function send() {
    const typed = input.value;
    const text = typed.trim();
    if (!text || sending) {
      return;
    }

    sending = true;
    form.querySelector('button').disabled = true;
    try {
      const response = await fetch(`${api}/messages`, {
        method: 'POST',
        headers: { ...headers, 'Content-Type': 'application/json' },
        credentials: 'same-origin',
        body: JSON.stringify({ text }),
      });
      if (response.ok) {
        // Whatever was typed while it was sent stays.
        if (input.value === typed) {
          input.value = '';
        }

        setStatus('');
        apply('message', await response.json());
      } else {
        let message = 'The message wasn\'t sent. Try again.';
        try {
          const body = await response.json();
          if (body && typeof body.error === 'string') {
            message = body.error + '.';
          }
        } catch {
          // Not JSON: keep the general message.
        }

        setStatus(response.status === 401 || response.status === 403 ? 'You can\'t use the chat any more. Reload the page.' : message);
      }
    } catch {
      setStatus('The message wasn\'t sent. Check your connection and try again.');
    } finally {
      sending = false;
      form.querySelector('button').disabled = false;
      input.focus();
    }
  }

  form.addEventListener('submit', (event) => {
    event.preventDefault();
    send();
  });
  input.addEventListener('keydown', (event) => {
    if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) {
      event.preventDefault();
      send();
    }
  });

  log.querySelectorAll('time[datetime]').forEach(localTime);
  log.querySelectorAll('.hp-chat-message').forEach((item) => addDelete(item, item.querySelector('.hp-chat-author')?.textContent || ''));
  scrollToEnd(false);

  const events = new EventSource(`${api}/stream`);
  events.addEventListener('ready', () => {
    setStatus('');
    reload();
  });
  events.addEventListener('message', (event) => apply('message', JSON.parse(event.data)));
  events.addEventListener('delete', (event) => apply('delete', JSON.parse(event.data)));
  events.addEventListener('clear', (event) => apply('clear', JSON.parse(event.data)));
  events.addEventListener('end', () => {
    events.close();
    setStatus('You\'re no longer signed in to the chat. Reload the page.');
  });
  events.addEventListener('error', () => {
    if (events.readyState === EventSource.CLOSED) {
      setStatus('New messages can\'t be shown right now. Reload the page.');
    } else {
      setStatus('Reconnecting…');
    }
  });
})();
