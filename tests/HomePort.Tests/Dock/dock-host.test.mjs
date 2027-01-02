// The Dock host script (src/HomePort.Web/wwwroot/js/dock-host.js) against messages a docked app could send, in a small
// stand-in for the portal page. Run by DockHostScriptTests with `node --test`; DOCK_HOST_JS names the script.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(process.env.DOCK_HOST_JS, 'utf8');
const APP = 'https://ship.example.test';

// A frame element and the window inside it, which records what the host posts to it.
class FakeFrame {
  constructor(pane) {
    this.pane = pane;
    this.dataset = { loaded: 'true', src: APP + '/' };
    this.style = {};
    this.attributes = { src: APP + '/' };
    this.contentWindow = { sent: [], postMessage(message, targetOrigin) { this.sent.push({ message, targetOrigin }); } };
  }

  getAttribute(name) {
    return this.attributes[name] ?? null;
  }

  set src(value) {
    this.attributes.src = value;
  }

  closest() {
    return this.pane;
  }

  focus() {
    this.focused = true;
  }
}

class FakeElement {}

class FakePane {
  constructor(tab, origin, grants, search = '{"max":5,"timeout":500,"min":2}') {
    this.dataset = { tab, dockOrigin: origin, dockGrants: grants, dockSearch: search };
    this.hidden = false;
    this.frame = new FakeFrame(this);
    this.classList = { contains: name => name === this.kind };
    this.attributes = new Set();
  }

  toggleAttribute(name, on) {
    this.attributes[on ? 'add' : 'delete'](name);
  }

  removeAttribute(name) {
    this.attributes.delete(name);
  }

  get kind() {
    return 'hp-pane';
  }

  querySelector(selector) {
    return selector === 'iframe.hp-frame' ? this.frame : null;
  }
}

// A surface's box on an account or admin page (DockSurfaceFrame.razor).
class FakeSurface extends FakePane {
  constructor(surface, grants = 'theme surfaces', subject = undefined) {
    super('SHIP', APP, grants);
    Object.assign(this.dataset, { dockSurface: surface, dockMinHeight: '160', dockSubject: subject, state: 'pending' });
  }

  get kind() {
    return 'hp-dock-surface';
  }

  // The status line; writes counts what a screen reader would hear.
  said = {
    dataset: { trying: 'Trying again', gaveUp: 'No answer', forgotten: 'Not paired' },
    text: '',
    writes: [],
    get textContent() { return this.text; },
    set textContent(value) { this.text = value; this.writes.push(value); },
    parentElement: { contains: element => element === this.button },
  };

  button = Object.assign(new FakeElement(), { closest: selector => (selector === '[data-dock-try]' ? this.button : this) });

  // In a window that isn't open.
  shut = false;

  // What HomePort shows in its place until it's drawn.
  waitsFor = '';

  // The two lines in its place, of which one shows.
  lines = [0, 1].map(() => ({
    hidden: null,
    setAttribute(name, value) { this.hidden = name === 'aria-hidden' ? value : this.hidden; },
    removeAttribute(name) { this.hidden = name === 'aria-hidden' ? null : this.hidden; },
  }));

  get hidesLines() {
    return this.lines.every(line => line.hidden === 'true');
  }

  querySelectorAll(selector) {
    return selector === '.hp-dock-waiting p' ? this.lines : [];
  }

  closest(selector) {
    return selector === 'dialog:not([open])' && this.shut ? {} : null;
  }

  querySelector(selector) {
    if (selector === '[data-dock-said]') {
      return this.said;
    }
    if (this.waitsFor && selector === '.hp-dock-waiting .hp-dock-again') {
      return { textContent: 'Signing you in again' };
    }
    if (this.waitsFor && (selector === '.hp-dock-waiting p' || selector === '.hp-dock-meanwhile')) {
      return { textContent: this.waitsFor };
    }
    return selector === 'iframe.hp-dock-surface-frame' ? this.frame : null;
  }
}

/** A portal page with the given panes, dock-host.js loaded into it. */
const page = (...panes) => pageWith({}, ...panes);

/** The same, with options: `accent` is what the page's --hp-blue holds. */
const pageWith = ({ accent = '', stored = new Map(), answers = {} }, ...panes) => {
  const window = new EventTarget();
  const document = new EventTarget();
  const events = [];
  document.addEventListener('hp:dock', event => events.push(event.detail));
  document.querySelectorAll = selector => panes.filter(pane =>
    (selector === '.hp-pane[data-dock-origin]' && pane.kind === 'hp-pane') || (selector === '.hp-dock-surface[data-dock-origin]' && pane.kind === 'hp-dock-surface'));
  document.querySelector = selector => (selector.includes('.hp-portal') ? { dataset: { theme: 'dark' } } : null);
  const assigned = [];
  const posts = [];
  const fetch = (url, options) => {
    posts.push({ url, method: options.method, credentials: options.credentials, body: options.body });
    return Promise.resolve(answers[url]?.());
  };
  window.location = { assign: url => assigned.push(url) };
  const kept = new Map();
  document.documentElement = { dataset: {}, style: { setProperty: (name, value) => kept.set(name, value) } };
  document.activeElement = null;
  window.matchMedia = () => ({ matches: false });
  // Timers run only when a test says so.
  const timers = [];
  const waits = [];
  const fakeSetTimeout = (callback, wait) => {
    waits[timers.length] = wait;
    return timers.push(callback);
  };
  const fakeClearTimeout = id => {
    timers[id - 1] = null;
  };
  const getComputedStyle = () => ({ getPropertyValue: name => (name === '--hp-blue' ? accent : '') });
  const observers = [];
  // Blazor says who a card is about: both attributes change at once.
  const tellSubject = (pane, id) => {
    pane.dataset.dockSubject = id;
    const target = Object.assign(new FakeElement(), { closest: () => pane });
    observers.at(-1)([{ target }, { target }]);
  };
  // The page draws its tabs and cards.
  const appear = () => observers.at(-2)([{ type: 'childList', addedNodes: [{}] }]);
  const readdress = (pane, src) => {
    pane.frame.src = src;
    observers.at(-2)([{ type: 'attributes', addedNodes: [], target: pane.frame }]);
  };
  const localStorage = { getItem: key => stored.get(key) ?? null, setItem: (key, value) => stored.set(key, value), removeItem: key => stored.delete(key) };
  const context = vm.createContext({
    window, document, localStorage, CustomEvent, Event, EventTarget, TextEncoder, URL, performance, crypto, getComputedStyle, fetch, Element: FakeElement,
    setTimeout: fakeSetTimeout, clearTimeout: fakeClearTimeout, HTMLIFrameElement: FakeFrame,
    MutationObserver: class { constructor(callback) { observers.push(callback); } observe() {} },
  });
  context.window.HomePortDock = undefined;
  vm.runInContext(source, context);
  const dock = window.HomePortDock;

  // A message as the browser delivers it: from a window, with the sender's origin.
  const receive = (data, { origin = APP, source = panes[0].frame.contentWindow } = {}) => {
    const event = new Event('message');
    Object.defineProperties(event, { data: { value: data }, origin: { value: origin }, source: { value: source } });
    window.dispatchEvent(event);
  };
  const load = pane => {
    const event = new Event('load');
    Object.defineProperty(event, 'target', { value: pane.frame });
    document.dispatchEvent(event);
  };
  const runTimers = () => timers.splice(0).forEach(callback => callback?.());
  // What's waiting now, by how long it waits; and runs only those that wait this long.
  const waiting = () => timers.map((callback, i) => (callback ? waits[i] : null)).filter(wait => wait !== null);
  const runAfter = wait => timers.forEach((callback, i) => {
    if (callback && waits[i] === wait) {
      timers[i] = null;
      callback();
    }
  });
  return { tellSubject, appear, readdress, waiting, runAfter, window, document, kept, events, dock, receive, load, runTimers, assigned, posts, of: kind => events.filter(e => e.kind === kind) };
};

const hello = (extra = {}) => ({
  dock: 1,
  type: 'dock:hello',
  supportedVersions: [1],
  app: { id: 'test.fake.ship', name: 'Fake SHIP' },
  capabilities: ['theme', 'navigate', 'sections', 'badge', 'search', 'shortcuts'],
  ...extra,
});
const sent = pane => pane.frame.contentWindow.sent;
// Values made inside the script's own realm compare by their JSON.
const same = (actual, expected) => assert.deepEqual(JSON.parse(JSON.stringify(actual)), expected);
const ALL = 'theme navigate sections badge search shortcuts';

test('a valid hello gets a welcome with the intersection of grants, posted to the exact origin', () => {
  const pane = new FakePane('SHIP', APP, 'theme sections badge');
  const host = page(pane);

  host.receive(hello({ capabilities: ['theme', 'navigate', 'sections', 'telepathy'] }));

  const [welcome] = sent(pane);
  assert.equal(welcome.targetOrigin, APP);
  assert.equal(welcome.message.type, 'dock:welcome');
  assert.equal(welcome.message.version, 1);
  same(welcome.message.granted, ['theme', 'sections']);
  same(welcome.message.theme, { mode: 'dark' });
  same(welcome.message.host, { name: 'HomePort', tab: '/tab/SHIP', tabPath: '/tab/SHIP?at={path}' });
  assert.equal(host.of('ready').length, 1);
});

