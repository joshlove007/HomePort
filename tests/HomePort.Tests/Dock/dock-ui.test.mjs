import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(process.env.DOCK_UI_JS, 'utf8');

const setup = ({ sections, icons, live, title } = {}) => {
  let now = 100000;
  class Clock extends Date { static now() { return now; } }
  class Element {
    constructor() { this.dataset = {}; this.children = []; this.attributes = {}; }
    setAttribute(name, value) { this.attributes[name] = value; }
    toggleAttribute(name, value) { this.attributes[name] = value; }
    append(...children) { children.forEach(child => child.parent = this); this.children.push(...children); }
    contains() { return false; }
    removeAttribute() {}
    querySelectorAll(selector) { return selector.includes('.hp-dock-badge') ? this.children.filter(child => child.className?.includes('hp-dock-badge')) : []; }
    remove() { if (this.parent) this.parent.children.splice(this.parent.children.indexOf(this), 1); }
    replaceChildren(...children) { this.children = []; this.append(...children); }
    addEventListener(name, callback) { this.listeners = { ...this.listeners, [name]: callback }; }
    get classList() { return { add() {}, remove() {}, toggle() {} }; }
    all(className) { return this.children.flatMap(child => [...(child.className?.split(' ').includes(className) ? [child] : []), ...child.all(className)]); }
    querySelector(selector) { return this.all(selector.slice(1))[0] ?? null; }
    closest() { return null; }
    getClientRects() { return [{ top: 10, bottom: 30, left: 10, right: 50 }]; }
  }
  const window = new EventTarget();
  window.innerHeight = 800;
  window.innerWidth = 1000;
  const document = new EventTarget();
  document.visibilityState = 'visible';
  const pane = new Element();
  pane.hidden = false;
  pane.dataset = { tab: 'Rigging', dockOrigin: 'https://ship.example.test', dockGrants: 'badge', dockBadges: 'https://ship.example.test/dock/badges' };
  const link = new Element();
  link.dataset = { hpTab: 'Rigging' };
  if (sections) {
    pane.dataset.dockGrants = 'badge sections';
    pane.dataset.dockSections = JSON.stringify(sections);
    pane.dataset.dockIcons = icons;
  }
  const nav = sections ? new Element() : null;
  if (nav) {
    const find = nav.querySelectorAll;
    nav.querySelectorAll = selector => selector.startsWith('.hp-dock-badge') ? find.call(nav, selector) : nav.all(selector.slice(1));
  }
  document.querySelector = selector => selector === '[data-hp-dock-nav]' ? nav : selector === '[data-hp-shell]' ? {} : selector === '.hp-portal' ? { dataset: {} } : null;
  document.querySelectorAll = selector => selector === '.hp-pane[data-dock-origin]' ? [pane] : selector === 'a[data-hp-tab]' ? [link] : selector === '[data-hp-header-title]' && title ? [title] : [];
  document.getElementById = () => null;
  document.createElement = () => new Element();
  const calls = [];
  let answer = { badges: [{ id: 'updates', count: 2, tone: 'warning', label: '2 updates' }] };
  let status = 200;
  let stalled = false;
  const timers = new Map();
  let nextTimer = 0;
  const state = { welcomed: false, granted: [], location: null, badge: null, sections: live ?? null };
  window.HomePortDock = { state: () => state, cleanText: text => typeof text === 'string' ? text.trim() : null, cleanPath: text => text };
  const fetch = (url, options) => {
    calls.push({ url, options });
    if (stalled) return new Promise((resolve, reject) => options.signal.addEventListener('abort', () => reject(new Error('aborted'))));
    return Promise.resolve({ ok: status === 200, status, json: () => Promise.resolve(answer) });
  };
  const context = vm.createContext({ window, document, CustomEvent, Event, Element, Date: Clock, AbortController, fetch, getComputedStyle: () => ({ visibility: 'visible' }),
    setInterval: () => 1, clearInterval() {}, setTimeout: callback => { timers.set(++nextTimer, callback); return nextTimer; }, clearTimeout: id => timers.delete(id) });
  vm.runInContext(source, context);
  const settle = () => new Promise(resolve => setImmediate(resolve));
  const advance = value => { now += value; };
  const visibility = () => document.dispatchEvent(new Event('visibilitychange'));
  const event = (kind, detail = {}) => document.dispatchEvent(new CustomEvent('hp:dock', { detail: { pane, kind, ...detail } }));
  return { nav, pane, link, calls, state, event, visibility, advance, settle, setAnswer: value => answer = value, setStatus: value => status = value,
    stall: () => stalled = true, resume: () => stalled = false, fireTimers: () => [...timers.values()].forEach(callback => callback()) };
};

test('badge reads are credentialed, bounded, and only use the first valid badge', async () => {
  const h = setup();
  await h.settle();
  assert.equal(h.calls.length, 1);
  assert.equal(h.calls[0].url, 'https://ship.example.test/dock/badges');
  assert.equal(h.calls[0].options.credentials, 'include');
  assert.equal(h.calls[0].options.headers['Dock-Request'], '1');
  assert.equal(h.link.children[0].textContent, '2');
  assert.equal(h.link.children[0].dataset.tone, 'warning');
  h.visibility();
  assert.equal(h.calls.length, 1);
  h.advance(60000);
  h.setAnswer({ badges: [{ id: 'bad', tone: 'future', label: 'bad' }, { id: 'ok', tone: 'info', label: 'ok' }, { id: 'next', tone: 'danger', label: 'next' }] });
  h.visibility();
  await h.settle();
  assert.equal(h.calls.length, 2);
  assert.equal(h.link.children[0].title, 'ok');
});

