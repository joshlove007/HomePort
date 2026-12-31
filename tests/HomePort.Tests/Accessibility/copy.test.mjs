import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import vm from 'node:vm';

const script = readFileSync(join(process.env.HOMEPORT_WEB_JS, 'copy.js'), 'utf8');

class Element {
  constructor(fields = {}) { Object.assign(this, { attributes: {}, hidden: false, textContent: '' }, fields); }
  closest() { return 'data-hp-copy' in this.attributes ? this : null; }
  getAttribute(name) { return this.attributes[name]; }
  setAttribute(name, value) { this.attributes[name] = value; }
  removeAttribute(name) { delete this.attributes[name]; }
  toggleAttribute(name, on) { if (on) this.attributes[name] = ''; else delete this.attributes[name]; }
  querySelector() { return this.label; }
}

const page = ({ clipboard, secure = true, command = true, source }) => {
  const state = { copied: [], commands: 0, timers: [] };
  const elements = { value: source };
  const button = new Element({ attributes: { 'data-hp-copy': 'value' }, hidden: true, label: { firstChild: { data: 'Copy' } } });
  let click;
  const document = {
    readyState: 'complete',
    addEventListener: (name, listener) => { if (name === 'click') click = listener; },
    querySelectorAll: () => [button],
    getElementById: id => elements[id] ?? null,
    createElement: () => new Element(),
    createRange: () => ({ selectNodeContents() {} }),
    execCommand: () => { state.commands++; return command; },
    body: { appendChild: child => { elements[child.id] = child; } },
  };
  const window = {
    isSecureContext: secure,
    getSelection: () => ({ removeAllRanges() {}, addRange() {} }),
    setTimeout: (action, delay) => { state.timers.push({ action, delay }); return state.timers.length; },
    clearTimeout: () => {},
  };
  const navigator = clipboard === undefined ? {} : { clipboard: { writeText: async text => { if (!clipboard) throw new Error('no'); state.copied.push(text); } } };
  vm.runInNewContext(script, { document, window, navigator, Element });
  return { ...state, state, button, elements, click: () => click({ target: button }) };
};

test('it copies text without the space around it, says so, and puts its label back', async () => {
  const p = page({ clipboard: true, source: new Element({ textContent: ' hello \n' }) });
  assert.equal(p.button.hidden, false);
  await p.click();
  assert.deepEqual(p.state.copied, ['hello']);
  assert.equal(p.button.label.firstChild.data, 'Copied');
  p.state.timers.forEach(timer => timer.action());
  assert.equal(p.button.label.firstChild.data, 'Copy');
  assert.equal(p.elements['hp-copy-status'].textContent, 'Copied.');
});

test("it copies a field's value", async () => {
  const p = page({ clipboard: true, source: new Element({ value: 'https://example.com/callback' }) });
  await p.click();
  assert.deepEqual(p.state.copied, ['https://example.com/callback']);
});

for (const [name, options] of [['over plain http', { secure: false }], ['when the browser refuses', { clipboard: false }]]) {
  test(`the older copy command stands in ${name}`, async () => {
    const p = page({ ...options, source: new Element({ textContent: 'hello' }) });
    await p.click();
    assert.equal(p.state.commands, 1);
    assert.equal(p.button.label.firstChild.data, 'Copied');
  });
}

test('when nothing works it leaves the text selected and says which keys to press', async () => {
  const p = page({ secure: false, command: false, source: new Element({ textContent: 'hello' }) });
  await p.click();
  assert.equal(p.button.label.firstChild.data, 'Press Ctrl+C');
  p.state.timers.forEach(timer => timer.action());
  assert.match(p.elements['hp-copy-status'].textContent, /press Ctrl\+C/);
});
