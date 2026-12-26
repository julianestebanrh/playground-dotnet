import { test } from 'node:test';
import assert from 'node:assert/strict';
import { register } from 'node:module';

const root = new URL('../../src/Playground.App/wwwroot/', import.meta.url);

// The UI imports its vendored libraries by site path (/lib/…), which only the server resolves.
register(`data:text/javascript,export const resolve = (s, context, next) => next(s.startsWith('/lib/') ? new URL('.' + s, '${root.href}').href : s, context);`);

// store.js reads this as it loads, whichever test imports it first.
globalThis.matchMedia = () => ({ matches: false });

test('a restored Databases view loads Docker without another click', async () => {
  const requested = [];
  globalThis.document = { getElementById: () => ({ textContent: JSON.stringify({ 'pg.view': 'dbs' }) }) };
  globalThis.fetch = async (path) => {
    requested.push(path);
    return new Response(JSON.stringify(path === '/api/docker/status' ? { running: false } : []));
  };

  const { boot } = await import(new URL('js/store.js', root));
  await boot();
  await new Promise((r) => setTimeout(r, 50));

  assert.ok(requested.includes('/api/docker/status'), `requested only ${requested.join(', ')}`);
});

test('one package install at a time: a second click waits for the first one to end', async () => {
  const posts = [];
  let finish;
  globalThis.fetch = async (path, init) => {
    if (init?.method !== 'POST') return new Response(JSON.stringify([]));
    posts.push(JSON.parse(init.body).id);
    await new Promise((r) => { finish = r; });
    return new Response(JSON.stringify({ packages: [], version: '1.0.0', restoreMs: 10 }));
  };
  const { S, addPackage } = await import(new URL('js/store.js', root));
  S.project = 'demo';

  const first = addPackage('Humanizer');
  const second = addPackage('Dapper');
  await new Promise((r) => setTimeout(r, 20));

  assert.deepEqual(posts, ['Humanizer']);
  assert.equal(S.pkgBusy, 'Humanizer');
  finish();
  await Promise.all([first, second]);
  assert.equal(S.pkgBusy, null);
});

test('a refused preference save is reported again once saving has worked in between', async () => {
  let refuse = true;
  globalThis.fetch = async () => (refuse ? new Response(JSON.stringify({ error: 'too large' }), { status: 413 }) : new Response(null, { status: 204 }));
  const { S } = await import(new URL('js/store.js', root));
  const { prefs } = await import(new URL('js/prefs.js', root));
  const warnings = () => S.toasts.filter((t) => t.message === 'Not saved for next time. too large').length;
  const save = async (value) => { prefs.set('pg.sql.demo', value); await new Promise((r) => setTimeout(r, 5)); };

  await save('one');
  await save('two');
  assert.equal(warnings(), 1); // said once while it keeps failing

  refuse = false;
  await save('three');
  refuse = true;
  await save('four');
  assert.equal(warnings(), 2);
});

test('a table click hands its query to the console once, so what is typed afterwards stays', async () => {
  const saved = [];
  globalThis.fetch = async (path, init) => {
    if (path === '/api/prefs') saved.push(init.body);
    return new Response('[]');
  };
  const { S, openSql, takeSql, startRun, endRun } = await import(new URL('js/store.js', root));
  S.project = 'p';

  openSql('sqlite:p', 'data.db', 'select 1');
  const { id } = S.tabs.at(-1);
  assert.equal(takeSql(id), 'select 1');
  assert.equal(takeSql(id), undefined); // the tab shows again: the draft wins

  openSql('sqlite:p', 'data.db', 'select 2'); // another click asks again
  assert.equal(takeSql(id), 'select 2');

  endRun(id, startRun(id, '/api/db/query'), { sets: [], ms: 1 });
  assert.deepEqual(S.tabs.find((t) => t.id === id).res, { sets: [], ms: 1 });
  openSql('sqlite:p', 'data.db'); // anything that saves the tabs
  await new Promise((r) => setTimeout(r, 50));
  assert.ok(saved.length > 0);
  assert.doesNotMatch(saved.join(), /"res"|"sql":/); // neither queries nor their rows are written to disk
});


test('an older SQL run never replaces the answer of a newer one', async () => {
  const { S, openSql, startRun, endRun } = await import(new URL('js/store.js', root));
  S.project = 'demo';
  S.tabs = [];
  openSql('sqlite:demo', 'data.db');
  const tab = () => S.tabs.find((t) => t.id === 'sql:sqlite:demo');

  const older = startRun('sql:sqlite:demo', '/api/db/query');
  const newer = startRun('sql:sqlite:demo', '/api/db/explain');
  endRun('sql:sqlite:demo', newer, { ms: 2 });
  endRun('sql:sqlite:demo', older, { ms: 1 });

  assert.deepEqual(tab().res, { ms: 2 });
  assert.equal(tab().busy, '');
});

