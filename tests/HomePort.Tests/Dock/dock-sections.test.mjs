import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(process.env.DOCK_UI_JS, 'utf8');

// Just enough of a page to lay out the header: each link is 80px wide, and More takes 60px of the room when it shows.
const setup = (count, room, current) => {
  const page = { room, link: 80, watched: [] };
  class Element {
    children = [];
    dataset = {};
    className = '';
    hidden = false;
    attributes = {};
    text = '';
    get textContent() { return this.text + this.children.map(child => child.textContent).join(''); }
    set textContent(value) { this.text = value; }
    setAttribute(name, value) { this.attributes[name] = value; }
    removeAttribute(name) { delete this.attributes[name]; }
    hasAttribute(name) { return name in this.attributes; }
    contains(other) { return other === this || this.children.some(child => child.contains(other)); }
    focus() { document.activeElement = this; }
    // What the styles hide: a link under More, More itself when it isn't needed, and all that's in either.
    getClientRects() {
      const gone = ['hp-dock-overflow', 'hp-dock-more-narrow'].flatMap(name => nav.all(name));
      return gone.some(element => element.contains(this)) ? [] : [{}];
    }
    append(...children) { this.children.push(...children); }
    replaceChildren(...children) { this.children = children; }
    addEventListener() {}
    get classList() {
      const names = () => this.className.split(' ').filter(Boolean);
      const add = name => { if (!names().includes(name)) this.className = [...names(), name].join(' '); };
      const remove = name => { this.className = names().filter(other => other !== name).join(' '); };
      return { add, remove, contains: name => names().includes(name) };
    }
    all(name) { return this.children.flatMap(child => [...(child.classList.contains(name) ? [child] : []), ...child.all(name)]); }
    querySelector(selector) { return this.all(selector.slice(1))[0] ?? null; }
    querySelectorAll(selector) { return this.all(selector.slice(1)); }
    get scrollWidth() { return this.children.filter(child => !child.classList.contains('hp-dock-overflow')).length * page.link; }
    get clientWidth() { return Math.min(this.scrollWidth, page.room - (nav.querySelector('.hp-dock-more').classList.contains('hp-dock-more-narrow') ? 0 : 60)); }
  }
  const nav = new Element();
  const pane = new Element();
  const sections = Array.from({ length: count }, (_, i) => ({ id: `s${i}`, label: `Section ${i}`, path: `/${i}` }));
  pane.dataset = { tab: 'Rigging', dockOrigin: 'https://rigging.example.test', dockGrants: 'sections', dockSections: JSON.stringify(sections) };
  const window = new EventTarget();
  const document = new EventTarget();
  let fontsReady;
  document.fonts = { ready: new Promise(resolve => fontsReady = resolve) };
  document.visibilityState = 'visible';
  document.querySelector = selector => selector === '[data-hp-dock-nav]' ? nav : selector === '[data-hp-shell]' ? {} : null;
  document.querySelectorAll = selector => selector === '.hp-pane[data-dock-origin]' ? [pane] : [];
  document.getElementById = () => null;
  document.createElement = () => new Element();
  window.HomePortDock = { state: () => ({ welcomed: false, granted: [], location: null }), cleanText: text => text, cleanPath: path => path };
  window.requestAnimationFrame = callback => callback();
  window.ResizeObserver = class {
    constructor(callback) { page.resized = callback; }
    observe(element) { page.watched.push(element); }
    disconnect() { page.watched = []; }
  };
  vm.runInNewContext(source, { window, document, Element, Event, CustomEvent, URL, AbortController, console, setTimeout: () => 0, clearTimeout() {}, setInterval() {}, fetch: async () => { throw new Error('offline'); } });
  document.dispatchEvent(new Event('hp:tabshown'));
  if (current !== undefined) {
    nav.all('hp-dock-link')[current].setAttribute('aria-current', 'page');
    window.dispatchEvent(new Event('resize'));
  }
  const summary = () => nav.all('hp-dock-summary')[0];
  const inline = () => nav.all('hp-dock-link').filter(a => !a.classList.contains('hp-dock-overflow')).map(a => a.textContent);
  const under = () => nav.all('hp-dock-menu-link').filter(a => a.classList.contains('hp-dock-shown')).map(a => a.textContent);
  const more = () => !nav.all('hp-dock-more')[0].classList.contains('hp-dock-more-narrow');
  return {
    inline, under, more, document, summary,
    links: () => nav.all('hp-dock-link'),
    marked: () => summary().hasAttribute('aria-current'),
    watched: () => page.watched,
    textSize: link => { page.link = link; page.resized(); },
    resize: width => { page.room = width; window.dispatchEvent(new Event('resize')); },
    loadFonts: async width => { page.room = width; fontsReady(); await new Promise(resolve => setImmediate(resolve)); },
  };
};

test('a wide header shows every section and no More', () => {
  const h = setup(8, 1000);
  assert.equal(h.inline().length, 8);
  assert.deepEqual(h.under(), []);
  assert.equal(h.more(), false);
});

test('what doesn\'t fit goes under More, last first, and none is lost', () => {
  const h = setup(8, 500);
  assert.deepEqual(h.inline(), ['Section 0', 'Section 1', 'Section 2', 'Section 3', 'Section 4']);
  assert.deepEqual(h.under(), ['Section 5', 'Section 6', 'Section 7']);
  assert.equal(h.more(), true);
});

test('sections come back when the window gets wider', () => {
  const h = setup(5, 300);
  assert.equal(h.inline().length, 3);
  h.resize(1000);
  assert.equal(h.inline().length, 5);
  assert.deepEqual(h.under(), []);
  assert.equal(h.more(), false);
});

test('they are measured again once the font has loaded', async () => {
  const h = setup(5, 400);
  assert.equal(h.inline().length, 5);
  await h.loadFonts(300);
  assert.equal(h.inline().length, 3);
  assert.equal(h.more(), true);
});

test('they are measured again when the text size changes and the window doesn\'t', () => {
  const h = setup(5, 400);
  assert.deepEqual(h.watched(), h.links());
  h.textSize(100);
  assert.equal(h.inline().length, 3);
  // Hiding links changes their size too, so the observer reports once more: nothing may move then.
  h.textSize(100);
  assert.equal(h.inline().length, 3);
  h.textSize(80);
  assert.equal(h.inline().length, 5);
});

test('More is marked while the open section is under it', () => {
  const h = setup(5, 1000, 4);
  assert.equal(h.marked(), false);
  h.resize(300);
  assert.equal(h.marked(), true);
  h.resize(1000);
  assert.equal(h.marked(), false);
});

test('the keyboard focus follows a link under More and comes back out', () => {
  const h = setup(5, 1000);
  h.links()[4].focus();
  h.resize(300);
  assert.equal(h.document.activeElement, h.summary());
  h.resize(1000);
  assert.equal(h.document.activeElement, h.links()[4]);
});

test('focus on a link that stays, or outside the bar, isn\'t moved', () => {
  const h = setup(5, 1000);
  h.links()[0].focus();
  h.resize(300);
  assert.equal(h.document.activeElement, h.links()[0]);
  const elsewhere = {};
  h.document.activeElement = elsewhere;
  h.resize(1000);
  assert.equal(h.document.activeElement, elsewhere);
});
