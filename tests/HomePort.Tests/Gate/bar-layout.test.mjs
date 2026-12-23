import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(process.env.HOMEPORT_BAR_JS, 'utf8');

class Style {
  constructor() { this.values = new Map(); }
  setProperty(key, value, priority = '') { this.values.set(key, { value: String(value), priority }); }
  getPropertyValue(key) { return this.values.get(key)?.value || ''; }
  getPropertyPriority(key) { return this.values.get(key)?.priority || ''; }
  removeProperty(key) { this.values.delete(key); }
}

class Element extends EventTarget {
  constructor(tag = 'div', spec = {}) {
    super();
    this.tagName = tag;
    this.spec = spec;
    this.style = new Style();
    this.attributes = new Map();
    this.children = [];
    this.parentElement = null;
    this.dataset = new Proxy({}, {
      get: (_, key) => this.getAttribute(`data-${key}`),
      set: (_, key, value) => { this.setAttribute(`data-${key}`, value); return true; },
    });
    this.className = '';
    this.hidden = false;
    this.isConnected = true;
    const names = new Set();
    this.classList = {
      add: (...values) => values.forEach(value => names.add(value)),
      remove: (...values) => values.forEach(value => names.delete(value)),
      contains: value => names.has(value),
      toggle: (value, on) => on === false ? names.delete(value) : names.add(value),
    };
  }
  setAttribute(key, value) { this.attributes.set(key, String(value)); }
  getAttribute(key) { return this.attributes.get(key) ?? null; }
  removeAttribute(key) { this.attributes.delete(key); }
  append(...children) {
    for (const child of children) {
      if (child instanceof Element) { child.parentElement = this; this.children.push(child); }
    }
  }
  replaceChildren(...children) { this.children = []; this.append(...children); }
  querySelector(selector) { return this.querySelectorAll(selector)[0] || null; }
  querySelectorAll(selector) {
    const found = [];
    for (const child of this.children) {
      if (selector.split(',').some(part => {
        const name = part.trim();
        if (name.startsWith('.')) return child.className.split(' ').includes(name.slice(1));
        if (name.startsWith('[')) return child.getAttribute(name.slice(1, -1)) !== null;
        return name === child.tagName;
      })) found.push(child);
      found.push(...child.querySelectorAll(selector));
    }
    return found;
  }
  getElementsByTagName() { return this.children.flatMap(child => [child, ...child.getElementsByTagName()]); }
  closest() { return null; }
  contains(other) { return other === this || this.children.some(child => child.contains(other)); }
  focus() {
    const root = this.getRootNode();
    if (root) root.activeElement = this;
  }
  getRootNode() { return this.parentElement ? this.parentElement.getRootNode() : this.shadow || this; }
  get href() { return this.getAttribute('href'); }
  set href(value) { this.setAttribute('href', value); }
  getBoundingClientRect() {
    const top = parseFloat(this.style.getPropertyValue('top') || this.spec.top || '0');
    const heightValue = this.style.getPropertyValue('height') || this.spec.height || '0';
    const height = heightValue.includes('calc') ? 768 - Number(heightValue.match(/\d+/)?.[0] || 0) : parseFloat(heightValue);
    const width = parseFloat(this.spec.width || '0');
    return { top, bottom: top + height, left: parseFloat(this.spec.left || '0'), width, height };
  }
  attachShadow() { this.shadow = new Element('shadow'); return this.shadow; }
}
class HTMLElement extends Element {}

const page = (profile = null, width = 1024, stored = {}, reply = { signedIn: true, avatar: 'https://bar.example.test/.homeport/bar-avatar', admin: 'https://portal.example.test/admin', theme: 'system' }) => {
  const html = new HTMLElement('html');
  const body = new HTMLElement('body');
  const layout = new HTMLElement('div');
  const header = new HTMLElement('header', { position: 'fixed', top: '0px', left: '0px', width: `${width}px`, height: '65px' });
  const drawer = new HTMLElement('aside', { position: 'fixed', top: '64px', left: '0px', width: '240px', height: '704px' });
  const popup = new HTMLElement('div', { position: 'fixed', top: '64px', left: '400px', width: '200px', height: '50px' });
  const tallPopup = new HTMLElement('div', { position: 'fixed', top: '64px', right: '0px', width: '320px', height: '300px' });
  const wide = new HTMLElement('div', { position: 'fixed', top: '64px', left: '0px', width: '500px', height: '400px' });
  const overlay = new HTMLElement('div', { position: 'fixed', top: '0px', left: '0px', width: `${width}px`, height: '768px' });
  html.append(body); body.append(layout); layout.append(header, drawer, popup, tallPopup, wide, overlay);
  const window = new EventTarget();
  window.top = window; window.innerWidth = width; window.innerHeight = 768;
  window.setTimeout = () => 1; window.clearTimeout = () => {}; window.requestAnimationFrame = callback => { callback(); return 1; };
  window.matchMedia = () => ({ matches: false });
  window.sessionStorage = window.localStorage = {
    getItem: key => stored[key] ?? null,
    setItem: (key, value) => { stored[key] = value; },
    removeItem: key => { delete stored[key]; },
  };
  const document = new EventTarget();
  document.documentElement = html; document.body = body; document.currentScript = { dataset: { homeportLauncher: 'off' } };
  document.createElement = tag => new HTMLElement(tag);
  document.createElementNS = (_, tag) => new HTMLElement(tag);
  const computed = target => {
    const spec = target.spec || {};
    return {
      position: spec.position || 'static', top: target.style.getPropertyValue('top') || spec.top || 'auto',
      left: target.style.getPropertyValue('left') || spec.left || 'auto', right: spec.right || 'auto',
      height: target.style.getPropertyValue('height') || spec.height || '0px', minHeight: 'auto',
      overflowX: 'visible', overflowY: 'visible', transform: 'none', filter: 'none', perspective: 'none',
      backdropFilter: 'none', contain: 'none', willChange: 'auto',
    };
  };
  const calls = [];
  const fetch = (url, options) => {
    calls.push({ url, options });
    return Promise.resolve({ ok: true, json: () => Promise.resolve(reply) });
  };
  const context = vm.createContext({
    window, document, HTMLElement, Element, URL, getComputedStyle: computed, fetch,
    MutationObserver: class { observe() {} disconnect() {} },
    CSSStyleSheet: class { replaceSync() {} },
  });
  const config = { portal: 'https://portal.example.test/', app: 'bar.example.test', name: 'Bar', style: 'top', pushDown: true, apps: 'https://portal.example.test/api/bar/apps', account: 'https://portal.example.test/account', theme: 'https://portal.example.test/api/bar/theme', signOut: 'https://portal.example.test/signout', profile };
  vm.runInContext(source.replace('__HOMEPORT_BAR_CONFIG__', JSON.stringify(config)), context);
  return { html, header, drawer, popup, tallPopup, wide, overlay, calls, stored };
};

