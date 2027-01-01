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
  let finish;
  globalThis.fetch = async (path, init) => {
    if (init?.method === 'PUT' && path.endsWith('/file')) puts.push(path);
    if (init?.method === 'DELETE') await new Promise((r) => { finish = r; });
    return new Response('[]');
  };
  const { S, removePackage, saveFile, registerBufferReader, registerBufferReloader } = await import(new URL('js/store.js', root));
  registerBufferReader(() => 'text from before the change');
  registerBufferReloader(async () => {});
  Object.assign(S, { project: 'one', singleFile: true, dirty: {}, pkgBusy: null });

  const removal = removePackage('Humanizer');
  await new Promise((r) => setTimeout(r, 10));
  await saveFile('Program.cs');

  assert.deepEqual(puts, []);
  finish();
  await removal;
  S.singleFile = false;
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
  S.dirty = { 'Program.cs': true };
  await saveFile('Program.cs');
  assert.equal(buffer, 'text the server wrote');
  assert.deepEqual(S.dirty, {}); // nothing left to save: it is what the server has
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

/** A normal project with the given buffers open, whose server answers log what happens to them. */
async function normalProject(buffers) {
  const calls = [];
  let finish = () => {};
  const server = { calls, hold: false, finish: () => finish() };
  globalThis.fetch = async (path, init) => {
    const method = init?.method || 'GET';
    if (method === 'PUT' && path.endsWith('/file')) calls.push(`save ${JSON.parse(init.body).path}`);
    if (method === 'DELETE' || (method === 'PUT' && path.endsWith('/settings'))) {
      calls.push('change');
      if (server.hold) await new Promise((r) => { finish = r; });
    }
    return new Response('[]');
  };
  const store = await import(new URL('js/store.js', root));
  store.registerBufferReader((path) => buffers[path] ?? null);
  store.registerBufferReloader(async (path) => { calls.push(`reload ${path}`); });
  Object.assign(store.S, { project: 'classic', singleFile: false, dirty: {}, stale: [], pkgBusy: null, info: {} });
  return { ...store, server };
}

test('a package change in a normal project keeps app.csproj and the editor the same', async () => {
  const { S, removePackage, saveFile, server } = await normalProject({ 'app.csproj': 'typed' });
  S.dirty = { 'app.csproj': true };
  server.hold = true;

  const removal = removePackage('Humanizer');
  await new Promise((r) => setTimeout(r, 10));
  await saveFile('app.csproj'); // nothing new in it: it would put the package back
  server.finish();
  await removal;

  assert.deepEqual(server.calls, ['save app.csproj', 'change', 'reload app.csproj']);
});

test('an SDK switch keeps app.csproj, global.json and the editor the same', async () => {
  const { S, setSdk, saveFile, server } = await normalProject({ 'app.csproj': 'typed', 'global.json': '{}' });
  S.dirty = { 'global.json': true };
  server.hold = true;

  const change = setSdk('11.0.100');
  await new Promise((r) => setTimeout(r, 10));
  await saveFile('app.csproj'); // they would put the old SDK back
  await saveFile('global.json');
  server.finish();
  await change;

  assert.deepEqual(server.calls, ['save global.json', 'change', 'reload app.csproj', 'reload global.json']);
  await saveFile('app.csproj'); // unlocked again
  assert.equal(server.calls.at(-1), 'save app.csproj');
});

test('an SDK switch in a single-file project leaves Program.cs writable', async () => {
  const { S, setSdk, saveFile, server } = await normalProject({ 'Program.cs': 'typed' });
  S.singleFile = true;
  server.hold = true;

  const change = setSdk('11.0.100');
  await new Promise((r) => setTimeout(r, 10));
  await saveFile('Program.cs');
  server.finish();
  await change;

  assert.deepEqual(server.calls, ['change', 'save Program.cs', 'reload global.json']);
  S.singleFile = false;
});

test('a refused SDK switch does not say the project now targets it', async () => {
  const { S, setSdk } = await normalProject({});
  globalThis.fetch = async () => new Response(JSON.stringify({ error: 'needs .NET 10' }), { status: 400 });
  S.toasts = [];

  await setSdk('9.0.100');

  assert.deepEqual(S.toasts.map((t) => t.message), ['needs .NET 10']);
});

