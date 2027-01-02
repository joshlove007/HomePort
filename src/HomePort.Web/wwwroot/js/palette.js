// The quick switcher (Components/Portal/QuickSwitcher.razor): Ctrl+K or Cmd+K anywhere, or the header's Search pill
// (a round button on narrow screens; on phones the switcher fills the screen).
// There's no single-key shortcut (WCAG 2.1.4). Focus starts in the search box (a combobox); the arrow keys move the
// selection, Enter opens it by clicking its link (so portal.js switches panes exactly as the sidebar does), and Tab
// moves between the search box and the Close button. Escape, Close or a click outside closes it and puts focus back
// where it was. Plain JavaScript, no build step.
(() => {
  'use strict';

  const palette = document.getElementById('hp-palette');
  if (!palette) {
    return;
  }

  const input = palette.querySelector('input');
  // The round close button, or Cancel on phones (app.css shows one of them).
  const closeButtons = [...palette.querySelectorAll('button[data-hp-palette-close]')];
  const empty = palette.querySelector('.hp-palette-empty');
  const box = palette.querySelector('.hp-palette-box');
  const count = palette.querySelector('[data-hp-palette-count]');
  const options = [...palette.querySelectorAll('[role="option"]')];
  let active = null;
  let opener = null;
  let ready = false;
  let openingAnnouncement = 0;

  const apple = /Mac|iPhone|iPad/.test(navigator.userAgentData?.platform || navigator.platform || '');
  if (apple) {
    document.querySelectorAll('[data-hp-palette-key]').forEach(key => {
      key.textContent = '\u2318K';
    });
  }

  const fold = text => text.toLowerCase().normalize('NFD').replace(/[\u0300-\u036f]/g, '');
  const entries = options.map((option, index) => ({
    option,
    index,
    name: fold(option.dataset.hpName || ''),
    detail: fold(option.dataset.hpDetail || ''),
    deeper: option.hasAttribute('data-hp-deeper'),
  }));

  // Lower is better; -1 is no match. The start of the name, the start of a word in it, anywhere in it, the category or
  // admin group, and last the query's letters in order ("jlf" finds Jellyfin).
  const score = (entry, query) => {
    if (!query) {
      return 0;
    }
    if (entry.name.startsWith(query)) {
      return 1;
    }
    if (entry.name.split(/[\s._\-/()]+/).some(word => word.startsWith(query))) {
      return 2;
    }
    if (entry.name.includes(query)) {
      return 3;
    }
    if (entry.detail.includes(query)) {
      return 4;
    }
    const letters = query.replace(/\s+/g, '');
    let next = 0;
    for (const char of entry.name) {
      if (char === letters[next]) {
        next++;
        if (next === letters.length) {
          return 5;
        }
      }
    }
    return -1;
  };

  // In the order shown: filter() moves the best matches to the top.
  const visible = () => [...palette.querySelectorAll('[role="listbox"] > li:not([hidden]) > [role="option"]')];

  const announceCount = () => {
    if (!count || !isOpen() || !ready) {
      return;
    }
    const total = visible().filter(option => !option.hasAttribute('data-hp-more')).length;
    const message = total === 0 ? box.dataset.hpNoResults : total === 1 ? box.dataset.hpOneResult : box.dataset.hpManyResults;
    const text = message.replace('{0}', String(total));
    if (count.textContent !== text) {
      count.textContent = text;
    }
  };

  // Somebody chose a row themselves since the last key, so it stays.
  let chosen = false;

  const setActive = option => {
    active?.setAttribute('aria-selected', 'false');
    active = option;
    if (option) {
      option.setAttribute('aria-selected', 'true');
      input.setAttribute('aria-activedescendant', option.id);
      option.scrollIntoView({ block: 'nearest' });
    } else {
      input.removeAttribute('aria-activedescendant');
    }
  };

  const filter = () => {
    const query = fold(input.value.trim());
    chosen = false;
    clearPeople().forEach(row => row.remove());
    clearSettings().forEach(row => row.remove());
    const matches = entries
      .map(entry => ({ entry, rank: score(entry, query) }))
      // Admin sub-pages (a plugin's settings, a widget's) wait for a query, so the empty list is the menu.
      .filter(match => match.rank >= 0 && (query || !match.entry.deeper))
      .sort((a, b) => a.rank - b.rank || a.entry.index - b.entry.index);
    const list = options[0]?.closest('[role="listbox"]');
    entries.forEach(entry => {
      entry.option.parentElement.hidden = true;
    });
    matches.forEach(({ entry }) => {
      entry.option.parentElement.hidden = false;
      list.appendChild(entry.option.parentElement);
    });
    addSettings(query, matches.find(match => match.rank > 4)?.entry.option.parentElement ?? null);
    const shown = visible();
    empty.hidden = shown.length > 0;
    setActive(shown[0] ?? null);
    announceCount();
  };

  // --- People (Components/Portal/PeopleSearch.cs) --------------------------------------------------------------------
  // For Co-Admins and up, who get the template: asked of HomePort only, after a 200 ms pause. One order for them and
  // HomePort's own rows: pages that start with what was typed (or a word in them does), people whose name does, pages that
  // only contain it, the other people, settings (below), and last the rows that only have its letters somewhere. Docked
  // apps' finds follow.
  const template = palette.querySelector('template[data-hp-people]');
  let asking = null;
  let pause = 0;
  let people = [];

  const clearPeople = () => {
    clearTimeout(pause);
    asking?.abort();
    asking = null;
    const gone = people;
    people = [];
    return gone;
  };

  // Where rows that arrive late go: after the ones with this rank.
  const placeAfter = query => {
    const list = palette.querySelector('[role="listbox"]');
    const shown = [...list.children];
    const ranks = new Map(entries.filter(entry => !entry.option.parentElement.hidden).map(entry => [entry.option.parentElement, score(entry, query)]));
    settingRows.forEach(item => ranks.set(item, 4.5));
    // Nothing is added above a row that somebody chose or has the mouse on: it would move away under them. Those can be
    // two rows, and then it's the lower one that counts.
    const held = [chosen ? active : null, list.querySelector('[role="option"]:hover')];
    const from = Math.max(...held.map(option => shown.indexOf(option?.parentElement))) + 1;
    const kept = shown[from - 1];
    return rank => shown.find((item, index) => index >= from && ((ranks.get(item) ?? 0) > rank || (!kept || ranks.has(kept)) && item.dataset.hpDockRow !== undefined)) ?? null;
  };

  const showPeople = (found, query) => {
    const sample = template.content.querySelector('li');
    const list = palette.querySelector('[role="listbox"]');
    const row = (person, index) => {
      const item = sample.cloneNode(true);
      const option = item.querySelector('a');
      option.id = `hp-palette-person-${index}`;
      option.href = person.href;
      option.querySelector('.hp-palette-name').textContent = person.name;
      option.querySelector('.hp-palette-detail').textContent = [template.dataset.hpPeopleLabel, person.detail].filter(Boolean).join(' \u00b7 ');
      return { item, starts: person.starts };
    };
    const after = placeAfter(query);
    const places = [after(2), after(4)];
    const rows = found.map(row);
    rows.forEach(({ item, starts }) => list.insertBefore(item, places[starts ? 0 : 1]));
    people = rows.map(({ item }) => item);
    if (!chosen) {
      setActive(visible()[0] ?? null);
    }
    document.dispatchEvent(new CustomEvent('hp:paletterows'));
  };

  const findPeople = () => {
    const query = input.value.trim();
    if (!template || query.length < 2) {
      return;
    }
    pause = setTimeout(() => {
      const mine = new AbortController();
      asking = mine;
      fetch(template.dataset.hpPeople, {
        method: 'POST',
        credentials: 'same-origin',
        headers: { Accept: 'application/json', 'Content-Type': 'application/json' },
        body: JSON.stringify({ query }),
        signal: mine.signal,
      })
        .then(response => (response.ok ? response.json() : null))
        .then(body => {
          if (asking === mine && body?.people?.length > 0) {
            showPeople(body.people, fold(query));
          }
        })
        .catch(() => {});
    }, 200);
  };

  // --- Settings on the admin pages (Components/Portal/SettingsSearch.cs) -----------------------------------------------
  // For the same people. Their names come once, when somebody first types, and are looked through here. A result opens its
  // page with the setting after the #, and js/setting-jump.js finds it there.
  const settingTemplate = palette.querySelector('template[data-hp-settings]');
  const maxSettings = 8;
  let settings = null;
  let asked = false;
  let settingRows = [];

  const clearSettings = () => {
    const gone = settingRows;
    settingRows = [];
    return gone;
  };

  const startsIn = (text, word) => text.split(/[^\p{L}\p{N}]+/u).some(part => part.startsWith(word));
  // Two letters are in nearly everything, so they have to start a word.
  const has = (text, word) => startsIn(text, word) || (word.length > 2 && text.includes(word));

  // Lower is better; -1 is no match. Each word typed has to be somewhere, and one of them in more than the page's name. Its
  // exact name, a card's heading, a field's name, and then the other words for it; HomePort's own pages all come before the
  // widgets' and plugins' ones. What's only under such a heading is last.
  const settingScore = (setting, query, typed) => {
    const extra = setting.extra ? 10 : 0;
    if (setting.name === query) {
      return extra;
    }
    if (typed.every(word => startsIn(setting.name, word))) {
      return extra + (setting.heading ? 1 : setting.name.startsWith(query) ? 2 : 3);
    }
    if (typed.every(word => has(setting.name, word))) {
      return extra + 4;
    }
    if (typed.every(word => startsIn(setting.words, word))) {
      return extra + 5;
    }
    if (!typed.every(word => has(setting.name, word) || has(setting.words, word) || has(setting.card, word) || has(setting.page, word))) {
      return -1;
    }
    return typed.some(word => has(setting.name, word) || has(setting.words, word)) ? extra + 6 : typed.some(word => has(setting.card, word)) ? extra + 20 : -1;
  };

  // The best ones, and a row for the rest when there are more.
  const addSettings = (query, before, all = false) => {
    if (!settings || query.length < 2) {
      return;
    }
    const typed = query.split(/\s+/);
    const [sample, more] = settingTemplate.content.querySelectorAll('li');
    const found = settings
      .map((setting, index) => ({ setting, index, rank: settingScore(setting, query, typed) }))
      .filter(match => match.rank >= 0)
      .sort((a, b) => a.rank - b.rank || a.index - b.index);
    settingRows = found.slice(0, all ? undefined : maxSettings).map(({ setting }, index) => {
      const item = sample.cloneNode(true);
      const option = item.querySelector('a');
      option.id = `hp-palette-setting-${index}`;
      option.href = setting.href;
      option.querySelector('.hp-palette-name').textContent = setting.title;
      option.querySelector('.hp-palette-detail').textContent = setting.detail;
      if (setting.outside) {
        option.setAttribute('data-enhance-nav', 'false');
      }
      return item;
    });
    if (found.length > settingRows.length) {
      const item = more.cloneNode(true);
      item.querySelector('a').querySelector('.hp-palette-name').textContent = settingTemplate.dataset.hpSettingsAll.replace('{0}', String(found.length));
      settingRows.push(item);
    }
    const list = palette.querySelector('[role="listbox"]');
    settingRows.forEach(item => list.insertBefore(item, before));
  };

  const showAll = () => {
    const row = settingRows.at(-1);
    const before = row.nextElementSibling;
    clearSettings().forEach(item => item.remove());
    addSettings(fold(input.value.trim()), before, true);
    // On to the first one that wasn't there.
    chosen = true;
    setActive(settingRows[maxSettings]?.querySelector('a') ?? null);
    input.focus();
    document.dispatchEvent(new CustomEvent('hp:paletterows'));
  };

  // Where it is, for what the page doesn't show at first: in what a button opens, or with another setting.
  const placeOf = (page, { card, label, how, through }) =>
    [page.name, label && card, how && how !== 'at' && `${/^(?:press|unfold)/.test(how) ? 'in' : 'with'} \u201c${through}\u201d`].filter(Boolean).join(' \u203a ');

  const linkTo = (page, { card, label, how, through }) => (how === 'at' ? `${page.href}#${through}`
    : `${page.href}#find=${encodeURIComponent(label)}&in=${encodeURIComponent(card)}${how ? `&how=${encodeURIComponent(how)}&by=${encodeURIComponent(through)}` : ''}`);

  const loadSettings = () => {
    if (!settingTemplate || asked || input.value.trim().length < 2) {
      return;
    }
    asked = true;
    fetch(settingTemplate.dataset.hpSettings, { credentials: 'same-origin', headers: { Accept: 'application/json' } })
      .then(response => (response.ok ? response.json() : Promise.reject(new Error(String(response.status)))))
      .then(body => {
        settings = body.pages.flatMap(page => page.settings.map(setting => ({
          title: setting.label || setting.card,
          detail: placeOf(page, setting),
          href: linkTo(page, setting),
          outside: setting.how === 'at',
          heading: !setting.label,
          extra: page.extra,
          name: fold(setting.label || setting.card),
          card: fold(setting.card),
          page: fold(page.name),
          words: fold(setting.words ?? ''),
        })));
        const query = fold(input.value.trim());
        if (!isOpen() || query.length < 2) {
          return;
        }
        addSettings(query, placeAfter(query)(4));
        if (!chosen) {
          setActive(visible()[0] ?? null);
        }
        document.dispatchEvent(new CustomEvent('hp:paletterows'));
      })
      // The next key asks again.
      .catch(() => {
        asked = false;
      });
  };

  const isOpen = () => !palette.hidden;
  const setExpanded = open => {
    input.setAttribute('aria-expanded', String(open));
    document.querySelectorAll('[data-hp-palette-open]').forEach(button => button.setAttribute('aria-expanded', String(open)));
  };

  // Where focus goes back to. Opening closes the launcher and the menus, so for something inside one of those it's the
  // button that opens it (the item itself is about to be hidden).
  const returnTarget = element => {
    if (!(element instanceof HTMLElement) || element === document.body) {
      return null;
    }
    if (element.closest('#hp-launcher')) {
      return document.querySelector('[data-hp-launcher-toggle]') ?? element;
    }
    return element.closest('details[data-hp-popup]')?.querySelector(':scope > summary') ?? element;
  };

  const focusable = element => element instanceof HTMLElement && element.isConnected &&
    !element.closest('[hidden], [inert]') && element.getClientRects().length > 0;

  // Showing a tab can hide what opened the switcher (a sidebar link on a phone, whose menu slides away): then the open
  // tab's link, or the header button that leads back to the tabs.
  const restoreFocus = () => {
    if (!opener) {
      return;
    }
    const candidates = [
      opener,
      document.querySelector('a[data-hp-tab][aria-current="page"]'),
      document.querySelector('[data-hp-palette-open]'),
      document.querySelector('[data-hp-launcher-toggle]'),
      document.querySelector('.hp-menu-button'),
    ];
    candidates.find(focusable)?.focus();
  };

  const open = () => {
    if (isOpen()) {
      input.focus();
      return;
    }
    // A window on top (a person's card) keeps the keys to itself: the search would open underneath it. It isn't closed
    // for this either, as it may show something only once.
    if (document.querySelector('dialog[open]')) {
      return;
    }
    opener = returnTarget(document.activeElement);
    window.HomePortHeader?.closeLauncher();
    document.querySelectorAll('details[data-hp-popup][open]').forEach(popup => {
      popup.open = false;
    });
    palette.hidden = false;
    setExpanded(true);
    ready = false;
    input.value = '';
    filter();
    announce();
    input.focus();
    // Let the modal and its live region enter the accessibility tree before the first count is written.
    openingAnnouncement = setTimeout(() => {
      ready = true;
      announceCount();
    }, 150);
  };

  const close = refocus => {
    if (!isOpen()) {
      return;
    }
    palette.hidden = true;
    // Closing can come from a click on one of them, which Blazor still has to see in its place (data-enhance-nav).
    const gone = [...clearPeople(), ...clearSettings()];
    setTimeout(() => gone.forEach(row => row.remove()));
    setExpanded(false);
    clearTimeout(openingAnnouncement);
    ready = false;
    if (count) {
      count.textContent = '';
    }
    document.dispatchEvent(new CustomEvent('hp:paletteclose'));
    if (refocus) {
      restoreFocus();
    }
    opener = null;
  };

  const move = step => {
    const shown = visible();
    if (shown.length === 0) {
      return;
    }
    const index = shown.indexOf(active);
    chosen = true;
    setActive(shown[(index + step + shown.length) % shown.length]);
  };

  // Docked apps search too (dock-ui.js): it hears each query after the list is filtered, adds its own rows at the end
  // of the list, and says so (hp:paletterows) so the selection and "Nothing matches" take them into account.
  const announce = () => document.dispatchEvent(new CustomEvent('hp:palettequery', { detail: { query: input.value } }));
  input.addEventListener('input', () => {
    filter();
    announce();
    loadSettings();
    findPeople();
  });
  document.addEventListener('hp:paletterows', () => {
    const shown = visible();
    if (!active || !shown.includes(active)) {
      setActive(shown[0] ?? null);
    }
    empty.hidden = shown.length > 0;
    announceCount();
  });

  palette.addEventListener('keydown', event => {
    // An input method is composing (Japanese, Chinese, ...): Enter, the arrows and Escape are its keys, not ours, and
    // nothing further up should act on them either.
    if (event.isComposing || event.keyCode === 229) {
      event.stopPropagation();
      return;
    }
    const inField = event.target === input;
    switch (event.key) {
      case 'ArrowDown':
      case 'ArrowUp':
        if (!inField) {
          return;
        }
        move(event.key === 'ArrowDown' ? 1 : -1);
        break;
      case 'Enter':
        if (!inField) {
          return;
        }
        if (active?.hasAttribute('data-hp-more')) {
          showAll();
        } else if (active) {
          // A tab row shows its tab (hp:tabshown closes the switcher); anything else closes it here.
          active.click();
          close(true);
        }
        break;
      case 'Escape':
        close(true);
        // The launcher and the menus close on Escape too; there's nothing else open to close.
        event.stopPropagation();
        break;
      case 'Tab': {
        // Focus stays in the dialog: the search box and the Close button.
        const stops = [input, ...closeButtons.filter(button => button.getClientRects().length > 0)];
        const index = stops.indexOf(document.activeElement);
        stops[(index + (event.shiftKey ? -1 : 1) + stops.length) % stops.length].focus();
        break;
      }
      default:
        return;
    }
    event.preventDefault();
  });

  palette.addEventListener('mousemove', event => {
    const option = event.target instanceof Element ? event.target.closest('[role="option"]') : null;
    if (option && option !== active) {
      chosen = true;
      setActive(option);
    }
  });

  palette.addEventListener('click', event => {
    const target = event.target instanceof Element ? event.target : null;
    if (target?.closest('[data-hp-more]')) {
      event.preventDefault();
      showAll();
    } else if (target?.closest('[data-hp-palette-close]')) {
      close(true);
    } else if (target?.closest('[role="option"]') && !target.closest('[data-hp-dock-open]')) {
      // A docked app's row (dock-ui.js) shows its tab first; hp:tabshown then closes the switcher, so focus doesn't go
      // back to a frame that's about to be hidden.
      close(true);
      const outside = target.closest('[data-hp-setting][data-enhance-nav="false"]');
      if (outside && event.button === 0 && !event.ctrlKey && !event.metaKey && !event.shiftKey && !event.altKey) {
        // Blazor's router puts this address in the bar before it loads it, and with a # in it the browser then has nothing to load.
        event.preventDefault();
        location.assign(outside.href);
      }
    }
  });

  const typing = element => element instanceof HTMLElement &&
    (element.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(element.tagName));

  // Ctrl+K, or Cmd+K on Apple systems. There Ctrl+K in a text field deletes to the end of the line, so it only opens
  // the switcher outside text fields.
  const isShortcut = event => {
    // Chrome sends keydown without a key when an autofill suggestion is picked.
    if (event.altKey || event.shiftKey || typeof event.key !== 'string' || event.key.toLowerCase() !== 'k') {
      return false;
    }
    if (!apple) {
      return event.ctrlKey && !event.metaKey;
    }
    return event.metaKey ? !event.ctrlKey : event.ctrlKey && !typing(event.target);
  };

  document.addEventListener('keydown', event => {
    if (event.isComposing || event.keyCode === 229) {
      return;
    }
    if (isShortcut(event)) {
      event.preventDefault();
      if (isOpen()) {
        close(true);
      } else {
        open();
      }
    }
  });

  document.addEventListener('click', event => {
    if (event.target instanceof Element && event.target.closest('[data-hp-palette-open]')) {
      open();
    }
  });

  // Ctrl+K pressed inside a docked app whose frame has focus (dock-ui.js); focus goes back to the frame on close.
  document.addEventListener('hp:paletteopen', open);

  // A tab chosen here (or anywhere) has been shown: focus goes back to where it was, or near it if that's gone.
  document.addEventListener('hp:tabshown', () => close(true));
})();
