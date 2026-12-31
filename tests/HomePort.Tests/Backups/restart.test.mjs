// Node tests for js/restart.js (run by DockHostScriptTests through `node --test`, with RESTART_JS pointing at the script):
// when the page that waits for a restart says HomePort is back.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const source = readFileSync(process.env.RESTART_JS, 'utf8');
const { watch, patience } = await import('data:text/javascript,' + encodeURIComponent(source));

// Runs it with one answer per question and a clock that only moves while it sleeps.
const run = async answers => {
  let time = 0;
  const shown = [];
  const queue = [...answers];
  await watch({
    ask: async () => queue.shift(),
    instance: 'old',
    show: state => shown.at(-1)?.state !== state && shown.push({ state, time }),
    sleep: async length => { time += length; },
    now: () => time,
  });
  return shown;
};

test('the old process still answering is never taken for the new one', async () => {
  const shown = await run(['old', 'old', null, null, 'new']);
  assert.deepEqual(shown.map(s => s.state), ['stopping', 'starting', 'back']);
});

test('a restart too quick to notice still counts', async () => {
  assert.deepEqual((await run(['new'])).map(s => s.state), ['back']);
});

test('after two minutes it says what to check, keeps looking and still notices when HomePort is there', async () => {
  const shown = await run(['old', ...Array(80).fill(null), 'new']);
  assert.deepEqual(shown.map(s => s.state), ['stopping', 'starting', 'late', 'back']);
  assert.equal(shown[2].time, patience);
});

test('a HomePort that never stops is said to be held up, not gone', async () => {
  const shown = await run([...Array(70).fill('old'), null, 'new']);
  assert.deepEqual(shown.map(s => s.state), ['stopping', 'held', 'late', 'back']);
});
