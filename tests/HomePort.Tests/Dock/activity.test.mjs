// Node tests for js/activity.js (run by DockHostScriptTests through `node --test`, with ACTIVITY_JS pointing at the script):
// only what a person does is passed on, never a page that's just open.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(process.env.ACTIVITY_JS, 'utf8');

// A page with a clock that only moves when told.
const open = (answer = () => ({ status: 204, ok: true })) => {
  let time = 0;
  let timers = [];
  const listeners = new Map();
  const sent = [];
  vm.runInContext(source, vm.createContext({
    window: {
      addEventListener: (type, listener) => listeners.set(type, listener),
      removeEventListener: type => listeners.delete(type),
    },
    performance: { now: () => time },
    setTimeout: (run, wait) => { const timer = { run, at: time + wait }; timers.push(timer); return timer; },
    clearTimeout: timer => { timers = timers.filter(t => t !== timer); },
    fetch: async (url, options) => { sent.push({ at: time, url, options, ago: JSON.parse(options.body).ago }); return answer(sent.length); },
  }));
  const settle = () => new Promise(resolve => setImmediate(resolve));
  return {
    sent,
    listeners,
    fire: async (type, event = {}) => { listeners.get(type)?.({ type, isTrusted: true, detail: 0, ...event }); await settle(); },
    pass: async seconds => {
      const until = time + seconds * 1000;
      for (;;) {
        const next = timers.filter(t => t.at <= until).sort((a, b) => a.at - b.at)[0];
        if (!next) break;
        timers = timers.filter(t => t !== next);
        time = next.at;
        next.run();
        await settle();
      }
      time = until;
    },
  };
};

test('a page left open for an hour says nothing, whatever scripts do on it', async () => {
  const page = open();
  for (let minute = 0; minute < 60; minute++) {
    await page.pass(60);
    await page.fire('click', { isTrusted: false });
    await page.fire('pagehide');
  }
  assert.equal(page.sent.length, 0);
});

test('one click is one report, by mouse, touch or keyboard, also when held', async () => {
  for (const [press, click] of [['pointerdown', { detail: 1 }], ['keydown', {}]]) {
    for (const held of [0, 5]) {
      const page = open();
      await page.fire(press);
      for (let second = 0; second < held; second++) {
        await page.pass(1);
        await page.fire('keydown', { repeat: true });
      }
      await page.fire('click', click);
      await page.pass(3600);
      assert.deepEqual(page.sent.map(s => [s.at, s.ago]), [[0, 0]], `${press}, held ${held}`);
    }
  }
});

test('one press of Enter or the space bar is one report with its own time, held down as well', async () => {
  // How long it's held, and when the computer starts repeating the key: many never do, for people who ask for that.
  for (const held of [0, 0.5, 1.5, 20, 200]) {
    for (const repeats of [0.5, 2, Infinity]) {
      for (const key of ['Enter', ' ']) {
        const page = open();
        const click = () => page.fire('click');
        await page.fire('keydown', { key });
        if (key === 'Enter') await click();
        for (let after = 0.5; after <= held; after += 0.5) {
          await page.pass(0.5);
          if (after >= repeats) {
            await page.fire('keydown', { key, repeat: true });
            if (key === 'Enter') await click();
          }
        }
        await page.fire('keyup', { key });
        if (key === ' ') await click();
        await page.pass(3600);
        assert.deepEqual(page.sent.map(s => [s.at, s.ago]), [[0, 0]], `${key === ' ' ? 'space' : key}, held ${held}, repeats after ${repeats}`);
        await page.fire('keydown', { key });
        assert.equal(page.sent.length, 2, 'the next press counts');
      }
    }
  }
});

test('a click without a press, as a screen reader makes one, counts', async () => {
  const page = open();
  await page.fire('click');
  assert.equal(page.sent.length, 1);
  assert.equal(page.sent[0].url, '/api/activity');
  assert.equal(page.sent[0].ago, 0);
  assert.equal(page.sent[0].options.keepalive, true);
});

test('more clicks go together, with when the last one was, and then it is quiet again', async () => {
  const page = open();
  await page.fire('click');
  await page.pass(5);
  await page.fire('keydown');
  await page.pass(3600);
  assert.deepEqual(page.sent.map(s => [s.at, s.ago]), [[0, 0], [15000, 10]]);
});

test('a click that leaves the page is not lost', async () => {
  const page = open();
  await page.fire('click');
  await page.pass(3);
  await page.fire('click');
  await page.fire('pagehide');
  assert.equal(page.sent.length, 2);
  await page.pass(60);
  assert.equal(page.sent.length, 2);
});

test('a key held down counts once', async () => {
  const page = open();
  await page.fire('keydown');
  await page.pass(20);
  await page.fire('keydown', { repeat: true });
  assert.equal(page.sent.length, 1);
});

test('somebody who did not sign in with single sign-on is left alone', async () => {
  const page = open(() => ({ status: 200, ok: true }));
  await page.fire('click');
  await page.pass(60);
  await page.fire('click');
  assert.equal(page.sent.length, 1);
  assert.equal(page.listeners.size, 0);
});

test('what waits when a report fails waits the minute too', async () => {
  for (const answer of [() => { throw new Error('offline'); }, () => ({ status: 503, ok: false })]) {
    let fail;
    const page = open(n => n === 1 ? new Promise((resolve, reject) => { fail = () => { try { resolve(answer()); } catch (error) { reject(error); } }; }) : { status: 204, ok: true });
    await page.fire('keydown');
    await page.pass(5);
    await page.fire('keydown');
    await page.pass(5);
    fail();
    await page.pass(0);
    await new Promise(resolve => setImmediate(resolve));
    await page.pass(3600);
    assert.deepEqual(page.sent.map(s => [s.at, s.ago]), [[0, 0], [60000, 55]]);
  }
});

test('after trouble it waits a minute', async () => {
  const page = open(n => { if (n === 1) throw new Error('offline'); return { status: 204, ok: true }; });
  await page.fire('click');
  await page.pass(30);
  await page.fire('click');
  assert.equal(page.sent.length, 1);
  await page.pass(60);
  assert.deepEqual(page.sent.map(s => s.at), [0, 60000]);
});
