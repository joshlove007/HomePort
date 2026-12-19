// HomePort header (Components/Layout/HomePortHeader.razor): the app launcher, the account and theme menus, and the
// shared light/dark choice. Plain JavaScript, no build step. Everything is wired by event delegation on the document,
// so it keeps working when an interactive (admin) page re-renders the header.
//
// Events, for the page around it:
//   hp:launcheropen  (document) the launcher opened, e.g. close a slide-in menu.
//   hp:themechange   (document) detail { choice: 'system'|'light'|'dark', dark: boolean }.
//   hp:tabreload     (document) the header's reload button was pressed (portal.js reloads the open tab).
// And it listens for:
//   hp:tabshown      (document) detail { name, url }: a tab was shown; closes the launcher, updates the header title,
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
    [document.documentElement, ...document.querySelectorAll('.hp-portal')].forEach(root => {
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
  // A popover of tiles under the 9-dot button. Opening moves focus to the current (or first) tile; Escape and the
  // button put it back on the button. A click elsewhere, focus moving out, or opening a tab closes it.
  const launcher = () => document.getElementById('hp-launcher');
  const launcherButton = () => document.querySelector('[data-hp-launcher-toggle]');
  const tiles = () => [...(launcher()?.querySelectorAll('.hp-launcher-tile') ?? [])];
  const launcherOpen = () => launcher()?.hidden === false;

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
      panel.scrollTop = 0;
      const all = tiles();
      (all.find(tile => tile.getAttribute('aria-current') === 'page') || all[0])?.focus();
    } else if (returnFocus) {
      launcherButton()?.focus();
    }
  };

  // Arrow keys move between tiles by where they are on screen, so they follow the grid across groups.
  const moveInLauncher = event => {
    const all = tiles();
    const index = all.indexOf(document.activeElement);
    if (index < 0) {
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

  window.HomePortHeader = { applyTheme, currentChoice, closeLauncher: () => setLauncherOpen(false, false) };
})();