test('a tab link the rules refuse is left out, never cut short', () => {
  const links = name => {
    const pane = new FakePane(name, APP, ALL);
    page(pane).receive(hello());
    return sent(pane)[0].message.host;
  };

  same(links('a/b {path}'), { name: 'HomePort', tab: '/tab/a%2Fb%20%7Bpath%7D', tabPath: '/tab/a%2Fb%20%7Bpath%7D?at={path}' });
  same(links('..'), { name: 'HomePort' });
  same(links('back\\slash'), { name: 'HomePort' });
  same(links('é'.repeat(50)), { name: 'HomePort' });
  same(links('é'.repeat(41)), { name: 'HomePort', tab: '/tab/' + '%C3%A9'.repeat(41) });
});

test('no theme in the welcome when the app opted out of it', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);

  host.receive(hello({ capabilities: ['navigate'] }));

  assert.equal(sent(pane)[0].message.theme, undefined);
});

test('only the docked frame on the docked origin is heard', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const other = new FakePane('Other', 'https://other.example.test', ALL);
  const host = page(pane, other);
  const nested = { postMessage() {} };

  host.receive(hello(), { origin: 'https://evil.example.test' });
  host.receive(hello(), { origin: 'null' });
  host.receive(hello(), { source: nested });
  host.receive(hello(), { source: other.frame.contentWindow });

  assert.equal(sent(pane).length, 0);
  assert.equal(sent(other).length, 0);
  assert.equal(host.events.length, 0);
});

test('envelopes that break the rules are dropped', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);

  host.receive({ ...hello(), dock: '1' });
  host.receive({ ...hello(), dock: 2 });
  host.receive({ ...hello(), type: 'hello' });
  host.receive(hello({ supportedVersions: [2, 3] }));
  host.receive(hello({ app: { id: 'Not A Token', name: 'x' } }));
  host.receive(hello({ capabilities: 'theme' }));
  host.receive([hello()]);
  host.receive(hello({ padding: 'x'.repeat(17 * 1024) }));

  assert.equal(sent(pane).length, 0);
});

test('nothing but hello counts before the handshake, and ungranted types never count', () => {
  const pane = new FakePane('SHIP', APP, 'theme navigate');
  const host = page(pane);

  host.receive({ dock: 1, type: 'dock:location', path: '/me' });
  host.receive(hello());
  host.receive({ dock: 1, type: 'dock:badge', badge: { tone: 'info', label: 'Hi' } });
  host.receive({ dock: 1, type: 'dock:location', path: '/me', title: 'Me' });

  assert.equal(host.of('badge').length, 0);
  same(host.of('location').map(e => e.path), ['/me']);
});

test('a page title loses the app name it ends with, since HomePort shows that itself', () => {
  const pane = new FakePane('Servers', APP, 'theme navigate');
  const host = page(pane);
  host.receive(hello({ app: { id: 'test.fake.rigging', name: 'Rigging' } }));
  const titles = ['Overview \u00b7 Rigging', 'Overview - SERVERS', 'Overview | Rigging \u00b7 Servers', 'Rigging', 'Rigging \u00b7 Overview', 'Read-Rigging', 'A \u00b7 B \u00b7 rigging',
    'Overview \u00b7 Rigging 2', '\u00b7 Rigging', undefined];

  titles.forEach((title, i) => host.receive({ dock: 1, type: 'dock:location', path: `/${i}`, title }));

  same(host.of('location').map(e => e.title), ['Overview', 'Overview', 'Overview', null, 'Rigging \u00b7 Overview', 'Read-Rigging', 'A \u00b7 B', 'Overview \u00b7 Rigging 2',
    '\u00b7 Rigging', null]);
  assert.equal(host.dock.state(pane).location.title, null);
});

test('paths that could leave the app are dropped with their item', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);
  host.receive(hello());

  host.receive({ dock: 1, type: 'dock:location', path: '//evil.example/x' });
  host.receive({ dock: 1, type: 'dock:location', path: '/\t/evil.example' });
  host.receive({ dock: 1, type: 'dock:location', path: '/a/..//evil.example/x' });
  host.receive({
    dock: 1,
    type: 'dock:sections',
    items: [
      { id: 'me', label: 'My \u202eprofile', path: '/me#top' },
      { id: 'out', label: 'Out', path: 'https://evil.example/' },
      { id: 'blank', label: '\u200b', path: '/blank' },
    ],
    current: 'me',
  });

  assert.equal(host.of('location').length, 0);
  same(host.of('sections')[0].items, [{ id: 'me', label: 'My profile', path: '/me' }]);
  assert.equal(host.of('sections')[0].current, 'me');
});

test('a field of the wrong type drops the whole message', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);
  host.receive(hello());

  host.receive({ dock: 1, type: 'dock:location', path: '/me', title: 42 });
  host.receive({ dock: 1, type: 'dock:sections', items: [{ id: 'a', label: 'A', path: '/a' }], current: 7 });
  host.receive({ dock: 1, type: 'dock:sections', items: [{ id: 'a', label: 'A', path: '/a' }, { id: 'b', label: 42, path: '/b' }], current: null });
  host.receive({ dock: 1, type: 'dock:sections', items: Array.from({ length: 9 }, (_, i) => ({ id: `s${i}`, label: 'S', path: '/s' })), current: null });
  host.receive({ dock: 1, type: 'dock:badge', badge: { tone: 'loud', label: 'Hi' } });
  host.receive({ dock: 1, type: 'dock:badge', badge: { count: 1000, tone: 'info', label: 'Hi' } });

  assert.equal(host.events.filter(e => ['location', 'sections', 'badge'].includes(e.kind)).length, 0);
});

test('badges are text only, at most one a second', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);
  host.receive(hello());

  host.receive({ dock: 1, type: 'dock:badge', badge: { count: 3, tone: 'warning', label: '  Recovery \u200bnot   set up ', reason: 'recovery-missing' } });
  host.receive({ dock: 1, type: 'dock:badge', badge: null });

  same(host.of('badge').map(e => e.badge), [{ count: 3, tone: 'warning', label: 'Recovery not set up', reason: 'recovery-missing' }]);
});

test('the shortcut opens the palette only while the app has focus', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);
  host.receive(hello());

  host.receive({ dock: 1, type: 'dock:shortcut', name: 'search' });
  host.document.activeElement = pane.frame;
  host.receive({ dock: 1, type: 'dock:shortcut', name: 'search' });
  host.receive({ dock: 1, type: 'dock:shortcut', name: 'other' });

  assert.equal(host.of('shortcut').length, 1);
});

test('navigation goes through dock:navigate when granted and is checked first', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);
  host.receive(hello());

  assert.equal(host.dock.navigate(pane, '/people?q=ann'), true);
  assert.equal(host.dock.navigate(pane, '//evil.example'), false);

  same(sent(pane).slice(1).map(s => s.message), [{ dock: 1, type: 'dock:navigate', path: '/people?q=ann' }]);
});

test('without navigate the page is loaded instead', () => {
  const pane = new FakePane('SHIP', APP, 'theme');
  const host = page(pane);

  assert.equal(host.dock.navigate(pane, '/me'), true);

  assert.equal(pane.frame.getAttribute('src'), APP + '/me');
  assert.equal(sent(pane).length, 0);
});

test('a theme change reaches only apps granted theme', () => {
  const themed = new FakePane('SHIP', APP, ALL);
  const plain = new FakePane('Plain', 'https://plain.example.test', 'navigate');
  const host = page(themed, plain);
  host.receive(hello());
  host.receive(hello(), { origin: 'https://plain.example.test', source: plain.frame.contentWindow });

  host.document.dispatchEvent(new CustomEvent('hp:themechange', { detail: { dark: true } }));

  same(sent(themed).at(-1).message, { dock: 1, type: 'dock:theme', mode: 'dark' });
  assert.equal(sent(plain).filter(s => s.message.type === 'dock:theme').length, 0);
});

test('search goes once to each app granted it, and only its latest answer counts', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const twin = new FakePane('SHIP admin', APP, ALL);
  const quiet = new FakePane('Quiet', 'https://quiet.example.test', 'theme');
  const host = page(pane, twin, quiet);
  host.receive(hello());
  host.receive(hello(), { source: twin.frame.contentWindow });

  assert.equal(host.dock.search('a').length, 0);
  host.dock.search('ann');

  const request = sent(pane).at(-1).message;
  assert.equal(request.type, 'dock:search');
  assert.equal(request.query, 'ann');
  assert.match(request.requestId, /^[A-Za-z0-9_-]{1,32}$/);
  assert.equal(sent(twin).filter(s => s.message.type === 'dock:search').length, 0);
  assert.equal(sent(quiet).length, 0);

  host.receive({ dock: 1, type: 'dock:results', requestId: 'stale', items: [] });
  host.receive({
    dock: 1,
    type: 'dock:results',
    requestId: request.requestId,
    items: [
      { kind: 'person', label: 'Ann Lee', detail: 'Staff', path: '/people/ann' },
      { kind: 'action', label: 'Reset password', path: '/reset' },
    ],
  });
  host.receive({ dock: 1, type: 'dock:results', requestId: request.requestId, items: [] });

  const results = host.of('results');
  assert.equal(results.length, 1);
  same(results[0].items, [{ kind: 'person', label: 'Ann Lee', detail: 'Staff', path: '/people/ann' }]);
});

