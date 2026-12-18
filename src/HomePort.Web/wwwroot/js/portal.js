// HomePort portal: theme toggle, mobile menu, icon fallbacks and the tab shell. Plain JavaScript, no build step.
// The shell keeps one iframe per opened tab and only hides it when another tab is shown, so apps aren't reloaded.
(() => {
  'use strict';

  const portal = document.querySelector('.hp-portal');
  if (!portal) {
    return;
  }

  // --- Light / dark -------------------------------------------------------------------------------------------
  const themeCookie = 'homeport_theme';
  const prefersDark = () => window.matchMedia('(prefers-color-scheme: dark)').matches;

  document.querySelectorAll('[data-hp-theme-toggle]').forEach(button => {
    button.addEventListener('click', () => {
      const current = portal.dataset.theme || (prefersDark() ? 'dark' : 'light');
      const next = current === 'dark' ? 'light' : 'dark';
      portal.dataset.theme = next;
      const secure = location.protocol === 'https:' ? '; secure' : '';
      document.cookie = `${themeCookie}=${next}; path=/; max-age=31536000; samesite=lax${secure}`;
    });
  });

  // --- Mobile menu --------------------------------------------------------------------------------------------
  const menuButton = document.querySelector('.hp-menu-button');
  const setMenuOpen = open => {
    portal.classList.toggle('hp-menu-open', open);
    menuButton?.setAttribute('aria-expanded', String(open));
  };
  document.querySelectorAll('[data-hp-menu-toggle]').forEach(toggle => {
    toggle.addEventListener('click', () => setMenuOpen(!portal.classList.contains('hp-menu-open')));
  });

  // --- User menu closes on a click elsewhere or Escape -------------------------------------------------------------
  const userMenu = document.querySelector('details.hp-usermenu');
  if (userMenu) {
    document.addEventListener('click', event => {
      if (userMenu.open && !userMenu.contains(event.target)) {
        userMenu.open = false;
      }
    });
    document.addEventListener('keydown', event => {
      if (event.key === 'Escape') {
        userMenu.open = false;
        setMenuOpen(false);
      }
    });
    // A click inside a tab's iframe never reaches this document, but it does take focus away from it.
    window.addEventListener('blur', () => {
      userMenu.open = false;
    });
  }

  // --- Categories: optionally only one open at a time -----------------------------------------------------------
  const sidebar = document.getElementById('hp-sidebar');
  if (sidebar?.dataset.autoCollapse === 'true') {
    sidebar.addEventListener('toggle', event => {
      const opened = event.target;
      if (opened.matches('details.hp-category') && opened.open) {
        sidebar.querySelectorAll('details.hp-category[open]').forEach(other => {
          if (other !== opened) {
            other.open = false;
          }
        });
      }
    }, true);
  }

  // --- Icons that fail to load get the generic icon ----------------------------------------------------------------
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

  // --- Tab shell ------------------------------------------------------------------------------------------------
  const shell = document.querySelector('[data-hp-shell]');
  if (!shell) {
    return;
  }

  const panes = new Map();
  shell.querySelectorAll('.hp-pane[data-tab]').forEach(pane => panes.set(pane.dataset.tab.toLowerCase(), pane));
  const initialName = shell.dataset.hpInitial;
  const baseTitle = 'HomePort';
  let current = panes.get((initialName || '').toLowerCase()) || null;

  const frameOf = pane => pane.querySelector('iframe.hp-frame');

  const load = pane => {
    const frame = frameOf(pane);
    if (frame && frame.dataset.loaded !== 'true') {
      frame.src = frame.dataset.src;
      frame.dataset.loaded = 'true';
    }
  };

  const unload = pane => {
    const frame = frameOf(pane);
    if (frame && frame.dataset.loaded === 'true') {
      frame.src = 'about:blank';
      frame.dataset.loaded = 'false';
    }
  };

  // timeout "close": a tab left in the background for timeout-ms is closed (it loads again when next opened).
  const closeTimers = new Map();
  const startCloseTimer = pane => {
    if (pane.dataset.timeout !== 'close') {
      return;
    }
    clearTimeout(closeTimers.get(pane));
    closeTimers.set(pane, setTimeout(() => {
      if (pane !== current) {
        unload(pane);
      }
    }, Number(pane.dataset.timeoutMs)));
  };

  // Organizr-style hash links (#Tab Name) match case-insensitively; spaces may come as %20, '_' or '-'.
  const findPane = name => {
    if (!name) {
      return null;
    }
    const wanted = name.toLowerCase();
    if (panes.has(wanted)) {
      return panes.get(wanted);
    }
    const loose = value => value.replace(/[\s_-]+/g, '');
    for (const [key, pane] of panes) {
      if (loose(key) === loose(wanted)) {
        return pane;
      }
    }
    return null;
  };

  const markLinks = name => {
    document.querySelectorAll('a[data-hp-tab]').forEach(link => {
      if (link.dataset.hpTab.toLowerCase() === (name || '').toLowerCase()) {
        link.setAttribute('aria-current', 'page');
        link.closest('details.hp-category')?.setAttribute('open', '');
      } else {
        link.removeAttribute('aria-current');
      }
    });
  };

  const show = pane => {
    if (!pane) {
      return;
    }
    if (current && current !== pane) {
      current.hidden = true;
      startCloseTimer(current);
    }
    clearTimeout(closeTimers.get(pane));
    pane.hidden = false;
    load(pane);
    current = pane;
    markLinks(pane.dataset.tab);
    document.title = `${pane.dataset.tab} \u00b7 ${baseTitle}`;
    setMenuOpen(false);
  };

  const hashName = () => {
    const raw = location.hash.slice(1);
    if (!raw) {
      return '';
    }
    try {
      return decodeURIComponent(raw);
    } catch {
      return raw;
    }
  };

  const showFromLocation = () => show(findPane(hashName()) || panes.get((initialName || '').toLowerCase()));

  document.querySelectorAll('a[data-hp-tab]').forEach(link => {
    link.addEventListener('click', event => {
      if (event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) {
        return;
      }
      const pane = findPane(link.dataset.hpTab);
      if (!pane) {
        return;
      }
      event.preventDefault();
      if (pane !== current) {
        history.pushState(null, '', '/#' + encodeURIComponent(link.dataset.hpTab));
      }
      show(pane);
    });
  });

  window.addEventListener('popstate', showFromLocation);
  window.addEventListener('hashchange', showFromLocation);

  // timeout "reload": reload a loaded tab every timeout-ms.
  panes.forEach(pane => {
    if (pane.dataset.timeout === 'reload') {
      setInterval(() => {
        const frame = frameOf(pane);
        if (frame && frame.dataset.loaded === 'true') {
          frame.src = frame.dataset.src;
        }
      }, Number(pane.dataset.timeoutMs));
    }
  });

  showFromLocation();
  panes.forEach(pane => {
    if (pane.dataset.preload === 'true') {
      load(pane);
      if (pane !== current) {
        startCloseTimer(pane);
      }
    }
  });
})();
