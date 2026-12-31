import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import vm from 'node:vm';

const script = readFileSync(join(process.env.HOMEPORT_WEB_JS, 'admin-focus.js'), 'utf8');

const page = ({ inDialog = true } = {}) => {
  const log = [];
  const listeners = {};
  const send = (name, event) => (listeners[name] ?? []).forEach(listener => listener(event));
  class HTMLElement {
    closest(selector) { return inDialog && selector === '.mud-dialog' ? this : null; }
    blur() { log.push('blur'); send('focusout', { target: this }); }
    focus() { log.push('focus'); }
  }
  const document = {
    body: {},
    documentElement: {},
    addEventListener: (name, listener) => (listeners[name] ??= []).push(listener),
  };
  class MutationObserver { observe() {} }
  vm.runInNewContext(script, { document, window: {}, Element: HTMLElement, HTMLElement, MutationObserver });
  const field = new HTMLElement();
  return {
    log,
    type: () => send('input', { target: field }),
    leave: () => send('focusout', { target: field }),
    key: (key, more = {}) => send('keydown', { target: field, key, ...more }),
  };
};

test('Escape right after typing leaves the field and comes back, once', () => {
  const p = page();
  p.type();
  p.key('a');
  assert.deepEqual(p.log, []);
  p.key('Escape');
  assert.deepEqual(p.log, ['blur', 'focus']);
  p.key('Escape');
  assert.deepEqual(p.log, ['blur', 'focus']);
});

test('nothing typed, already left, still composing or outside a dialog: Escape is left alone', () => {
  const untouched = page();
  untouched.key('Escape');
  const left = page();
  left.type();
  left.leave();
  left.key('Escape');
  const composing = page();
  composing.type();
  composing.key('Escape', { isComposing: true });
  const outside = page({ inDialog: false });
  outside.type();
  outside.key('Escape');
  for (const p of [untouched, left, composing, outside]) {
    assert.deepEqual(p.log, []);
  }
});
