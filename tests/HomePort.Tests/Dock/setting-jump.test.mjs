// Node tests for js/setting-jump.js (run by AdminSettingsTests through `node --test`, with SETTING_JUMP_JS pointing at the script
// and SETTING_NAMES at what an Admin is offered): where a setting's address leads. A small fake page, no browser.
import { test, mock } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(process.env.SETTING_JUMP_JS, 'utf8');
const { pages } = JSON.parse(readFileSync(process.env.SETTING_NAMES, 'utf8'));
mock.timers.enable({ apis: ['setTimeout', 'setInterval', 'Date'] });

class Part {
  attributes = new Map();
  dataset = {};
  isConnected = true;
  constructor(tagName, textContent = '') { Object.assign(this, { tagName: tagName.toUpperCase(), textContent }); }
  setAttribute(name, value) { this.attributes.set(name, value); }
  getAttribute(name) { return this.attributes.get(name) ?? null; }
  hasAttribute(name) { return this.attributes.has(name); }
  removeAttribute(name) { this.attributes.delete(name); }
  querySelector() { return null; }
  closest() { return null; }
  scrollIntoView() {}
  getBoundingClientRect() { return { bottom: 0 }; }
  focus() { this.page.document.activeElement = this; }
  remove() { this.page.lines = this.page.lines.filter(one => one !== this); }
}

// Opens an address on a page with these parts ([tag, text], in order), and waits until it's over.
const visit = async (path, hash, parts, { names = pages, wait = 6000 } = {}) => {
  const page = { lines: [], asked: 0 };
  const make = (tag, text) => Object.assign(new Part(tag, text), { page });
  const all = [make('h1', 'Title'), ...parts.map(([tag, text]) => make(tag, text))];
  all.forEach((part, index) => { part.compareDocumentPosition = other => (all.indexOf(other) > index ? 4 : 2); });
  const shell = make('div');
  shell.dataset.hpPage = path;
  shell.setAttribute('data-hp-live', '');
  const main = make('main');
  main.contains = () => true;
  main.querySelector = selector => (selector === '[data-hp-page]' ? shell : all[0]);
  main.querySelectorAll = selector => all.filter(part => selector.split(', ').some(one => one === part.tagName.toLowerCase() || (one === '.mud-expand-panel-header' && part.tagName === 'SUMMARY')));
  const body = make('body');
  body.appendChild = line => page.lines.push(line);
  const location = { pathname: path, hash, search: '' };
  const document = {
    body, activeElement: body, addEventListener() {}, getElementById: () => main, createElement: tag => make(tag),
    querySelector: selector => (selector === 'template[data-hp-settings]' ? { dataset: { hpSettings: '/names' } } : null),
    querySelectorAll: () => all.filter(part => part.hasAttribute('data-hp-found')),
  };
  page.document = document;
  const window = { innerHeight: 900, scrollTo() {} };
  vm.runInNewContext(source, {
    window, document, location, history: { replaceState() { location.hash = ''; } }, Node: { DOCUMENT_POSITION_FOLLOWING: 4 }, Element: Part, URL, URLSearchParams,
    setTimeout, clearTimeout, setInterval, clearInterval, Date,
    fetch: async () => { page.asked++; return names ? { ok: true, json: async () => ({ pages: names }) } : { ok: false, status: 403 }; },
  });
  for (let passed = 0; passed < wait; passed += 100) {
    for (let i = 0; i < 6; i++) {
      await Promise.resolve();
    }
    mock.timers.tick(100);
  }
  window.HomePortSettingJump.stop();
  return { line: page.lines.at(-1)?.textContent ?? null, focus: document.activeElement, location, asked: page.asked };
};

const notThere = 'This isn\u2019t on the page at the moment.';
const address = ({ card, label }, more = '') => `#find=${encodeURIComponent(label)}&in=${encodeURIComponent(card)}${more}`;
const element = { press: 'button', 'press or edit': 'button', use: 'button', unfold: 'summary', 'turn on': 'label', choose: 'legend' };
const behind = pages.flatMap(page => page.settings.filter(one => one.through && one.how !== 'at').map(one => ({ ...one, path: page.href })));

test('each setting that is not there at first leads to what the list says, and only a button that opens something gets the focus', async () => {
  assert.ok(behind.length > 80);
  for (const one of behind) {
    const { line, focus, location } = await visit(one.path, address(one), [['h2', 'Some card'], [element[one.how], one.through]]);
    assert.ok(line?.includes(`\u201c${one.through}\u201d`), `${one.path} ${one.label}: ${line}`);
    assert.equal(focus.tagName, one.how.startsWith('press') ? 'BUTTON' : 'H2', `${one.path} ${one.label}`);
    assert.equal(location.hash, '');
  }
});

test('each setting that is there gets no line', async () => {
  for (const { href, settings } of pages.filter(page => page.href.startsWith('/admin'))) {
    for (const one of settings) {
      const { line, focus, asked } = await visit(href, address(one, '&how=press&by=Save'), [['h2', one.card], ...(one.label ? [['label', one.label]] : []), ['button', 'Save']], { wait: 200 });
      assert.deepEqual([line, asked], [null, 0]);
      assert.notEqual(focus.tagName, 'BUTTON');
    }
  }
});

test('an address the list does not have gets no name into the line, and no button the focus', async () => {
  const gate = behind.find(one => one.path === '/admin/gate' && one.how === 'press or edit');
  const buttons = [['h2', 'Some card'], ['button', 'Back up now'], ['button', gate.through], ['button', 'Delete']];
  for (const [path, hash] of [
    ['/admin/backups', '#find=Nothing&in=&how=press&by=Back%20up%20now'],
    ['/admin/backups', '#find=Back%20up%20now&in='],
    ['/admin/backups', '#find=&in=Back%20up%20now'],
    // A real one, on another page, under another card, and not quite by its name.
    ['/admin/backups', address(gate, `&how=press&by=${encodeURIComponent(gate.through)}`)],
    ['/admin/gate', address({ ...gate, card: 'Gate' }, '&how=press&by=Add%20app')],
    ['/admin/gate', address({ ...gate, label: gate.label.toUpperCase() }, '&how=press&by=Add%20app')],
    ['/admin/gate', '#find=constructor&in=&how=constructor&by=Delete'],
  ]) {
    const { line, focus } = await visit(path, hash, buttons);
    assert.equal(line, notThere, path + hash);
    assert.equal(focus.tagName, 'H1', path + hash);
  }
  // A real one with another button behind it: still the list's.
  const { line, focus } = await visit('/admin/gate', address(gate, '&how=press&by=Delete'), buttons);
  assert.ok(line.includes(gate.through) && !line.includes('Delete'));
  assert.equal(focus.textContent, gate.through);
});

test('without the list, or what it names, the line only says it is not there', async () => {
  const [one] = behind;
  for (const [parts, more] of [[[['button', one.through]], { names: null }], [[['button', 'Delete']], {}]]) {
    const { line, focus, asked } = await visit(one.path, address(one), parts, more);
    assert.deepEqual([line, focus.tagName, asked], [notThere, 'H1', 1]);
  }
});
