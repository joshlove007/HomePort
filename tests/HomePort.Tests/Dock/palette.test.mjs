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
