import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import vm from 'node:vm';

const source = name => readFileSync(join(process.env.HOMEPORT_WEB_JS, name), 'utf8');

class Element {
  constructor() {
    this.dataset = {};
    this.attributes = {};
    this.listeners = {};
    this.children = [];
    this.hidden = false;
    this.textContent = '';
  }
  addEventListener(name, listener) { (this.listeners[name] ??= []).push(listener); }
  dispatch(name, event = {}) {
    event.target ??= this;
    event.preventDefault ??= () => { event.prevented = true; };
    event.stopPropagation ??= () => {};
    this.listeners[name]?.forEach(listener => listener(event));
  }
  dispatchEvent(event) { this.dispatch(event.type, event); }
  setAttribute(name, value) { this.attributes[name] = value; }
  removeAttribute(name) { delete this.attributes[name]; }
  hasAttribute(name) { return name in this.attributes; }
  getClientRects() { return [1]; }
  closest(selector) { return selector === '[hidden], [inert]' && this.hidden ? this : null; }
  focus() { this.document.activeElement = this; }
  scrollIntoView() {}
  click() { this.clicked = true; }
  appendChild(child) { this.children = this.children.filter(item => item !== child); this.children.push(child); }
  append(...children) { this.children.push(...children); }
  querySelectorAll() { return []; }
}

// The template QuickSwitcher.razor gives Co-Admins: one row.
const peopleTemplate = () => {
  const row = () => {
    const li = new Element();
    const parts = { a: new Element(), '.hp-palette-name': new Element(), '.hp-palette-detail': new Element() };
    parts.a.querySelector = selector => parts[selector];
    parts.a.parentElement = li;
    li.children = [parts.a];
    li.querySelector = selector => parts[selector];
    li.cloneNode = () => row();
    return li;
  };
  return { dataset: { hpPeople: '/people', hpPeopleLabel: 'People' }, content: { querySelector: () => row() } };
};

const page = ({ people, names = ['Alpha', 'Beta'] } = {}) => {
  const document = new Element();
  const palette = new Element();
  const box = new Element();
  const list = new Element();
  const input = new Element();
  const close = new Element();
  const empty = new Element();
  const count = new Element();
  const opener = new Element();
  const main = new Element();
  for (const element of [document, palette, box, list, input, close, empty, count, opener, main]) { element.document = document; }
  palette.hidden = true;
  count.parentElement = box;
  box.dataset = { hpNoResults: 'No results', hpOneResult: '1 result', hpManyResults: '{0} results' };
  input.value = '';
  opener.isConnected = true;
  document.activeElement = opener;
  document.body = new Element();
  const rows = names.map((name, index) => {
    const row = new Element();
    const option = new Element();
    option.id = `option-${index}`;
    option.dataset = { hpName: name };
    option.parentElement = row;
    option.closest = selector => selector === '[role="listbox"]' ? list : null;
    row.children = [option];
    return row;
  });
  const options = rows.map(row => row.children[0]);
  list.children = [...rows];
  palette.querySelector = selector => selector === 'input' ? input : selector === '.hp-palette-empty' ? empty
    : selector === '.hp-palette-box' ? box : selector === '[data-hp-palette-count]' ? count : selector === '[role="listbox"]' ? list : null;
  palette.querySelectorAll = selector => selector.startsWith('button') ? [close] : selector === '[role="option"]' ? options
    : list.children.filter(row => !row.hidden).map(row => row.children[0]).filter(option => option.id);
  document.getElementById = id => id === 'hp-palette' ? palette : id === 'hp-admin-main' ? main : null;
  document.querySelector = selector => selector === '[data-hp-palette-open]' ? opener : selector === '[data-hp-shell]' ? palette : null;
  document.querySelectorAll = selector => selector === '[data-hp-palette-open]' ? [opener] : [];
  const template = people ? peopleTemplate() : null;
  const find = palette.querySelector;
  palette.querySelector = selector => selector === 'template[data-hp-people]' ? template : find(selector);
  list.insertBefore = (row, before) => {
    row.remove = () => { list.children = list.children.filter(item => item !== row); };
    list.children.splice(before ? list.children.indexOf(before) : list.children.length, 0, row);
  };
  list.querySelector = () => null;
  const asked = [];
  const fetch = (url, options) => {
    const { query } = JSON.parse(options.body);
    // Goes on after an abort, as an answer does that was already in when the next key was pressed.
    return new Promise(resolve => {
      asked.push({ query, answer: () => resolve({ ok: true, json: () => Promise.resolve({ people: people(query) }) }) });
    });
  };
  const window = { HomePortHeader: { closeLauncher() {} }, addEventListener() {} };
  const timers = new Map();
  let timer = 0;
  const context = vm.createContext({ document, window, navigator: { platform: 'Linux' }, HTMLElement: Element, Element,
    CustomEvent: class { constructor(type, options) { this.type = type; this.detail = options?.detail; } },
    fetch, AbortController,
    setTimeout: (callback, delay) => { timers.set(++timer, { callback, delay }); return timer; },
    clearTimeout: id => timers.delete(id), setInterval: () => 0, clearInterval() {},
    MutationObserver: class { observe() {} disconnect() {} } });
  const run = name => vm.runInContext(source(name), context);
  const key = (target, key, extra = {}) => palette.dispatch('keydown', { target, key, ...extra });
  const tick = delay => [...timers].filter(([, entry]) => entry.delay === delay).forEach(([id, entry]) => {
    timers.delete(id);
    entry.callback();
  });
  return { document, palette, list, input, close, empty, count, opener, main, options, window, run, key, tick, asked };
};

