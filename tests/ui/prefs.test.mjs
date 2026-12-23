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

test('delayed changes go out together once per delay, or at once when flushed', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const sent = [];
  const prefs = createPrefs({}, async (patch) => { sent.push(patch); });
  prefs.set('pg.sql.a', 's', 500);
  t.mock.timers.tick(300);
  prefs.set('pg.sql.a', 'se', 500); // typing on does not push the write further away
  assert.equal(prefs.get('pg.sql.a'), 'se');
  assert.equal(sent.length, 0);
  t.mock.timers.tick(200);
  await tick();
  assert.deepEqual(sent, [{ 'pg.sql.a': 'se' }]);

  prefs.set('pg.sql.a', 'sel', 500);
  prefs.flush();
  await tick();
  assert.deepEqual(sent[1], { 'pg.sql.a': 'sel' });

  prefs.set('pg.sql.a', 'sele', 500);
  prefs.set('pg.theme', 'dark'); // an immediate change takes the waiting ones with it
  await tick();
  assert.deepEqual(sent[2], { 'pg.sql.a': 'sele', 'pg.theme': 'dark' });
  t.mock.timers.tick(1000);
  await tick();
  assert.equal(sent.length, 3);
});

test('a change delayed while a request is in flight waits for its own delay', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const sent = [];
  let release;
  const prefs = createPrefs({}, (patch) => { sent.push(patch); return new Promise((r) => { release = r; }); });
  prefs.set('pg.theme', 'dark');
  prefs.set('pg.sql.a', 's', 500);
  release();
  await tick();
  assert.equal(sent.length, 1);
  t.mock.timers.tick(500);
  await tick();
  assert.deepEqual(sent[1], { 'pg.sql.a': 's' });
});

test('reports a refused save', async () => {
  const errors = [];
  const prefs = createPrefs({}, async () => { throw new Error('too large'); });
  prefs.onError((e) => errors.push(e.message));
  prefs.set('pg.theme', 'dark');
  await tick();
  assert.deepEqual(errors, ['too large']);
});