test('more results than the manifest allows drop the answer', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);
  host.receive(hello());
  host.dock.search('ann');
  const { requestId } = sent(pane).at(-1).message;

  host.receive({ dock: 1, type: 'dock:results', requestId, items: Array.from({ length: 6 }, () => ({ kind: 'page', label: 'P', path: '/p' })) });

  assert.equal(host.of('results').length, 0);
});

test('every hello gets a welcome and resets the tab, since it may be a new document', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);
  host.receive(hello());
  host.receive(hello());

  host.load(pane);
  host.receive(hello());

  assert.equal(sent(pane).filter(s => s.message.type === 'dock:welcome').length, 3);
  assert.equal(host.of('reset').length, 3);
});

test('a hello before or after its own load proves the document', () => {
  for (const order of [['hello', 'load'], ['load', 'hello']]) {
    const pane = new FakePane('SHIP', APP, ALL);
    const host = page(pane);
    order.forEach(step => (step === 'hello' ? host.receive(hello()) : host.load(pane)));

    host.runTimers();

    assert.equal(host.of('nohello').length, 0, order.join(' then '));
  }
});

test('a later document that never says hello gets the hint, loses the handshake and is reset', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);
  host.receive(hello());
  host.load(pane);
  host.runTimers();
  const resets = host.of('reset').length;

  host.load(pane);
  host.runTimers();
  host.receive({ dock: 1, type: 'dock:location', path: '/elsewhere' });

  assert.equal(host.of('nohello').length, 1);
  assert.equal(host.of('reset').length, resets + 1);
  assert.equal(host.of('location').length, 0);
});

test('a hello between two loads proves the second page, whichever page sent it', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);
  host.load(pane);
  host.load(pane);
  host.receive(hello());
  host.load(pane);
  host.runTimers();
  host.receive({ dock: 1, type: 'dock:location', path: '/me' });

  assert.equal(host.of('nohello').length, 0);
  assert.equal(host.of('location').length, 1);
});

test('a late hello and the next document\'s early hello are told apart', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);
  host.load(pane);
  host.receive(hello());
  host.receive(hello());

  host.load(pane);
  host.runTimers();

  assert.equal(host.of('nohello').length, 0);
});

test('at most five hellos a document', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);

  for (let i = 0; i < 7; i++) {
    host.receive(hello());
  }

  assert.equal(sent(pane).length, 5);
});

test('after a document without a hello, the next one\'s early hello still proves it', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);
  host.load(pane);
  host.runTimers();

  host.receive(hello());
  host.load(pane);
  host.runTimers();
  host.receive({ dock: 1, type: 'dock:sections', items: [{ id: 'me', label: 'Me', path: '/me' }], current: 'me' });

  assert.equal(host.of('nohello').length, 1);
  assert.equal(host.of('sections').length, 1);
});

test('a query typed and taken back while its answer is coming isn\'t asked twice', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);
  host.receive(hello());

  host.dock.search('ab');
  host.dock.search('abc');
  host.dock.search('ab');
  const requests = sent(pane).filter(s => s.message.type === 'dock:search');
  host.receive({ dock: 1, type: 'dock:results', requestId: requests[0].message.requestId, items: [] });

  assert.equal(requests.length, 1);
  assert.equal(sent(pane).filter(s => s.message.type === 'dock:search').length, 1);
});

test('a query cut back below the minimum or dropped never goes out later', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);
  host.receive(hello());

  host.dock.search('ab');
  host.dock.search('abc');
  host.dock.search('a');
  host.receive({ dock: 1, type: 'dock:results', requestId: sent(pane).at(-1).message.requestId, items: [] });
  host.dock.search('xy');
  host.dock.search('xyz');
  host.dock.dropQueued();
  host.receive({ dock: 1, type: 'dock:results', requestId: sent(pane).at(-1).message.requestId, items: [] });

  same(sent(pane).filter(s => s.message.type === 'dock:search').map(s => s.message.query), ['ab', 'xy']);
});

test('a new page\'s badge isn\'t lost to the last page\'s rate', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);
  const badge = { dock: 1, type: 'dock:badge', badge: { tone: 'info', label: 'Recovery not set up' } };
  host.receive(hello());
  host.receive(badge);

  host.receive(hello());
  host.receive(badge);

  assert.equal(host.of('badge').length, 2);
});

test('the last sections and badge are kept for scripts that start later, until a reset', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);
  host.receive(hello());
  host.receive({ dock: 1, type: 'dock:sections', items: [{ id: 'me', label: 'Me', path: '/me' }], current: 'me' });
  host.receive({ dock: 1, type: 'dock:badge', badge: { count: 1, tone: 'danger', label: 'Expired' } });

  same(host.dock.state(pane).sections, { items: [{ id: 'me', label: 'Me', path: '/me' }], current: 'me' });
  same(host.dock.state(pane).badge, { count: 1, tone: 'danger', label: 'Expired' });

  host.receive(hello());
  assert.equal(host.dock.state(pane).sections, null);
  assert.equal(host.dock.state(pane).badge, null);
});

test('a result of the wrong type drops the answer but not the question', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);
  host.receive(hello());
  host.dock.search('ann');
  const { requestId } = sent(pane).at(-1).message;

  host.receive({ dock: 1, type: 'dock:results', requestId, items: [{ kind: 'person', label: 'Ann', detail: 42, path: '/ann' }] });
  host.receive({ dock: 1, type: 'dock:results', requestId, items: [{ kind: 'person', label: 'Ann', path: '/ann' }] });

  const results = host.of('results');
  assert.equal(results.length, 1);
  same(results[0].items, [{ kind: 'person', label: 'Ann', detail: null, path: '/ann' }]);
});

test('a hello with no version in common proves nothing', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);
  host.load(pane);
  host.receive(hello({ supportedVersions: [2] }));

  host.load(pane);
  host.runTimers();

  assert.equal(host.of('nohello').length, 1);
  assert.equal(sent(pane).length, 0);
});

test('a search asked of the last page never goes to the next one', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);
  host.receive(hello());
  host.dock.search('ab');
  const { requestId } = sent(pane).at(-1).message;
  host.dock.search('abc');

  host.receive(hello({ capabilities: ['theme'] }));
  host.runTimers();
  host.receive({ dock: 1, type: 'dock:results', requestId, items: [] });

  assert.equal(sent(pane).filter(s => s.message.type === 'dock:search').length, 1);
  assert.equal(host.of('results').length, 0);
});
test('tab, LF and CR become a space and other control characters go (§6)', () => {
  const host = page(new FakePane('SHIP', APP, ALL));

  assert.equal(host.dock.cleanText('a\nb\r\nc\td', 40), 'a b c d');
  assert.equal(host.dock.cleanText('Bell\u0007and\u000bform\u000cfeed\u0085', 40), 'Bellandformfeed');
  assert.equal(host.dock.cleanText('\n\r\t', 40), null);
});
test('the theme carries HomePort\'s accent, normalised, and leaves out one that isn\'t a colour', () => {
  for (const [value, expected] of [[' #2563EB ', '#2563eb'], ['#abc', '#aabbcc'], ['var(--x)', undefined], ['', undefined]]) {
    const pane = new FakePane('SHIP', APP, ALL);
    const host = pageWith({ accent: value }, pane);
    host.receive(hello());
    host.document.dispatchEvent(new CustomEvent('hp:themechange'));

    assert.equal(sent(pane)[0].message.theme.accent, expected, value);
    assert.equal(sent(pane).at(-1).message.accent, expected, value);
  }
});
const GUID = '04030201-0605-0807-090a-0b0c0d0e0f10';
const surfaceHello = () => hello({ capabilities: ['theme', 'navigate', 'surfaces'] });

test('a surface frame gets its own welcome, only theme and surfaces, then its context', () => {
  const pane = new FakePane('SHIP', APP, ALL + ' surfaces');
  const surface = new FakeSurface('account.security', 'theme navigate surfaces');
  const host = page(pane, surface);

  host.receive(surfaceHello(), { source: surface.frame.contentWindow });

  same(sent(surface).map(s => s.message.type), ['dock:welcome', 'dock:context']);
  same(sent(surface)[0].message.granted, ['theme', 'surfaces']);
  same(sent(surface)[0].message.host, { name: 'HomePort' });
  same(sent(surface)[1].message, { dock: 1, type: 'dock:context', surface: 'account.security' });
  assert.equal(surface.dataset.state, 'ready');
  assert.equal(sent(pane).length, 0);
});

test('only admin.user and admin.group get a subject, and only a well-formed objectGUID', () => {
  for (const [name, subject, expected] of [['admin.user', GUID, GUID], ['admin.user', 'Not-A-Guid', undefined], ['admin.group', GUID, GUID], ['admin.group', 'Family', undefined], ['account.profile', GUID, undefined]]) {
    const surface = new FakeSurface(name, 'theme surfaces', subject);
    const host = page(surface);
    host.receive(surfaceHello(), { source: surface.frame.contentWindow });

    assert.equal(sent(surface).at(-1).message.subject?.id, expected, `${name} ${subject}`);
  }
});

