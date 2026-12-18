// The quick switcher (Components/Portal/QuickSwitcher.razor): Ctrl+K or Cmd+K anywhere, "/" when not typing, or the
// header's Search pill. Focus stays in the search box (a combobox); the arrow keys move the selection, Enter opens it
// by clicking its link (so portal.js switches panes exactly as the sidebar does), Escape or a click outside closes it
// and puts focus back where it was. Plain JavaScript, no build step.
(() => {
  'use strict';

  const palette = document.getElementById('hp-palette');
  if (!palette) {
    return;
  }

  const input = palette.querySelector('input');
  const empty = palette.querySelector('.hp-palette-empty');
  const options = [...palette.querySelectorAll('[role="option"]')];
  let active = null;
  let opener = null;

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
    const matches = entries
      .map(entry => ({ entry, rank: score(entry, query) }))
      .filter(match => match.rank >= 0)
      .sort((a, b) => a.rank - b.rank || a.entry.index - b.entry.index);
    const list = options[0]?.closest('[role="listbox"]');
    entries.forEach(entry => {
      entry.option.parentElement.hidden = true;
    });
    matches.forEach(({ entry }) => {
      entry.option.parentElement.hidden = false;
      list.appendChild(entry.option.parentElement);
    });
    empty.hidden = matches.length > 0;
    setActive(matches[0]?.entry.option ?? null);
  };

  const isOpen = () => !palette.hidden;

  const open = () => {
    if (isOpen()) {
      input.focus();
      return;
    }
    opener = document.activeElement;
    window.HomePortHeader?.closeLauncher();
    document.querySelectorAll('details[data-hp-popup][open]').forEach(popup => {
      popup.open = false;
    });
    palette.hidden = false;
    input.value = '';
    filter();
    input.focus();
  };

  const close = restoreFocus => {
    if (!isOpen()) {
      return;
    }
    palette.hidden = true;
    if (restoreFocus && opener instanceof HTMLElement && opener.isConnected && opener !== document.body) {
      opener.focus();
    }
    opener = null;
  };

  const move = step => {
    const shown = visible();
    if (shown.length === 0) {
      return;
    }
    const index = shown.indexOf(active);
    setActive(shown[(index + step + shown.length) % shown.length]);
  };

  input.addEventListener('input', filter);

  palette.addEventListener('keydown', event => {
    switch (event.key) {
      case 'ArrowDown':
        move(1);
        break;
      case 'ArrowUp':
        move(-1);
        break;
      case 'Enter':
        if (active) {
          const chosen = active;
          close(true);
          chosen.click();
        }
        break;
      case 'Escape':
        close(true);
        // The launcher and the menus close on Escape too; there's nothing else open to close.
        event.stopPropagation();
        break;
      case 'Tab':
        // The search box is the only stop in the dialog.
        break;
      default:
        return;
    }
    event.preventDefault();
  });

  palette.addEventListener('mousemove', event => {
    const option = event.target instanceof Element ? event.target.closest('[role="option"]') : null;
    if (option && option !== active) {
      setActive(option);
    }
  });

  palette.addEventListener('click', event => {
    const target = event.target instanceof Element ? event.target : null;
    if (target?.closest('[data-hp-palette-close]')) {
      close(true);
    } else if (target?.closest('[role="option"]')) {
      close(true);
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
    if (isShortcut(event)) {
      event.preventDefault();
      if (isOpen()) {
        close(true);
      } else {
        open();
      }
    } else if (event.key === '/' && !event.ctrlKey && !event.metaKey && !event.altKey && !isOpen() && !typing(event.target)) {
      event.preventDefault();
      open();
    }
  });

  document.addEventListener('click', event => {
    if (event.target instanceof Element && event.target.closest('[data-hp-palette-open]')) {
      open();
    }
  });

  // A tab chosen here (or anywhere) has been shown.
  document.addEventListener('hp:tabshown', () => close(false));
})();
