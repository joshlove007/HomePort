// Node tests for js/dock-status.js (run by DockHostScriptTests through `node --test`, with DOCK_STATUS_JS pointing at
// the script): what it asks the app for, what it shows, and what it refuses to show. A small fake page, no browser.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(process.env.DOCK_STATUS_JS, 'utf8');
const URL_ = 'https://ship.example.test/api/dock/v1/status';
const ME = '04030201-0605-0807-090a-0b0c0d0e0f10';
const ANN = '11111111-2222-3333-4444-555555555555';

class FakeElement {
  constructor(dataset = {}, row = null) {
    this.dataset = dataset;
    this.children = [];
    this.attributes = {};
    this.row = row;
    this.textContent = '';
    this.hidden = false;
  }

  get childElementCount() {
    return this.children.length;
  }

  get text() {
    return [this.textContent, ...this.children.map(child => child.text ?? String(child))].join(' ').trim();
  }

  append(...nodes) {
    nodes.forEach(node => { if (node instanceof FakeElement) node.parent = this; });
    this.children.push(...nodes);
  }

  prepend(...nodes) {
    nodes.forEach(node => { node.parent = this; });
    this.children.unshift(...nodes);
  }

  replaceChildren(...nodes) {
    this.children = nodes;
  }

  setAttribute(name, value) {
    this.attributes[name] = value;
  }

  removeAttribute(name) {
    delete this.attributes[name];
    if (name === 'title') {
      delete this.title;
    }
  }

  addEventListener(type, listener) {
    this.listener = listener;
  }

  querySelector(selector) {
    const name = selector.replace('.', '');
    return this.children.find(child => child.className === name) ?? null;
  }

  querySelectorAll() {
    return this.children.filter(child => child instanceof FakeElement);
  }

  remove() {
    this.removed = true;
    this.parent.children = this.parent.children.filter(child => child !== this);
  }

  closest(selector) {
    return selector === 'tr' ? this.row : null;
  }
}

/** A page with one status source and the given cells; `answers` is what the app replies, in order. */
const pageWith = ({ self, followed, ids = [], answers, mfaFix }) => {
  const sourceElement = new FakeElement({ url: URL_, tab: 'SHIP', signin: 'https://ship.example.test/signin', ...(self ? { self } : {}), ...(followed ? { followed: 'true' } : {}), ...(mfaFix ? { mfaFix } : {}) });
  const cells = ids.map(id => new FakeElement({ hpDockStatusId: id }, { hidden: false }));
  const requests = [];
  const observers = [];
  const window = new EventTarget();
  const document = new EventTarget();
  document.visibilityState = 'visible';
  document.body = {};
  let shown = true;
  document.querySelectorAll = selector => (!shown ? [] : selector === '[data-hp-dock-status-source]' ? [sourceElement] : selector === '[data-hp-dock-status-id]' ? cells : []);
  let reloads = 0;
  const location = { pathname: '/admin/users', reload() { reloads += 1; } };
  document.createElement = () => new FakeElement();
  const fetch = async (url, options) => {
    requests.push({ url, options });
    const answer = (await answers.shift()) ?? { status: 500 };
    return { status: answer.status ?? 200, ok: (answer.status ?? 200) === 200, json: async () => answer.body };
  };
  const context = vm.createContext({
    window, document, fetch, URL, Date, Number, Math, String, Array, Set, Map, Boolean, sessionStorage: { getItem: () => null, setItem() {}, removeItem() {} },
    location, setTimeout, clearTimeout, encodeURIComponent, Element: FakeElement,
    MutationObserver: class { constructor(callback) { observers.push(callback); } observe() {} },
  });
  vm.runInContext(source, context);
  // An unrelated change elsewhere on the page.
  const elsewhere = () => observers.forEach(callback => callback([{ target: {} }]));
  const addCell = id => cells.push(new FakeElement({ hpDockStatusId: id }, { hidden: false }));
  // In-app navigation: the address changes and the page's content is swapped, the document (and script) staying.
  const goTo = pathname => {
    location.pathname = pathname;
    shown = pathname === '/admin/users';
    elsewhere();
  };
  const card = kind => {
    const event = new Event('hp:dock');
    event.detail = { kind, pane: { dataset: { dockSurface: 'admin.user' } } };
    document.dispatchEvent(event);
  };
  const comeBack = () => window.dispatchEvent(new Event('focus'));
  return { card, comeBack, sourceElement, cells, requests, elsewhere, addCell, goTo, reloads: () => reloads };
};

