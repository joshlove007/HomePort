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
}

const page = () => {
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
  box.dataset = { hpNoResults: 'No results', hpOneResult: '1 result', hpManyResults: '{0} results' };
  input.value = '';
  opener.isConnected = true;
  document.activeElement = opener;
  document.body = new Element();
  const rows = ['Alpha', 'Beta'].map((name, index) => {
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
    : selector === '.hp-palette-box' ? box : selector === '[data-hp-palette-count]' ? count : null;
  palette.querySelectorAll = selector => selector.startsWith('button') ? [close] : selector === '[role="option"]' ? options
    : list.children.filter(row => !row.hidden).map(row => row.children[0]);
  document.getElementById = id => id === 'hp-palette' ? palette : id === 'hp-admin-main' ? main : null;
  document.querySelector = selector => selector === '[data-hp-palette-open]' ? opener : null;
  document.querySelectorAll = selector => selector === '[data-hp-palette-open]' ? [opener] : [];
  const window = { HomePortHeader: { closeLauncher() {} } };
  const context = vm.createContext({ document, window, navigator: { platform: 'Linux' }, HTMLElement: Element, Element,
    CustomEvent: class { constructor(type, options) { this.type = type; this.detail = options?.detail; } } });
  const run = name => vm.runInContext(source(name), context);
  const key = (target, key, extra = {}) => palette.dispatch('keydown', { target, key, ...extra });
  return { document, palette, input, close, empty, count, opener, main, options, run, key };
};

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
  assert.equal(p.count.textContent, '2 results');
});

test('input announces zero and one, and Enter opens only the active result', () => {
  const p = page();
  p.run('palette.js');
  p.opener.closest = selector => selector === '[data-hp-palette-open]' ? p.opener : null;
  p.document.dispatch('click', { target: p.opener });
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