test('resize sets the height only, clamped, and only from a surface frame', () => {
  const pane = new FakePane('SHIP', APP, ALL + ' surfaces');
  const surface = new FakeSurface('account.security');
  const host = page(pane, surface);
  host.receive(surfaceHello(), { source: surface.frame.contentWindow });
  host.receive(hello({ capabilities: ['theme', 'surfaces'] }));

  host.receive({ dock: 1, type: 'dock:resize', height: 12 }, { source: surface.frame.contentWindow });
  const small = surface.frame.style.height;
  host.receive({ dock: 1, type: 'dock:resize', height: 99999 }, { source: surface.frame.contentWindow });
  const tall = surface.frame.style.height;
  host.receive({ dock: 1, type: 'dock:resize', height: 300.5 }, { source: surface.frame.contentWindow });
  host.receive({ dock: 1, type: 'dock:resize', height: 300 });

  assert.equal(small, '160px');
  assert.equal(tall, '4000px');
  assert.equal(surface.frame.style.height, '4000px');
  assert.equal(pane.frame.style.height, undefined);
});

test('open goes to the docked tab at a checked path, and a surface sends nothing else', () => {
  const surface = new FakeSurface('account.security');
  const host = page(surface);
  host.receive(surfaceHello(), { source: surface.frame.contentWindow });

  host.receive({ dock: 1, type: 'dock:open', path: '//evil.example/' }, { source: surface.frame.contentWindow });
  host.receive({ dock: 1, type: 'dock:open', path: '/me/security?tab=mfa' }, { source: surface.frame.contentWindow });
  host.receive({ dock: 1, type: 'dock:location', path: '/me' }, { source: surface.frame.contentWindow });

  same(host.assigned, ['/tab/SHIP?at=%2Fme%2Fsecurity%3Ftab%3Dmfa']);
  assert.equal(host.of('location').length, 0);
});

test('a page a card opens leads back to the list the card was on', () => {
  const surface = new FakeSurface('admin.user', 'theme surfaces', GUID);
  surface.dataset.dockBack = 'users';
  const host = page(surface);
  host.receive(surfaceHello(), { source: surface.frame.contentWindow });

  host.receive({ dock: 1, type: 'dock:open', path: `/admin/users/${GUID}` }, { source: surface.frame.contentWindow });

  same(host.assigned, [`/tab/SHIP?at=${encodeURIComponent(`/admin/users/${GUID}`)}&back=users`]);
  same(host.of('open').length, 1);
});

const changed = (extra = {}) => ({ dock: 1, type: 'dock:changed', kind: 'user', id: GUID, ...extra });

test('news of a change from a tab or a card only says which app it was', () => {
  const pane = new FakePane('SHIP', APP, ALL + ' changes');
  const surface = new FakeSurface('admin.user', 'theme surfaces changes', GUID);
  const host = page(pane, surface);
  host.receive(changed());
  host.receive(hello({ capabilities: ['changes'] }));
  host.receive(hello({ capabilities: ['surfaces', 'changes'] }), { source: surface.frame.contentWindow });
  same(sent(surface)[0].message.granted, ['surfaces', 'changes']);
  assert.equal(host.posts.length, 0);

  host.receive(changed());
  host.receive(changed({ kind: 'group' }), { source: surface.frame.contentWindow });

  const post = { url: '/api/dock/changed', method: 'POST', credentials: 'same-origin', body: JSON.stringify({ app: APP }) };
  same(host.posts, [post, post]);
  same(host.of('changed').map(e => [e.what, e.id]), [['user', GUID], ['group', GUID]]);
});

test('news of a change is dropped unless it is exactly right, granted and at most two a second', () => {
  const pane = new FakePane('SHIP', APP, ALL + ' changes');
  const host = page(pane);
  host.receive(hello({ capabilities: ['changes'] }));

  for (const extra of [{ kind: 'computer' }, { kind: ['user'] }, { id: GUID.toUpperCase().replace('0', 'A') }, { id: `{${GUID}}` }, { id: 7 }, { why: 'renamed' }, { id: undefined }]) {
    host.receive(changed(extra));
  }
  host.receive(changed(), { origin: 'https://evil.example.test' });
  assert.equal(host.posts.length, 0);

  for (let i = 0; i < 10; i += 1) {
    host.receive(changed());
  }
  assert.equal(host.posts.length, 2);
  assert.equal(host.of('changed').length, 2);

  const without = new FakePane('SHIP', APP, ALL);
  const other = page(without);
  other.receive(hello({ capabilities: ['theme', 'changes'] }));
  other.receive(changed());
  assert.equal(other.posts.length, 0);
});

const ASKING_MS = 5 * 60 * 1000;

// A card in a window with HomePort's own buttons beside it, and a clock the test moves. `say` leaves room for the rate.
const asking = (t, setUp = [new FakeSurface('admin.user', 'theme surfaces', GUID)]) => {
  // Whole milliseconds: with a fraction, adding 500 can come out a hair under 500 later, which the limit rightly refuses.
  let now = Math.ceil(performance.now());
  t.mock.method(performance, 'now', () => now);
  const surface = setUp.at(-1);
  surface.parentElement = {};
  const host = page(...setUp);
  const from = { source: surface.frame.contentWindow };
  const welcome = () => host.receive(hello({ capabilities: ['theme', 'surfaces'] }), from);
  const wait = ms => { now += ms; };
  const send = (open, extra = {}) => host.receive({ dock: 1, type: 'dock:dialog', open }, { ...from, ...extra });
  const say = (open, extra) => { wait(1000); send(open, extra); };
  const press = (parentElement, control = true) => {
    const event = new Event('click');
    const target = Object.assign(new FakeElement(), {
      closest: selector => (selector === 'button, a' && control ? target : selector === '[data-dock-actions]' ? { parentElement } : null),
    });
    Object.defineProperty(event, 'target', { value: target });
    host.document.dispatchEvent(event);
  };
  welcome();
  return { surface, host, welcome, wait, send, say, press, dimmed: () => surface.attributes.has('data-dock-asking') };
};

test('a card that asks something dims the buttons under it, and nothing else happens', t => {
  const { surface, host, say, dimmed } = asking(t);
  const before = [sent(surface).length, host.events.length, JSON.stringify(surface.frame.style), host.document.activeElement];

  say(true);
  assert.equal(dimmed(), true);
  assert.equal(surface.frame.focused, undefined);
  // A second box on top of the first says nothing new, and neither does closing one of them.
  say(true);
  assert.equal(dimmed(), true);
  say(false);
  assert.equal(dimmed(), false);
  say(false);
  assert.equal(dimmed(), false);

  same([sent(surface).length, host.events.length, JSON.stringify(surface.frame.style), host.document.activeElement], before);
  same([host.posts, host.assigned], [[], []]);
});

test('only true or false counts, from a card, at its own origin, once it is welcome', t => {
  const pane = new FakePane('SHIP', APP, ALL + ' surfaces');
  const surface = new FakeSurface('admin.user', 'theme surfaces', GUID);
  const { host, say, dimmed } = asking(t, [pane, surface]);
  host.receive(hello({ capabilities: ['theme', 'navigate', 'surfaces'] }));

  for (const open of [1, 'true', null, undefined, {}, [true]]) {
    say(open);
  }
  say(true, { origin: 'https://evil.example.test' });
  say(true, { source: {} });
  assert.equal(dimmed(), false);
  // The app's tab.
  say(true, { source: pane.frame.contentWindow });
  same([dimmed(), pane.attributes.has('data-dock-asking')], [false, false]);

  say(true);
  for (const open of [0, 'false', null, undefined]) {
    say(open);
  }
  assert.equal(dimmed(), true);

  const shy = new FakeSurface('admin.user');
  const early = page(shy);
  early.receive({ dock: 1, type: 'dock:dialog', open: true }, { source: shy.frame.contentWindow });
  assert.equal(shy.attributes.has('data-dock-asking'), false);
});

test('at most two a second count, for each card', t => {
  const { send, wait, dimmed } = asking(t);
  send(true);
  send(false);
  send(true);
  assert.equal(dimmed(), false);
  wait(500);
  send(true);
  assert.equal(dimmed(), true);
});

test('a click on a dimmed button ends it, until the card opens its next box', t => {
  const { surface, say, press, dimmed } = asking(t);
  say(true);
  press({});
  press(surface.parentElement, false);
  assert.equal(dimmed(), true, 'another window, or beside the buttons');
  press(surface.parentElement);
  assert.equal(dimmed(), false);
  say(true);
  assert.equal(dimmed(), false, 'the same box');
  say(false);
  say(true);
  assert.equal(dimmed(), true);
});

test('without a false it ends after 5 minutes, and only a new welcome or document lets it dim again', t => {
  const { surface, host, welcome, wait, say, dimmed } = asking(t);
  say(true);
  wait(ASKING_MS);
  host.runAfter(ASKING_MS);
  assert.equal(dimmed(), false);
  say(true);
  say(false);
  say(true);
  assert.equal(dimmed(), false);
  welcome();
  say(true);
  assert.equal(dimmed(), true);
  wait(ASKING_MS);
  host.runAfter(ASKING_MS);
  host.load(surface);
  say(true);
  assert.equal(dimmed(), true);
});

