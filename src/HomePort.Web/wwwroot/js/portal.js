// HomePort portal: mobile menu, icon fallbacks and the tab shell. Plain JavaScript, no build step.
// The shell keeps one iframe per opened tab and only hides it when another tab is shown, so apps aren't reloaded.
(() => {
  'use strict';

  const portal = document.querySelector('.hp-portal');
  if (!portal) {
    return;
  }

  // --- Mobile menu --------------------------------------------------------------------------------------------
  // On narrow screens the sidebar slides over the content. While closed it's inert, so keyboard and screen reader
  // users don't tab through links they can't see. The breakpoint matches app.css. The header (js/header.js) does
  // the launcher, the account menu and light/dark.
  const menuButton = document.querySelector('.hp-menu-button');
  const sidebar = document.getElementById('hp-sidebar');
  const narrow = window.matchMedia('(max-width: 700px)');
  const syncSidebar = () => {
    if (sidebar) {
      sidebar.inert = narrow.matches && !portal.classList.contains('hp-menu-open');
    }
  };
  const setMenuOpen = open => {
    portal.classList.toggle('hp-menu-open', open);
    menuButton?.setAttribute('aria-expanded', String(open));
    syncSidebar();
  };
  document.querySelectorAll('[data-hp-menu-toggle]').forEach(toggle => {
    toggle.addEventListener('click', () => setMenuOpen(!portal.classList.contains('hp-menu-open')));
  });
  document.addEventListener('keydown', event => {
    if (event.key === 'Escape') {
      setMenuOpen(false);
    }
  });
  document.addEventListener('hp:launcheropen', () => setMenuOpen(false));
  narrow.addEventListener('change', syncSidebar);
  syncSidebar();
  // --- Categories: optionally only one open at a time -----------------------------------------------------------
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

  // A #<name> this page has no pane for (a new-window tab, one that needs signing in, or no tabs shown here at all):
  // /tab/<name> knows what to do with it. Only on the portal start page, so other pages keep ordinary #anchors.
  const onPortalPage = location.pathname === '/' || location.pathname.startsWith('/tab/');
  const openOnServer = name => {
    if (onPortalPage) {
      location.assign('/tab/' + encodeURIComponent(name));
    }
  };

  const shell = document.querySelector('[data-hp-shell]');
  if (!shell) {
    const openFromHash = () => {
      if (hashName()) {
        openOnServer(hashName());
      }
    };
    window.addEventListener('hashchange', openFromHash);
    openFromHash();
    // A guest with no tabs at /: a #<name> went to /tab/<name> above (which asks them to sign in and comes back);
    // otherwise on to the sign-in page. Only a site-relative path is followed.
    const signIn = document.querySelector('[data-hp-signin-redirect]')?.dataset.hpSigninRedirect;
    if (!hashName() && signIn && signIn.startsWith('/') && !signIn.startsWith('//')) {
      location.replace(signIn);
    }
    return;
  }

  const panes = new Map();
  shell.querySelectorAll('.hp-pane[data-tab]').forEach(pane => panes.set(pane.dataset.tab.toLowerCase(), pane));
  const initialName = shell.dataset.hpInitial;
  const baseTitle = 'HomePort';
  let current = panes.get((initialName || '').toLowerCase()) || null;

  const frameOf = pane => pane.querySelector('iframe.hp-frame');

  // timeout "reload": reload a tab every timeout-ms, counted from when its iframe first loads.
  const reloadTimers = new Map();
  const startReloadTimer = pane => {
    if (pane.dataset.timeout !== 'reload' || reloadTimers.has(pane)) {
      return;
    }
    reloadTimers.set(pane, setInterval(() => {
      const frame = frameOf(pane);
      if (frame && frame.dataset.loaded === 'true') {
        frame.src = frame.dataset.src;
      }
    }, Number(pane.dataset.timeoutMs)));
  };

  const load = pane => {
    const frame = frameOf(pane);
    if (frame && frame.dataset.loaded !== 'true') {
      frame.src = frame.dataset.src;
      frame.dataset.loaded = 'true';
    }
    if (frame) {
      startReloadTimer(pane);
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

  // Hash links (#Tab Name) match case-insensitively. An exact name wins, also when it belongs to a tab without a pane
  // (new window, admin), which then goes through /tab/<name>. Only after that may spaces come as %20, '_' or '-'.
  const visibleNames = new Set(JSON.parse(shell.dataset.hpNames || '[]').map(name => name.toLowerCase()));
  const findPane = name => {
    if (!name) {
      return null;
    }
    const wanted = name.toLowerCase();
    if (panes.has(wanted)) {
      return panes.get(wanted);
    }
    if (visibleNames.has(wanted)) {
      return null;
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
    document.dispatchEvent(new CustomEvent('hp:tabshown', { detail: { name: pane.dataset.tab } }));
  };

  const showFromLocation = () => {
    const name = hashName();
    const pane = findPane(name);
    if (name && !pane) {
      openOnServer(name);
      return;
    }
    show(pane || panes.get((initialName || '').toLowerCase()));
  };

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