const settle = () => new Promise(resolve => { setImmediate(resolve); });
const openPeople = (people, names) => {
  const p = page({ people, names });
  p.run('palette.js');
  p.opener.closest = selector => selector === '[data-hp-palette-open]' ? p.opener : null;
  p.document.dispatch('click', { target: p.opener });
  return { ...p, type: value => { p.input.value = value; p.input.dispatch('input'); }, people: () => p.list.children.filter(row => row.children[0].href).map(row => row.children[0].href) };
};

test('people are asked for after a pause, and a late answer to an earlier query shows nobody', async () => {
  const p = openPeople(query => [{ name: query, detail: null, href: `/person/${query}` }]);
  p.type('a');
  p.tick(200);
  assert.equal(p.asked.length, 0);
  p.type('zo');
  p.type('zoe');
  p.tick(200);
  p.type('zoey');
  p.tick(200);
  assert.deepEqual(p.asked.map(a => a.query), ['zoe', 'zoey']);
  p.asked[1].answer();
  p.asked[0].answer();
  await settle();
  assert.deepEqual(p.people(), ['/person/zoey']);
  assert.equal(p.empty.hidden, true);
  p.key(p.input, 'Escape');
  // Still there while the click that closed it goes on to the page's other listeners.
  assert.deepEqual(p.people(), ['/person/zoey']);
  p.tick(undefined);
  assert.deepEqual(p.people(), []);
});

// What the list shows from top to bottom, once the people are in.
const order = async (names, people, query, before = () => {}) => {
  const p = openPeople(() => people.map(([name, starts], index) => ({ name, starts, detail: null, href: `/person/${index}` })), names);
  p.type(query);
  before(p);
  p.tick(200);
  p.asked[0].answer();
  await settle();
  const rows = p.list.children.filter(row => !row.hidden).map(row => row.children[0]);
  const name = row => row.dataset.hpName ?? row.querySelector('.hp-palette-name').textContent;
  return { shown: rows.map(name), active: name(rows.find(row => row.id === p.input.attributes['aria-activedescendant'])) };
};

test('pages and people in one order: starting with it, then containing it, then only its letters', async () => {
  assert.deepEqual(await order(['Malibu dashboard', 'Alice tools'], [['Alicia Example', true]], 'ali'),
    { shown: ['Alice tools', 'Alicia Example', 'Malibu dashboard'], active: 'Alice tools' });
  assert.deepEqual(await order(['A long list', 'Malibu dashboard', 'Alice tools'], [['Alicia Example', true], ['Rosalind Example', false]], 'ali'),
    { shown: ['Alice tools', 'Alicia Example', 'Malibu dashboard', 'Rosalind Example', 'A long list'], active: 'Alice tools' });
  assert.deepEqual(await order(['A long list', 'Malibu dashboard'], [['Alicia Example', true]], 'ali'),
    { shown: ['Alicia Example', 'Malibu dashboard', 'A long list'], active: 'Alicia Example' });
});

test('people never go above a row that was chosen or has the mouse on it', async () => {
  const names = ['Malibu dashboard', 'Alice tools', 'Mali guide'];
  const found = [['Alicia Example', true]];
  assert.deepEqual(await order(names, found, 'ali', p => p.key(p.input, 'ArrowDown')),
    { shown: ['Alice tools', 'Malibu dashboard', 'Alicia Example', 'Mali guide'], active: 'Malibu dashboard' });
  assert.deepEqual(await order(names, found, 'ali', p => { p.list.querySelector = selector => selector.endsWith(':hover') ? p.options[0] : null; }),
    { shown: ['Alice tools', 'Malibu dashboard', 'Alicia Example', 'Mali guide'], active: 'Alice tools' });
  // One chosen with the arrows, the mouse on another: below the lower of the two, whichever that is.
  const both = (steps, hovered) => p => {
    for (let step = 0; step < steps; step++) { p.key(p.input, 'ArrowDown'); }
    p.list.querySelector = selector => selector.endsWith(':hover') ? p.options[hovered] : null;
  };
  assert.deepEqual(await order(names, found, 'ali', both(1, 2)),
    { shown: ['Alice tools', 'Malibu dashboard', 'Mali guide', 'Alicia Example'], active: 'Malibu dashboard' });
  assert.deepEqual(await order(names, found, 'ali', both(2, 0)),
    { shown: ['Alice tools', 'Malibu dashboard', 'Mali guide', 'Alicia Example'], active: 'Mali guide' });
});