test('opening and closing again and again gets no more than those 5 minutes', t => {
  const { host, wait, say, dimmed } = asking(t);
  say(true);
  wait(ASKING_MS - 61000);
  say(false);
  // Time without a box doesn't count.
  wait(ASKING_MS);
  say(true);
  assert.equal(dimmed(), true);
  const [left] = host.waiting().filter(ms => ms > 50000 && ms < ASKING_MS);
  assert.equal(Math.round(left / 1000), 60);
  wait(left);
  host.runAfter(left);
  assert.equal(dimmed(), false);
  say(false);
  say(true);
  assert.equal(dimmed(), false);
});

test('every load ends the dimming, also of a box opened before it, until the next true', t => {
  const { surface, host, welcome, say, dimmed } = asking(t);
  // hello, open, load
  say(true);
  host.load(surface);
  assert.equal(dimmed(), false);
  say(true);
  assert.equal(dimmed(), true);
  // An error page, which never says hello.
  host.load(surface);
  assert.equal(dimmed(), false);
  // load, hello, open
  welcome();
  say(true);
  assert.equal(dimmed(), true);
});

test('a card that loads again with a box open starts plain', t => {
  const { surface, host, welcome, say, dimmed } = asking(t);
  host.load(surface);
  say(true);
  // Its hello comes first, then its load.
  welcome();
  assert.equal(dimmed(), false);
  host.load(surface);
  assert.equal(dimmed(), false);
  say(true);
  // Its load comes first, then its hello.
  host.load(surface);
  assert.equal(dimmed(), false);
  welcome();
  assert.equal(dimmed(), false);
});

test('an emptied card is plain, also when its page had said hello', t => {
  const { surface, host, welcome, say, dimmed } = asking(t);
  host.load(surface);
  welcome();
  say(true);
  surface.frame.src = 'about:blank';
  host.load(surface);
  assert.equal(dimmed(), false);
});

test('a surface that never says hello gives way to its link', () => {
  const surface = new FakeSurface('account.profile');
  const host = page(surface);

  host.load(surface);
  host.runTimers();

  assert.equal(surface.dataset.state, 'nohello');
});

// Counts how often the frame gets its address.
const countLoads = pane => {
  let loads = 0;
  pane.frame.contentWindow.location = { replace: () => { loads += 1; } };
  return () => loads;
};
const click = (host, target) => {
  const event = new Event('click');
  Object.defineProperty(event, 'target', { value: target });
  host.document.dispatchEvent(event);
};

test('a surface is tried again further and further apart, and says so once', () => {
  const surface = new FakeSurface('account.security');
  const host = page(surface);
  const loads = countLoads(surface);
  host.load(surface);
  host.runAfter(4000);

  [5000, 10000, 20000, 40000].forEach((wait, i) => {
    assert.equal(surface.said.textContent, 'Trying again');
    same(host.waiting(), [wait]);
    host.runAfter(wait);
    assert.equal(loads(), i + 1);
    host.load(surface);
    assert.equal(surface.dataset.state, 'nohello');
    host.runAfter(4000);
  });

  same(host.waiting(), []);
  same(surface.said.writes, ['Trying again', 'No answer']);
});

const knownAnswer = state => ({ ok: true, json: () => Promise.resolve({ state }) });
const settle = () => new Promise(resolve => { setImmediate(resolve); });

test('an app that no longer knows HomePort is not tried again, and a card says so', async () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const surface = new FakeSurface('account.security');
  pane.dataset.tabId = '7';
  surface.dataset.tabId = '7';
  const host = pageWith({ answers: { '/api/dock/7/known': () => knownAnswer('forgotten') } }, pane, surface);
  host.load(pane);
  host.load(surface);
  host.runAfter(4000);
  await settle();

  same(host.waiting(), []);
  assert.equal(host.of('forgotten').length, 2);
  assert.equal(surface.said.textContent, 'Not paired');
  assert.equal(surface.dataset.frameHint, 'forgotten');
  // Two frames of one app, one question.
  assert.equal(host.posts.length, 1);

  countLoads(surface);
  click(host, surface.button);
  assert.equal(surface.said.textContent, 'Trying again');
  host.receive(surfaceHello(), { source: surface.frame.contentWindow });
  assert.equal(surface.dataset.state, 'ready');
  assert.equal(surface.dataset.frameHint, undefined);
});

test('a forgotten app is left alone when the window or the network comes back, until somebody presses Try again', async t => {
  const pane = new FakePane('SHIP', APP, ALL);
  const surface = new FakeSurface('account.security');
  pane.dataset.tabId = '7';
  surface.dataset.tabId = '7';
  const host = pageWith({ answers: { '/api/dock/7/known': () => knownAnswer('forgotten') } }, pane, surface);
  const loads = [countLoads(pane), countLoads(surface)];
  host.load(pane);
  host.load(surface);
  host.runAfter(4000);
  await settle();
  // Long after the last try.
  const now = performance.now();
  t.mock.method(performance, 'now', () => now + 600000);

  host.window.dispatchEvent(new Event('focus'));
  host.window.dispatchEvent(new Event('online'));
  host.document.dispatchEvent(new Event('visibilitychange'));
  same(loads.map(count => count()), [0, 0]);

  click(host, surface.button);
  same(loads.map(count => count()), [0, 1]);
});

test('the page keeps no room for a card whose app no longer knew HomePort last time, until it says hello', async () => {
  const stored = new Map();
  const visitWith = state => {
    const surface = new FakeSurface('account.security');
    surface.dataset.tabId = '7';
    const host = pageWith({ stored, answers: { '/api/dock/7/known': () => knownAnswer(state) } }, surface);
    host.appear();
    return { surface, host, isAway: () => surface.attributes.has('data-dock-away') };
  };

  const first = visitWith('forgotten');
  assert.equal(first.isAway(), false);
  first.host.load(first.surface);
  first.host.runAfter(4000);
  await settle();
  assert.equal(first.isAway(), true);

  const next = visitWith('unknown');
  assert.equal(next.isAway(), true);
  next.host.receive(surfaceHello(), { source: next.surface.frame.contentWindow });
  assert.equal(next.isAway(), false);
  assert.equal(stored.size, 0);

  // An app that only doesn't answer may be back next time.
  const down = visitWith('unknown');
  down.host.load(down.surface);
  down.host.runAfter(4000);
  await settle();
  assert.equal(down.isAway(), false);
  assert.equal(stored.size, 0);
});

test('each app is remembered by itself, and one that is paired again starts anew', async () => {
  const stored = new Map();
  const OTHER = 'https://other.example.com';
  const visitWith = (profilePairing = '1') => {
    const profile = new FakeSurface('account.profile');
    Object.assign(profile.dataset, { tabId: '8', dockOrigin: OTHER, dockPaired: profilePairing });
    const security = new FakeSurface('account.security');
    Object.assign(security.dataset, { tabId: '7', dockPaired: '5' });
    const host = pageWith({ stored, answers: { '/api/dock/8/known': () => knownAnswer('forgotten'), '/api/dock/7/known': () => knownAnswer('known') } }, profile, security);
    host.appear();
    return { profile, security, host, away: () => [profile, security].map(pane => pane.attributes.has('data-dock-away')) };
  };

  const first = visitWith();
  first.host.load(first.profile);
  first.host.runAfter(4000);
  await settle();
  assert.deepEqual(first.away(), [true, false]);

  // The healthy app keeps its room, and its hello leaves the other's absence.
  const next = visitWith();
  assert.deepEqual(next.away(), [true, false]);
  next.host.receive(surfaceHello(), { source: next.security.frame.contentWindow });
  assert.deepEqual(visitWith().away(), [true, false]);

  // Paired again: its room is there before it says anything.
  assert.deepEqual(visitWith('2').away(), [false, false]);

  // One entry per app, and never many.
  for (let app = 0; app < 20; app++) {
    const surface = new FakeSurface('account.security');
    Object.assign(surface.dataset, { tabId: '7', dockOrigin: `https://app${app}.example.com`, dockPaired: '1' });
    const host = pageWith({ stored, answers: { '/api/dock/7/known': () => knownAnswer('forgotten') } }, surface);
    host.appear();
    host.load(surface);
    host.runAfter(4000);
    await settle();
  }
  assert.equal(stored.size, 1);
  assert.equal(JSON.parse(stored.get('hp-dock-away')).length, 8);

  // What can't be read counts as nothing.
  for (const odd of ['1', 'x', 'null', '[null,1]', '{}']) {
    stored.set('hp-dock-away', odd);
    assert.deepEqual(visitWith().away(), [false, false]);
  }
});

test('any other answer, and one that comes after a hello, changes nothing', async () => {
  for (const state of ['known', 'unknown']) {
    const surface = new FakeSurface('account.security');
    surface.dataset.tabId = '7';
    const host = pageWith({ answers: { '/api/dock/7/known': () => knownAnswer(state) } }, surface);
    host.load(surface);
    host.runAfter(4000);
    await settle();
    assert.equal(surface.said.textContent, 'Trying again');
    same(host.waiting(), [5000]);
  }

  const late = new FakeSurface('account.security');
  late.dataset.tabId = '7';
  const host = pageWith({ answers: { '/api/dock/7/known': () => knownAnswer('forgotten') } }, late);
  host.load(late);
  host.runAfter(4000);
  host.receive(surfaceHello(), { source: late.frame.contentWindow });
  await settle();
  assert.equal(late.dataset.state, 'ready');
  assert.equal(host.of('forgotten').length, 0);
});

