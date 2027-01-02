// Node tests for js/palette.js (run by DockHostScriptTests through `node --test`, with PALETTE_JS pointing at the script):
// when the search opens. A small fake page, no browser.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(process.env.PALETTE_JS, 'utf8');

const page = () => {
  class HTMLElement extends EventTarget {
    hidden = false;
    value = '';
    dataset = {};
    setAttribute() {}
    removeAttribute() {}
    closest() { return null; }
    focus() { document.activeElement = this; }
  }
  const input = new HTMLElement();
  const parts = { input, '.hp-palette-empty': new HTMLElement(), '.hp-palette-box': new HTMLElement() };
  const palette = new HTMLElement();
  palette.hidden = true;
  palette.querySelector = selector => parts[selector] ?? null;
  palette.querySelectorAll = () => [];
  const document = new EventTarget();
  Object.assign(document, { body: new HTMLElement(), activeElement: null, windowOpen: false });
  document.getElementById = () => palette;
  document.querySelector = selector => (selector === 'dialog[open]' && document.windowOpen ? new HTMLElement() : null);
  document.querySelectorAll = () => [];
  vm.runInNewContext(source, {
    document, window: {}, navigator: { platform: 'Win32' }, HTMLElement, Element: HTMLElement,
    CustomEvent: class extends Event { constructor(type, init) { super(type); this.detail = init?.detail; } },
    setTimeout: () => 0, clearTimeout() {},
  });
  const press = () => {
    const event = Object.assign(new Event('keydown', { cancelable: true }), { key: 'k', ctrlKey: true, altKey: false, shiftKey: false, metaKey: false });
    document.dispatchEvent(event);
    return event;
  };
  return { document, palette, input, press, fromCard: () => document.dispatchEvent(new Event('hp:paletteopen')) };
};

for (const way of ['press', 'fromCard']) {
  test(`the search stays closed under an open window, and opens again after it (${way})`, () => {
    const { document, palette, input, press, ...ways } = page();
    const ask = way === 'press' ? press : ways.fromCard;
    const before = new EventTarget();
    document.activeElement = before;

    document.windowOpen = true;
    ask();
    assert.equal(palette.hidden, true);
    assert.equal(document.activeElement, before);

    document.windowOpen = false;
    ask();
    assert.equal(palette.hidden, false);
    assert.equal(document.activeElement, input);
  });
}

test('the browser doesn\'t get the key either while a window is open', () => {
  const { document, press } = page();
  document.windowOpen = true;
  assert.equal(press().defaultPrevented, true);
});

// --- Settings (SettingsSearch.cs): enough of a page for the list itself.
class Part extends EventTarget {
  children = [];
  hidden = false;
  value = '';
  dataset = {};
  textContent = '';
  attributes = new Map();
  constructor(kind = '') { super(); this.kind = kind; }
  get parentElement() { return this.parent ?? null; }
  setAttribute(name, value) { this.attributes.set(name, value); }
  removeAttribute(name) { this.attributes.delete(name); }
  hasAttribute(name) { return this.attributes.has(name); }
  closest(selector) { return selector === '[role="listbox"]' ? this.parent?.parent : null; }
  insertBefore(child, before) {
    child.remove();
    this.children.splice(before ? this.children.indexOf(before) : this.children.length, 0, child);
    child.parent = this;
  }
  appendChild(child) { this.insertBefore(child, null); }
  remove() {
    if (this.parent) {
      this.parent.children.splice(this.parent.children.indexOf(this), 1);
      this.parent = null;
    }
  }
  querySelector(selector) { return selector.includes(':hover') ? null : this.children.find(child => child.kind === selector) ?? null; }
  scrollIntoView() {}
  focus() {}
  cloneNode() {
    const copy = new Part(this.kind);
    this.children.forEach(child => copy.appendChild(child.cloneNode()));
    return copy;
  }
}