test('without the template nobody is asked for', () => {
  const p = openPeople(undefined);
  p.type('zoe');
  p.tick(200);
  assert.equal(p.asked.length, 0);
});

test('opening, arrows, result counts, Escape and reopening keep combobox and opener in sync', () => {
  const p = page();
  p.run('palette.js');
  assert.equal(p.input.attributes['aria-expanded'], undefined);
  p.document.dispatch('click', { target: p.opener });
  // The document's listener checks closest() on the click target.
  p.opener.closest = selector => selector === '[data-hp-palette-open]' ? p.opener : null;
  p.document.dispatch('click', { target: p.opener });
  assert.equal(p.palette.hidden, false);
  assert.equal(p.input.attributes['aria-expanded'], 'true');
  assert.equal(p.opener.attributes['aria-expanded'], 'true');
  assert.equal(p.document.activeElement, p.input);
  assert.equal(p.count.textContent, '');
  p.tick(150);
  assert.equal(p.count.textContent, '2 results');
  assert.equal(p.input.attributes['aria-activedescendant'], 'option-0');
  p.key(p.input, 'ArrowDown');
  assert.equal(p.input.attributes['aria-activedescendant'], 'option-1');
  p.key(p.input, 'ArrowDown');
  assert.equal(p.input.attributes['aria-activedescendant'], 'option-0');
  p.key(p.input, 'Tab');
  assert.equal(p.document.activeElement, p.close);
  p.key(p.close, 'Tab');
  assert.equal(p.document.activeElement, p.input);
  p.key(p.input, 'Escape');
  assert.equal(p.palette.hidden, true);
  assert.equal(p.input.attributes['aria-expanded'], 'false');
  assert.equal(p.opener.attributes['aria-expanded'], 'false');
  assert.equal(p.document.activeElement, p.opener);
  assert.equal(p.count.textContent, '');
  p.document.dispatch('click', { target: p.opener });
  p.tick(150);
  assert.equal(p.count.textContent, '2 results');
  p.key(p.input, 'Escape');
  p.document.dispatch('click', { target: p.opener });
  p.key(p.input, 'Escape');
  p.tick(150);
  assert.equal(p.count.textContent, '');
});

test('input announces zero and one, and Enter opens only the active result', () => {
  const p = page();
  p.run('palette.js');
  p.opener.closest = selector => selector === '[data-hp-palette-open]' ? p.opener : null;
  p.document.dispatch('click', { target: p.opener });
  p.tick(150);
  p.input.value = 'missing';
  p.input.dispatch('input');
  assert.equal(p.empty.hidden, false);
  assert.equal(p.count.textContent, 'No results');
  assert.equal(p.input.attributes['aria-activedescendant'], undefined);
  p.key(p.input, 'Enter');
  assert.equal(p.palette.hidden, false);
  p.input.value = 'beta';
  p.input.dispatch('input');
  assert.equal(p.count.textContent, '1 result');
  assert.equal(p.input.attributes['aria-activedescendant'], 'option-1');
  p.key(p.input, 'Enter');
  assert.equal(p.options[1].clicked, true);
  assert.equal(p.palette.hidden, true);
});

test('IME composition is not treated as a shortcut and the admin skip focuses its main', () => {
  const p = page();
  p.run('palette.js');
  p.run('admin-focus.js');
  p.opener.closest = selector => selector === '[data-hp-palette-open]' ? p.opener : null;
  p.document.dispatch('click', { target: p.opener });
  const event = { target: p.input, key: 'Enter', isComposing: true };
  p.palette.dispatch('keydown', event);
  assert.equal(p.palette.hidden, false);
  const skip = new Element();
  skip.closest = selector => selector === '[data-hp-skip]' ? skip : null;
  p.document.dispatch('click', { target: skip });
  assert.equal(p.document.activeElement, p.main);
});

