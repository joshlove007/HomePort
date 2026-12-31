import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(process.env.DOCK_UI_JS, 'utf8');

// Just enough of a page to lay out the header: each link is 80px wide, and More takes 60px of the room when it shows.
const setup = (count, room) => {
  const page = { room };
  class Element {
    children = [];
    dataset = {};
    className = '';
    hidden = false;
    setAttribute() {}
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
    get scrollWidth() { return this.children.filter(child => !child.classList.contains('hp-dock-overflow')).length * 80; }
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
  vm.runInNewContext(source, { window, document, Element, Event, CustomEvent, URL, AbortController, console, setTimeout: () => 0, clearTimeout() {}, setInterval() {}, fetch: async () => { throw new Error('offline'); } });
  document.dispatchEvent(new Event('hp:tabshown'));
  const inline = () => nav.all('hp-dock-link').filter(a => !a.classList.contains('hp-dock-overflow')).map(a => a.textContent);
  const under = () => nav.all('hp-dock-menu-link').filter(a => a.classList.contains('hp-dock-shown')).map(a => a.textContent);
  const more = () => !nav.all('hp-dock-more')[0].classList.contains('hp-dock-more-narrow');
  return {
    inline, under, more,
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