test('a package typed into app.csproj shows up in the panel, and half typed XML says nothing', async () => {
  const dapper = [{ id: 'Dapper', version: '2.1.35' }];
  let broken = false;
  const { S, saveFile } = await normalProject({ 'app.csproj': 'typed' });
  globalThis.fetch = async (path, init) => {
    if (init?.method === 'PUT') return new Response(null, { status: 204 });
    if (path !== '/api/projects/classic') return new Response('[]');
    return new Response(JSON.stringify(broken ? { info: {}, files: [], packages: [], problem: 'app.csproj cannot be read' } : { info: {}, files: [], packages: dapper }));
  };
  const save = async () => { await saveFile('app.csproj'); await new Promise((r) => setTimeout(r, 10)); };
  Object.assign(S, { packages: [], toasts: [] });

  await save();
  assert.deepEqual(S.packages, dapper);

  broken = true;
  await save();
  assert.equal(S.problem, 'app.csproj cannot be read'); // the Packages panel shows it
  assert.deepEqual(S.toasts, []);

  broken = false;
  await save();
  assert.equal(S.problem, null);
  assert.deepEqual(S.packages, dapper);
});

test('app.csproj stays read-only until every change to it is over', async () => {
  const { S, removePackage, setSdk, saveFile, server } = await normalProject({ 'app.csproj': 'typed' });
  let finishRemoval;
  const answer = globalThis.fetch;
  globalThis.fetch = async (path, init) => {
    if (init?.method === 'DELETE') await new Promise((r) => { finishRemoval = r; });
    return answer(path, init);
  };

  const removal = removePackage('Humanizer');
  await new Promise((r) => setTimeout(r, 10));
  await setSdk('11.0.100'); // ends first
  server.calls.length = 0;
  await saveFile('app.csproj');

  assert.deepEqual(server.calls, []);
  finishRemoval();
  await removal;
  assert.deepEqual(S.locked, []);
});

test('text typed while a save is in flight is still saved before a change', async () => {
  let buffer = 'typed', finishSave;
  const sent = [];
  const { S, saveFile, removePackage, registerBufferReader } = await normalProject({});
  registerBufferReader(() => buffer);
  const answer = globalThis.fetch;
  globalThis.fetch = async (path, init) => {
    if (init?.method === 'PUT' && path.endsWith('/file')) {
      sent.push(JSON.parse(init.body).content);
      if (sent.length === 1) await new Promise((r) => { finishSave = r; });
    }
    return answer(path, init);
  };
  S.dirty = { 'app.csproj': true };

  const saving = saveFile('app.csproj');
  buffer = 'typed, and more';
  finishSave();
  await saving;
  await removePackage('Humanizer');

  assert.deepEqual(sent, ['typed', 'typed, and more']);
});

test('an SDK switch goes to the project it was asked for, even if another opens meanwhile', async () => {
  const switched = [];
  let finishSave;
  const { S, setSdk } = await normalProject({ 'global.json': '{}' });
  const answer = globalThis.fetch;
  globalThis.fetch = async (path, init) => {
    if (init?.method === 'PUT' && path.endsWith('/file')) await new Promise((r) => { finishSave = r; });
    if (path.endsWith('/settings')) switched.push(path);
    return answer(path, init);
  };
  S.dirty = { 'global.json': true };

  const change = setSdk('11.0.100');
  await new Promise((r) => setTimeout(r, 10));
  Object.assign(S, { project: 'other', dirty: {} });
  finishSave();
  await change;

  assert.deepEqual(switched, ['/api/projects/classic/settings']);
});

test('a change in one project leaves the files of another writable', async () => {
  const { S, removePackage, saveFile, isLocked, server } = await normalProject({ 'app.csproj': 'typed' });
  server.hold = true;

  const removal = removePackage('Humanizer');
  await new Promise((r) => setTimeout(r, 10));
  S.project = 'other';
  assert.ok(!isLocked('app.csproj'));
  await saveFile('app.csproj');
  S.project = 'classic';
  assert.ok(isLocked('app.csproj'));

  server.finish();
  await removal;
  assert.deepEqual(server.calls, ['change', 'save app.csproj', 'reload app.csproj']);
});