const settle = () => new Promise(resolve => setTimeout(resolve, 20));
const inDays = days => new Date(Date.now() + days * 86400000).toISOString();

test('the list asks with credentials and the Dock-Request header, and draws what needs a look', async () => {
  const page = pageWith({
    ids: [ME, ANN, 'not-a-guid'],
    answers: [{ body: { users: [{ id: ME, locked: true, recoveryReady: false }, { id: ANN, passwordExpiresAt: inDays(3), mfaEnrolled: true }] } }],
  });
  await settle();

  assert.equal(page.requests.length, 1);
  assert.equal(page.requests[0].url, `${URL_}?ids=${ME},${ANN}`);
  assert.equal(page.requests[0].options.credentials, 'include');
  assert.equal(page.requests[0].options.headers['Dock-Request'], '1');
  assert.match(page.cells[0].text, /Locked.*Recovery not set/);
  assert.match(page.cells[1].text, /Password expires in 3 days/);
  assert.equal(page.cells[2].text, '');
});

test('an account with a wrongly typed field shows nothing', async () => {
  const page = pageWith({ ids: [ME], answers: [{ body: { users: [{ id: ME, locked: 'yes' }] } }] });
  await settle();

  assert.equal(page.cells[0].text, '');
});

test('a 401 offers to sign in to the app instead', async () => {
  const page = pageWith({ ids: [ME], answers: [{ status: 401 }] });
  await settle();

  assert.match(page.sourceElement.text, /Sign in to SHIP to see status/);
});

