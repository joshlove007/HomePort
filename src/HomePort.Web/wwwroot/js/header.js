// HomePort header (Components/Layout/HomePortHeader.razor): the app launcher, the account and theme menus, and the
// shared light/dark choice. Plain JavaScript, no build step. Everything is wired by event delegation on the document,
// so it keeps working when an interactive (admin) page re-renders the header.
//
// Events, for the page around it:
//   hp:launcheropen  (document) the launcher opened, e.g. close a slide-in menu.
//   hp:themechange   (document) detail { choice: 'system'|'light'|'dark', dark: boolean }.
//   hp:tabreload     (document) the header's reload button was pressed (portal.js reloads the open tab).
// And it listens for:
//   hp:tabshown      (document) detail { name, url }: a tab was shown; closes the launcher, updates the header title and logo,
//                    and shows the reload and new-window buttons when url (an iframe tab's address) is set.
(() => {
  'use strict';

  if (window.HomePortHeader) {
    return;
  }

  // --- Light / dark / system -----------------------------------------------------------------------------------------
  const themeCookie = 'homeport_theme';
  const colors = { light: '#ffffff', dark: '#0b1220' };
  const systemDark = window.matchMedia('(prefers-color-scheme: dark)');

  const currentChoice = () => {
    const match = document.cookie.match(/(?:^|;\s*)homeport_theme=(light|dark)(?:;|$)/);
    return match ? match[1] : 'system';
  };

  const setThemeColor = choice => {
    document.querySelectorAll('meta[name="theme-color"]').forEach(meta => meta.remove());
    const add = (content, media) => {
      const meta = document.createElement('meta');
      meta.name = 'theme-color';
      meta.content = content;
      if (media) {
        meta.media = media;
      }
      document.head.appendChild(meta);
    };
    if (choice === 'system') {
      add(colors.light, '(prefers-color-scheme: light)');
      add(colors.dark, '(prefers-color-scheme: dark)');
    } else {
      add(colors[choice]);
    }
  };

  const applyTheme = choice => {
    [document.documentElement, ...document.querySelectorAll('.hp-portal, [data-hp-theme-root]')].forEach(root => {
      if (choice === 'system') {
        delete root.dataset.theme;
      } else {
        root.dataset.theme = choice;
      }
    });
    const secure = location.protocol === 'https:' ? '; secure' : '';
    document.cookie = choice === 'system'
      ? `${themeCookie}=; path=/; max-age=0; samesite=lax${secure}`
      : `${themeCookie}=${choice}; path=/; max-age=31536000; samesite=lax${secure}`;
    document.querySelectorAll('[data-hp-theme-choice]').forEach(button => {
      button.setAttribute('aria-pressed', String(button.dataset.hpThemeChoice === choice));
    });
    setThemeColor(choice);
    const dark = choice === 'dark' || (choice === 'system' && systemDark.matches);
    document.dispatchEvent(new CustomEvent('hp:themechange', { detail: { choice, dark } }));
  };

  systemDark.addEventListener('change', () => {
    if (currentChoice() === 'system') {
      document.dispatchEvent(new CustomEvent('hp:themechange', { detail: { choice: 'system', dark: systemDark.matches } }));
    }
  });

  // --- App launcher --------------------------------------------------------------------------------------------------
  // A popover of tiles under the 9-dot button. Opening moves focus to the filter field on wide screens when there is
  // one (more than 12 apps), otherwise to the current (or first) tile; Escape and the button put it back on the button.
  // A click elsewhere, focus moving out, or opening a tab closes it.
  const launcher = () => document.getElementById('hp-launcher');
  const launcherButton = () => document.querySelector('[data-hp-launcher-toggle]');
  const launcherFilter = () => launcher()?.querySelector('[data-hp-launcher-filter]') ?? null;
  const wide = window.matchMedia('(min-width: 701px)');
  // Tiles the filter left in view.
  const tiles = () => [...(launcher()?.querySelectorAll('.hp-launcher-tile') ?? [])].filter(tile => !tile.closest('[hidden]'));
  const launcherOpen = () => launcher()?.hidden === false;

  const fold = text => (text || '').toLowerCase().normalize('NFD').replace(/[\u0300-\u036f]/g, '');

  // A tile stays when its name or its category's name contains what was typed.
  const filterLauncher = () => {
    const panel = launcher();
    const field = launcherFilter();
    if (!panel || !field) {
      return;
    }
    const query = fold(field.value.trim());
    let shown = 0;
    panel.querySelectorAll('.hp-launcher-group').forEach(group => {
      const heading = fold(group.dataset.hpHeading);
      let inGroup = 0;
      group.querySelectorAll('.hp-launcher-tile').forEach(tile => {
        const match = !query || fold(tile.title).includes(query) || heading.includes(query);
        tile.parentElement.hidden = !match;
        inGroup += match ? 1 : 0;
      });
      group.hidden = inGroup === 0;
      shown += inGroup;
    });
    const empty = panel.querySelector('[data-hp-launcher-empty]');
    if (empty) {
      empty.textContent = shown > 0 ? '' : empty.dataset.hpNoMatch;
    }
  };

  // The tiles scroll in whole rows: the panel's height stops 8px under the last row that fits, never through a tile,
  // and a 16px fade at the bottom edge (data-hp-more) shows while there are more tiles below. Measured from layout
  // offsets, which the opening animation's scale doesn't change.
  const launcherBody = () => launcher()?.querySelector('.hp-launcher-body') ?? null;
  // Set by fitRows when the shown tiles are one row, shown whole: what the body cuts off below it is padding, not tiles.
  let loneRow = false;
  const updateMore = () => {
    const body = launcherBody();
    launcher()?.toggleAttribute('data-hp-more', Boolean(body) && !loneRow && body.scrollTop + body.clientHeight < body.scrollHeight - 1);
  };
  const fitRows = () => {
    const panel = launcher();
    const body = launcherBody();
    if (!panel || !body || panel.hidden) {
      return;
    }
    loneRow = false;
    panel.style.maxHeight = '';
    body.style.maxHeight = '';
    const style = getComputedStyle(panel);
    const offset = element => {
      let y = 0;
      for (let node = element; node && node !== panel; node = node.offsetParent) {
        y += node.offsetTop;
      }
      return y;
    };
    const bodyTop = offset(body);
    const borders = parseFloat(style.borderTopWidth) + parseFloat(style.borderBottomWidth);
    const room = parseFloat(style.maxHeight) - borders - bodyTop;
    if (Number.isFinite(room) && body.scrollHeight > room) {
      // Whole rows: each grid cell's bottom (a one-line name's cell and a two-line one's end together), the tallest
      // per row, so a row only fits when every cell in it does. The body ends 8px under it, or where the next row
      // starts if that's sooner, so no sliver of the next row shows.
      const rows = new Map();
      tiles().forEach(tile => {
        const cell = tile.closest('li') ?? tile;
        const top = offset(cell) - bodyTop;
        rows.set(top, Math.max(rows.get(top) ?? 0, top + cell.offsetHeight));
      });
      const tops = [...rows.keys()].sort((a, b) => a - b);
      const ends = tops.map((top, i) => Math.min(rows.get(top) + 8, tops[i + 1] ?? Infinity)).filter(end => end <= room);
      if (ends.length > 0) {
        body.style.maxHeight = `${Math.max(...ends)}px`;
        loneRow = tops.length === 1;
      } else if (tops.length > 0) {
        // A short window: the cap (70vh) leaves no room for even the first whole row (say, filtered down to a category
        // under its heading). When the window has room below the button for that row, the cap rises just enough for
        // it, its 8px below cut short rather than the row left out, never past the window's bottom less 8px. A lone
        // row gets the whole body, its padding included, when there's room for it.
        const rowEnd = rows.get(tops[0]);
        const anchor = panel.offsetParent;
        const panelTop = anchor ? anchor.getBoundingClientRect().top + panel.offsetTop : panel.offsetTop;
        const available = window.innerHeight - 8 - (panelTop + borders + bodyTop);
        if (rowEnd <= available) {
          const wanted = tops.length === 1 ? body.scrollHeight : Math.min(rowEnd + 8, tops[1]);
          const height = Math.min(wanted, available);
          panel.style.maxHeight = `${borders + bodyTop + height}px`;
          body.style.maxHeight = `${height}px`;
          loneRow = tops.length === 1;
        }
      }
    }
    updateMore();
  };

  const setLauncherOpen = (open, returnFocus) => {
    const panel = launcher();
    if (!panel || launcherOpen() === open) {
      return;
    }
    panel.hidden = !open;
    launcherButton()?.setAttribute('aria-expanded', String(open));
    if (open) {
      closePopups(null);
      document.dispatchEvent(new CustomEvent('hp:launcheropen'));
      const field = launcherFilter();
      if (field && field.value) {
        field.value = '';
        filterLauncher();
      }
      const body = panel.querySelector('.hp-launcher-body');
      if (body) {
        body.scrollTop = 0;
      }
      fitRows();
      const all = tiles();
      // A phone's on-screen keyboard would cover the tiles, so the field only takes focus on wide screens.
      (field && wide.matches ? field : all.find(tile => tile.getAttribute('aria-current') === 'page') || all[0])?.focus();
    } else if (returnFocus) {
      launcherButton()?.focus();
    }
  };

  // Arrow keys move between tiles by where they are on screen, so they follow the grid across groups. Up from the top
  // row goes to the filter field; typing on a tile types into it.
  const moveInLauncher = event => {
    const field = launcherFilter();
    const all = tiles();
    if (field && document.activeElement === field) {
      if (event.key === 'ArrowDown' && all.length > 0) {
        event.preventDefault();
        all[0].focus();
      } else if (event.key === 'Enter' && all.length > 0) {
        event.preventDefault();
        all[0].click();
      }
      return;
    }
    const index = all.indexOf(document.activeElement);
    if (index < 0) {
      return;
    }
    if (field && event.key.length === 1 && event.key !== ' ' && !event.ctrlKey && !event.metaKey && !event.altKey) {
      // Focus moves before the key's character is typed, so it lands in the field.
      field.focus();
      return;
    }
    let next = null;
    if (event.key === 'ArrowRight') {
      next = all[index + 1];
    } else if (event.key === 'ArrowLeft') {
      next = all[index - 1];
    } else if (event.key === 'Home') {
      next = all[0];
    } else if (event.key === 'End') {
      next = all[all.length - 1];
    } else if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      const down = event.key === 'ArrowDown';
      const from = all[index].getBoundingClientRect();
      let best = Infinity;
      all.forEach(tile => {
        const rect = tile.getBoundingClientRect();
        const rows = down ? rect.top - from.top : from.top - rect.top;
        if (rows > 1) {
          const score = rows * 10 + Math.abs(rect.left - from.left);
          if (score < best) {
            best = score;
            next = tile;
          }
        }
      });
      if (!next && !down) {
        next = field;
      }
    } else {
      return;
    }
    event.preventDefault();
    next?.focus();
  };

  // --- Account and theme menus (<details data-hp-popup>) ---------------------------------------------------------------
  const closePopups = except => {
    document.querySelectorAll('details[data-hp-popup][open]').forEach(popup => {
      if (popup !== except) {
        popup.open = false;
      }
    });
  };

  // --- Wiring ----------------------------------------------------------------------------------------------------------
  document.addEventListener('click', event => {
    const target = event.target instanceof Element ? event.target : null;
    const toggle = target?.closest('[data-hp-launcher-toggle]');
    if (toggle) {
      setLauncherOpen(!launcherOpen(), true);
      return;
    }
    const choice = target?.closest('[data-hp-theme-choice]');
    if (choice) {
      applyTheme(choice.dataset.hpThemeChoice);
      return;
    }
    const panel = launcher();
    if (launcherOpen() && !panel.contains(target)) {
      setLauncherOpen(false, false);
    }
    // Tiles that leave the page (new window, admin) close it and put focus back on the Apps button, where a keyboard
    // user carries on after the new window; tab tiles close it once the tab is shown.
    if (target?.closest('#hp-launcher .hp-launcher-tile:not([data-hp-tab])')) {
      setLauncherOpen(false, true);
    }
    if (target?.closest('[data-hp-tab-reload]')) {
      document.dispatchEvent(new CustomEvent('hp:tabreload'));
    }
    closePopups(target?.closest('details[data-hp-popup]'));
  });

  document.addEventListener('keydown', event => {
    // An input method is composing (in the launcher's filter, say): Enter, Escape and the arrows are its keys.
    if (event.isComposing || event.keyCode === 229) {
      return;
    }
    if (event.key === 'Escape') {
      if (launcherOpen()) {
        setLauncherOpen(false, true);
      }
      const open = document.querySelector('details[data-hp-popup][open]');
      if (open) {
        open.open = false;
        open.querySelector('summary')?.focus();
      }
      return;
    }
    if (launcher()?.contains(document.activeElement)) {
      moveInLauncher(event);
    }
  });

  document.addEventListener('input', event => {
    if (event.target instanceof Element && event.target.matches('[data-hp-launcher-filter]')) {
      filterLauncher();
      // Filtering changes the rows: the matches start at the top, and the height fits whole rows of them again.
      const body = launcherBody();
      if (body) {
        body.scrollTop = 0;
      }
      fitRows();
    }
  });

  // Scroll events don't bubble: caught on the way down.
  document.addEventListener('scroll', event => {
    if (event.target instanceof Element && event.target.matches('.hp-launcher-body')) {
      updateMore();
    }
  }, true);
  window.addEventListener('resize', () => {
    if (launcherOpen()) {
      fitRows();
    }
  });

  // Focus leaving both the panel and its button (Tab past the last tile, Shift+Tab past the button) closes it.
  document.addEventListener('focusout', event => {
    const panel = launcher();
    const button = launcherButton();
    const to = event.relatedTarget;
    if (launcherOpen() && (panel.contains(event.target) || event.target === button) && to && !panel.contains(to) && to !== button) {
      setLauncherOpen(false, false);
    }
  });

  // A click inside a tab's iframe never reaches this document, but it does take focus away from it.
  window.addEventListener('blur', () => {
    setLauncherOpen(false, false);
    closePopups(null);
  });

  document.addEventListener('hp:tabshown', event => {
    // Keyboard users who picked a tile carry on from the launcher button rather than from a hidden tile.
    setLauncherOpen(false, launcher()?.contains(document.activeElement) === true);
    document.querySelectorAll('[data-hp-header-title]').forEach(title => {
      title.textContent = event.detail?.name ?? '';
    });
    // The open tab's logo beside its name (wide screens): a copy of its menu link's.
    const name = event.detail?.name;
    const source = name ? [...document.querySelectorAll('a[data-hp-tab]')].find(link => link.dataset.hpTab === name)?.querySelector('.hp-icon-tile') : null;
    document.querySelectorAll('[data-hp-header-icon]').forEach(slot => {
      slot.replaceChildren(...(source ? [source.cloneNode(true)] : []));
    });
    // Reload and open-in-a-new-window, for iframe tabs only.
    const url = event.detail?.url;
    document.querySelectorAll('[data-hp-tab-actions]').forEach(actions => {
      actions.hidden = !url;
      const link = actions.querySelector('[data-hp-tab-newwindow]');
      if (link && url) {
        link.href = url;
      }
    });
  });

  // --- Icons and logos that fail to load (img[data-fallback]) get the generic icon -----------------------------------
  // Here rather than in portal.js so the admin pages get it too; the capture listener also sees images an interactive
  // page renders later.
  const useFallback = img => {
    const fallback = img.dataset.fallback;
    if (fallback && !img.src.endsWith(fallback)) {
      img.src = fallback;
    }
  };
  document.addEventListener('error', event => {
    if (event.target instanceof HTMLImageElement) {
      useFallback(event.target);
    }
  }, true);
  document.querySelectorAll('img[data-fallback]').forEach(img => {
    if (img.complete && img.naturalWidth === 0) {
      useFallback(img);
    }
  });

  window.HomePortHeader = { applyTheme, currentChoice, closeLauncher: () => setLauncherOpen(false, false) };
})();