test('a hello during the tries shows the surface and ends them', () => {
  const surface = new FakeSurface('account.security');
  const host = page(surface);
  const loads = countLoads(surface);
  host.load(surface);
  host.runAfter(4000);
  host.runAfter(5000);
  host.document.activeElement = surface.button;

  host.receive(surfaceHello(), { source: surface.frame.contentWindow });
  host.load(surface);
  host.window.dispatchEvent(new Event('online'));

  assert.equal(surface.dataset.state, 'ready');
  assert.equal(surface.said.textContent, '');
  assert.ok(surface.frame.focused);
  // Only the wait for something to read, no try.
  same(host.waiting(), [4500]);
  assert.equal(loads(), 1);
});

test('nothing is tried while the page is hidden, and at once when it is looked at again', () => {
  const surface = new FakeSurface('account.security');
  const host = page(surface);
  const loads = countLoads(surface);
  host.load(surface);
  host.runAfter(4000);
  host.document.hidden = true;
  host.runAfter(5000);
  assert.equal(loads(), 0);

  host.document.hidden = false;
  host.document.dispatchEvent(new Event('visibilitychange'));
  host.window.dispatchEvent(new Event('focus'));

  assert.equal(loads(), 1);
});

test('a try that never loads anything counts as failed, and Try again starts over', () => {
  const surface = new FakeSurface('account.security');
  const host = page(surface);
  const loads = countLoads(surface);
  host.load(surface);
  host.runAfter(4000);
  for (const wait of [5000, 10000, 20000, 40000]) {
    host.runAfter(wait);
    host.runAfter(60000);
  }
  assert.equal(surface.said.textContent, 'No answer');

  click(host, surface.button);

  assert.equal(loads(), 5);
  assert.equal(surface.said.textContent, 'Trying again');
  host.load(surface);
  host.runAfter(4000);
  same(host.waiting(), [95000, 10000]);
});

test('a card whose connection hangs is told as soon as a silent one, and ends as soon, without breaking off what loads', () => {
  const surface = new FakeSurface('account.security');
  surface.frame.src = `${APP}/card`;
  const host = page(surface);
  const loads = countLoads(surface);
  host.appear();

  host.runAfter(1000);
  host.runAfter(8000);
  assert.equal(surface.said.textContent, 'Trying again');
  assert.ok(surface.attributes.has('data-dock-trying'));
  assert.equal(loads(), 0);
  host.runAfter(60000);
  host.runAfter(5000);
  assert.equal(loads(), 1);
  host.runAfter(8000);
  host.runAfter(95000);
  assert.equal(surface.said.textContent, 'No answer');
  assert.ok(!surface.attributes.has('data-dock-trying'));
  // What still loads keeps its time.
  same(host.waiting(), [60000]);
  same(surface.said.writes, ['Trying again', 'No answer']);

  // It loads after all.
  host.receive(surfaceHello(), { source: surface.frame.contentWindow });
  assert.equal(surface.dataset.state, 'ready');
});

test('coming back after "no answer" leaves what still loads alone, and replaces it once it hung for its whole time', t => {
  const surface = new FakeSurface('account.security');
  surface.frame.src = `${APP}/card`;
  const host = page(surface);
  const loads = countLoads(surface);
  let now = performance.now();
  t.mock.method(performance, 'now', () => now);
  const comeBack = () => {
    now += 6000;
    host.window.dispatchEvent(new Event('focus'));
    host.window.dispatchEvent(new Event('online'));
  };
  host.appear();
  host.runAfter(8000);
  host.runAfter(60000);
  host.runAfter(5000);
  assert.equal(loads(), 1);
  host.runAfter(8000);
  host.runAfter(95000);
  assert.equal(surface.said.textContent, 'No answer');
  comeBack();
  comeBack();
  assert.equal(loads(), 1);

  // Its own time is over: one new load, however often somebody comes back.
  host.runAfter(60000);
  assert.equal(loads(), 1);
  comeBack();
  comeBack();
  comeBack();
  assert.equal(loads(), 2);
  same(surface.said.writes, ['Trying again', 'No answer']);
  host.receive(surfaceHello(), { source: surface.frame.contentWindow });
  assert.equal(surface.dataset.state, 'ready');
});

test('a card that worked and then hangs ends as soon too', t => {
  const surface = new FakeSurface('account.security');
  const host = page(surface);
  countLoads(surface);
  const now = performance.now();
  t.mock.method(performance, 'now', () => now);
  host.receive(surfaceHello(), { source: surface.frame.contentWindow });
  host.load(surface);
  host.load(surface);
  host.runAfter(4000);
  assert.equal(surface.said.textContent, 'Trying again');
  host.runAfter(5000);
  host.runAfter(8000);
  host.runAfter(95000);
  assert.equal(surface.said.textContent, 'No answer');
});

test('a try that has only just begun when the time is up gets its chance', () => {
  const surface = new FakeSurface('account.security');
  surface.frame.src = `${APP}/card`;
  const host = page(surface);
  countLoads(surface);
  host.appear();
  host.load(surface);
  host.runAfter(4000);
  host.runAfter(5000);
  host.runAfter(95000);
  assert.equal(surface.said.textContent, 'Trying again');
  host.runAfter(8000);
  assert.equal(surface.said.textContent, 'No answer');
});

test('opening somebody while their card still loads starts the time over, not the load', () => {
  const surface = new FakeSurface('admin.user');
  surface.frame.src = `${APP}/card`;
  const host = page(surface);
  const loads = countLoads(surface);
  host.appear();
  host.runAfter(1000);
  host.runAfter(8000);
  host.tellSubject(surface, PERSON);
  assert.equal(loads(), 0);
  same(host.waiting(), [60000, 95000]);
});

test('what a card waits for is said once, until the card is there to read', () => {
  const surface = new FakeSurface('account.security');
  surface.waitsFor = 'Getting your password';
  surface.frame.src = `${APP}/card`;
  const host = page(surface);
  const from = { source: surface.frame.contentWindow };
  host.appear();
  same(surface.said.writes, []);
  host.runAfter(1000);
  host.receive(surfaceHello(), from);
  assert.equal(surface.said.textContent, 'Getting your password');
  host.receive(resize(300), from);
  host.runAfter(80);
  assert.equal(surface.dataset.drawn, '');
  same(surface.said.writes, ['Getting your password', '']);
});

test('the status line says what the page says while the app signs in again', () => {
  const surface = new FakeSurface('account.security');
  surface.waitsFor = 'Getting your password';
  surface.frame.src = `${APP}/card`;
  const host = page(surface);
  const from = { source: surface.frame.contentWindow };
  host.appear();
  host.receive(surfaceHello(), from);
  host.receive(resize(25), from);
  host.runAfter(1000);
  assert.equal(surface.said.textContent, 'Signing you in again');

  // A second page for signing in, and then the one with the card: nothing new to say.
  host.receive(surfaceHello(), from);
  host.receive(resize(25), from);
  host.runAfter(80);
  host.receive(surfaceHello(), from);
  host.receive(resize(25), from);
  host.receive(resize(300), from);
  host.runAfter(80);
  same(surface.said.writes.filter(Boolean), ['Signing you in again']);
  assert.equal(surface.said.textContent, '');
});

test('the status line only changes to signing in once the card stays small', () => {
  const surface = new FakeSurface('account.security');
  surface.waitsFor = 'Getting your password';
  surface.frame.src = `${APP}/card`;
  const host = page(surface);
  const from = { source: surface.frame.contentWindow };
  host.appear();
  host.receive(surfaceHello(), from);
  host.runAfter(1000);
  host.receive(resize(25), from);
  host.receive(surfaceHello(), from);
  host.runAfter(80);
  same(surface.said.writes.filter(Boolean), ['Getting your password']);

  host.receive(resize(25), from);
  host.runAfter(80);
  same(surface.said.writes.filter(Boolean), ['Getting your password', 'Signing you in again']);
  assert.equal(surface.dataset.small, '');

  // The card that comes straight after its first small height takes the place of the words as they are.
  const next = new FakeSurface('account.security');
  next.waitsFor = 'Getting your password';
  next.frame.src = `${APP}/card`;
  const other = page(next);
  other.appear();
  other.receive(surfaceHello(), { source: next.frame.contentWindow });
  other.runAfter(1000);
  other.receive(resize(25), { source: next.frame.contentWindow });
  other.receive(resize(300), { source: next.frame.contentWindow });
  other.runAfter(80);
  same(next.said.writes.filter(Boolean), ['Getting your password']);
  assert.equal(next.said.textContent, '');
});

test('the words are said again when they come back after no answer, and read on the page until then', () => {
  const surface = new FakeSurface('account.security');
  surface.waitsFor = 'Getting your password';
  surface.frame.src = `${APP}/card`;
  const host = page(surface);
  countLoads(surface);
  const from = { source: surface.frame.contentWindow };
  host.appear();
  host.runAfter(1000);
  assert.ok(surface.hidesLines);
  host.load(surface);
  host.runAfter(4000);
  host.runAfter(5000);
  assert.equal(surface.said.textContent, 'Trying again');

  host.receive(surfaceHello(), from);
  host.receive(resize(25), from);
  assert.equal(surface.said.textContent, '');
  assert.ok(!surface.hidesLines);
  host.runAfter(1000);
  assert.equal(surface.said.textContent, 'Signing you in again');
  assert.ok(surface.hidesLines);
  host.receive(resize(300), from);
  host.runAfter(80);
  assert.equal(surface.said.textContent, '');
});