test('your own status shows only when it is really yours', async () => {
  const mine = pageWith({ self: ME, answers: [{ body: { users: [{ id: ME, passwordExpiresAt: 'never', mfaEnrolled: false }] } }] });
  const same = pageWith({ self: ME, followed: true, answers: [{ body: { users: [{ id: ME, passwordExpiresAt: 'never' }] } }] });
  const theirs = pageWith({ self: ME, answers: [{ body: { users: [{ id: ANN, passwordExpiresAt: 'never' }] } }] });
  await settle();

  assert.equal(mine.requests[0].url, `${URL_}?ids=self`);
  assert.match(mine.sourceElement.text, /^From SHIP: .*doesn't expire.*No second factor/);
  // The app HomePort follows has the same account, so its name says nothing.
  assert.equal(same.sourceElement.text, 'Your password doesn\'t expire.');
  assert.match(theirs.sourceElement.text, /signed in to SHIP as someone else/);
  assert.doesNotMatch(theirs.sourceElement.text, /expire/);
});

test('after signing in the sign-in line goes, also when there is nothing else to say', async () => {
  const page = pageWith({ self: ME, followed: true, answers: [{ status: 401 }, { body: { users: [{ id: ME }] } }] });
  await settle();
  const line = page.sourceElement.querySelector('.hp-dock-status-note');
  assert.match(line.text, /Sign in to SHIP/);

  page.comeBack();
  await settle();
  assert.equal(line.removed, true);
});

test('a filter hides the rows that don\'t match', async () => {
  // The third row is someone HomePort has no objectGUID for: no facts, so no match.
  const page = pageWith({ ids: [ME, ANN, ''], answers: [{ body: { users: [{ id: ME, locked: true }, { id: ANN, locked: false }] } }] });
  await settle();

  const filters = page.sourceElement.children.find(child => child.className === 'hp-dock-status-filters');
  filters.children.find(button => button.textContent === 'Locked').listener();

  assert.equal(page.cells[0].row.hidden, false);
  assert.equal(page.cells[1].row.hidden, true);
  assert.equal(page.cells[2].row.hidden, true);
  assert.equal(page.requests[0].url, `${URL_}?ids=${ME},${ANN}`);
});

test('the locked filter also keeps a row HomePort calls locked itself, and the other filters don\'t', async () => {
  const page = pageWith({ ids: [ME, ANN, ''], answers: [{ body: { users: [{ id: ME, locked: false }, { id: ANN, locked: false }] } }] });
  page.cells[0].dataset.locked = 'true';
  page.cells[2].dataset.locked = 'true';
  await settle();

  const press = name => page.sourceElement.children.find(child => child.className === 'hp-dock-status-filters')
    .children.find(button => button.textContent === name).listener();
  press('Locked');
  assert.deepEqual(page.cells.map(cell => cell.row.hidden), [false, true, false]);
  press('No MFA');
  assert.deepEqual(page.cells.map(cell => cell.row.hidden), [true, true, true]);
});

test('other changes on the page don\'t ask again, signed in or out', async () => {
  const self = pageWith({ self: ME, answers: [{ body: { users: [{ id: ME }] } }] });
  const out = pageWith({ ids: [ME], answers: [{ status: 401 }] });
  await settle();

  self.elsewhere();
  out.elsewhere();
  await new Promise(resolve => setTimeout(resolve, 250));

  assert.equal(self.requests.length, 1);
  assert.equal(out.requests.length, 1);
});

test('a card that comes back while the list is being asked gets one more read, and no loop', async () => {
  let refuse;
  const page = pageWith({ ids: [ME], answers: [new Promise(resolve => { refuse = resolve; }), { status: 401 }, { body: { users: [{ id: ME }] } }] });
  page.card('ready');
  refuse({ status: 401 });
  await settle();

  // The session wasn't renewed after all: nothing is asked until the card loads again.
  assert.equal(page.requests.length, 2);
  assert.match(page.sourceElement.text, /Sign in to SHIP/);

  page.card('ready');
  await settle();
  assert.equal(page.requests.length, 3);
  assert.match(page.cells[0].text, /All set/);
});

test('the filters are there as soon as the list is, not with the answer', async () => {
  const page = pageWith({ ids: [ME], answers: [] });
  await settle();
  page.goTo('/admin/tabs');
  page.sourceElement.children = [];

  page.goTo('/admin/users');

  assert.ok(page.sourceElement.querySelector('.hp-dock-status-filters'));
});

// The styles keep one line of filters, one line beside or under them and two lines of chips free (admin-access.css, app.css).
test('the list gets no more than the room kept for it: with a session, without one and with SHIP down', async () => {
  const worst = { id: ME, locked: true, disabled: true, mustChangePassword: true, recoveryReady: false, mfaEnrolled: false, protected: true };
  for (const answer of [{ body: { users: [worst] } }, { body: { users: [worst], mfaAvailable: false } }, { status: 401 }, { status: 503 }]) {
    const page = pageWith({ ids: [ME], answers: [answer] });
    page.elsewhere();
    assert.equal(page.sourceElement.children.filter(child => child.className === 'hp-dock-status-filters').length, 1);
    await settle();

    assert.ok(page.sourceElement.children.length <= 2, page.sourceElement.text);
    assert.ok(page.cells[0].children.length <= 3, page.cells[0].text);
  }
});

test('more than two things to look at are counted, and named for whoever asks', async () => {
  const page = pageWith({ ids: [ME], answers: [{ body: { users: [{ id: ME, locked: true, disabled: true, recoveryReady: false, mfaEnrolled: false }] } }] });
  await settle();

  assert.deepEqual(page.cells[0].children.map(child => child.textContent), ['Locked', 'Disabled', '+2']);
  assert.equal(page.cells[0].children[2].attributes['aria-label'], 'Also: Recovery not set, No MFA');
});

test('coming back to the list asks again', async () => {
  const page = pageWith({ ids: [ME], answers: [{ body: { users: [{ id: ME, locked: true }] } }, { body: { users: [{ id: ME }] } }] });
  await settle();

  page.goTo('/admin/tabs');
  page.goTo('/admin/users');
  await new Promise(resolve => setTimeout(resolve, 250));

  assert.equal(page.requests.length, 2);
  assert.match(page.cells[0].text, /All set/);
  assert.equal(page.reloads(), 0);
});

test('a 401 that arrives after leaving the list is dropped', async () => {
  let answerLate;
  const late = new Promise(resolve => { answerLate = resolve; });
  const page = pageWith({ ids: [ME], answers: [late, { body: { users: [{ id: ME }] } }] });
  await settle();

  page.goTo('/admin/tabs');
  answerLate({ status: 401 });
  await settle();
  page.goTo('/admin/users');
  await new Promise(resolve => setTimeout(resolve, 250));

  assert.equal(page.requests.length, 2);
  assert.match(page.cells[0].text, /All set/);
  assert.doesNotMatch(page.sourceElement.text, /Sign in/);
});

test('arriving in place at a plan or logbook page loads it, for its stricter policy', async () => {
  for (const path of ['/admin/plans', '/admin/logbook/7', '/admin/%70lans/1', '/%61dmin/logbook']) {
    const page = pageWith({ ids: [ME], answers: [] });
    await settle();

    page.goTo(path);

    assert.equal(page.reloads(), 1, path);
  }
});

test('a later 401 forgets what the earlier session could see', async () => {
  const page = pageWith({ ids: [ME], answers: [{ body: { users: [{ id: ME, locked: true, lastSignIn: '2026-12-01' }] } }, { status: 401 }] });
  await settle();
  const before = page.cells[0].text;

  page.addCell(ANN);
  page.elsewhere();
  await new Promise(resolve => setTimeout(resolve, 250));

  assert.match(before, /Locked/);
  assert.equal(page.cells[0].text, '');
  assert.equal(page.cells[0].title, undefined);
  assert.match(page.sourceElement.text, /Sign in to SHIP/);
});
test('signing in inside a card on the page fills in the list too', async () => {
  const page = pageWith({ ids: [ME], answers: [{ status: 401 }, { body: { users: [{ id: ME, locked: true }] } }] });
  await settle();
  page.card('badge');
  await settle();
  assert.equal(page.requests.length, 1);

  page.card('ready');
  await settle();
  assert.equal(page.requests.length, 2);
  assert.match(page.cells[0].text, /Locked/);

  page.card('ready');
  await settle();
  assert.equal(page.requests.length, 2);
});

// The three cases of the suite's contract C12 (dock-status-mfa-vectors.json).
test('an app without a second factor gets one warning, not one on every person', async () => {
  for (const [mfaAvailable, perPerson, overall] of [[true, true, false], [false, false, true], [undefined, true, false], ['no', true, false]]) {
    const users = [{ id: ME, mfaEnrolled: false }, { id: ANN, mfaEnrolled: false, locked: true }];
    const page = pageWith({ ids: [ME, ANN], answers: [{ body: { users, mfaAvailable } }], mfaFix: 'https://ship.example.test/settings/Authenticator' });
    await settle();

    const warnings = page.sourceElement.children.filter(child => child.className === 'hp-dock-status-mfa');
    const filters = page.sourceElement.children.find(child => child.className === 'hp-dock-status-filters');
    assert.equal(warnings.length, overall ? 1 : 0);
    assert.equal(/No MFA/.test(page.cells[0].text), perPerson);
    assert.match(page.cells[1].text, /Locked/);
    assert.equal(filters.children.find(button => button.textContent === 'No MFA').hidden, overall);
    if (overall) {
      assert.match(warnings[0].text, /SHIP doesn't offer a second factor.*Turn it on/);
      assert.match(warnings[0].title, /Authenticator app settings/);
      assert.equal(warnings[0].children.find(child => child.href).href, 'https://ship.example.test/settings/Authenticator');
    }
  }
});

test('the warning goes, and the filter comes back, once the app offers a second factor', async () => {
  const user = { id: ME, mfaEnrolled: false };
  const page = pageWith({ ids: [ME], answers: [{ body: { users: [user] } }, { body: { users: [{ id: ANN }], mfaAvailable: false } }, { body: { users: [user], mfaAvailable: true } }] });
  await settle();
  const button = name => page.sourceElement.children.find(child => child.className === 'hp-dock-status-filters').children.find(child => child.textContent === name);
  button('No MFA').listener();

  page.addCell(ANN);
  page.elsewhere();
  await new Promise(resolve => setTimeout(resolve, 250));
  assert.match(page.sourceElement.text, /doesn't offer a second factor/);
  assert.match(page.cells[0].text, /All set/);
  // The chosen filter went with the warning, so nobody is hidden by a button that isn't there.
  assert.equal(button('All').attributes['aria-pressed'], 'true');
  assert.equal(page.cells[1].row.hidden, false);

  page.goTo('/admin/tabs');
  page.goTo('/admin/users');
  await new Promise(resolve => setTimeout(resolve, 250));
  assert.doesNotMatch(page.sourceElement.text, /second factor/);
  assert.equal(button('No MFA').hidden, false);
  assert.match(page.cells[0].text, /No MFA/);
});

test('your own page says the app offers no second factor', async () => {
  const page = pageWith({ self: ME, answers: [{ body: { users: [{ id: ME, mfaEnrolled: false }], mfaAvailable: false } }] });
  await settle();

  assert.match(page.sourceElement.text, /A second factor can't be set up yet\./);
  assert.doesNotMatch(page.sourceElement.text, /No second factor yet/);
});