test('Dock headings mark only their English words, not the user-supplied tab name', () => {
  const p = page();
  const pane = new Element();
  pane.dataset = { tab: 'Événements', dockOrigin: 'https://apps.example.test', dockGrants: 'search' };
  p.document.querySelectorAll = selector => selector === '.hp-pane[data-dock-origin]' ? [pane] : [];
  p.document.createElement = () => new Element();
  p.window.HomePortDock = { state: () => ({ welcomed: true, granted: ['search'] }), dropQueued() {}, cancelSearch() {}, search() {} };
  p.run('dock-ui.js');
  p.palette.hidden = false;
  p.document.dispatch('hp:palettequery', { detail: { query: 'x' } });
  p.tick(200);
  p.document.dispatch('hp:dock', { detail: { kind: 'results', pane, query: 'x', items: [{ kind: 'people', label: 'One', path: '/one' }] } });
  const heading = p.list.children.find(item => item.className === 'hp-palette-group');
  assert.deepEqual(heading.children.map(child => typeof child === 'string' ? child : [child.lang, child.textContent]),
    [['und', 'Événements'], ' · ', ['en', 'People']]);
  const row = p.list.children.find(item => item.children?.[0]?.className === 'hp-palette-option');
  assert.equal(row.children[0].lang, 'und');
});

// The up/down dots of portal.js: a link's data-health and the words a screen reader hears.
const dots = links => {
  const document = new Element();
  document.document = document;
  document.documentElement = new Element();
  document.visibilityState = 'visible';
  document.getElementById = () => null;
  document.querySelector = selector => selector === '.hp-portal' ? new Element() : null;
  document.querySelectorAll = selector => selector === 'a[data-hp-health]' ? links : [];
  let now = 0;
  let answer = null;
  let ask = null;
  const context = vm.createContext({ document, location: { pathname: '/', hash: '' },
    window: { matchMedia: () => ({ matches: false, addEventListener() {} }), addEventListener() {} },
    localStorage: { getItem: () => null, setItem() {} }, AbortSignal: { timeout: () => null }, Date: { now: () => now },
    setInterval: callback => { ask = callback; },
    fetch: async () => { if (!answer) { throw new Error('no answer'); } return { ok: true, json: async () => answer }; } });
  vm.runInContext(source('portal.js'), context);
  return async states => { answer = states; now += 60000; await ask(); };
};

const dotLink = (id, offOnly) => {
  const link = new Element();
  const text = new Element();
  text.dataset = { up: 'up', down: 'down', off: 'off', unknown: 'not known' };
  link.dataset = { hpHealth: id, ...(offOnly ? { hpHealthOffOnly: '' } : {}) };
  link.querySelector = () => text;
  return { link, said: () => [link.dataset.health, text.textContent] };
};

test('a tab without the dot shows one only while its app is off, also when a check gets no answer', async () => {
  const asked = dotLink('1', false);
  const offOnly = dotLink('2', true);
  const check = dots([asked.link, offOnly.link]);
  await check({ 1: 'up', 2: 'off' });
  assert.deepEqual([asked.said(), offOnly.said()], [['up', 'up'], ['off', 'off']]);
  await check({ 1: 'up' });
  assert.deepEqual(offOnly.said(), [undefined, '']);
  await check(null);
  assert.deepEqual([asked.said(), offOnly.said()], [['unknown', 'not known'], [undefined, '']]);
});


