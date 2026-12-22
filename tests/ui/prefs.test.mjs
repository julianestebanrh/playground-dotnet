import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createPrefs } from '../../src/Playground.App/wwwroot/js/prefs.js';

const tick = () => new Promise((r) => setImmediate(r));

test('reads what the server saved and falls back for missing values', () => {
  const prefs = createPrefs({ 'pg.sidebarOpen': false }, async () => {});
  assert.equal(prefs.get('pg.sidebarOpen', true), false);
  assert.equal(prefs.get('pg.view', 'files'), 'files');
});

test('sends one request at a time, batching the changes made meanwhile', async () => {
  const sent = [];
  let release;
  const prefs = createPrefs({}, (patch) => { sent.push(patch); return new Promise((r) => { release = r; }); });
  prefs.set('pg.sidebarW', 300);
  prefs.set('pg.sidebarW', 310);
  prefs.set('pg.last', 'alpha');
  prefs.set('pg.sidebarW', 320);
  assert.equal(prefs.get('pg.sidebarW'), 320);
  assert.deepEqual(sent, [{ 'pg.sidebarW': 300 }]);
  release();
  await tick();
  assert.deepEqual(sent[1], { 'pg.sidebarW': 320, 'pg.last': 'alpha' });
});

test('skips unchanged values and keeps saving after a failed request', async () => {
  const sent = [];
  const prefs = createPrefs({ 'pg.theme': 'light' }, async (patch) => { sent.push(patch); throw new Error('offline'); });
  prefs.set('pg.theme', 'light');
  assert.equal(sent.length, 0);
  prefs.set('pg.theme', 'dark');
  await tick();
  prefs.set('pg.last', null);
  await tick();
  assert.deepEqual(sent, [{ 'pg.theme': 'dark' }, { 'pg.last': null }]);
});