test('a welcomed frame stops reads and its live badge wins', async () => {
  const h = setup();
  await h.settle();
  h.state.welcomed = true;
  h.event('ready');
  h.event('badge', { badge: { tone: 'danger', label: 'Live' } });
  h.advance(60000);
  h.visibility();
  assert.equal(h.calls.length, 1);
  assert.equal(h.link.children[0].title, 'Live');
  h.event('badge', { badge: null });
  assert.equal(h.link.children.length, 0);
});

test('network and non-200 answers clear fetched badges', async () => {
  const h = setup();
  await h.settle();
  h.advance(60000);
  h.setStatus(401);
  h.visibility();
  await h.settle();
  assert.equal(h.link.children.length, 0);
});

test('a stalled body aborts and releases the next poll', async () => {
  const h = setup();
  await h.settle();
  h.advance(60000);
  h.stall();
  h.visibility();
  h.fireTimers();
  await h.settle();
  assert.equal(h.link.children.length, 0);
  h.resume();
  h.advance(60000);
  h.visibility();
  await h.settle();
  assert.equal(h.calls.length, 3);
});

const labels = nav => nav.all('hp-dock-link').map(a => a.children.at(-1).textContent);
const iconsIn = nav => nav.all('hp-dock-link').map(a => a.all('hp-dock-section-icon')[0]?.children[0].src ?? null);
const home = { id: 'home', label: 'Home', path: '/' };
const people = { id: 'people', label: 'People', path: '/people' };

test("section icons are HomePort's copies, beside a name that is always there", () => {
  const { nav } = setup({ sections: [home, people], icons: '{"home":"/images/tabs/dock-1.svg"}' });
  assert.deepEqual(labels(nav), ['Home', 'People']);
  assert.deepEqual(iconsIn(nav), ['/images/tabs/dock-1.svg', null]);
  const tile = nav.all('hp-dock-section-icon')[0];
  assert.equal(tile.children[0].alt, '');
  tile.children[0].listeners.error();
  assert.deepEqual(labels(nav), ['Home', 'People']);
  assert.deepEqual(iconsIn(nav), [null, null]);
});

test("an icon in the app's live list is never used", () => {
  const live = { items: [{ ...home, icon: '/evil.svg' }, { ...people, icon: 'https://elsewhere.example.test/a.svg' }], current: 'people' };
  const { nav } = setup({ sections: [home], icons: '{"home":"/images/tabs/dock-1.svg"}', live });
  assert.deepEqual(labels(nav), ['Home', 'People']);
  assert.deepEqual(iconsIn(nav), ['/images/tabs/dock-1.svg', null]);
});

test('anything but an address in images/tabs is no icon', () => {
  for (const icons of ['not json', 'null', '{"home":"https://elsewhere.example.test/a.svg"}', '{"home":"/images/tabs/../a.svg"}', '{"home":7}']) {
    const { nav } = setup({ sections: [home], icons });
    assert.deepEqual(labels(nav), ['Home']);
    assert.deepEqual(iconsIn(nav), [null]);
  }
});

test("on a phone the app's name opens its sections, and says so to a screen reader", () => {
  const { nav } = setup({ sections: [home] });
  const narrow = nav.all('hp-dock-summary-narrow')[0];
  assert.equal(narrow.children.map(child => child.textContent).join(''), 'Rigging sections');
});

test("the header says the page's name without its area, and nothing when the sections say it", () => {
  const heading = { name: 'Rigging', long: false, get textContent() { return this.name + this.children.map(child => child.textContent).join(''); }, classList: { toggle: (name, on) => { heading.long = on; } }, children: [], querySelector() { return this.children[0] ?? null; }, append(crumb) { crumb.remove = () => { this.children = []; }; this.children = [crumb]; } };
  const h = setup({ sections: [home, people], live: { items: [home, people], current: 'people' }, title: heading });
  h.pane.dataset.dockGrants = 'navigate sections';
  h.state.granted = ['navigate', 'sections'];
  const shown = title => {
    h.state.location = { path: '/x', title };
    h.event('location');
    return heading.children[0]?.textContent ?? null;
  };

  assert.equal(shown('Ann Lee \u00b7 Directory and people'), ' \u203a Ann Lee');
  assert.equal(shown('Ann Lee'), ' \u203a Ann Lee');
  assert.equal(shown('People \u00b7 Directory'), null);
  assert.equal(shown('Rigging \u00b7 Directory'), null);
  assert.equal(shown(null), null);

  // A name too long for two lines gets smaller text, and the tooltip always has all of it.
  const long = 'Everybody who may sign in and when it was last checked';
  assert.equal(shown(long), ` \u203a ${long}`);
  assert.deepEqual([heading.long, heading.title], [true, `Rigging \u203a ${long}`]);
  assert.equal(shown('Ann Lee'), ' \u203a Ann Lee');
  assert.deepEqual([heading.long, heading.title], [false, 'Rigging \u203a Ann Lee']);
});
