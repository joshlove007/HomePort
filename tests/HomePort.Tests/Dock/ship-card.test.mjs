// The window with SHIP's card (ship-card.js): what closes it. Run by DockHostScriptTests.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';

const source = readFileSync(process.env.SHIP_CARD_JS, 'utf8');
const { start } = await import(`data:text/javascript,${encodeURIComponent(source)}`);

// 100 to 700 across, 80 to 480 down.
const visit = () => {
  globalThis.window = {};
  globalThis.document = Object.assign(new EventTarget(), { hidden: false });
  const dialog = Object.assign(new EventTarget(), {
    open: true,
    closed: 0,
    close() { this.closed += 1; },
    getBoundingClientRect: () => ({ left: 100, right: 700, top: 80, bottom: 480 }),
  });
  const card = start(dialog, { invokeMethodAsync: async () => {} });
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
  return { dialog, card, press };
};

const [OUTSIDE, BELOW, PADDING, TEXT] = [[20, 200], [400, 600], [104, 200], [300, 200]];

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