test('a fixed drawer clipped below a fixed header moves with it, not popups or overlays', () => {
  const app = page();
  assert.equal(app.html.style.getPropertyValue('margin-top'), '56px');
  assert.equal(app.header.style.getPropertyValue('top'), '56px');
  assert.equal(app.drawer.style.getPropertyValue('top'), '120px');
  assert.equal(app.drawer.style.getPropertyValue('height'), 'calc(100vh - 120px)');
  assert.equal(app.popup.style.getPropertyValue('top'), '');
  assert.equal(app.tallPopup.style.getPropertyValue('top'), '');
  assert.equal(app.wide.style.getPropertyValue('top'), '');
  assert.equal(app.overlay.style.getPropertyValue('top'), '');
});

test('a 240px drawer still moves below a fixed header on a 390px phone', () => {
  const app = page(null, 390);
  assert.equal(app.header.style.getPropertyValue('top'), '56px');
  assert.equal(app.drawer.style.getPropertyValue('top'), '120px');
  assert.equal(app.drawer.style.getPropertyValue('height'), 'calc(100vh - 120px)');
});

test('strict CSP pages fetch profile on their own origin and draw avatar and settings', async () => {
  const app = page('https://bar.example.test/.homeport/bar-profile');
  await new Promise(resolve => setImmediate(resolve));
  const bar = app.html.children.find(child => child.tagName === 'homeport-bar');
  assert.equal(app.calls.length, 1);
  assert.equal(app.calls[0].url, 'https://bar.example.test/.homeport/bar-profile');
  assert.equal(app.calls[0].options.mode, 'same-origin');
  assert.ok(bar.shadow.querySelector('.avatar'));
  assert.ok(bar.shadow.querySelector('.settings'));
});

test('an open account menu refreshes when strict CSP profile arrives without losing focused controls', async () => {
  const stored = { 'homeport.bar.admin': 'https://portal.example.test/admin' };
  const app = page('https://bar.example.test/.homeport/bar-profile', 1024, stored,
    { signedIn: false, signInUrl: 'https://bar.example.test/.homeport/bar-signin', theme: 'system' });
  const bar = app.html.children.find(child => child.tagName === 'homeport-bar');
  const account = bar.shadow.querySelector('.account');
  account.dispatchEvent(new Event('click'));
  const menu = bar.shadow.querySelector('.menu');
  const theme = menu.querySelector('[data-theme]');
  theme.focus();
  assert.equal(bar.shadow.activeElement, theme);
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(menu.querySelectorAll('a').find(item => item.getAttribute('href') === 'https://bar.example.test/.homeport/bar-signin')?.children.find(child => child.tagName === 'span')?.textContent, 'Sign in to HomePort');
  assert.equal(bar.shadow.activeElement, menu.querySelector('[data-theme]'));
});

test('a strict CSP profile never resets a saved theme or cached admin link when identity is unknown', async () => {
  const stored = { 'homeport.bar.theme': 'light', 'homeport.bar.admin': 'https://portal.example.test/admin' };
  const app = page('https://bar.example.test/.homeport/bar-profile', 1024, stored,
    { signedIn: null, signInUrl: 'https://bar.example.test/.homeport/bar-signin', theme: 'system' });
  await new Promise(resolve => setImmediate(resolve));
  const bar = app.html.children.find(child => child.tagName === 'homeport-bar');
  assert.equal(app.stored['homeport.bar.theme'], 'light');
  assert.equal(app.stored['homeport.bar.admin'], 'https://portal.example.test/admin');
  assert.ok(bar.shadow.querySelector('.settings'));
});
