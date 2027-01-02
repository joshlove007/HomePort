// A setting chosen in Ctrl+K (js/palette.js) opens its page with #find=<label>&in=<card's heading>. This finds it there:
// the card is scrolled below the header and outlined for two seconds, and its heading gets the focus, so a screen reader says
// where it is and nothing can be changed by accident. A setting that isn't there now leads to its card, and otherwise the page
// opens at the top. Anything somebody does themselves meanwhile ends it. Plain JavaScript, no build step.
(() => {
  'use strict';

  if (window.HomePortSettingJump) {
    return;
  }

  const patience = 5000;
  const step = 100;
  const shownFor = 2000;
  let current = null;

  const plain = element => element.textContent.replace(/\s+/g, ' ').replace(/ ?\*$/, '').trim();

  const wanted = hash => {
    if (!hash.startsWith('#find=')) {
      return null;
    }
    const parts = new URLSearchParams(hash.slice(1));
    const [label, card] = [parts.get('find') ?? '', parts.get('in') ?? ''];
    return label || card ? { label, card } : null;
  };

  const page = () => document.getElementById('hp-admin-main');
  const before = (a, b) => Boolean(a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING);

  // The heading a field is under: the last one before it.
  const headingOf = (element, headings) => headings.filter(heading => before(heading, element)).at(-1) ?? null;

  const find = ({ label, card }) => {
    const main = page();
    if (!main) {
      return {};
    }
    const titles = [...main.querySelectorAll('h2')];
    const cards = card ? titles.filter(heading => plain(heading) === card) : [];
    if (!label) {
      return { heading: cards[0] };
    }
    const fields = [...main.querySelectorAll('label, legend')].filter(field => plain(field.querySelector('.hp-choice-name') ?? field) === label);
    // The same words twice on a page: the one in the right card.
    const field = card ? fields.find(one => cards.includes(headingOf(one, titles))) ?? fields[0] : fields[0];
    if (!field) {
      return { heading: cards[0] };
    }
    const heading = headingOf(field, [...main.querySelectorAll('h1, h2, h3')]) ?? undefined;
    // In a part that only unfolds with the switch above it: the card says what to turn on.
    return field.closest('.mud-collapse-container:not(.mud-collapse-entered, .mud-collapse-entering)') ? { heading } : { field, heading };
  };

  const open = element => {
    for (let part = element.closest('details:not([open])'); part; part = part.parentElement?.closest('details:not([open])')) {
      part.open = true;
    }
  };

  // What gets the outline: the card around the heading, or what's around the field when the page's own title is all there is.
  const boxOf = ({ field, heading }) => {
    const around = '.mud-card, .mud-paper, section, fieldset';
    const box = heading?.closest(around);
    return box && page().contains(box) && (!field || box.contains(field)) ? box : field?.closest('.mud-input-control, .hp-duration, fieldset') ?? field ?? heading;
  };

  const clear = () => document.querySelectorAll('[data-hp-found]').forEach(element => element.removeAttribute('data-hp-found'));

  const show = (found, job) => {
    clear();
    if (found.field) {
      open(found.field);
    }
    if (found.heading) {
      open(found.heading);
    }
    const box = boxOf(found);
    box.setAttribute('data-hp-found', 'card');
    box.scrollIntoView({ block: 'start', behavior: 'instant' });
    if (found.field && found.field !== box) {
      const control = found.field.closest('.mud-input-control, .hp-duration, .mud-switch, .mud-checkbox') ?? found.field;
      control.setAttribute('data-hp-found', 'field');
      // Further down in a long card.
      const place = control.getBoundingClientRect();
      if (place.bottom > window.innerHeight - 96) {
        control.scrollIntoView({ block: 'center', behavior: 'instant' });
      }
    }
    job.focus = found.heading ?? page().querySelector('h1');
    focus(job);
    clearTimeout(job.fade);
    job.fade = setTimeout(clear, shownFor);
  };

  const focus = job => {
    if (job.focus && document.activeElement !== job.focus) {
      if (!job.focus.hasAttribute('tabindex')) {
        job.focus.setAttribute('tabindex', '-1');
      }
      job.focus.focus({ preventScroll: true });
    }
  };

  const stop = () => {
    if (!current) {
      return;
    }
    clearInterval(current.timer);
    current = null;
  };

  const top = job => {
    window.scrollTo({ top: 0, behavior: 'instant' });
    job.focus = page()?.querySelector('h1');
    focus(job);
  };

  const look = job => {
    if (location.pathname !== job.path) {
      // On the way there, or still asked about unsaved changes. Somewhere else: it's over.
      if (location.pathname !== job.from || Date.now() > job.until) {
        stop();
      }
      return;
    }
    if (!job.arrived) {
      if (job.from !== job.path && !wanted(location.hash)) {
        // They stayed for their unsaved changes, and came here later another way.
        stop();
        return;
      }
      job.arrived = true;
      job.until = Date.now() + patience;
      // Gone from the address, so a reload or a copied link doesn't jump again.
      if (wanted(location.hash)) {
        history.replaceState(history.state, '', location.pathname + location.search);
      }
    }
    const found = find(job);
    const best = found.field ?? found.heading;
    // Again when the live page has put new elements in place of the first ones.
    if (best && best !== job.shown) {
      job.shown = best;
      show(found, job);
    } else if (job.focus?.isConnected && (document.activeElement === document.body || document.activeElement?.tagName === 'H1')) {
      // The page put the focus on its title after all.
      focus(job);
    }
    if (Date.now() > job.until) {
      if (!job.shown) {
        top(job);
      }
      stop();
    }
  };

  const start = (target, path, wait) => {
    stop();
    const job = { ...target, path, from: location.pathname, until: Date.now() + wait };
    current = job;
    job.timer = setInterval(() => look(job), step);
    look(job);
  };

  // Their own hands on the page come first.
  ['pointerdown', 'wheel', 'touchstart', 'keydown'].forEach(type => document.addEventListener(type, () => {
    if (current?.arrived) {
      stop();
    }
  }, { capture: true, passive: true }));

  document.addEventListener('click', event => {
    const row = event.target instanceof Element ? event.target.closest('a[data-hp-setting]') : null;
    if (!row || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) {
      return;
    }
    const link = new URL(row.href);
    const target = wanted(link.hash);
    if (!target) {
      return;
    }
    if (link.pathname === location.pathname) {
      // Here already: nothing to load, and nothing typed on the page is at risk.
      event.preventDefault();
    }
    // After the switcher has closed and put the focus back. The question about unsaved changes can take a while.
    setTimeout(() => start(target, link.pathname, 60000));
  }, true);

  const arrive = () => {
    const target = wanted(location.hash);
    if (target) {
      start(target, location.pathname, patience);
    }
  };
  window.HomePortSettingJump = { arrive, stop };
  arrive();
})();