// One docked tab, with dock-host.js and portal.js as the portal loads them. Only the timers a test runs go off.
const APP = 'https://ship.example.test';
const dockedTab = ({ known = 'unknown', up = 'up', framing = null, src = APP + '/', ...dataset } = {}) => {
  const document = new Element();
  const window = new Element();
  document.documentElement = Object.assign(new Element(), { classList: { contains: () => false } });
  const frame = new Element();
  const pane = new Element();
  const shell = new Element();
  const sent = [];
  let loads = 0;
  pane.dataset = { tab: 'SHIP', tabId: '7', ...(dataset.dockPause ? {} : { dockOrigin: APP }), ...dataset };
  pane.classList = { contains: () => false };
  pane.toggleAttribute = () => {};
  frame.dataset = { src };
  frame.getAttribute = () => frame.address ?? null;
  Object.defineProperty(frame, 'src', { get: () => frame.address, set: value => { frame.address = value; loads += 1; } });
  frame.contentWindow = { postMessage: message => sent.push(message), location: { replace: () => { loads += 1; } } };
  frame.closest = () => pane;
  shell.dataset = { hpInitial: 'SHIP' };
  shell.closest = () => pane;
  const answers = { known, up, framing };
  const timers = new Map();
  let id = 0;
  let reload = () => {};
  pane.querySelector = selector => selector === 'iframe.hp-frame' ? frame : null;
  pane.closest = selector => selector === '.hp-pane' || selector === '[data-hp-retry]' ? pane : null;
  shell.querySelectorAll = selector => selector === '.hp-pane[data-tab]' ? [pane] : [];
  document.getElementById = () => null;
  const portal = Object.assign(new Element(), { classList: { toggle() {}, contains: () => false } });
  document.querySelector = selector => selector === '.hp-portal' ? portal : selector === '[data-hp-shell]' ? shell : null;
  document.querySelectorAll = selector => selector === '.hp-pane[data-dock-origin]' && pane.dataset.dockOrigin ? [pane] : [];
  Object.assign(window, { matchMedia: () => ({ matches: false, addEventListener() {} }) });
  const realm = vm.createContext({ document, window, location: { pathname: '/', hash: '', href: 'https://home.example.test/', protocol: 'https:' }, URL, TextEncoder, performance, crypto,
    history: { replaceState() {}, pushState() {} }, localStorage: { getItem: () => null, setItem() {} }, HTMLElement: Element, Element, HTMLIFrameElement: Element,
    getComputedStyle: () => ({ getPropertyValue: () => '' }), CustomEvent: class { constructor(type, options) { this.type = type; this.detail = options?.detail; } },
    setTimeout: (callback, wait) => { timers.set(++id, [callback, wait]); return id; }, clearTimeout: key => timers.delete(key), setInterval: callback => { reload = callback; return 1; },
    fetch: async url => ({ ok: true, json: async () => url.endsWith('/frame-check') ? { verdict: await answers.framing } :
      { state: url.includes('/known') ? answers.known : answers.up } }) });
  vm.runInContext(source('dock-host.js'), realm);
  vm.runInContext(source('portal.js'), realm);
  // The timers that wait this long.
  const after = async wait => {
    for (const [key, [callback, waits]] of [...timers]) {
      if (waits === wait && timers.delete(key)) { callback(); }
    }
    await settle();
  };
  const frameLoads = async () => {
    document.dispatch('load', { target: frame });
    frame.dispatch('load');
    await settle();
  };
  const events = {
    'its frame loads': frameLoads,
    'the scheduled reload': () => reload(),
    'coming back to the window': () => window.dispatch('focus'),
    'the network is back': () => window.dispatch('online'),
    'the tab is shown again': () => window.dispatch('hashchange'),
    'Try again': () => shell.dispatch('click', { target: pane }),
    'Show the page anyway': () => shell.dispatch('click', { target: Object.assign(new Element(),
      { closest: selector => selector === '.hp-pane' ? pane : selector === '[data-hp-show-anyway]' ? shell : null }) }),
    hello: () => window.dispatch('message', { source: frame.contentWindow, origin: APP,
      data: { dock: 1, type: 'dock:hello', supportedVersions: [1], app: { id: 'test.fake.ship', name: 'Fake SHIP' }, capabilities: [] } }),
    // Its frame loads, and nothing said hello for 4 seconds.
    'no hello, and it forgot HomePort': async () => { answers.known = 'forgotten'; await frameLoads(); await after(4000); },
    'no hello, and no clear answer': async () => { answers.known = 'unknown'; await frameLoads(); await after(4000); },
  };
  return { pane, frame, answers, sent, after, waits: () => new Set([...timers.values()].map(([, wait]) => wait)), loads: () => loads, event: async name => { await events[name](); await settle(); },
    // What covers the app, if anything, and what is known against it.
    now: () => [pane.dataset.state === 'failed' ? pane.dataset.reason : 'open', pane.dataset.frameHint ?? null].join('/') };
};