test('a package typed just before a change that fails still shows up in the panel', async () => {
  const dapper = [{ id: 'Dapper', version: '2.1.35' }];
  const { S, removePackage } = await normalProject({ 'app.csproj': 'typed' });
  globalThis.fetch = async (path, init) => {
    if (init?.method === 'PUT') return new Response(null, { status: 204 });
    if (init?.method === 'DELETE') return new Response(JSON.stringify({ error: 'Package not referenced.' }), { status: 404 });
    return new Response(JSON.stringify({ info: {}, files: [], packages: dapper }));
  };
  Object.assign(S, { packages: [], dirty: { 'app.csproj': true } });

  await removePackage('Humanizer');
  await new Promise((r) => setTimeout(r, 10));

  assert.deepEqual(S.packages, dapper);
});

test('closing a tab or changing packages again never saves a buffer that could not be reread', async () => {
  const { S, removePackage, closeTab, registerBufferReloader, server } = await normalProject({ 'app.csproj': 'old' });
  registerBufferReloader(async () => { throw new Error('in use'); });
  await removePackage('Humanizer');
  server.calls.length = 0;
  S.tabs = [{ kind: 'file', id: 'file:app.csproj', path: 'app.csproj' }];

  await removePackage('Dapper');
  await closeTab('file:app.csproj');

  assert.deepEqual(server.calls, ['change']);
  assert.deepEqual(S.stale, ['app.csproj']);
});

test('a package change is not sent when the typed text cannot be saved, and the file is writable again', async () => {
  const { S, removePackage, isLocked, server } = await normalProject({ 'app.csproj': 'typed' });
  const answer = globalThis.fetch;
  globalThis.fetch = async (path, init) => {
    if (init?.method === 'PUT') return new Response(JSON.stringify({ error: 'disk full' }), { status: 500 });
    return answer(path, init);
  };
  S.dirty = { 'app.csproj': true };

  await removePackage('Humanizer');

  assert.deepEqual(server.calls, []);
  assert.ok(!isLocked('app.csproj'));
  assert.equal(S.pkgBusy, null);
});

test('opening a project with a problem says it, and another project starts without it', async () => {
  globalThis.fetch = async (path) => {
    if (path.endsWith('/baseline')) return new Response('{}');
    if (path === '/api/projects/broken') return new Response(JSON.stringify({ info: {}, files: [], packages: [], problem: 'app.csproj cannot be read' }));
    if (path === '/api/projects/fine') return new Response(JSON.stringify({ info: {}, files: [], packages: [], problem: null }));
    return new Response('[]');
  };
  const { S, openProject } = await import(new URL('js/store.js', root));
  S.toasts = [];

  await openProject('broken');
  assert.equal(S.project, 'broken');
  assert.equal(S.problem, 'app.csproj cannot be read');
  assert.deepEqual(S.toasts.map((t) => t.message), ['app.csproj cannot be read']);

  await openProject('fine');
  assert.equal(S.problem, null);
});

test('Refresh in the Databases view asks the open table lists to load again', async () => {
  const requested = [];
  globalThis.fetch = async (path) => {
    requested.push(path);
    return new Response(JSON.stringify(path === '/api/docker/status' ? { running: false } : []));
  };
  const { S, reloadDatabases } = await import(new URL('js/store.js', root));
  const before = S.schemaRev;

  await reloadDatabases();
  assert.notEqual(S.schemaRev, before);
  assert.ok(requested.includes('/api/db/connections') && requested.includes('/api/docker/status'), `requested only ${requested.join(', ')}`);
});

test('the database shown as Pg.Connection() is the one the program gets', async () => {
  const { defaultConnection } = await import(new URL('js/store.js', root));
  const templates = [{ id: 'mysql', db: 'mysql' }, { id: 'efsqlite', db: 'sqlite' }, { id: 'hello', db: null }];
  const connections = [{ id: 'mssql', provider: 'sqlserver' }, { id: 'my', provider: 'mysql' }, { id: 'my-2', provider: 'mysql' }];
  const of = (template, linked) => defaultConnection({ template, connections: linked }, connections, templates);

  assert.equal(of('mysql', ['mssql', 'my-2', 'my']), 'my-2');
  assert.equal(of('mysql', ['mssql']), undefined);
  assert.equal(of('hello', ['removed', 'mssql', 'my']), 'mssql');
  assert.equal(of('efsqlite', ['mssql', 'my']), 'mssql');
});