test('a single-file package change saves what was typed, then takes the text the server wrote', async () => {
  const calls = [];
  let saves = true;
  globalThis.fetch = async (path, init) => {
    const method = init?.method || 'GET';
    if (method === 'PUT' && path.endsWith('/file')) {
      if (!saves) return new Response(JSON.stringify({ error: 'disk full' }), { status: 500 });
      calls.push(`save ${JSON.parse(init.body).content}`);
    }
    if (method === 'POST' && path.endsWith('/packages')) {
      calls.push(`add while busy with ${S.pkgBusy}`);
      return new Response(JSON.stringify({ packages: [], version: '1.0.0', restoreMs: 10 }));
    }
    return new Response('{}');
  };
  const { S, addPackage, registerBufferReader, registerBufferReloader } = await import(new URL('js/store.js', root));
  registerBufferReader(() => 'typed');
  registerBufferReloader(async (path) => { calls.push(`reload ${path}`); });
  Object.assign(S, { project: 'one', singleFile: true, dirty: { 'Program.cs': true }, pkgBusy: null });

  await addPackage('Humanizer');
  assert.deepEqual(calls, ['save typed', 'add while busy with Humanizer', 'reload Program.cs']);

  calls.length = 0;
  saves = false;
  S.dirty = { 'Program.cs': true };
  await addPackage('Dapper');
  assert.deepEqual(calls, []); // the server would rewrite a file without the typed text
  assert.equal(S.pkgBusy, null);
  S.singleFile = false;
});

test('Cmd+S runs the project only with "run on save" on, and only once the save worked', async () => {
  let calls = [];
  let saves = true;
  globalThis.window = {};
  globalThis.fetch = async (path, init) => {
    if (init?.method === 'PUT' && path.endsWith('/file')) {
      if (!saves) return new Response(JSON.stringify({ error: 'disk full' }), { status: 500 });
      calls.push('save');
    }
    if (path.endsWith('/run')) calls.push('run');
    return new Response(path.endsWith('/run') ? '' : '[]');
  };
  const { S, saveAndRun, setRunOnSave, registerBufferReader } = await import(new URL('js/store.js', root));
  registerBufferReader(() => 'typed');
  Object.assign(S, { project: 'one', singleFile: false, dirty: {}, pkgBusy: null });
  const press = async () => { calls = []; S.run.status = 'idle'; await saveAndRun('Program.cs'); return calls; };

  assert.equal(S.runOnSave, false); // off until the person turns it on
  assert.deepEqual(await press(), ['save']);

  setRunOnSave(true);
  assert.deepEqual(await press(), ['save', 'run']);

  saves = false;
  S.dirty = { 'Program.cs': true };
  assert.deepEqual(await press(), []); // it would run the text from before
  setRunOnSave(false);
});

test('Cmd+S during a package change does not put the old Program.cs back', async () => {
  const puts = [];
  globalThis.fetch = async (path, init) => {
    if (init?.method === 'PUT' && path.endsWith('/file')) puts.push(path);
    return new Response('{}');
  };
  const { S, saveFile, registerBufferReader } = await import(new URL('js/store.js', root));
  registerBufferReader(() => 'text from before the install');
  Object.assign(S, { project: 'one', singleFile: true, dirty: {}, pkgBusy: 'Humanizer' });

  await saveFile('Program.cs');

  assert.deepEqual(puts, []);
  Object.assign(S, { singleFile: false, pkgBusy: null });
});

test('Cmd+S does not run while a package change is still going', async () => {
  const calls = [];
  globalThis.fetch = async (path) => {
    if (path.endsWith('/run')) calls.push('run');
    return new Response(path.endsWith('/run') ? '' : '[]');
  };
  const { S, saveAndRun, setRunOnSave } = await import(new URL('js/store.js', root));
  Object.assign(S, { project: 'one', singleFile: true, dirty: {}, pkgBusy: 'Humanizer' });
  S.run.status = 'idle';
  setRunOnSave(true);

  await saveAndRun('Program.cs');

  assert.deepEqual(calls, []);
  setRunOnSave(false);
  Object.assign(S, { singleFile: false, pkgBusy: null });
});

test('a Program.cs that could not be reread after a package change is read again instead of saved', async () => {
  const puts = [];
  let runs = 0, readable = false, buffer = 'text from before the change';
  globalThis.fetch = async (path, init) => {
    if (init?.method === 'PUT' && path.endsWith('/file')) puts.push(JSON.parse(init.body).content);
    if (path.endsWith('/run')) runs++;
    if (path === '/api/projects/two') return new Response(JSON.stringify({ info: {}, files: [], packages: [] }));
    if (path.endsWith('/baseline')) return new Response('{}');
    return new Response(path.endsWith('/run') ? '' : '[]');
  };
  const { S, removePackage, saveFile, saveAndRun, setRunOnSave, openProject, isStale, registerBufferReader, registerBufferReloader } = await import(new URL('js/store.js', root));
  registerBufferReader(() => buffer);
  registerBufferReloader(async () => {
    if (!readable) throw new Error('the file is in use');
    buffer = 'text the server wrote';
  });
  Object.assign(S, { project: 'one', singleFile: true, dirty: {}, pkgBusy: null, toasts: [] });

  await removePackage('Humanizer');
  assert.ok(isStale('Program.cs'));
  assert.ok(S.toasts.some((t) => t.message.includes('the file is in use')));

  setRunOnSave(true);
  S.run.status = 'idle';
  await saveAndRun('Program.cs');
  setRunOnSave(false);
  assert.deepEqual(puts, []); // it would put the package back
  assert.equal(runs, 0); // what would run is not what the editor shows

  readable = true;
  await saveFile('Program.cs');
  assert.equal(buffer, 'text the server wrote');
  assert.ok(!isStale('Program.cs'));
  assert.deepEqual(puts, []);
  await saveFile('Program.cs');
  assert.deepEqual(puts, ['text the server wrote']);

  readable = false;
  await removePackage('Dapper');
  await openProject('two'); // the buffers go with the project
  assert.ok(!isStale('Program.cs'));
  S.singleFile = false;
});