// Every event against every state: what the tab shows then / what it keeps, and a * when the app was loaded (again).
const STATES = {
  fine: async () => { const tab = dockedTab({ timeout: 'reload', timeoutMs: '1000' }); await tab.event('hello'); await tab.event('its frame loads'); return tab; },
  down: async () => { const tab = dockedTab({ timeout: 'reload', timeoutMs: '1000', up: 'down' }); await tab.after(8000); return tab; },
  forgotten: async () => { const tab = dockedTab({ timeout: 'reload', timeoutMs: '1000' }); await tab.event('no hello, and it forgot HomePort'); return tab; },
  'forgotten before this page': async () => { const tab = dockedTab({ timeout: 'reload', timeoutMs: '1000', frameHint: 'forgotten', known: 'forgotten' }); await settle(); return tab; },
  paused: async () => dockedTab({ timeout: 'reload', timeoutMs: '1000', dockPause: 'Paused' }),
  insecure: async () => dockedTab({ timeout: 'reload', timeoutMs: '1000', src: 'http://ship.example.test/' }),
};
const EVENTS = {
  '(at first)': ['open/', 'down/', 'forgotten/forgotten', 'forgotten/forgotten', 'paused/', 'insecure/'],
  'the scheduled reload': ['open/*', 'open/*', 'forgotten/forgotten', 'forgotten/forgotten', 'paused/', 'insecure/'],
  'coming back to the window': ['open/', 'down/', 'forgotten/forgotten', 'forgotten/forgotten', 'paused/', 'insecure/'],
  'the network is back': ['open/', 'down/', 'forgotten/forgotten', 'forgotten/forgotten', 'paused/', 'insecure/'],
  'the tab is shown again': ['open/', 'down/', 'forgotten/forgotten', 'forgotten/forgotten', 'paused/', 'insecure/'],
  'Try again': ['open/*', 'open/*', 'open/forgotten*', 'open/forgotten*', 'paused/', 'open/*'],
  hello: ['open/', 'open/', 'open/', null, 'paused/', null],
  'no hello, and it forgot HomePort': ['forgotten/forgotten', 'forgotten/forgotten', 'forgotten/forgotten', null, 'paused/', null],
  'no hello, and no clear answer': ['open/', 'down/', 'forgotten/forgotten', null, 'paused/', null],
};
for (const [event, expected] of Object.entries(EVENTS)) {
  test(`what a docked tab shows: ${event}`, async () => {
    for (const [index, [state, make]] of Object.entries(STATES).entries()) {
      // null: its frame has no page, so this can't happen.
      if (expected[index] === null) {
        continue;
      }
      const tab = await make();
      const before = tab.loads();
      if (event !== '(at first)') {
        await tab.event(event);
      }
      assert.equal(tab.now() + (tab.loads() > before ? '*' : ''), expected[index], `${state}: ${event}`);
    }
  });
}

test('a forgotten app that works again after Try again stays open, and one that still says no gets its card back', async () => {
  const back = await STATES.forgotten();
  for (const event of ['Try again', 'hello', 'the scheduled reload']) { await back.event(event); }
  assert.equal(back.now(), 'open/');

  const gone = await STATES['forgotten before this page']();
  for (const event of ['Try again', 'no hello, and it forgot HomePort', 'the scheduled reload']) { await gone.event(event); }
  assert.equal(gone.now(), 'forgotten/forgotten');
});

// An ordinary tab the server says refuses to be shown in HomePort.
const blockedTab = async options => {
  const tab = dockedTab({ dockOrigin: undefined, frameHint: 'blocked', ...options });
  await settle();
  return tab;
};

test('a blocked app that still refuses after Try again never leaves an empty pane', async () => {
  // A Co-Admin's pane checks it again: the card comes back, also when the load comes first.
  const coAdmin = await blockedTab({ frameRecheck: 'true', framing: 'blocked' });
  await coAdmin.event('Try again');
  await coAdmin.event('its frame loads');
  assert.deepEqual([coAdmin.now(), coAdmin.pane.dataset.reason, coAdmin.loads()], ['blocked/blocked', 'blocked', 1]);

  // Nobody else may ask for that check, and it may have no answer: the bar with the ways out, at once.
  for (const options of [{}, { frameRecheck: 'true' }, { frameRecheck: 'true', framing: 'unknown' }]) {
    const tab = await blockedTab(options);
    await tab.event('Try again');
    await tab.event('its frame loads');
    await tab.after(0);
    assert.deepEqual([tab.now(), tab.pane.dataset.hint], ['open/blocked', 'unknown']);
  }
});

test('a Co-Admin can show a blocked app anyway, for this time only', async () => {
  const tab = await blockedTab({ frameRecheck: 'true', framing: 'blocked', timeout: 'reload', timeoutMs: '1000' });
  await tab.event('Try again');
  assert.equal(tab.now(), 'blocked/blocked');
  await tab.event('Show the page anyway');
  await tab.event('its frame loads');
  await tab.after(0);
  // The app, with the bar, and the mark is still there for the next time.
  assert.deepEqual([tab.now(), tab.pane.dataset.hint, tab.loads()], ['open/blocked', 'unknown', 2]);
  await tab.event('the scheduled reload');
  assert.deepEqual([tab.now(), tab.loads()], ['blocked/blocked', 2]);
});

test('a docked app that says hello is shown, whether the check that calls it blocked is in before that or after', async () => {
  for (const order of [['the check', 'hello'], ['hello', 'the check']]) {
    const tab = dockedTab({ frameHint: 'blocked', frameRecheck: 'true', framing: 'blocked' });
    await settle();
    let answer;
    tab.answers.framing = new Promise(resolve => { answer = resolve; });
    await tab.event('Try again');
    for (const step of order) {
      if (step === 'hello') {
        await tab.event('hello');
      } else {
        answer('blocked');
        await settle();
        assert.equal(tab.now(), order[0] === step ? 'blocked/blocked' : 'open/');
      }
    }
    await tab.event('its frame loads');
    for (const wait of [...tab.waits()].filter(wait => wait <= 1500)) { await tab.after(wait); }
    assert.deepEqual([tab.now(), tab.pane.dataset.state, tab.pane.dataset.hint], ['open/', 'loaded', undefined], order.join());
  }
});