const row = (name = '', detail = '') => {
  const [item, option] = [new Part('li'), new Part('a')];
  option.dataset = { hpName: name, hpDetail: detail };
  option.appendChild(new Part('.hp-palette-name'));
  option.appendChild(new Part('.hp-palette-detail'));
  option.children[0].textContent = name;
  item.appendChild(option);
  return item;
};

const searching = (pages, answers) => {
  const [input, list, palette, document] = [new Part(), new Part(), new Part(), new EventTarget()];
  pages.forEach(([name, detail]) => list.appendChild(row(name, detail)));
  palette.hidden = true;
  const parts = {
    input, '.hp-palette-empty': new Part(), '.hp-palette-box': new Part(), '[role="listbox"]': list,
    'template[data-hp-settings]': { dataset: { hpSettings: '/names' }, content: { querySelector: () => row() } },
  };
  palette.querySelector = selector => parts[selector] ?? null;
  palette.querySelectorAll = selector => (selector.startsWith('button') ? [] : list.children.filter(item => selector === '[role="option"]' || !item.hidden).map(item => item.children[0]));
  Object.assign(document, { body: new Part(), activeElement: null, getElementById: () => palette, querySelector: () => null, querySelectorAll: () => [] });
  let asked = 0;
  vm.runInNewContext(source, {
    document, window: {}, navigator: { platform: 'Win32' }, HTMLElement: Part, Element: Part, AbortController,
    CustomEvent: class extends Event { constructor(type, init) { super(type); this.detail = init?.detail; } },
    setTimeout: () => 0, clearTimeout() {},
    fetch: async () => answers[Math.min(asked++, answers.length - 1)],
  });
  document.dispatchEvent(new Event('hp:paletteopen'));
  const type = async text => {
    input.value = text;
    input.dispatchEvent(new Event('input'));
    await new Promise(resolve => setImmediate(resolve));
    return list.children.filter(item => !item.hidden).map(item => item.children[0].children[0].textContent);
  };
  return { type, list, asked: () => asked };
};

const names = {
  ok: true,
  json: async () => ({
    pages: [
      { name: 'Email', href: '/admin/email', settings: [
        { card: 'Mail server (SMTP)', label: '', words: 'relay' }, { card: 'Mail server (SMTP)', label: 'Host', words: null },
        { card: 'Mail server (SMTP)', label: 'Host again', words: null }] },
      { name: 'Many', href: '/admin/many', settings: Array.from({ length: 12 }, (_, i) => ({ card: '', label: `Crowd ${i}`, words: null })) },
    ],
  }),
};

test('settings come after the pages, before rows that only have the letters, with the best first', async () => {
  const { type, list } = searching([['Hosting', 'Admin'], ['Home stats', 'Admin'], ['Users', 'Admin']], [names]);
  assert.deepEqual(await type('host'), ['Hosting', 'Host', 'Host again', 'Home stats']);
  assert.equal(list.children.find(item => item.children[0].id === 'hp-palette-setting-0').children[0].href, '/admin/email#find=Host&in=Mail%20server%20(SMTP)');
  assert.deepEqual(await type('again host'), ['Host again']);
  assert.deepEqual(await type('relay'), ['Mail server (SMTP)']);
  assert.deepEqual(await type('smtp'), ['Mail server (SMTP)', 'Host', 'Host again']);
  // The page's name narrows it down, and alone finds the page, not everything on it.
  assert.deepEqual(await type('email again'), ['Host again']);
  assert.deepEqual(await type('email'), []);
});

test('at most eight, from two letters, asked for once, and again only when that failed', async () => {
  const { type, asked } = searching([['Users', 'Admin']], [{ ok: false }, names]);
  await type('c');
  assert.equal(asked(), 0);
  assert.deepEqual(await type('crowd'), []);
  assert.equal((await type('crowd')).length, 8);
  assert.equal((await type('cr')).length, 8);
  // Two letters have to start a word.
  assert.deepEqual(await type('wd'), []);
  assert.equal(asked(), 2);
});
