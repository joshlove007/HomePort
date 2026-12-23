import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(process.env.DOCK_UI_JS, 'utf8');

const setup = () => {
  let now = 100000;
  class Clock extends Date { static now() { return now; } }
  class Element {
    constructor() { this.dataset = {}; this.children = []; this.attributes = {}; }
    setAttribute(name, value) { this.attributes[name] = value; }
    toggleAttribute(name, value) { this.attributes[name] = value; }
    append(...children) { children.forEach(child => child.parent = this); this.children.push(...children); }
    querySelectorAll(selector) { return selector.includes('.hp-dock-badge') ? this.children.filter(child => child.className?.includes('hp-dock-badge')) : []; }
    remove() { if (this.parent) this.parent.children.splice(this.parent.children.indexOf(this), 1); }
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
  document.querySelector = selector => selector === '[data-hp-shell]' ? {} : selector === '.hp-portal' ? { dataset: {} } : null;
  document.querySelectorAll = selector => selector === '.hp-pane[data-dock-origin]' ? [pane] : selector === 'a[data-hp-tab]' ? [link] : [];
  document.getElementById = () => null;
  document.createElement = () => new Element();
  const calls = [];
  let answer = { badges: [{ id: 'updates', count: 2, tone: 'warning', label: '2 updates' }] };
  let status = 200;
  let stalled = false;
  const timers = new Map();
  let nextTimer = 0;
  const state = { welcomed: false, granted: [], location: null, badge: null };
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
  return { pane, link, calls, state, event, visibility, advance, settle, setAnswer: value => answer = value, setStatus: value => status = value,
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