test('Show the page anyway needs one click, also when the server cannot reach the app or it is on this computer', async () => {
  for (const options of [{ up: 'down' }, { up: 'unknown', src: 'http://127.0.0.1:8080/' }]) {
    for (const slow of [false, true]) {
      const tab = await blockedTab({ frameRecheck: 'true', framing: 'blocked', timeout: 'reload', timeoutMs: '1000', ...options });
      await tab.event('Try again');
      await tab.event('Show the page anyway');
      if (slow) { await tab.after(8000); }
      await tab.event('its frame loads');
      await tab.after(0);
      assert.deepEqual([tab.now(), tab.pane.dataset.state, tab.pane.dataset.hint], ['open/blocked', 'loaded', 'unknown'], JSON.stringify([options, slow]));
    }
  }

  // Only for that time: Try again asks the server as before.
  const tab = await blockedTab({ up: 'down' });
  await tab.event('Show the page anyway');
  await tab.event('Try again');
  await tab.event('its frame loads');
  assert.equal(tab.now(), 'down/blocked');
});

test('a slow blocked app keeps the bar when it has loaded after all', async () => {
  const tab = await blockedTab();
  await tab.event('Try again');
  await tab.after(8000);
  await tab.after(0);
  await tab.event('its frame loads');
  assert.deepEqual([tab.now(), tab.pane.dataset.hint], ['open/blocked', 'unknown']);
});

test('a blocked app that allows HomePort by now opens with Try again, without a bar', async () => {
  const tab = await blockedTab({ frameRecheck: 'true', framing: 'blocked' });
  tab.answers.framing = 'allowed';
  await tab.event('Try again');
  await tab.event('its frame loads');
  await tab.after(0);
  assert.deepEqual([tab.now(), tab.pane.dataset.hint], ['open/', undefined]);
});

test('a fresh page asks whether the app knows HomePort again, and loads it when it does', async () => {
  const back = dockedTab({ frameHint: 'forgotten', known: 'known' });
  assert.equal(back.now(), 'forgotten/forgotten');
  await settle();
  assert.deepEqual([back.now(), back.loads()], ['open/', 1]);
});

// admin-drag.js with one row (and the page beside it), and MudBlazor's server slow to mark the row: "marked" says it has.
const dragPage = () => {
  const document = new Element();
  document.documentElement = { toggleAttribute() {} };
  const row = new Element();
  const beside = Object.assign(new Element(), { closest: () => null });
  const page = { marked: false, ended: [], timer: null, now: 0 };
  Object.assign(row, { isConnected: true, closest: () => row, classList: { contains: () => page.marked },
    dispatchEvent: event => { page.ended.push(event); page.marked = false; document.dispatch('dragend', { target: row }); } });
  vm.runInContext(source('admin-drag.js'), vm.createContext({ document, window: {}, Element, Date: { now: () => page.now },
    MouseEvent: class { constructor(type, options) { Object.assign(this, options, { type }); } },
    setTimeout: callback => { page.timer = callback; return 1; }, clearTimeout: () => { page.timer = null; } }));
  page.on = (name, target = row) => document.dispatch(name, { target, touches: [{}] });
  page.beside = beside;
  page.wait = () => { const timer = page.timer; page.timer = null; timer?.(); };
  return page;
};

test('a touch the phone takes away ends the drag once the server has started it', () => {
  const page = dragPage();
  page.on('touchstart');
  page.on('touchcancel');
  page.wait();
  assert.equal(page.ended.length, 0);
  page.marked = true;
  page.wait();
  // Blazor only passes on a drag event that has a dataTransfer.
  assert.deepEqual(page.ended.map(event => [event.type, event.bubbles, typeof event.dataTransfer]), [['dragend', true, 'object']]);
});

test('a touch taken away ends the drag after a long stop too, and a drag that never starts is not waited for for ever', () => {
  const page = dragPage();
  page.on('touchstart');
  page.on('touchcancel');
  // The page stands still during a call, and its timer goes off before the server's answer is in.
  page.now += 60000;
  page.wait();
  page.marked = true;
  page.wait();
  assert.equal(page.ended.length, 1);

  page.on('touchstart');
  page.on('touchcancel');
  let waits = 0;
  for (; page.timer && waits < 1000; waits++) { page.wait(); }
  assert.equal(waits, 201);
});

