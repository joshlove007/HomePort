// The window with SHIP's card (ship-card.js): what closes it. Run by DockHostScriptTests.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';

const source = readFileSync(process.env.SHIP_CARD_JS, 'utf8');
const { start } = await import(`data:text/javascript,${encodeURIComponent(source)}`);

// 100 to 700 across, 80 to 480 down.
const visit = (open = true) => {
  globalThis.window = {};
  globalThis.document = Object.assign(new EventTarget(), { hidden: false });
  const dialog = Object.assign(new EventTarget(), {
    open,
    inert: false,
    closed: 0,
    showModal() {
      assert.equal(this.inert, false, 'inert, the browser would put the focus nowhere');
      this.open = true;
    },
    close() {
      this.open = false;
      this.closed += 1;
      this.dispatchEvent(new Event('close'));
    },
    getBoundingClientRect: () => ({ left: 100, right: 700, top: 80, bottom: 480 }),
  });
  const told = [];
  const card = start(dialog, { invokeMethodAsync: async (...call) => told.push(call) });
  const send = (type, x, y, target = dialog) => {
    const event = new Event(type);
    Object.defineProperties(event, { target: { value: target }, clientX: { value: x }, clientY: { value: y } });
    dialog.dispatchEvent(event);
  };
  // A press and a release; the browser gives the click the element both have in common.
  const press = (from, to, target) => {
    send('pointerdown', ...from, target);
    send('click', ...to);
  };
  return { dialog, card, press, told };
};

const [OUTSIDE, BELOW, PADDING, TEXT] = [[20, 200], [400, 600], [104, 200], [300, 200]];

test('the window is inert whenever it is closed, however it closed', () => {
  const { dialog, card, press } = visit(false);
  assert.equal(dialog.inert, true);
  card.show();
  assert.equal(dialog.inert, false);
  card.close();
  assert.equal(dialog.inert, true);
  card.show();
  press(OUTSIDE, OUTSIDE);
  assert.equal(dialog.inert, true);
  card.stop();
});

test('the page hears which one closed, and nothing when the next one is open already', () => {
  const { dialog, card, told } = visit(false);
  card.show(1);
  card.close();
  card.show(2);
  assert.deepEqual(told, [['ClosedAsync', 1]]);
  // The browser says so a moment after it closed.
  dialog.open = false;
  card.show(3);
  dialog.dispatchEvent(new Event('close'));
  assert.equal(dialog.inert, false);
  assert.equal(told.length, 1);
  card.show(4);
  card.close();
  assert.deepEqual(told[1], ['ClosedAsync', 4]);
  card.stop();
});

test('a click beside the window closes it', () => {
  for (const at of [OUTSIDE, BELOW]) {
    const { dialog, card, press } = visit();
    press(at, at);
    card.stop();
    assert.equal(dialog.closed, 1);
  }
});

test('a click in the window\'s own padding doesn\'t', () => {
  const { dialog, card, press } = visit();
  press(PADDING, PADDING);
  card.stop();
  assert.equal(dialog.closed, 0);
});

test('marking text that ends or begins beside the window doesn\'t', () => {
  const { dialog, card, press } = visit();
  press(TEXT, OUTSIDE, {});
  press(PADDING, OUTSIDE);
  press(OUTSIDE, TEXT);
  press(OUTSIDE, PADDING);
  card.stop();
  assert.equal(dialog.closed, 0);
});
