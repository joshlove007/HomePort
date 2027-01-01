// A docked app's account status in HomePort (the Dock spec §8.4): read here, in the browser, with the person's
// own sign-in to the app, and drawn read-only with textContent. Nothing read here goes to HomePort's server.
//
// A source element ([data-hp-dock-status-source]: data-url, data-tab, data-signin) says where to read. With data-self
// (the person's objectGUID) it asks for ids=self and shows the answer only when it's that person's. Otherwise it asks
// for the objectGUIDs of the page's [data-hp-dock-status-id] elements, at most 100 a request, draws each one's facts
// there, and offers filters on the rows. A 401 shows "Sign in to <app> to see status", and the page reads again when
// it gets focus back, or when a card on it loads again, as it does after a sign-in there. An app that says it offers no
// second factor (C12: mfaAvailable false) gets one warning, with a link to data-mfa-fix when there is one, instead of
// "No MFA" on every person. Plain JavaScript, no build step.
(() => {
  'use strict';

  if (window.HomePortDockStatus) {
    return;
  }
  window.HomePortDockStatus = true;

  const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
  const DAY = /^\d{4}-\d{2}-\d{2}$/;
  const BATCH = 100;
  const SOON_DAYS = 14;
  const MOST_CHIPS = 2;
  const PAUSE_MS = 10 * 1000;

  // What the app said, by objectGUID, for this page only, and for the one source it came from: another source (a
  // different app now docked, after in-app navigation) starts afresh, and late answers to the old one are dropped.
  const facts = new Map();
  const asked = new Set();
  let current = null;
  let generation = 0;
  // Each look at the cells has a number, and newest says which one asked about somebody last. Only that one's answer
  // counts: a slow older one must not undo what a change brought.
  let looks = 0;
  const newest = new Map();
  // The newest look that got an answer.
  let answered = 0;
  // Who got no answer, and from when they're asked again: an app that's down isn't asked at every redraw.
  const failed = new Map();
  let retry = 0;
  // Whether the app offers a second factor at all (C12): false only when it says so; undefined from an older app.
  let mfaAvailable;
  const forget = () => {
    facts.clear();
    mfaAvailable = undefined;
    drawMfa();
    asked.clear();
    failed.clear();
    clearTimeout(retry);
    generation += 1;
    cells().forEach(cell => {
      cell.replaceChildren();
      cell.removeAttribute('title');
    });
  };
  let signedOut = false;
  // The person's own status is read once a page, and again only after signing in to the app.
  let selfAsked = false;
  let filter = 'all';

  const sources = () => [...document.querySelectorAll('[data-hp-dock-status-source]')];
  const cells = () => [...document.querySelectorAll('[data-hp-dock-status-id]')];

  // --- Reading (§8.4) ----------------------------------------------------------------------------------------------
  const time = value => (typeof value === 'string' && !Number.isNaN(Date.parse(value)) ? new Date(value) : null);
  const optional = (value, check) => value === undefined || check(value);
  const bool = value => typeof value === 'boolean';

  // One account's facts, or null when a field has the wrong type (only id is required).
  const clean = item => {
    if (!item || typeof item !== 'object' || !GUID.test(item.id) ||
        !optional(item.locked, bool) || !optional(item.disabled, bool) || !optional(item.mustChangePassword, bool) ||
        !optional(item.recoveryReady, bool) || !optional(item.mfaEnrolled, bool) || !optional(item.protected, bool) ||
        !optional(item.lockedUntil, value => time(value) !== null) ||
        !optional(item.passwordExpiresAt, value => value === 'never' || time(value) !== null) ||
        !optional(item.lastSignIn, value => typeof value === 'string' && DAY.test(value))) {
      return null;
    }
    return {
      id: item.id,
      locked: item.locked,
      lockedUntil: item.lockedUntil === undefined ? null : time(item.lockedUntil),
      disabled: item.disabled,
      expires: item.passwordExpiresAt === undefined ? undefined : item.passwordExpiresAt === 'never' ? 'never' : time(item.passwordExpiresAt),
      mustChange: item.mustChangePassword,
      recoveryReady: item.recoveryReady,
      mfa: item.mfaEnrolled,
      lastSignIn: item.lastSignIn ?? null,
      protected: item.protected,
    };
  };

  // The answer's accounts and whether the app offers a second factor, or 'signed-out' on a 401, or null on anything else.
  const read = async (url, ids) => {
    try {
      const response = await fetch(`${url}?ids=${ids.map(encodeURIComponent).join(',')}`, { credentials: 'include', headers: { 'Dock-Request': '1' } });
      // An answer at all proves this page's policy reaches the app: a later arrival on it may reload again for its own.
      sessionStorage.removeItem(`hp-dock-status-reload:${location.pathname}`);
      if (response.status === 401) {
        return 'signed-out';
      }
      const body = response.ok ? await response.json() : null;
      return Array.isArray(body?.users)
        ? { users: body.users.map(clean).filter(Boolean), mfaAvailable: bool(body.mfaAvailable) ? body.mfaAvailable : undefined }
        : null;
    } catch {
      return null;
    }
  };

  // --- Drawing -------------------------------------------------------------------------------------------------------
  const daysUntil = date => Math.ceil((date.getTime() - Date.now()) / 86400000);

  // The facts worth a look, as [text, tone]; an account with none of them is "All set".
  const notes = fact => {
    const list = [];
    if (fact.locked) {
      list.push([fact.lockedUntil ? `Locked until ${fact.lockedUntil.toLocaleString()}` : 'Locked', 'warning']);
    }
    if (fact.disabled) {
      list.push(['Disabled', 'danger']);
    }
    if (fact.mustChange) {
      list.push(['Must change password', 'warning']);
    } else if (fact.expires instanceof Date) {
      const days = daysUntil(fact.expires);
      if (days <= 0) {
        list.push(['Password expired', 'danger']);
      } else if (days <= SOON_DAYS) {
        list.push([`Password expires in ${days} day${days === 1 ? '' : 's'}`, 'warning']);
      }
    }
    if (fact.recoveryReady === false) {
      list.push(['Recovery not set', 'warning']);
    }
    if (fact.mfa === false && mfaAvailable !== false) {
      list.push(['No MFA', 'warning']);
    }
    if (fact.protected) {
      list.push(['Protected', 'info']);
    }
    return list;
  };

  const chip = (text, tone) => {
    const span = document.createElement('span');
    span.className = 'hp-dock-status-chip';
    span.dataset.tone = tone;
    span.textContent = text;
    // The column has a set width, so a long one may be cut.
    span.title = text;
    return span;
  };

  const drawCell = cell => {
    const fact = facts.get(cell.dataset.hpDockStatusId);
    cell.replaceChildren();
    cell.removeAttribute('title');
    if (!fact) {
      return;
    }
    // Two lines at most, which the row keeps free from the start: a row that grew would move the others under a click.
    const list = notes(fact);
    const shown = list.length > MOST_CHIPS ? list.slice(0, MOST_CHIPS) : list;
    cell.append(...(list.length ? shown.map(([text, tone]) => chip(text, tone)) : [chip('All set', 'ok')]));
    if (list.length > shown.length) {
      const rest = list.slice(MOST_CHIPS).map(([text]) => text).join(', ');
      const more = chip(`+${list.length - shown.length}`, 'info');
      more.className += ' hp-dock-status-more';
      more.title = rest;
      more.setAttribute('role', 'img');
      more.setAttribute('aria-label', `Also: ${rest}`);
      cell.append(more);
    }
    if (fact.lastSignIn) {
      cell.title = `Last sign-in about ${fact.lastSignIn}`;
    }
  };

  // The sentence for a person's own account page.
  const ownStatus = (fact, tab, offered) => {
    // The SHIP that HomePort follows has this same account, so it needs no name; another app's own account does.
    const parts = tab ? [`From ${tab}:`] : [];
    if (fact.mustChange) {
      parts.push('You must change your password.');
    } else if (fact.expires instanceof Date) {
      const days = daysUntil(fact.expires);
      parts.push(days <= 0 ? 'Your password has expired.' : `Your password expires in ${days} day${days === 1 ? '' : 's'}.`);
    } else if (fact.expires === 'never') {
      parts.push('Your password doesn\'t expire.');
    }
    if (fact.recoveryReady !== undefined) {
      parts.push(fact.recoveryReady ? 'Password recovery is set up.' : 'Password recovery isn\'t set up yet.');
    }
    if (offered === false) {
      parts.push('A second factor can\'t be set up yet.');
    } else if (fact.mfa !== undefined) {
      parts.push(fact.mfa ? 'A second factor is on.' : 'No second factor yet.');
    }
    return parts.join(' ');
  };

  const note = (source, text, link) => {
    const p = document.createElement('p');
    p.className = 'hp-dock-status-note';
    p.textContent = text;
    if (link) {
      const a = document.createElement('a');
      a.href = link.href;
      a.target = '_blank';
      a.rel = 'noopener';
      a.textContent = link.text;
      p.append(' ', a);
    }
    source.querySelector('.hp-dock-status-note')?.remove();
    source.append(p);
  };

  const signInPrompt = source => {
    const tab = source.dataset.tab || 'the app';
    const p = document.createElement('p');
    p.className = 'hp-dock-status-note';
    const a = document.createElement('a');
    a.href = source.dataset.signin;
    a.target = '_blank';
    a.rel = 'noopener';
    a.textContent = `Sign in to ${tab} to see status`;
    p.append(a);
    source.querySelector('.hp-dock-status-note')?.remove();
    source.append(p);
  };

  // --- Filters on the rows (Users page) --------------------------------------------------------------------------------
  const FILTERS = [
    ['all', 'All'],
    ['locked', 'Locked', fact => fact.locked],
    ['expiring', 'Password expiring', fact => fact.mustChange || (fact.expires instanceof Date && daysUntil(fact.expires) <= SOON_DAYS)],
    ['recovery', 'Recovery not set', fact => fact.recoveryReady === false],
    ['mfa', 'No MFA', fact => fact.mfa === false],
  ];

  const applyFilter = () => {
    const test = FILTERS.find(([name]) => name === filter)?.[2];
    cells().forEach(cell => {
      const row = cell.closest('tr');
      if (row) {
        const fact = facts.get(cell.dataset.hpDockStatusId);
        // A row HomePort itself calls locked is locked too (only set while HomePort follows this app).
        const here = filter === 'locked' && cell.dataset.locked === 'true';
        row.hidden = Boolean(test) && !here && !(fact && test(fact));
      }
    });
  };

  const drawFilters = source => {
    if (source.querySelector('.hp-dock-status-filters')) {
      return;
    }
    const group = document.createElement('div');
    group.className = 'hp-dock-status-filters';
    group.setAttribute('role', 'group');
    group.setAttribute('aria-label', `Filter by ${source.dataset.tab || 'app'} status`);
    FILTERS.forEach(([name, label]) => {
      const button = document.createElement('button');
      button.type = 'button';
      button.className = 'hp-dock-status-filter';
      button.dataset.filter = name;
      button.textContent = label;
      button.setAttribute('aria-pressed', String(name === filter));
      button.addEventListener('click', () => {
        filter = name;
        group.querySelectorAll('button').forEach(other => other.setAttribute('aria-pressed', String(other === button)));
        applyFilter();
      });
      group.append(button);
    });
    source.prepend(group);
  };

  // --- No second factor in the app at all (C12) -------------------------------------------------------------------------
  // One warning on the Users page, and no "No MFA" filter, for as long as the app says so.
  const drawMfa = () => sources().filter(source => !source.dataset.self).forEach(source => {
    const off = mfaAvailable === false;
    if (off && filter === 'mfa') {
      filter = 'all';
    }
    source.querySelector('.hp-dock-status-filters')?.querySelectorAll('button').forEach(button => {
      button.hidden = off && button.dataset.filter === 'mfa';
      button.setAttribute('aria-pressed', String(button.dataset.filter === filter));
    });
    const shown = source.querySelector('.hp-dock-status-mfa');
    if (!off) {
      shown?.remove();
    } else if (!shown) {
      const tab = source.dataset.tab || 'The app';
      const p = document.createElement('p');
      p.className = 'hp-dock-status-mfa';
      // One line, where the line about signing in would be: that room is free already, so the list doesn't move.
      p.textContent = `${tab} doesn't offer a second factor.`;
      p.title = `${tab} can't check people's second steps. Turn it on in ${tab}'s Authenticator app settings.`;
      if (source.dataset.mfaFix) {
        const a = document.createElement('a');
        a.href = source.dataset.mfaFix;
        a.target = '_blank';
        a.rel = 'noopener';
        a.textContent = 'Turn it on';
        a.setAttribute('aria-label', `Turn it on in ${tab}'s Authenticator app settings`);
        p.append(' ', a);
      }
      source.append(p);
    }
  });

  // --- Running ---------------------------------------------------------------------------------------------------
  // A card that came back while a read was out may have signed the person in after that read was refused.
  let reading = 0;
  let cardCame = false;
  const refresh = async () => {
    reading += 1;
    try {
      await readAll();
    } finally {
      reading -= 1;
      if (reading === 0 && cardCame) {
        cardCame = false;
        again();
      }
    }
  };
  const readAll = async () => {
    for (const source of sources()) {
      const url = source.dataset.url;
      if (!url) {
        continue;
      }
      const self = source.dataset.self;
      if (self) {
        if (selfAsked) {
          continue;
        }
        selfAsked = true;
        const answer = await read(url, ['self']);
        if (answer === 'signed-out') {
          signedOut = true;
          sources().forEach(signInPrompt);
        } else if (answer && answer.users.length > 0) {
          const own = answer.users[0];
          const text = own.id === self
            ? ownStatus(own, source.dataset.followed === 'true' ? null : source.dataset.tab || 'the app', answer.mfaAvailable)
            : `You're signed in to ${source.dataset.tab || 'the app'} as someone else, so its status isn't shown here.`;
          // An earlier "Sign in" line goes in any case.
          source.querySelector('.hp-dock-status-note')?.remove();
          if (text) {
            note(source, text);
          }
        }
        continue;
      }

      drawFilters(source);
      if (url !== current) {
        current = url;
        forget();
      }
      const round = generation;
      const wanted = [...new Set(cells().map(cell => cell.dataset.hpDockStatusId).filter(id => GUID.test(id || '') && !asked.has(id) && !(failed.get(id) > Date.now())))];
      // Marked before asking, so a second refresh while this one waits doesn't ask again.
      looks += 1;
      const look = looks;
      wanted.forEach(id => {
        asked.add(id);
        failed.delete(id);
        newest.set(id, look);
      });
      for (let start = 0; start < wanted.length; start += BATCH) {
        const ids = wanted.slice(start, start + BATCH);
        const answer = await read(url, ids);
        if (round !== generation) {
          return;
        }
        // A reply that a newer one has overtaken doesn't count, whatever it says: not for somebody who was asked about
        // again since, and a 401 not at all once a newer look got an answer.
        const mine = ids.filter(id => newest.get(id) === look);
        if (mine.length === 0) {
          continue;
        }
        if (answer === 'signed-out' && look < answered) {
          // Whoever only this one asked about is asked again at once: that look is the newest, so its 401 would count.
          mine.forEach(id => asked.delete(id));
          refresh();
          continue;
        }
        if (answer === 'signed-out') {
          signedOut = true;
          // Whatever an earlier session could see isn't what the next sign-in may see.
          forget();
          // The page may have been redrawn while the request was out: the prompt goes on the source shown now.
          sources().forEach(signInPrompt);
          break;
        }
        // Asked again after a change, and no answer, or one without them: what was known is old, and none is better.
        mine.forEach(id => facts.delete(id));
        if (!answer) {
          mine.forEach(id => {
            asked.delete(id);
            failed.set(id, Date.now() + PAUSE_MS);
          });
          retryLater();
        } else {
          answer.users.filter(fact => mine.includes(fact.id)).forEach(fact => facts.set(fact.id, fact));
          if (look >= answered) {
            answered = look;
            mfaAvailable = answer.mfaAvailable;
          }
          sources().forEach(live => live.querySelector('.hp-dock-status-note')?.remove());
        }
      }
      drawMfa();
      cells().forEach(drawCell);
      applyFilter();
    }
  };

  // One timer for everybody on the page who got no answer, set anew after each failure and each redraw, so nobody is
  // forgotten. When the first pause is over, all of them are asked together: one round a pause, while an app stays down.
  const retryLater = () => {
    clearTimeout(retry);
    const ends = cells().map(cell => failed.get(cell.dataset.hpDockStatusId)).filter(end => end !== undefined);
    // Nobody looks at a hidden page: coming back to it calls this again.
    if (ends.length > 0 && document.visibilityState === 'visible') {
      retry = setTimeout(() => {
        failed.clear();
        refresh();
      }, Math.max(0, Math.min(...ends) - Date.now()));
    }
  };
  document.addEventListener('visibilitychange', retryLater);

  // After a sign-in in another tab, coming back reads again.
  const again = () => {
    if (signedOut && document.visibilityState === 'visible') {
      signedOut = false;
      selfAsked = false;
      forget();
      refresh();
    }
  };
  // Or in a card on this page: the card loads again once it's done, and that proves nothing yet, so it's only asked.
  document.addEventListener('hp:dock', event => {
    if (event.detail?.kind === 'ready' && event.detail.pane?.dataset.dockSurface) {
      if (reading > 0) {
        cardCame = true;
      } else {
        again();
      }
    }
  });
  window.addEventListener('focus', again);
  document.addEventListener('visibilitychange', again);

  // Plan and Logbook pages have a stricter policy (SecurityHeaders.TopLevelOnlyPaths) that arriving in place wouldn't
  // give them, so they load afresh. Escapes are decoded first, as routing does: /admin/%70lans is a plan page too.
  const topLevelOnly = () => /\/admin\/(plans|logbook)(\/|$)/i.test(
    location.pathname.replace(/%([0-9a-f]{2})/gi, (_, hex) => String.fromCharCode(parseInt(hex, 16))));
  const loadedTopLevelOnly = topLevelOnly();

  // The user list redraws its rows (search, edits): new ones are read, and every row keeps its facts and the filter.
  let pending = 0;
  const ours = node => node instanceof Element && node.closest('[data-hp-dock-status-id], [data-hp-dock-status-source]') !== null;
  new MutationObserver(records => {
    // What this script draws itself doesn't count.
    if (records.every(record => record.type !== 'attributes' && ours(record.target))) {
      return;
    }
    // The same row with another account in the app: the old one's status goes at once.
    records.filter(record => record.type === 'attributes').forEach(record => drawCell(record.target));
    if (!loadedTopLevelOnly && topLevelOnly()) {
      location.reload();
      return;
    }
    // Left the user list: the next visit asks again, as the app's answers may have changed by then. Answers still on
    // their way are dropped.
    if (sources().length === 0) {
      forget();
      signedOut = false;
      filter = 'all';
    }
    // At once, or the list would move down under somebody's click when they come.
    sources().filter(source => !source.dataset.self).forEach(drawFilters);
    drawMfa();
    clearTimeout(pending);
    pending = setTimeout(() => {
      if (sources().length > 0) {
        // A redrawn page gets its prompt back while the person still isn't signed in to the app.
        cells().filter(cell => cell.childElementCount === 0).forEach(drawCell);
        applyFilter();
        // Signed out, nothing is asked again until the person comes back from signing in (again()).
        if (signedOut) {
          sources().filter(source => !source.querySelector('.hp-dock-status-note')).forEach(signInPrompt);
        } else {
          refresh();
          retryLater();
        }
      }
    }, 150);
  }).observe(document.body, { childList: true, subtree: true, attributes: true, attributeFilter: ['data-hp-dock-status-id'] });

  // Blazor keeps the document, and its Content-Security-Policy, across admin pages. Admin pages are all loaded with a
  // policy that reaches the app (AdminLayout); a document loaded before the app was paired doesn't, so it loads again.
  document.addEventListener('securitypolicyviolation', event => {
    const source = sources()[0];
    const key = `hp-dock-status-reload:${location.pathname}`;
    let origin = null;
    try {
      origin = source ? new URL(source.dataset.url).origin : null;
    } catch {
      origin = null;
    }
    // Once a minute at most, so a page whose own policy still refuses never reloads in a loop.
    const last = Number(sessionStorage.getItem(key) || 0);
    // Only an enforced policy blocked the read; a report-only one just reports it.
    if (origin && event.disposition === 'enforce' && event.violatedDirective.startsWith('connect-src') && (event.blockedURI || '').startsWith(origin) &&
        Date.now() - last > 60000) {
      sessionStorage.setItem(key, String(Date.now()));
      location.reload();
    }
  });

  // A card says somebody changed: their facts are read again. The old ones stay until that read is over.
  document.addEventListener('hp:dock', event => {
    const { kind, what, id } = event.detail ?? {};
    if (kind !== 'changed' || what !== 'user' || signedOut) {
      return;
    }
    // Also somebody who got no answer before: something happened, so their pause is over.
    const known = [asked.delete(id), failed.delete(id)].includes(true);
    if (known) {
      refresh();
    }
  });

  refresh();
})();