test("a long press that becomes the browser's own drag goes on after the touch is cancelled", () => {
  for (const order of [['dragstart', 'touchcancel'], ['touchcancel', 'dragstart']]) {
    const page = dragPage();
    page.on('touchstart');
    page.marked = true;
    order.forEach(name => page.on(name));
    page.wait();
    assert.equal(page.ended.length, 0, order.join());

    // Its own end is the end of it: the next touch that is taken away ends its drag again.
    page.on('dragend');
    page.on('touchstart');
    page.on('touchcancel');
    page.wait();
    assert.equal(page.ended.length, 1, order.join());
  }
});

test('only a new drag keeps a cancelled one from being ended', () => {
  for (const [name, ends] of [['touchstart beside', 1], ['pointerdown', 1], ['touchstart', 0], ['dragstart', 0]]) {
    const page = dragPage();
    page.on('touchstart');
    page.on('touchcancel');
    page.on(name.split(' ')[0], name.endsWith('beside') ? page.beside : undefined);
    page.marked = true;
    page.wait();
    assert.equal(page.ended.length, ends, name);
  }
});

test('the error bar takes the focus itself, so typing on and Enter keep the page, and one Tab gets to Reload', () => {
  const document = new Element();
  const make = () => Object.assign(new Element(), { document, isConnected: true, matches: () => false });
  const [bar, reload, dismiss, field, dialog] = [make(), make(), make(), make(), make()];
  bar.id = 'blazor-error-ui';
  let shown = false;
  bar.getClientRects = () => shown ? [1] : [];
  bar.querySelector = selector => selector === '.reload' ? reload : null;
  bar.querySelectorAll = () => [reload, dismiss];
  for (const element of [bar, reload, dismiss]) { element.closest = selector => selector === '#blazor-error-ui' ? bar : null; }
  document.documentElement = new Element();
  document.body = new Element();
  document.activeElement = field;
  let changed;
  const window = {};
  vm.runInContext(source('admin-focus.js'), vm.createContext({ document, window, HTMLElement: Element, Element,
    MutationObserver: class { constructor(callback) { changed = callback; } observe() {} } }));
  const show = on => { shown = on; changed([{ target: bar }]); };
  const press = (key, shiftKey = false) => {
    const event = { target: document.activeElement, key, shiftKey };
    document.dispatch('keydown', event);
    return event.prevented === true;
  };

  for (const modal of [true, false]) {
    document.querySelectorAll = () => modal ? [dialog] : [];
    document.activeElement = field;
    show(true);
    assert.equal(document.activeElement, bar);
    assert.equal(press('a') || press('Enter'), false);
    assert.equal(document.activeElement, bar);
    assert.equal(reload.clicked, undefined);
    assert.equal(press('Tab'), true);
    assert.equal(document.activeElement, reload);
    // Without a dialog the browser's own Tab goes on from there.
    if (!modal) {
      assert.equal(press('Tab') || press('Tab', true), false);
    } else {
      press('Tab');
      assert.equal(document.activeElement, dismiss);
      press('Tab');
      assert.equal(document.activeElement, reload);
      press('Tab', true);
      assert.equal(document.activeElement, dismiss);
      press('Tab', true);
      assert.equal(document.activeElement, reload);
      bar.focus();
      press('Tab', true);
      assert.equal(document.activeElement, dismiss);
    }
    show(false);
    assert.equal(document.activeElement, field);
  }
});

test('confirming in a window: a double click opens one, and a box only hears its own bad news', async () => {
  const channels = [];
  globalThis.BroadcastChannel = class { constructor() { channels.push(this); } close() {} };
  globalThis.document = Object.assign(new Element(), { removeEventListener() {} });
  const { listen } = await import('data:text/javascript,' + encodeURIComponent(source('confirm.js')));
  const form = page => {
    const heard = [];
    const root = Object.assign(new Element(), { removeEventListener() {} });
    listen(root, page, { invokeMethodAsync: async (method, result) => { if (method === 'ConfirmedElsewhereAsync') { heard.push(result); } } });
    const link = { dataset: {}, closest: () => link };
    const click = detail => { const event = { target: link, detail }; root.dispatch('click', event); return event.prevented === true; };
    return { heard, click };
  };
  const first = form('aa');
  const second = form('bb');
  const say = data => channels.forEach(channel => channel.onmessage({ data }));
  say({ result: 'failed', page: '' });
  assert.deepEqual([first.heard, second.heard], [[null], [null]]);
  assert.deepEqual([first.click(1), first.click(2), first.click(1)], [false, true, true]);
  say({ result: 'failed', page: '' });
  say({ result: 'mfa', page: 'bb' });
  say({ result: 'ok', page: 'bb' });
  assert.deepEqual([first.heard, second.heard], [[null, 'failed', null, 'ok'], [null, null, 'mfa', 'ok']]);
});
