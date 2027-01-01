// Node tests for js/account.js (run by DockHostScriptTests through `node --test`, with ACCOUNT_JS pointing at the script).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(process.env.ACCOUNT_JS, 'utf8');

// What the script makes of the same moment, 31 December 2026 23:30 UTC, for a reader in this time zone.
const shown = (timeZone, kind) => {
  const element = { dateTime: '2026-12-31T23:30:00Z', dataset: { hpLocal: kind }, textContent: 'as the server wrote it', title: '' };
  const Zoned = { DateTimeFormat: class extends Intl.DateTimeFormat { constructor(_, options) { super('en-US', { ...options, timeZone }); } } };
  const document = { querySelectorAll: () => [element], querySelector: () => null };
  vm.runInNewContext(source, { document, Intl: Zoned, Date, Number });
  return element;
};

test('a day is the reader\'s own day, without a time, and the tooltip has both', () => {
  const ahead = shown('Asia/Tokyo', 'day');
  assert.equal(ahead.textContent, 'Jan 1, 2027');
  assert.match(ahead.title, /January 1, 2027.*8:30/);

  const behind = shown('America/New_York', 'day');
  assert.equal(behind.textContent, 'Dec 31, 2026');
  assert.match(behind.title, /December 31, 2026.*6:30/);
});

test('the other times keep theirs', () => {
  assert.match(shown('UTC', 'text').textContent, /^Dec 31, 2026, 11:30/);
  assert.equal(shown('UTC', '').textContent, 'as the server wrote it');
});
