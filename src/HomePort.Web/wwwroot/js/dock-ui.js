// The docked apps' place in HomePort's chrome (the Dock spec §8.2): the open app's sections after its name in
// the header, and its badge on its tab's links. Everything comes from dock-host.js's "hp:dock" events, already
// checked; it's drawn with textContent and fixed attribute names only, inside these bounded spots. Plain JavaScript.
(() => {
  'use strict';

  const dock = window.HomePortDock;
  const nav = document.querySelector('[data-hp-dock-nav]');
  if (!dock || !document.querySelector('[data-hp-shell]')) {
    return;
  }

  const live = new WeakMap();
  // Lists kept from an app's last page until its next one sends its own: the timer that ends the wait.
  const kept = new WeakMap();
  const keepFor = 4000;
  const badges = new WeakMap();
  const fetched = new WeakMap();
  const attempts = new Map();
  const pending = new Set();
  const badgeTimeout = 5000;
  const panes = () => [...document.querySelectorAll('.hp-pane[data-dock-origin]')];
  const shownPane = () => panes().find(pane => !pane.hidden) || null;
  // What the app has now: after its hello, the capabilities both sides agreed on; before it, what the admin approved.
  const has = (pane, capability) => {
    const now = dock.state(pane);
    return now.welcomed ? now.granted.includes(capability) : (pane.dataset.dockGrants || '').split(' ').includes(capability);
  };
  const tabHref = (pane, path) => '/#' + encodeURIComponent(pane.dataset.tab) + path;

  // Before the app sends its live list: the manifest's sections without "requires" (Home.razor), checked again here.
  const manifestSections = pane => {
    try {
      const items = JSON.parse(pane.dataset.dockSections || '[]');
      return Array.isArray(items)
        ? items.map(item => ({ id: item.id, label: dock.cleanText(item.label, 40), path: dock.cleanPath(item.path, pane.dataset.dockOrigin) }))
          .filter(item => item.label && item.path !== null).slice(0, 8)
        : [];
    } catch {
      return [];
    }
  };
  const sectionsOf = pane => live.get(pane) || { items: manifestSections(pane), current: null };

  // HomePort's own copies of the section icons, by section id (Home.razor). An icon in the app's live list is never
  // used (the Dock spec, H19); dock-host.js drops it.
  const iconOf = (pane, id) => {
    try {
      const icons = JSON.parse(pane.dataset.dockIcons || '{}');
      return Object.hasOwn(icons, id) && /^\/images\/tabs\/[\w.-]+$/.test(icons[id]) ? icons[id] : null;
    } catch {
      return null;
    }
  };

  // --- Sections, after the open tab's name: every one that fits, the rest under More (on phones, all under its name) ----
  const link = (pane, item, current, className) => {
    const a = document.createElement('a');
    a.className = className;
    a.href = tabHref(pane, item.path);
    a.dataset.hpDockPath = item.path;
    a.dataset.hpDockSection = item.id;
    const label = document.createElement('span');
    label.textContent = item.label;
    const icon = iconOf(pane, item.id);
    if (icon) {
      const tile = document.createElement('span');
      tile.className = 'hp-dock-section-icon';
      const image = document.createElement('img');
      image.alt = '';
      image.addEventListener('error', () => tile.remove());
      image.src = icon;
      tile.append(image);
      a.append(tile);
    }
    a.append(label);
    if (item.id === current) {
      a.setAttribute('aria-current', 'page');
    }
    return a;
  };

  // The page's title after the tab's name in the header ("SHIP › Ann Lee"), unless it only repeats the highlighted
  // section or the tab's name. Apps add the page's area after a dot ("Ann Lee \u00b7 Directory"): there's no room for that,
  // and the sections say it. header.js writes the name itself on hp:tabshown, before this runs.
  const renderCrumb = () => {
    const pane = shownPane();
    const page = pane && has(pane, 'navigate') ? dock.state(pane).location : null;
    const { items, current } = pane && has(pane, 'sections') ? sectionsOf(pane) : { items: [], current: null };
    const name = page?.title?.split(' \u00b7 ')[0];
    const repeats = name === pane?.dataset.tab || name === items.find(item => item.id === current)?.label;
    document.querySelectorAll('[data-hp-header-title]').forEach(title => {
      title.querySelector('.hp-header-crumb')?.remove();
      if (name && !repeats && title.textContent === pane.dataset.tab) {
        const crumb = document.createElement('span');
        crumb.className = 'hp-header-crumb';
        crumb.textContent = ` \u203a ${name}`;
        title.append(crumb);
      }
      // The tooltip has all of it, for a window too narrow for even the smaller text.
      title.classList.toggle('hp-header-long', title.textContent.length > 45);
      title.title = title.textContent;
    });
  };

  // An app sends its sections again after every page, mostly the same ones: then only the mark moves, and the links (and
  // the keyboard's place on them, and an open menu) stay. Other sections of the same app are drawn anew, and the place
  // is found again by the section's id, or else its address. A section that's gone leaves the place on the bar itself,
  // never on another section: Enter would open that one.
  let drawn = { pane: null, items: '' };
  const renderSections = () => {
    renderCrumb();
    if (!nav) {
      return;
    }
    const pane = shownPane();
    const { items, current } = pane && has(pane, 'sections') ? sectionsOf(pane) : { items: [], current: null };
    const now = { pane, items: JSON.stringify(items.map(item => [item.id, item.label, item.path])) };
    if (items.length > 0 && now.pane === drawn.pane && now.items === drawn.items) {
      ['.hp-dock-link', '.hp-dock-menu-link'].forEach(links => nav.querySelectorAll(links).forEach((a, i) => {
        if (items[i].id === current) {
          a.setAttribute('aria-current', 'page');
        } else {
          a.removeAttribute('aria-current');
        }
      }));
      fit();
      return;
    }
    const focused = now.pane === drawn.pane && nav.contains(document.activeElement) ? document.activeElement : null;
    const opened = Boolean(focused && nav.querySelector('.hp-dock-more')?.open);
    drawn = now;
    nav.replaceChildren();
    nav.hidden = items.length === 0;
    if (items.length === 0) {
      return;
    }
    nav.setAttribute('aria-label', `${pane.dataset.tab} sections`);
    // Only the inline strip clips (the More menu hangs below the header, so the nav itself can't).
    const strip = document.createElement('span');
    strip.className = 'hp-dock-strip';
    items.forEach(item => strip.append(link(pane, item, current, 'hp-dock-link')));
    nav.append(strip);
    const more = document.createElement('details');
    more.className = 'hp-dock-more hp-dock-more-narrow';
    more.dataset.hpPopup = '';
    const summary = document.createElement('summary');
    summary.className = 'hp-dock-summary';
    const wide = document.createElement('span');
    wide.className = 'hp-dock-summary-wide';
    wide.textContent = 'More';
    const narrow = document.createElement('span');
    narrow.className = 'hp-dock-summary-narrow';
    const name = document.createElement('span');
    name.textContent = pane.dataset.tab;
    const what = document.createElement('span');
    what.className = 'hp-visually-hidden';
    what.textContent = ' sections';
    narrow.append(name, what);
    summary.append(wide, narrow);
    const panel = document.createElement('div');
    panel.className = 'hp-usermenu-panel hp-dock-menu';
    items.forEach(item => panel.append(link(pane, item, current, 'hp-dock-menu-link hp-dock-inline-too')));
    more.append(summary, panel);
    nav.append(more);
    more.open = opened;
    fit();
    if (focused) {
      // Only what shows can take the focus: the same link, or More when the link is under it or More had it.
      const { hpDockSection: id, hpDockPath: path } = focused.dataset;
      const links = [...nav.querySelectorAll(focused.classList.contains('hp-dock-menu-link') ? '.hp-dock-menu-link' : '.hp-dock-link')];
      const again = id === undefined ? summary : links.find(a => a.dataset.hpDockSection === id) || links.find(a => a.dataset.hpDockPath === path);
      nav.setAttribute('tabindex', '-1');
      ([again, again || opened ? summary : null].find(place => place?.getClientRects().length) || nav).focus();
    }
    sizes?.disconnect();
    nav.querySelectorAll('.hp-dock-link').forEach(a => sizes?.observe(a));
  };

  // When the inline links don't fit beside the header's buttons, their icons go first, all at once: an icon never costs a
  // section its place. Then links move under More, last first, and More is marked when the open section is there. It
  // always starts from every link shown with its icon, so measuring again changes nothing until a width has.
  const fit = () => {
    if (!nav || nav.hidden) {
      return;
    }
    const strip = nav.querySelector('.hp-dock-strip');
    const inline = [...nav.querySelectorAll('.hp-dock-link')];
    const listed = [...nav.querySelectorAll('.hp-dock-menu-link')];
    const more = nav.querySelector('.hp-dock-more');
    const summary = nav.querySelector('.hp-dock-summary');
    const focused = nav.contains(document.activeElement) ? document.activeElement : null;
    summary?.removeAttribute('aria-current');
    inline.forEach((a, i) => {
      a.classList.remove('hp-dock-overflow');
      listed[i]?.classList.remove('hp-dock-shown');
    });
    more?.classList.add('hp-dock-more-narrow');
    strip?.classList.remove('hp-dock-plain');
    if (strip && strip.scrollWidth > strip.clientWidth) {
      strip.classList.add('hp-dock-plain');
    }
    for (let i = inline.length - 1; i >= 0 && strip && strip.scrollWidth > strip.clientWidth; i--) {
      inline[i].classList.add('hp-dock-overflow');
      listed[i]?.classList.add('hp-dock-shown');
      more?.classList.remove('hp-dock-more-narrow');
      if (inline[i].hasAttribute('aria-current')) {
        summary?.setAttribute('aria-current', 'true');
      }
    }
    // The keyboard's place moves with a link that went under More, and back out when More goes away.
    if (focused && focused.getClientRects().length === 0) {
      (summary?.getClientRects().length ? summary : inline.at(-1))?.focus();
    }
  };
  // Another text size, or an icon that didn't load, changes the links without resizing the window. In a frame of its own,
  // because it may hide or show the links being watched.
  const sizes = window.ResizeObserver ? new window.ResizeObserver(() => window.requestAnimationFrame(fit)) : null;
  window.addEventListener('resize', fit);
  // The web font is wider or narrower than the fallback the links were first measured in.
  document.fonts?.ready.then(fit);

  nav?.addEventListener('click', event => {
    const target = event.target instanceof Element ? event.target.closest('a[data-hp-dock-path]') : null;
    const pane = shownPane();
    if (!target || !pane || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) {
      return;
    }
    event.preventDefault();
    const menu = target.closest('details');
    if (menu) {
      // The link goes out of sight with its menu, and the keyboard's place with it.
      menu.querySelector('.hp-dock-summary').focus();
      menu.removeAttribute('open');
    }
    dock.navigate(pane, target.dataset.hpDockPath);
  });

  // --- Badges, on the tab's links (sidebar, launcher, switcher) and a dot on the Apps button -------------------------
  // HomePort's own password reminder already says when a password expires, so the app's badge for that waits.
  const hidden = badge => badge.reason === 'password-expiry' && document.querySelector('[data-hp-password-notice]');

  const renderBadge = pane => {
    const badge = badges.has(pane) ? badges.get(pane) : fetched.get(pane);
    document.querySelectorAll('a[data-hp-tab]').forEach(a => {
      if (a.dataset.hpTab !== pane.dataset.tab) {
        return;
      }
      a.querySelectorAll('.hp-dock-badge, .hp-dock-badge-label').forEach(old => old.remove());
      if (!badge || hidden(badge)) {
        return;
      }
      const mark = document.createElement('span');
      mark.className = 'hp-dock-badge';
      mark.dataset.tone = badge.tone;
      mark.title = badge.label;
      mark.setAttribute('aria-hidden', 'true');
      if (Number.isInteger(badge.count)) {
        mark.textContent = badge.count > 99 ? '99+' : String(badge.count);
      }
      const label = document.createElement('span');
      label.className = 'hp-visually-hidden hp-dock-badge-label';
      label.textContent = ` (${badge.label})`;
      a.append(mark, label);
    });
    const any = panes().some(other => {
      const value = badges.has(other) ? badges.get(other) : fetched.get(other);
      return value && !hidden(value);
    });
    document.querySelectorAll('[data-hp-launcher-toggle]').forEach(button => button.toggleAttribute('data-hp-badged', any));
  };

  const visible = pane => {
    if (document.visibilityState === 'hidden') return false;
    return [...document.querySelectorAll('a[data-hp-tab]')].some(a => {
      if (a.dataset.hpTab !== pane.dataset.tab || a.closest('[hidden], [inert]')) return false;
      const rect = a.getClientRects()[0];
      return rect && rect.bottom > 0 && rect.top < window.innerHeight && rect.right > 0 && rect.left < window.innerWidth &&
        getComputedStyle(a).visibility !== 'hidden';
    });
  };

  const badgeAnswer = data => {
    if (!Array.isArray(data?.badges)) return null;
    const ids = new Set();
    for (const item of data.badges.slice(0, 8)) {
      if (!item || typeof item !== 'object' || typeof item.id !== 'string' || !/^[a-z0-9][a-z0-9._-]{0,63}$/.test(item.id) || ids.has(item.id)) continue;
      ids.add(item.id);
      if ((item.count !== undefined && (!Number.isInteger(item.count) || item.count < 0 || item.count > 999)) ||
          !['info', 'warning', 'danger'].includes(item.tone)) continue;
      const label = dock.cleanText(item.label, 60);
      const reason = ['password-expiry', 'recovery-missing', 'mfa-setup', 'approvals', 'updates', 'other'].includes(item.reason) ? item.reason : undefined;
      if (label) return { count: item.count, tone: item.tone, label, reason };
    }
    return null;
  };

  const readBadges = () => {
    const now = Date.now();
    panes().forEach(pane => {
      const url = pane.dataset.dockBadges;
      if (!url || !has(pane, 'badge') || dock.state(pane).welcomed || !visible(pane) || pending.has(url) || now - (attempts.get(url) ?? -60000) < 60000) return;
      attempts.set(url, now);
      pending.add(url);
      const controller = new AbortController();
      const timer = setTimeout(() => controller.abort(), badgeTimeout);
      fetch(url, { credentials: 'include', headers: { 'Dock-Request': '1' }, signal: controller.signal })
        .then(response => response.ok && response.status === 200 ? response.json() : null)
        .then(data => {
          const badge = badgeAnswer(data);
          if (!dock.state(pane).welcomed) {
            if (badge) fetched.set(pane, badge); else fetched.delete(pane);
            renderBadge(pane);
          }
        })
        .catch(() => {
          if (!dock.state(pane).welcomed) {
            fetched.delete(pane);
            renderBadge(pane);
          }
        })
        .finally(() => { clearTimeout(timer); pending.delete(url); });
    });
  };

  document.addEventListener('visibilitychange', readBadges);
  document.addEventListener('scroll', readBadges, true);
  document.addEventListener('toggle', readBadges, true);
  document.addEventListener('hp:launcheropen', readBadges);
  document.addEventListener('hp:tabshown', readBadges);
  window.addEventListener('resize', readBadges);
  setInterval(readBadges, 60000);
  readBadges();

  const stopKeeping = pane => {
    clearTimeout(kept.get(pane));
    kept.delete(pane);
  };
  // A new page of the same app says hello first and sends its sections a moment later. Until then its last list stays:
  // the manifest's leaves out every section with "requires", so the bar would lose them, and the keyboard's place, on
  // each page. Not for long, counted from the first page that didn't answer, and not without a hello.
  const keepSections = pane => {
    if (!live.has(pane) || !dock.state(pane).welcomed) {
      stopKeeping(pane);
      live.delete(pane);
    } else if (!kept.has(pane)) {
      kept.set(pane, setTimeout(() => {
        stopKeeping(pane);
        live.delete(pane);
        if (pane === shownPane()) {
          renderSections();
        }
      }, keepFor));
    }
  };

  document.addEventListener('hp:dock', event => {
    const { pane, kind } = event.detail;
    if (kind === 'sections') {
      stopKeeping(pane);
      live.set(pane, { items: event.detail.items, current: event.detail.current });
    } else if (kind === 'badge') {
      badges.set(pane, event.detail.badge);
      fetched.delete(pane);
      renderBadge(pane);
    } else if (kind === 'reset') {
      keepSections(pane);
      badges.delete(pane);
      if (dock.state(pane).welcomed) {
        fetched.delete(pane);
      } else {
        readBadges();
      }
      renderBadge(pane);
    } else if (kind === 'ready') {
      fetched.delete(pane);
      renderBadge(pane);
    } else if (kind === 'shortcut') {
      document.dispatchEvent(new CustomEvent('hp:paletteopen'));
    }
    if ((kind === 'sections' || kind === 'reset' || kind === 'ready') && pane === shownPane()) {
      renderSections();
    } else if (kind === 'location' && pane === shownPane()) {
      // A longer title leaves the sections less room.
      renderCrumb();
      fit();
    }
  });

  // --- Ctrl+K: the apps' sections, and what the apps find (protocol §8, §12.4) --------------------------------------
  // Grouped under the tab's name, after HomePort's own rows. A query goes out only while the switcher is open, after a
  // 200 ms pause, and not at all when the person turned app search off; results are dropped when it closes.
  const palette = document.getElementById('hp-palette');
  const list = palette?.querySelector('[role="listbox"]');
  const searchOff = document.querySelector('.hp-portal')?.dataset.hpAppSearch === 'off';
  let query = '';
  // The query last sent to the apps: only answers to it are shown (an earlier answer to the same text may still come).
  let asked = null;
  let pause = 0;
  let rows = 0;

  const fold = text => text.toLowerCase().normalize('NFD').replace(/[\u0300-\u036f]/g, '');
  const tileOf = pane => [...document.querySelectorAll('a[data-hp-tab]')].find(a => a.dataset.hpTab === pane.dataset.tab)?.querySelector('.hp-icon-tile');
  const announce = () => document.dispatchEvent(new CustomEvent('hp:paletterows'));
  const clearRows = () => list?.querySelectorAll('li[data-hp-dock-row]').forEach(li => li.remove());

  const heading = (name, message, separator = ' \u00b7 ') => {
    const li = document.createElement('li');
    li.setAttribute('role', 'presentation');
    li.className = 'hp-palette-group';
    li.dataset.hpDockRow = '';
    const tab = document.createElement('span');
    tab.lang = 'und';
    tab.textContent = name;
    const label = document.createElement('span');
    label.lang = 'en';
    label.textContent = message;
    li.append(tab, separator, label);
    return li;
  };

  const row = (pane, label, detail, path) => {
    const li = document.createElement('li');
    li.setAttribute('role', 'presentation');
    li.dataset.hpDockRow = '';
    const a = document.createElement('a');
    a.className = 'hp-palette-option';
    a.id = `hp-dock-option-${++rows}`;
    a.setAttribute('role', 'option');
    a.setAttribute('aria-selected', 'false');
    a.lang = 'und';
    a.tabIndex = -1;
    a.href = tabHref(pane, path);
    a.dataset.hpDockOpen = pane.dataset.tab;
    a.dataset.hpDockPath = path;
    const tile = tileOf(pane);
    if (tile) {
      a.append(tile.cloneNode(true));
    }
    const name = document.createElement('span');
    name.className = 'hp-palette-name';
    name.textContent = label;
    a.append(name);
    if (detail) {
      const extra = document.createElement('span');
      extra.className = 'hp-palette-detail';
      extra.textContent = detail;
      a.append(extra);
    }
    li.append(a);
    return li;
  };

  // Sections whose name matches: instant, from what each app last said (or its manifest).
  const sectionRows = () => {
    const wanted = fold(query);
    if (!wanted || !list) {
      return;
    }
    panes().filter(pane => has(pane, 'sections')).forEach(pane => {
      const matches = sectionsOf(pane).items.filter(item => fold(item.label).includes(wanted));
      if (matches.length > 0) {
        list.append(heading(pane.dataset.tab, 'Sections'));
        matches.forEach(item => list.append(row(pane, item.label, null, item.path)));
      }
    });
  };

  const kindLabel = kind => kind.charAt(0).toUpperCase() + kind.slice(1);

  const showResults = (pane, detail) => {
    if (!list || palette.hidden || asked === null || detail.query !== asked) {
      return;
    }
    if (detail.late) {
      const li = heading(pane.dataset.tab, "didn't answer", ' ');
      li.classList.add('hp-palette-late');
      list.append(li);
      announce();
      return;
    }
    const kinds = [...new Set(detail.items.map(item => item.kind))];
    kinds.forEach(kind => {
      list.append(heading(pane.dataset.tab, kindLabel(kind)));
      detail.items.filter(item => item.kind === kind).forEach(item => list.append(row(pane, item.label, item.detail, item.path)));
    });
    announce();
  };

  document.addEventListener('hp:palettequery', event => {
    // Cut as dock-host.js cuts what it sends (100 characters), so answers can be matched to it.
    query = [...(event.detail?.query || '').trim()].slice(0, 100).join('').trim();
    asked = null;
    clearTimeout(pause);
    dock.dropQueued();
    clearRows();
    sectionRows();
    announce();
    if (query && !searchOff) {
      pause = setTimeout(() => {
        asked = query;
        dock.search(query);
      }, 200);
    }
  });

  document.addEventListener('hp:paletteclose', () => {
    query = '';
    asked = null;
    clearTimeout(pause);
    clearRows();
    dock.cancelSearch();
  });

  // A row opens its app at that page (portal.js shows the tab); the switcher closes itself.
  palette?.addEventListener('click', event => {
    const target = event.target instanceof Element ? event.target.closest('a[data-hp-dock-open]') : null;
    if (!target || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) {
      return;
    }
    event.preventDefault();
    document.dispatchEvent(new CustomEvent('hp:dockopen', { detail: { tab: target.dataset.hpDockOpen, path: target.dataset.hpDockPath } }));
  });

  document.addEventListener('hp:dock', event => {
    if (event.detail.kind === 'results') {
      showResults(event.detail.pane, event.detail);
    }
  });

  // What the apps sent before this script ran.
  panes().forEach(pane => {
    const { sections, badge } = dock.state(pane);
    if (sections) {
      live.set(pane, sections);
    }
    if (badge) {
      badges.set(pane, badge);
      renderBadge(pane);
    }
  });

  document.addEventListener('hp:tabshown', renderSections);
  // The reminder is gone, so a password-expiry badge it was standing in for shows now.
  document.addEventListener('hp:passwordnoticeclosed', () => panes().forEach(renderBadge));
  renderSections();
})();