test('a drawn card that loads again says what it waits for, unless it is there within a second', () => {
  const surface = new FakeSurface('account.security');
  surface.waitsFor = 'Getting your password';
  surface.frame.src = `${APP}/card`;
  const host = page(surface);
  const from = { source: surface.frame.contentWindow };
  const draw = () => {
    host.receive(resize(300), from);
    host.runAfter(80);
    assert.equal(surface.dataset.drawn, '');
  };
  host.appear();
  host.receive(surfaceHello(), from);
  draw();
  host.load(surface);
  host.receive(surfaceHello(), from);
  draw();
  host.runAfter(1000);
  same(surface.said.writes.filter(Boolean), []);

  // The first load counts the hello before it.
  host.load(surface);
  host.load(surface);
  assert.equal(surface.dataset.state, 'pending');
  host.runAfter(1000);
  same(surface.said.writes.filter(Boolean), ['Getting your password']);
  host.receive(surfaceHello(), from);
  host.receive(resize(25), from);
  host.runAfter(80);
  assert.equal(surface.said.textContent, 'Signing you in again');
  draw();
  assert.equal(surface.said.textContent, '');
  assert.ok(!surface.hidesLines);
});

test('what was still to happen for a page does not happen once the next one loads', () => {
  for (const [height, next] of [[25, 'load'], [300, 'load'], [25, 'start']]) {
    const surface = new FakeSurface('account.security');
    surface.waitsFor = 'Getting your password';
    surface.frame.src = `${APP}/card`;
    const host = page(surface);
    const from = { source: surface.frame.contentWindow };
    host.appear();
    host.receive(surfaceHello(), from);
    host.load(surface);
    host.runAfter(1000);
    host.receive(resize(height), from);
    if (next === 'load') {
      host.load(surface);
      assert.equal(surface.dataset.state, 'pending');
    } else {
      host.readdress(surface, `${APP}/card?again`);
    }
    host.runAfter(80);
    host.runAfter(4500);
    assert.equal(surface.dataset.small, undefined, `${height} ${next}`);
    assert.equal(surface.dataset.drawn, undefined, `${height} ${next}`);
    assert.equal(surface.said.textContent, 'Getting your password');
    same(surface.said.writes.filter(Boolean), ['Getting your password']);
  }
});

test('a short card that loads again is not taken for signing in', () => {
  const surface = new FakeSurface('account.security');
  surface.waitsFor = 'Getting your password';
  surface.frame.src = `${APP}/card`;
  const host = page(surface);
  const from = { source: surface.frame.contentWindow };
  host.appear();
  host.load(surface);
  host.receive(surfaceHello(), from);
  host.receive(resize(25), from);
  host.runAfter(4500);
  assert.equal(surface.dataset.drawn, '');

  host.load(surface);
  host.load(surface);
  assert.equal(surface.dataset.state, 'pending');
  host.runAfter(1000);
  same(surface.said.writes.filter(Boolean), ['Getting your password']);
});

test('a card loaded in advance says what it waits for once its window is open', () => {
  const surface = new FakeSurface('admin.user');
  Object.assign(surface, { waitsFor: 'Getting password', shut: true });
  surface.frame.src = `${APP}/card`;
  const host = page(surface);
  host.appear();
  host.runAfter(1000);
  same(surface.said.writes, []);
  same(host.waiting().includes(1000), false);

  host.tellSubject(surface, PERSON);
  host.runAfter(1000);
  same(surface.said.writes, []);
  surface.shut = false;
  host.runAfter(1000);
  same(surface.said.writes, ['Getting password']);
});

test('a try waits while somebody types in HomePort, and an app that takes the focus gives it back', () => {
  const surface = new FakeSurface('account.security');
  const host = page(surface);
  const loads = countLoads(surface);
  const field = Object.assign(new FakeElement(), { isConnected: true, matches: () => true, focus() { host.document.activeElement = field; } });
  const fire = (type, target, more = {}) => {
    const event = Object.assign(new Event(type), more);
    Object.defineProperty(event, 'target', { value: target });
    host.document.dispatchEvent(event);
  };
  const taken = () => {
    fire('focusout', field);
    host.document.activeElement = surface.frame;
    host.window.dispatchEvent(new Event('blur'));
    host.runAfter(0);
    return host.document.activeElement === field;
  };
  host.load(surface);
  host.runAfter(4000);
  field.focus();
  fire('focusin', field);
  fire('keydown', field, { key: 'a' });

  host.runAfter(5000);
  assert.equal(loads(), 0);
  assert.ok(taken(), 'a card that is still hidden');

  host.document.activeElement = null;
  host.window.dispatchEvent(new Event('online'));
  assert.equal(loads(), 0, 'too soon after the first one');
  host.receive(surfaceHello(), { source: surface.frame.contentWindow });
  assert.ok(!taken(), 'a card that somebody opened and that loaded by itself keeps it');
});

test('a card that is ready in a closed window never keeps the focus, and does once it is open', () => {
  const surface = new FakeSurface('admin.user');
  surface.shut = true;
  const host = page(surface);
  const from = { source: surface.frame.contentWindow };
  const field = Object.assign(new FakeElement(), { isConnected: true, matches: () => true, focus() { host.document.activeElement = field; } });
  const typing = new Event('focusin');
  Object.defineProperty(typing, 'target', { value: field });
  const taken = () => {
    field.focus();
    host.document.dispatchEvent(typing);
    host.document.activeElement = surface.frame;
    host.window.dispatchEvent(new Event('blur'));
    host.runAfter(0);
    return host.document.activeElement === field;
  };
  host.receive(surfaceHello(), from);
  host.receive(resize(236), from);
  host.runAfter(80);
  assert.equal(surface.dataset.state, 'ready');
  assert.equal(surface.dataset.drawn, '');
  assert.ok(taken());

  // A bigger height brings no focus either.
  host.receive(resize(500), from);
  assert.ok(!surface.frame.focused);

  surface.shut = false;
  assert.ok(!taken());
});

test('a tab with a # in its address is taken out and put back, and that ends no round of tries', () => {
  const pane = new FakePane('SHIP', APP, ALL);
  const host = page(pane);
  const url = APP + '/#/page';
  pane.frame.attributes.src = url;
  pane.frame.dataset.src = url;
  const steps = [];
  pane.frame.remove = () => steps.push('out');
  pane.frame.parentNode = { insertBefore: () => steps.push('in') };
  host.load(pane);
  host.runAfter(4000);
  host.runAfter(5000);

  same(steps, ['out', 'in']);
  host.load(pane);
  host.runAfter(4000);
  same(host.waiting(), [10000]);

  // The bar's Try again.
  host.dock.loadAgain(pane.frame, url);
  same(host.waiting(), [60000]);
  assert.equal(pane.attributes.has('data-dock-trying'), false);
});

test('a tab is tried again too, unless it said hello or somebody clicked into it', () => {
  const run = before => {
    const pane = new FakePane('SHIP', APP, ALL);
    const host = page(pane);
    const loads = countLoads(pane);
    before(host, pane);
    host.load(pane);
    host.runAfter(4000);
    const trying = pane.attributes.has('data-dock-trying');
    host.runAfter(5000);
    host.window.dispatchEvent(new Event('online'));
    return [trying, loads()];
  };

  same(run(() => {}), [true, 1]);
  same(run((host, pane) => {
    host.receive(hello());
    host.load(pane);
  }), [false, 0]);
  same(run((host, pane) => {
    host.document.activeElement = pane.frame;
    host.window.dispatchEvent(new Event('blur'));
    host.runAfter(0);
  }), [false, 0]);
  same(run((host, pane) => host.dock.leaveAlone(pane)), [false, 0]);
});

test('a surface reload hides again until the new document says hello', () => {
  const surface = new FakeSurface('account.profile');
  const host = page(surface);
  host.receive(surfaceHello(), { source: surface.frame.contentWindow });
  host.load(surface);
  assert.equal(surface.dataset.state, 'ready');

  host.load(surface);
  assert.equal(surface.dataset.state, 'pending');
  host.receive(surfaceHello(), { source: surface.frame.contentWindow });
  assert.equal(surface.dataset.state, 'ready');
  host.runTimers();
  assert.equal(surface.dataset.state, 'ready');
});

test('a theme change follows the event, not a page attribute that hasn\'t caught up', () => {
  const surface = new FakeSurface('account.security');
  const host = page(surface);
  host.receive(surfaceHello(), { source: surface.frame.contentWindow });

  host.document.dispatchEvent(new CustomEvent('hp:themechange', { detail: { choice: 'light', dark: false } }));

  assert.equal(sent(surface).at(-1).message.mode, 'light');
});

test('an address opened outside the tab says so once, as DockRules.Standalone does', () => {
  const { dock } = page();
  for (const [url, expected] of [
    ['https://ship.example.test/', 'https://ship.example.test/?dock_standalone=1'],
    ['https://ship.example.test/people?q=ann', 'https://ship.example.test/people?q=ann&dock_standalone=1'],
    ['https://ship.example.test/people?#top', 'https://ship.example.test/people?&dock_standalone=1#top'],
    ['https://ship.example.test/#a?b', 'https://ship.example.test/?dock_standalone=1#a?b'],
    ['https://ship.example.test/?dock_standalone=1', 'https://ship.example.test/?dock_standalone=1'],
    ['https://ship.example.test/?q=dock_standalone=1', 'https://ship.example.test/?q=dock_standalone=1&dock_standalone=1'],
  ]) {
    assert.equal(dock.standalone(url), expected);
  }
});

