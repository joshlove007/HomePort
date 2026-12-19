// Calendar card (Homepage/Widgets/Calendar): lays out CalendarCard's JSON as a month, a week or an agenda. homepage.js
// fetches the data and draws the card's chrome; this listens for its "hp:data" event and builds the views with DOM
// calls and textContent only, never HTML. Days come from the server (HomePort's time zone), so dates here are handled
// as plain calendar days (UTC midnight), never in the browser's zone. Colours are only ever #rrggbb.
(() => {
  'use strict';

  const storeKey = 'homeport.calendar.view';
  const views = ['month', 'week', 'agenda'];
  // Phones open in the agenda unless the visitor chose a view before.
  const phone = '(max-width: 599px)';
  const day = 86400000;
  const maxMarks = 3;
  // Rendered-row budgets, so thousands of events (some lasting weeks) never become hundreds of thousands of rows: the
  // agenda shows this many rows, then "Show more"; a single day in the month or week view this many, then "and N more".
  const agendaPageRows = 150;
  const dayRows = 40;
  const hex = /^#[0-9a-f]{6}$/i;
  const states = new WeakMap();

  const parse = text => {
    const [y, m, d] = String(text).split('-').map(Number);
    return new Date(Date.UTC(y, (m || 1) - 1, d || 1));
  };
  const iso = date => date.toISOString().slice(0, 10);
  const add = (date, days) => new Date(date.getTime() + days * day);
  const monthStart = date => new Date(Date.UTC(date.getUTCFullYear(), date.getUTCMonth(), 1));
  const addMonths = (date, months) => new Date(Date.UTC(date.getUTCFullYear(), date.getUTCMonth() + months, 1));
  // The same day of another month, or that month's last day when it's shorter.
  const shiftMonths = (date, months) => {
    const target = addMonths(date, months);
    const length = new Date(Date.UTC(target.getUTCFullYear(), target.getUTCMonth() + 1, 0)).getUTCDate();
    return add(target, Math.min(date.getUTCDate(), length) - 1);
  };
  const weekStart = (date, first) => add(date, -((date.getUTCDay() - first + 7) % 7));
  const words = (date, options) => date.toLocaleDateString(undefined, { timeZone: 'UTC', ...options });
  const text = value => (typeof value === 'string' ? value : '');

  const element = (tag, className, content) => {
    const node = document.createElement(tag);
    if (className) {
      node.className = className;
    }

    if (content !== undefined && content !== null) {
      node.textContent = content;
    }

    return node;
  };

  const storedView = () => {
    try {
      const value = localStorage.getItem(storeKey);
      return views.includes(value) ? value : null;
    } catch {
      return null;
    }
  };

  const storeView = view => {
    try {
      localStorage.setItem(storeKey, view);
    } catch {
      // Private browsing: the choice lasts for this page only.
    }
  };

  // Every day an event is on, within the loaded window.
  const index = data => {
    const byDay = new Map();
    const first = parse(data.first);
    const last = parse(data.last);
    for (const event of Array.isArray(data.events) ? data.events : []) {
      let from = parse(event.date);
      const to = parse(event.lastDate || event.date);
      if (from < first) {
        from = first;
      }

      for (let at = from; at <= to && at <= last; at = add(at, 1)) {
        const key = iso(at);
        if (!byDay.has(key)) {
          byDay.set(key, []);
        }

        byDay.get(key).push(event);
      }
    }

    return byDay;
  };

  const sourceOf = (state, event) => state.sources.get(event.source) || { label: '', color: '' };

  const paint = (node, color) => {
    if (hex.test(color)) {
      node.style.setProperty('--hp-cal-color', color);
    }
  };

  // What the time column says on one of the days an event covers: a timed event that runs past midnight starts
  // "from 11p" and ends "until 1a"; a day it covers whole, or an all-day event, is "All day".
  const when = (event, dayKey) => {
    const endDate = event.endDate || event.lastDate || event.date;
    if (event.allDay) {
      return 'All day';
    }

    if (event.date === endDate) {
      return event.endTime ? `${text(event.time)}–${text(event.endTime)}` : text(event.time);
    }

    if (dayKey === event.date) {
      return `from ${text(event.time)}`;
    }

    return dayKey === endDate && event.endTime ? `until ${text(event.endTime)}` : 'All day';
  };

  // An event's whole span, for the agenda, which lists it once (under dayKey): "All day", "Fri 18 Dec – Sun 20 Dec",
  // "7p–8p", "11p – Sat 19 Dec 1a"; one still going from an earlier day names the day it started,
  // "Fri 18 Dec 11p – Sun 20 Dec 1a".
  const rangeLabel = (event, dayKey) => {
    const endDate = event.endDate || event.lastDate || event.date;
    const day = key => words(parse(key), { weekday: 'short', day: 'numeric', month: 'short' });
    if (event.allDay) {
      return event.date === endDate ? 'All day' : `${day(event.date)} – ${day(endDate)}`;
    }

    if (event.date === endDate) {
      return event.endTime ? `${text(event.time)}–${text(event.endTime)}` : text(event.time);
    }

    const starts = event.date < dayKey ? `${day(event.date)} ${text(event.time)}` : text(event.time);
    return `${starts} – ${day(endDate)}${event.endTime ? ` ${text(event.endTime)}` : ''}`;
  };

  // whole: the agenda's row, with the event's whole span; otherwise what it is on dayKey (month and week views).
  const eventItem = (state, event, dayKey, whole) => {
    const source = sourceOf(state, event);
    const item = element('li', whole ? 'hp-cal-event hp-cal-span' : 'hp-cal-event');
    paint(item, source.color);
    item.append(element('span', 'hp-cal-time', whole ? rangeLabel(event, dayKey) : when(event, dayKey)));
    const body = element('span', 'hp-cal-text');
    const title = element('span', 'hp-cal-title', text(event.title));
    title.title = text(event.title);
    const sub = [text(event.subtitle), source.label].filter(Boolean).join(' · ');
    body.append(title, element('span', 'hp-cal-sub', sub));
    item.append(body);
    if (event.downloaded) {
      item.append(element('span', 'hp-cal-badge hp-cal-done', 'Downloaded'));
    } else if (event.unmonitored) {
      item.append(element('span', 'hp-cal-badge', 'Unmonitored'));
    }

    return item;
  };

  // A day's list, at most dayRows rows and a line saying how many more there are.
  const dayList = (state, events, dayKey) => {
    const list = eventList(state, events.slice(0, dayRows), dayKey);
    if (events.length <= dayRows) {
      return list;
    }

    const wrapper = element('div');
    wrapper.append(list, element('p', 'hp-muted hp-cal-none', `and ${events.length - dayRows} more`));
    return wrapper;
  };

  const eventList = (state, events, dayKey, whole = false) => {
    const list = element('ul', 'hp-cal-list');
    events.forEach(event => list.append(eventItem(state, event, dayKey, whole)));
    return list;
  };

  const dayLabel = (date, today) => {
    const key = iso(date);
    if (key === iso(today)) {
      return `Today, ${words(date, { weekday: 'long', day: 'numeric', month: 'long' })}`;
    }

    if (key === iso(add(today, 1))) {
      return `Tomorrow, ${words(date, { weekday: 'long', day: 'numeric', month: 'long' })}`;
    }

    return words(date, { weekday: 'long', day: 'numeric', month: 'long' });
  };

  const count = n => (n === 0 ? 'no events' : n === 1 ? '1 event' : `${n} events`);

  // --- Month: a grid of days (arrow keys move, the chosen day's events are listed under it) -------------------------
  const month = (card, state) => {
    const anchor = monthStart(state.selected);
    const first = weekStart(anchor, state.firstDay);
    const next = addMonths(anchor, 1);
    const table = element('table', 'hp-cal-month');
    table.setAttribute('role', 'grid');
    table.setAttribute('aria-label', words(anchor, { month: 'long', year: 'numeric' }));
    const head = element('thead');
    const names = element('tr');
    for (let i = 0; i < 7; i++) {
      const date = add(first, i);
      const th = element('th', null, words(date, { weekday: 'narrow' }));
      th.scope = 'col';
      th.abbr = words(date, { weekday: 'long' });
      th.title = th.abbr;
      names.append(th);
    }

    head.append(names);
    const body = element('tbody');
    const selectedKey = iso(state.selected);
    for (let row = first; row < next; row = add(row, 7)) {
      const tr = element('tr');
      for (let i = 0; i < 7; i++) {
        const date = add(row, i);
        const key = iso(date);
        const events = state.byDay.get(key) || [];
        const cell = element('td', 'hp-cal-day');
        cell.setAttribute('role', 'gridcell');
        cell.dataset.calDate = key;
        cell.tabIndex = key === selectedKey ? 0 : -1;
        cell.setAttribute('aria-selected', String(key === selectedKey));
        cell.setAttribute('aria-label', `${dayLabel(date, state.today)}, ${count(events.length)}`);
        cell.classList.toggle('hp-cal-outside', date.getUTCMonth() !== anchor.getUTCMonth());
        if (key === iso(state.today)) {
          cell.classList.add('hp-cal-is-today');
          cell.setAttribute('aria-current', 'date');
        }

        cell.append(element('span', 'hp-cal-num', String(date.getUTCDate())));
        if (events.length > 0) {
          const marks = element('span', 'hp-cal-marks');
          marks.setAttribute('aria-hidden', 'true');
          events.slice(0, maxMarks).forEach(event => {
            const mark = element('span', 'hp-cal-mark');
            paint(mark, sourceOf(state, event).color);
            marks.append(mark);
          });
          if (events.length > maxMarks) {
            marks.append(element('span', 'hp-cal-extra', `+${events.length - maxMarks}`));
          }

          const titles = element('span', 'hp-cal-titles');
          titles.setAttribute('aria-hidden', 'true');
          events.slice(0, 2).forEach(event => {
            const title = element('span', 'hp-cal-cell-title', text(event.title));
            paint(title, sourceOf(state, event).color);
            titles.append(title);
          });
          if (events.length > 2) {
            titles.append(element('span', 'hp-cal-extra', `+${events.length - 2} more`));
          }

          cell.append(marks, titles);
        }

        tr.append(cell);
      }

      body.append(tr);
    }

    table.append(head, body);
    const selectedEvents = state.byDay.get(selectedKey) || [];
    const panel = element('section', 'hp-cal-dayview');
    panel.setAttribute('aria-live', 'polite');
    panel.append(element('h4', 'hp-cal-dayhead', dayLabel(state.selected, state.today)));
    panel.append(selectedEvents.length > 0 ? dayList(state, selectedEvents, selectedKey) : element('p', 'hp-muted hp-cal-none', 'Nothing on this day.'));
    return {
      label: words(anchor, { month: 'long', year: 'numeric' }),
      nodes: [table, panel],
      canBack: anchor > monthStart(state.first),
      canForward: next <= state.last,
    };
  };

  // --- Week: seven days in a column, each with its events ------------------------------------------------------------
  const week = (card, state) => {
    const first = weekStart(state.selected, state.firstDay);
    const list = element('ol', 'hp-cal-week');
    for (let i = 0; i < 7; i++) {
      const date = add(first, i);
      const key = iso(date);
      const events = state.byDay.get(key) || [];
      const item = element('li', 'hp-cal-weekday');
      if (key === iso(state.today)) {
        item.classList.add('hp-cal-is-today');
        item.setAttribute('aria-current', 'date');
      }

      const head = element('h4', 'hp-cal-dayhead', words(date, { weekday: 'short', day: 'numeric', month: 'short' }));
      item.append(head, events.length > 0 ? dayList(state, events, key) : element('p', 'hp-muted hp-cal-none', 'Nothing planned'));
      list.append(item);
    }

    const last = add(first, 6);
    return {
      label: `${words(first, { day: 'numeric', month: 'short' })} – ${words(last, { day: 'numeric', month: 'short', year: 'numeric' })}`,
      nodes: [list],
      canBack: first > state.first,
      canForward: last < state.last,
    };
  };

  // --- Agenda: today onwards, day by day -----------------------------------------------------------------------------
  // Today onwards; an event lasting several days is listed once, on its first day from today, with its whole span. At
  // most state.agendaRows rows (agendaPageRows more for each "Show more", offered only when something is left). After
  // "Show more" the first new row (state.focusRow) can take focus.
  const agendaEvents = (state, key, todayKey) =>
    (state.byDay.get(key) || []).filter(event => (event.date < todayKey ? todayKey : event.date) === key);

  const agenda = (card, state) => {
    const wrapper = element('div', 'hp-cal-agenda');
    const todayKey = iso(state.today);
    let shown = 0;
    let more = false;
    let date = state.today;
    for (; date <= state.last && shown < state.agendaRows; date = add(date, 1)) {
      const key = iso(date);
      const events = agendaEvents(state, key, todayKey);
      if (events.length === 0) {
        continue;
      }

      const listed = events.slice(0, state.agendaRows - shown);
      const list = eventList(state, listed, key, true);
      const focusAt = Number.isInteger(state.focusRow) ? state.focusRow - shown : -1;
      if (focusAt >= 0 && focusAt < listed.length) {
        const row = list.children[focusAt];
        row.tabIndex = -1;
        row.dataset.calFocus = '';
      }

      const section = element('section', 'hp-cal-agenda-day');
      section.append(element('h4', 'hp-cal-dayhead', dayLabel(date, state.today)), list);
      wrapper.append(section);
      shown += listed.length;
      more = listed.length < events.length;
    }

    // The page ended on a day's last row: look ahead for anything left before offering more.
    for (; !more && shown >= state.agendaRows && date <= state.last; date = add(date, 1)) {
      more = agendaEvents(state, iso(date), todayKey).length > 0;
    }

    if (shown === 0) {
      wrapper.append(element('p', 'hp-muted hp-cal-none', text(state.data.emptyText) || 'Nothing coming up.'));
    } else if (more) {
      const button = element('button', 'hp-cal-today hp-cal-more-button', 'Show more');
      button.type = 'button';
      button.dataset.calMore = '';
      wrapper.append(button);
    }

    return { label: 'Coming up', nodes: [wrapper], canBack: false, canForward: false, still: true };
  };
  const layouts = { month, week, agenda };

  const render = (card, restoreFocus) => {
    const state = states.get(card);
    const bar = card.querySelector('[data-cal-bar]');
    const target = card.querySelector('[data-cal-body]');
    if (!state || !bar || !target) {
      return;
    }

    const result = layouts[state.view](card, state);
    target.replaceChildren(...result.nodes);
    target.dataset.view = state.view;
    bar.hidden = false;
    card.querySelectorAll('[data-cal-view]').forEach(button => button.setAttribute('aria-pressed', String(button.dataset.calView === state.view)));
    const label = card.querySelector('[data-cal-label]');
    if (label) {
      label.textContent = result.label;
    }

    const unit = state.view === 'month' ? 'month' : 'week';
    card.querySelectorAll('[data-cal-step]').forEach(button => {
      const back = button.dataset.calStep === '-1';
      button.hidden = Boolean(result.still);
      button.disabled = back ? !result.canBack : !result.canForward;
      const name = back ? `Previous ${unit}` : `Next ${unit}`;
      button.setAttribute('aria-label', name);
      button.title = name;
    });
    const today = card.querySelector('[data-cal-today]');
    if (today) {
      today.hidden = Boolean(result.still);
    }

    if (restoreFocus) {
      target.querySelector('td[tabindex="0"]')?.focus();
    }
  };

  const legend = (card, state) => {
    const list = card.querySelector('[data-cal-legend]');
    if (!list) {
      return;
    }

    list.replaceChildren(...[...state.sources.values()].map(source => {
      const item = element('li', 'hp-cal-legend-item');
      const swatch = element('span', 'hp-cal-swatch');
      swatch.setAttribute('aria-hidden', 'true');
      paint(swatch, source.color);
      item.append(swatch, element('span', null, source.failed ? `${source.label} (couldn't be read)` : source.label));
      return item;
    }));
    list.hidden = state.sources.size === 0;
  };

  // "Sonarr", "Sonarr and Holidays", "Sonarr, Radarr and Holidays", "Sonarr, Radarr and 3 more".
  const names = list => (list.length > 3 ? `${list.slice(0, 2).join(', ')} and ${list.length - 2} more`
    : list.length === 1 ? list[0] : `${list.slice(0, -1).join(', ')} and ${list[list.length - 1]}`);

  // The sources that failed while others answered, in one line under the grid with Retry (homepage.js reloads the card
  // for [data-hp-retry]): "Sonarr and Holidays didn't answer", "Radarr needs a look in settings". Names are the labels
  // HomePort gives its sources, never an address. When the line goes away with focus on its Retry, focus moves to the
  // card's refresh button.
  const unanswered = (card, state) => {
    const line = card.querySelector('[data-cal-failed]');
    const words = card.querySelector('[data-cal-failed-text]');
    if (!line || !words) {
      return;
    }

    const failed = [...state.sources.values()].filter(source => source.failed && source.label);
    const quiet = failed.filter(source => !source.fix).map(source => source.label);
    const fix = failed.filter(source => source.fix).map(source => source.label);
    const parts = [
      quiet.length > 0 ? `${names(quiet)} didn't answer` : '',
      fix.length > 0 ? `${names(fix)} ${fix.length === 1 ? 'needs' : 'need'} a look in settings` : '',
    ].filter(Boolean);
    const hadFocus = line.contains(document.activeElement);
    words.textContent = parts.join('; ');
    line.hidden = parts.length === 0;
    if (line.hidden && hadFocus) {
      card.querySelector('[data-hp-refresh]')?.focus();
    }
  };

  document.addEventListener('hp:data', event => {
    const card = event.target;
    if (!(card instanceof Element) || !card.matches('.hp-widget-calendar')) {
      return;
    }

    const data = event.detail && typeof event.detail === 'object' ? event.detail : {};
    const previous = states.get(card);
    const today = parse(data.today);
    const first = parse(data.first);
    const last = parse(data.last);
    const sources = new Map((Array.isArray(data.sources) ? data.sources : []).map(source => [text(source.key), {
      label: text(source.label),
      color: text(source.color),
      failed: source.failed === true,
      fix: source.fix === true,
    }]));
    const view = previous?.view || storedView() || (window.matchMedia(phone).matches ? 'agenda' : views.includes(data.view) ? data.view : 'month');
    let selected = previous?.selected || today;
    if (selected < first || selected > last) {
      selected = today;
    }

    const state = { data, today, first, last, sources, view, selected, firstDay: Number(data.firstDay) % 7 || 0, byDay: index(data), agendaRows: previous?.agendaRows || agendaPageRows };
    states.set(card, state);
    const hadFocus = card.querySelector('[data-cal-body]')?.contains(document.activeElement);
    legend(card, state);
    unanswered(card, state);
    render(card, hadFocus);
  });

  const cardOf = node => (node instanceof Element ? node.closest('.hp-widget-calendar') : null);

  const select = (card, date, focus) => {
    const state = states.get(card);
    if (!state) {
      return;
    }

    state.selected = date < state.first ? state.first : date > state.last ? state.last : date;
    render(card, focus);
  };

  document.addEventListener('click', event => {
    const target = event.target instanceof Element ? event.target : null;
    const card = cardOf(target);
    const state = card && states.get(card);
    if (!state) {
      return;
    }

    const viewButton = target.closest('[data-cal-view]');
    if (viewButton) {
      state.view = views.includes(viewButton.dataset.calView) ? viewButton.dataset.calView : 'month';
      storeView(state.view);
      render(card, false);
      return;
    }

    const step = target.closest('[data-cal-step]');
    if (step) {
      const direction = step.dataset.calStep === '-1' ? -1 : 1;
      const date = state.view === 'month' ? shiftMonths(state.selected, direction) : add(state.selected, 7 * direction);
      select(card, date, false);
      return;
    }

    if (target.closest('[data-cal-more]')) {
      // The button is replaced, so focus goes to the first row it brought in (the last page's too).
      state.focusRow = state.agendaRows;
      state.agendaRows += agendaPageRows;
      render(card, false);
      card.querySelector('[data-cal-focus]')?.focus();
      state.focusRow = null;
      return;
    }

    if (target.closest('[data-cal-today]')) {
      select(card, state.today, false);
      return;
    }

    const cell = target.closest('td[data-cal-date]');
    if (cell) {
      select(card, parse(cell.dataset.calDate), true);
    }
  });

  // The month grid's keys: arrows move a day or a week, Home and End to the week's ends, Page Up and Page Down a month.
  document.addEventListener('keydown', event => {
    const cell = event.target instanceof Element ? event.target.closest('td[data-cal-date]') : null;
    const card = cardOf(cell);
    const state = card && states.get(card);
    if (!state) {
      return;
    }

    const date = parse(cell.dataset.calDate);
    const moves = {
      ArrowLeft: () => add(date, -1),
      ArrowRight: () => add(date, 1),
      ArrowUp: () => add(date, -7),
      ArrowDown: () => add(date, 7),
      Home: () => weekStart(date, state.firstDay),
      End: () => add(weekStart(date, state.firstDay), 6),
      PageUp: () => shiftMonths(date, -1),
      PageDown: () => shiftMonths(date, 1),
    };
    if (moves[event.key]) {
      event.preventDefault();
      select(card, moves[event.key](), true);
    } else if (event.key === 'Enter' || event.key === ' ') {
      event.preventDefault();
      select(card, date, true);
    }
  });
})();
