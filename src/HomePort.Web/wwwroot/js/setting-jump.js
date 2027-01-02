// A setting chosen in Ctrl+K (js/palette.js) opens its page with #find=<label>&in=<card's heading>. This finds it there:
// the card is scrolled below the header and outlined for two seconds, and its heading gets the focus, so a screen reader says
// where it is and nothing can be changed by accident. One that isn't there until something else is used leads to
// that, with a line saying so; any other that isn't there now to its card, or the top of the page, and a line that says that.
// What to use, and so what the line says, only comes from HomePort's own list (SettingsSearch). Only a button
// that just opens something gets the focus; of one that does something, its heading does. Anything somebody does themselves
// meanwhile ends it. Plain JavaScript, no build step.
(() => {
  'use strict';

  if (window.HomePortSettingJump) {
    return;
  }

  const patience = 5000;
  const longest = 60000;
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
  // An address changes before its page is there, and the page before it's live: then its parts come again, and its title gets
  // the focus.
  const shell = path => {
    const found = page()?.querySelector('[data-hp-page]');
    return found?.dataset.hpPage === path ? found : null;
  };
  const before = (a, b) => Boolean(a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING);

  // The heading a field is under: the last one before it.
  const headingOf = (element, headings) => headings.filter(heading => before(heading, element)).at(-1) ?? null;

  const notes = {
    press: by => `This is in what \u201c${by}\u201d opens. Choose that to get to it.`,
    'press or edit': by => `This is in an editor. Choose \u201c${by}\u201d, or edit one in the list.`,
    use: by => `This shows after you use \u201c${by}\u201d.`,
    unfold: by => `This is in \u201c${by}\u201d. Open that to see it.`,
    'turn on': by => `Turn on \u201c${by}\u201d to see this.`,
    choose: by => `Whether you see this depends on what\u2019s chosen for \u201c${by}\u201d.`,
  };
  const notThere = 'This isn\u2019t on the page at the moment.';

  // HomePort's own list, read once it's needed: null until it's there, and empty when it can't be read.
  let pages = null;
  let reading = false;
  const readList = () => {
    if (reading) {
      return;
    }
    reading = true;
    const address = document.querySelector('template[data-hp-settings]')?.dataset.hpSettings;
    (address ? fetch(address, { credentials: 'same-origin', headers: { Accept: 'application/json' } }) : Promise.reject(new Error('no list')))
      .then(response => (response.ok ? response.json() : Promise.reject(new Error(String(response.status)))))
      .then(body => { pages = body.pages; })
      .catch(() => { pages = []; });
  };
  const listed = ({ path, label, card }) => pages?.find(one => one.href === path)?.settings.find(one => one.label === label && one.card === card);

  // What brings it up, by the name it has on the page.
  const opener = (job, titles) => {
    const { how, through: by } = listed(job) ?? {};
    if (!by || !Object.hasOwn(notes, how)) {
      return null;
    }
    const name = element => element.getAttribute('aria-label') ?? plain(element);
    const press = how.startsWith('press');
    const button = press || how === 'use';
    const field = how === 'unfold' ? [...page().querySelectorAll('.mud-expand-panel-header')].find(element => name(element).startsWith(by))
      : [...page().querySelectorAll(button ? 'button' : 'label, legend, [role="radiogroup"]')].find(element => name(element) === by);
    return field ? { field, heading: headingOf(field, titles) ?? undefined, note: notes[how](by), button: press } : null;
  };

  const find = job => {
    const main = page();
    if (!main) {
      return {};
    }
    const found = locate(job, main);
    if (found.field || (found.heading && !job.label)) {
      return found;
    }
    readList();
    return opener(job, [...main.querySelectorAll('h1, h2, h3')]) ?? { ...found, missing: true };
  };

  const locate = ({ label, card }, main) => {
    const titles = [...main.querySelectorAll('h2')];
    const cards = card ? titles.filter(heading => plain(heading) === card) : [];
    if (!label) {
      return { heading: cards[0] };
    }
    // Not one in a part that only unfolds with the switch or the panel above it.
    const fields = [...main.querySelectorAll('label, legend')].filter(field => plain(field.querySelector('.hp-choice-name') ?? field) === label &&
      !field.closest('.mud-collapse-container:not(.mud-collapse-entered, .mud-collapse-entering)'));
    // The same words twice on a page: the one in the right card.
    const field = card ? fields.find(one => cards.includes(headingOf(one, titles))) ?? fields[0] : fields[0];
    if (!field) {
      return { heading: cards[0] };
    }
    return { field, heading: headingOf(field, [...main.querySelectorAll('h1, h2, h3')]) ?? undefined };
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

  let fade = 0;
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
    job.focus = found.button ? found.field : found.heading ?? page().querySelector('h1');
    focus(job);
    say(found.note);
    clearTimeout(fade);
    fade = setTimeout(clear, shownFor);
  };

  // One line at the bottom of the window, until they do something. Outside the live page, which puts its own parts in place.
  let line = null;
  const say = text => {
    line?.remove();
    line = null;
    if (!text) {
      return;
    }
    line = document.createElement('p');
    line.className = 'hp-found-note';
    line.setAttribute('role', 'status');
    document.body.appendChild(line);
    const mine = line;
    // A screen reader says what changes in it, not what it came with.
    setTimeout(() => { mine.textContent = text; }, 50);
  };

  const focus = job => {
    if (job.focus && document.activeElement !== job.focus) {
      if (job.focus.tagName !== 'BUTTON' && !job.focus.hasAttribute('tabindex')) {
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
    if (!job.landed) {
      if (job.from !== job.path && !wanted(location.hash)) {
        // They stayed for their unsaved changes, and came here later another way.
        stop();
        return;
      }
      job.landed = true;
      // Gone from the address, so a reload or a copied link doesn't jump again.
      if (wanted(location.hash)) {
        history.replaceState(history.state, '', location.pathname + location.search);
      }
    }
    if (!job.arrived) {
      if (!shell(job.path)) {
        if (Date.now() > job.until) {
          stop();
        }
        return;
      }
      job.arrived = true;
    }
    if (!job.live && shell(job.path)?.hasAttribute('data-hp-live')) {
      // From here, however long the page itself took.
      job.live = true;
      job.until = Date.now() + patience;
    }
    const found = find(job);
    const best = found.field ?? found.heading;
    job.missing = found.missing ?? !best;
    // Again when the live page has put new elements in place of the first ones.
    if (best && best !== job.shown) {
      job.shown = best;
      show(found, job);
    } else if (job.focus?.isConnected && (document.activeElement === document.body || document.activeElement?.tagName === 'H1')) {
      // The page put the focus on its title after all.
      focus(job);
    }
    // Not while the list is still on its way, for up to a minute.
    if (Date.now() > (job.missing && !pages ? job.started + longest : job.until)) {
      if (!job.shown) {
        top(job);
      }
      if (job.missing) {
        say(notThere);
      }
      stop();
    }
  };

  const start = (target, path) => {
    stop();
    say(null);
    if (pages?.length === 0) {
      // It couldn't be read last time.
      pages = null;
      reading = false;
    }
    const job = { ...target, path, from: location.pathname, started: Date.now(), until: Date.now() + longest };
    current = job;
    job.timer = setInterval(() => look(job), step);
    look(job);
  };

  // Their own hands on the page come first.
  ['pointerdown', 'wheel', 'touchstart', 'keydown'].forEach(type => document.addEventListener(type, () => {
    if (current?.arrived) {
      stop();
    }
    if (line && type !== 'wheel') {
      say(null);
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
    setTimeout(() => start(target, link.pathname));
  }, true);

  const arrive = () => {
    const target = wanted(location.hash);
    if (target) {
      start(target, location.pathname);
    }
  };
  window.HomePortSettingJump = { arrive, stop };
  arrive();
})();