const resize = height => ({ dock: 1, type: 'dock:resize', height });

test('a card is shown once it has something to read, and a new document starts over', () => {
  const surface = new FakeSurface('admin.user');
  const host = page(surface);
  const from = { source: surface.frame.contentWindow };
  host.receive(surfaceHello(), from);
  host.receive(resize(5), from);
  assert.equal(surface.dataset.drawn, undefined);

  host.receive(resize(236), from);
  assert.equal(surface.dataset.drawn, undefined);
  host.runTimers();
  assert.equal(surface.dataset.drawn, '');

  host.receive(surfaceHello(), from);
  assert.equal(surface.dataset.drawn, undefined);
});

test('a card that stays small is shown after a while', () => {
  const surface = new FakeSurface('admin.user');
  const host = page(surface);
  const from = { source: surface.frame.contentWindow };
  host.receive(surfaceHello(), from);
  host.receive(resize(25), from);
  host.runTimers();

  assert.equal(surface.dataset.drawn, '');
});

test('an app that renews its session and loads again is covered the whole time', () => {
  const surface = new FakeSurface('admin.user');
  const host = page(surface);
  const from = { source: surface.frame.contentWindow };
  host.receive(surfaceHello(), from);
  host.load(surface);
  host.receive(resize(97), from);
  // Only the long wait is left, and the second document starts it again.
  assert.deepEqual(host.waiting(), [4500]);
  host.receive(surfaceHello(), from);
  host.load(surface);
  assert.deepEqual(host.waiting(), [4500]);
  assert.equal(surface.dataset.state, 'ready');
  assert.equal(surface.dataset.drawn, undefined);

  host.receive(resize(236), from);
  host.runAfter(80);
  assert.equal(surface.dataset.drawn, '');
});

test('a card that gets small right after it was tall enough waits for what is left of its time', () => {
  const surface = new FakeSurface('admin.user');
  const host = page(surface);
  const from = { source: surface.frame.contentWindow };
  host.receive(surfaceHello(), from);
  host.receive(resize(236), from);
  assert.deepEqual(host.waiting(), [80]);
  host.receive(resize(97), from);
  host.runAfter(80);
  assert.equal(surface.dataset.drawn, undefined);
  assert.equal(surface.dataset.small, '');
  // Not a new full wait: some of it is over.
  const [left] = host.waiting();
  assert.ok(left > 80 && left <= 4500, String(left));

  host.receive(resize(236), from);
  host.runAfter(80);
  assert.equal(surface.dataset.drawn, '');
});

test('the account cards keep the room they took last time, and nothing else is remembered', () => {
  const stored = new Map();
  const security = new FakeSurface('account.security');
  const person = new FakeSurface('admin.user');
  const host = pageWith({ stored }, security, person);
  for (const surface of [security, person]) {
    const from = { source: surface.frame.contentWindow };
    host.receive(surfaceHello(), from);
    host.receive(resize(783), from);
  }
  host.runAfter(80);
  host.runAfter(2000);
  assert.deepEqual([...stored], [['hp-dock-height:account.security', '783']]);

  assert.deepEqual([...pageWith({ stored }).kept], [['--hp-account-security-height', '783px']]);
  for (const odd of ['-1', '12', '999999', '1px;x', '']) {
    assert.equal(pageWith({ stored: new Map([['hp-dock-height:account.security', odd]]) }).kept.size, 0);
  }
});

const visit = (stored, ...heights) => {
  const surface = new FakeSurface('account.security');
  const host = pageWith({ stored }, surface);
  const from = { source: surface.frame.contentWindow };
  host.receive(surfaceHello(), from);
  const show = height => {
    host.receive(resize(height), from);
    host.runAfter(80);
  };
  heights.forEach(show);
  return { surface, host, from, show, kept: () => stored.get('hp-dock-height:account.security') };
};

test('a card that grows in steps is remembered as tall as it ends up', () => {
  const stored = new Map();
  const first = visit(stored, 236);
  assert.equal(first.surface.dataset.drawn, '');
  // The room stays, and nothing is remembered yet.
  assert.equal(first.surface.dataset.rested, undefined);
  assert.equal(first.kept(), undefined);

  first.show(783);
  first.host.runAfter(2000);
  assert.equal(first.surface.dataset.rested, '');
  assert.equal(first.kept(), '783');
  assert.deepEqual([...pageWith({ stored }).kept], [['--hp-account-security-height', '783px']]);

  // Also when it still grows later on.
  first.show(820);
  first.host.runAfter(2000);
  assert.equal(first.kept(), '820');
});

test('a short sign-in page on the way keeps the room, and is never remembered', () => {
  const { surface, host, from, show, kept } = visit(new Map([['hp-dock-height:account.security', '780']]), 97);
  // It stays so long that it's shown.
  host.runAfter(4500);
  assert.equal(surface.dataset.drawn, '');
  assert.equal(surface.dataset.rested, undefined);

  host.receive(surfaceHello(), from);
  assert.equal(host.waiting().includes(2000), false);
  show(780);
  host.runAfter(2000);
  assert.equal(surface.dataset.rested, '');
  assert.equal(kept(), '780');

  // One that's there to stay leaves no hole.
  const out = visit(new Map([['hp-dock-height:account.security', '780']]), 97);
  out.host.runAfter(4500);
  out.host.runAfter(2000);
  assert.equal(out.surface.dataset.rested, '');
  assert.equal(out.kept(), '780');
});

test('what somebody opened in the card is never remembered', () => {
  const { surface, host, show, kept } = visit(new Map(), 236);
  host.document.activeElement = surface.frame;
  host.window.dispatchEvent(new Event('blur'));
  host.runAfter(0);
  show(900);
  host.runAfter(2000);
  assert.equal(surface.dataset.rested, '');
  assert.equal(kept(), undefined);
});

test('a card that really is short gives the room back, and is remembered when it was so twice', () => {
  const stored = new Map([['hp-dock-height:account.security', '780']]);
  const first = visit(stored, 300);
  first.host.runAfter(2000);
  assert.equal(first.surface.dataset.rested, '');
  assert.equal(first.kept(), '780');

  const second = visit(stored, 304);
  second.host.runAfter(2000);
  assert.equal(second.kept(), '304');
  assert.equal(stored.size, 1);
});

const PERSON = '11111111-2222-3333-4444-555555555555';

test('opening somebody tells a card that was loaded in advance once who it is about', () => {
  const surface = new FakeSurface('admin.user');
  const host = page(surface);
  const from = { source: surface.frame.contentWindow };
  host.receive(surfaceHello(), from);
  host.receive(resize(25), from);
  host.runTimers();
  const before = sent(surface).length;

  host.tellSubject(surface, PERSON);

  same(sent(surface).slice(before).map(x => [x.message.type, x.message.subject?.id]), [['dock:context', PERSON]]);
  // What it drew for nobody isn't shown for them.
  assert.equal(surface.dataset.drawn, undefined);
});

test('a card loaded in advance that got no answer tries again at once when somebody is opened', () => {
  const surface = new FakeSurface('admin.user');
  const host = page(surface);
  const loads = countLoads(surface);
  host.load(surface);
  host.runAfter(4000);
  assert.equal(loads(), 0);

  host.tellSubject(surface, PERSON);
  assert.equal(loads(), 1);
  assert.equal(surface.said.textContent, 'Trying again');

  host.receive(surfaceHello(), { source: surface.frame.contentWindow });
  same(sent(surface).at(-1).message.subject.id, PERSON);
});

test('a card loaded in advance is only called unpaired when the app says so, not because nobody is opened yet', async () => {
  for (const answers of [true, false]) {
    const surface = new FakeSurface('admin.user');
    surface.dataset.tabId = '7';
    const host = pageWith({ answers: { '/api/dock/7/known': () => knownAnswer('forgotten') } }, surface);
    const loads = countLoads(surface);
    host.load(surface);
    if (answers) {
      host.receive(surfaceHello(), { source: surface.frame.contentWindow });
    }
    host.runAfter(4000);
    await settle();

    assert.equal(host.posts.length, answers ? 0 : 1);
    assert.equal(surface.dataset.frameHint, answers ? undefined : 'forgotten');

    host.tellSubject(surface, PERSON);
    assert.equal(loads(), 0);
    assert.equal(surface.said.textContent, answers ? '' : 'Not paired');
  }
});

test('a card that took over from Try again gets the focus only once it can be seen', () => {
  const surface = new FakeSurface('admin.user');
  const plain = surface.querySelector.bind(surface);
  surface.querySelector = selector => (selector === '.hp-dock-meanwhile' ? {} : plain(selector));
  const host = page(surface);
  const from = { source: surface.frame.contentWindow };
  host.load(surface);
  host.runAfter(4000);
  host.document.activeElement = surface.button;

  host.receive(surfaceHello(), from);
  assert.ok(!surface.frame.focused);
  host.document.activeElement = null;
  host.receive(resize(236), from);
  host.runAfter(80);
  assert.ok(surface.frame.focused);
});
