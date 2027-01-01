// Global state + actions. The state object is mutated in place and subscribers re-render on a short timer,
// so thousands of streamed run events cost one render per ~16 ms.
import { useState, useEffect, useRef } from './ui.js';
import { api, enc } from './api.js';
import { prefs } from './prefs.js';

export function freshRun() {
  return { status: 'idle', phases: {}, meta: null, out: [], diags: [], env: null, benches: [], times: [], tables: [], sqls: [], proc: null, done: null, startedAt: 0, userTab: false, seq: 0, earlier: [] };
}

export const S = {
  ready: false, error: null,
  platform: 'mac', desktop: false, home: '', os: '', cores: 0, sdks: [], defaultSdk: null, templates: [], projects: [],
  project: null, info: null, files: [], packages: [], singleFile: false,
  problem: null, // why the project file cannot be read
  locked: [], stale: [], // open buffers the server is rewriting, and those it rewrote that could not be read again
  tabs: [], active: null, dirty: {},
  view: prefs.get('pg.view', 'files'), sidebarOpen: prefs.get('pg.sidebarOpen', true),
  sidebarW: prefs.get('pg.sidebarW', 300), bottomH: prefs.get('pg.bottomH', 320),
  bottom: 'output', bottomState: 'open',
  run: freshRun(), history: [], baseline: null,
  runOnSave: prefs.get('pg.runOnSave', false),
  theme: prefs.get('pg.theme', matchMedia('(prefers-color-scheme: light)').matches ? 'light' : 'dark'),
  dialog: null, palette: false, toasts: [],
  connections: [], docker: null, containers: [], dockerKinds: [],
  schemaRev: 0, // bumped to make the open table lists load again
};

const subs = new Set();
let timer = null;
let version = 0; // bumped on every change so late subscribers can catch up
export function notify() {
  version++;
  if (timer) return;
  timer = setTimeout(() => { timer = null; subs.forEach((f) => f()); }, 16);
}
export function set(patch) { Object.assign(S, patch); notify(); }
export function useStore() {
  const [, force] = useState(0);
  const seen = useRef(version);
  seen.current = version;
  useEffect(() => {
    const f = () => force((n) => n + 1);
    subs.add(f);
    if (seen.current !== version) f(); // a change landed between first render and subscription
    return () => subs.delete(f);
  }, []);
  return S;
}

// ───────────── helpers ─────────────
export function toast(message, kind = 'info', ms = 4200) {
  const t = { id: Math.random().toString(36).slice(2), message, kind };
  S.toasts = [...S.toasts, t];
  notify();
  setTimeout(() => { S.toasts = S.toasts.filter((x) => x.id !== t.id); notify(); }, kind === 'err' ? ms + 3000 : ms);
}
const fail = (e) => toast(e.message || String(e), 'err');

// Said once until a save works again: the same draft would otherwise fail on every pause in typing.
let saveWarned = false;
prefs.onSaved(() => { saveWarned = false; });
prefs.onError((e) => {
  if (saveWarned) return;
  saveWarned = true;
  toast(`Not saved for next time. ${e.message}`, 'err');
});

export const confirmDialog = (opts) => new Promise((resolve) => set({ dialog: { type: 'confirm', ...opts, resolve } }));
export const promptDialog = (opts) => new Promise((resolve) => set({ dialog: { type: 'prompt', ...opts, resolve } }));
export function closeDialog(result) {
  const d = S.dialog;
  set({ dialog: null });
  if (d?.resolve) d.resolve(result);
}

export function applyTheme(theme = S.theme) {
  document.documentElement.setAttribute('data-theme', theme);
  window.__pgMonacoTheme?.(theme);
}
// Only an explicit choice is saved: until then the app keeps following the system theme.
export function toggleTheme() { set({ theme: S.theme === 'dark' ? 'light' : 'dark' }); prefs.set('pg.theme', S.theme); applyTheme(); }

export function setView(view) {
  if (S.view === view && S.sidebarOpen) { set({ sidebarOpen: false }); prefs.set('pg.sidebarOpen', false); return; }
  set({ view, sidebarOpen: true });
  prefs.set('pg.view', view); prefs.set('pg.sidebarOpen', true);
  if (view === 'dbs') refreshDatabases();
  if (view === 'sdks') refreshSdks();
}
export function setSidebarW(w) { S.sidebarW = w; prefs.set('pg.sidebarW', w); notify(); }
export function setBottomH(h) { S.bottomH = h; prefs.set('pg.bottomH', h); notify(); }
export function setBottom(tab, user = true) {
  S.bottom = tab;
  if (user) S.run.userTab = true;
  if (S.bottomState === 'closed') S.bottomState = 'open';
  notify();
}

// ───────────── boot ─────────────
export async function boot() {
  try {
    const [state, templates, projects] = await Promise.all([api.get('/api/state'), api.get('/api/templates'), api.get('/api/projects')]);
    set({ ready: true, platform: state.platform, desktop: state.desktop, home: state.home, os: state.os, cores: state.cores, sdks: state.sdks, defaultSdk: state.defaultSdk, templates, projects });
    const last = prefs.get('pg.last', null);
    const target = projects.find((p) => p.name === last) || projects[0];
    if (target) await openProject(target.name);
    if (S.view === 'dbs') refreshDatabases(); // a restored view gets no click to load it
  } catch (e) {
    set({ ready: true, error: e.message });
  }
}

export async function refreshProjects() { set({ projects: await api.get('/api/projects') }); }

export async function openProject(name) {
  try {
    const [p, history, { baseline }] = await Promise.all([api.get(`/api/projects/${enc(name)}`), api.get(`/api/projects/${enc(name)}/history`),
      api.get(`/api/projects/${enc(name)}/baseline`)]);
    const saved = prefs.get(`pg.tabs.${name}`, null);
    const paths = new Set(p.files.map((f) => f.path));
    let tabs = (saved?.tabs || []).filter((t) => t.kind === 'sql' || paths.has(t.path));
    if (!tabs.some((t) => t.kind === 'file')) {
      const first = p.files.find((f) => f.path === 'Program.cs') || p.files.find((f) => f.path.endsWith('.cs')) || p.files[0];
      if (first) tabs = [{ kind: 'file', id: 'file:' + first.path, path: first.path }, ...tabs];
    }
    const active = tabs.find((t) => t.id === saved?.active)?.id || tabs[0]?.id || null;
    prefs.set('pg.last', name);
    set({ project: name, info: p.info, files: p.files, packages: p.packages, problem: p.problem || null, singleFile: !!p.singleFile, stale: name === S.project ? S.stale : [], tabs, active, dirty: {}, run: freshRun(), history, baseline });
    persistTabs();
    refreshConnections();
    if (p.problem) toast(p.problem, 'err');
  } catch (e) { fail(e); }
}

// A SQL tab's `sql` runs as soon as the tab shows, so it is not saved: reopening the app must not run queries.
// Its text is restored from the draft the console keeps.
function persistTabs() { if (S.project) prefs.set(`pg.tabs.${S.project}`, { tabs: S.tabs.map(({ sql, nonce, res, busy, run, ...tab }) => tab), active: S.active }); }

export async function reloadProject() {
  const project = S.project;
  if (!project) return;
  const p = await api.get(`/api/projects/${enc(project)}`);
  if (S.project !== project) return; // answered after moving on
  set({ info: p.info, files: p.files, packages: p.packages, problem: p.problem || null, singleFile: !!p.singleFile });
}

export async function createProject({ name, template, sdk }) {
  try {
    const info = await api.post('/api/projects', { name, template, sdk });
    await refreshProjects();
    await openProject(info.name);
    toast(`Created “${info.name}”`, 'ok');
    return info;
  } catch (e) { fail(e); }
}

export async function deleteProject(name) {
  const ok = await confirmDialog({ title: `Delete “${name}”?`, body: 'The project folder and all its files will be permanently deleted from disk. This cannot be undone.', confirm: 'Delete permanently', danger: true });
  if (!ok) return;
  try {
    await api.del(`/api/projects/${enc(name)}`);
    prefs.set(`pg.tabs.${name}`, null);
    await refreshProjects();
    if (S.project === name) {
      prefs.set('pg.last', null);
      set({ project: null, info: null, files: [], packages: [], problem: null, singleFile: false, tabs: [], active: null, run: freshRun(), history: [] });
      if (S.projects[0]) await openProject(S.projects[0].name);
    }
    toast(`Deleted “${name}”`);
  } catch (e) { fail(e); }
}

export async function renameProject(name) {
  const to = await promptDialog({ title: 'Rename project', label: 'Project name', value: name, confirm: 'Rename' });
  if (!to || to === name) return;
  try {
    await api.post(`/api/projects/${enc(name)}/rename`, { to });
    await refreshProjects();
    if (S.project === name) await openProject(to);
  } catch (e) { fail(e); }
}

export async function duplicateProject(name) {
  try { const info = await api.post(`/api/projects/${enc(name)}/duplicate`); await refreshProjects(); await openProject(info.name); toast(`Duplicated as “${info.name}”`, 'ok'); } catch (e) { fail(e); }
}

export async function exportProject(name) {
  try {
    const r = await api.post(`/api/projects/${enc(name)}/export`);
    if (!r.cancelled) toast(`Exported to ${r.path}`, 'ok');
  } catch (e) { fail(e); }
}

export async function importProject() {
  const warning = 'Opening a project restores it and runs its build settings, so only import zips you trust.';
  let path = null;
  if (S.desktop) {
    if (!(await confirmDialog({ title: 'Import a project', body: warning, confirm: 'Choose zip…' }))) return;
  } else {
    path = await promptDialog({ title: 'Import a project', label: `Path of the exported .zip. ${warning}`, confirm: 'Import' });
    if (!path) return;
  }
  try {
    const r = await api.post('/api/projects/import', { path });
    if (r.cancelled) return;
    await refreshProjects();
    await openProject(r.name);
    toast(`Imported as “${r.name}”`, 'ok');
  } catch (e) { fail(e); }
}

export async function revealProject(name = S.project) { try { await api.post('/api/reveal', { project: name ?? null }); } catch (e) { fail(e); } }

export async function cleanProject() {
  try { await api.post(`/api/projects/${enc(S.project)}/clean`); toast('Build cache cleared', 'ok'); } catch (e) { fail(e); }
}

// ───────────── settings ─────────────
export async function updateSettings(patch, project = S.project) {
  if (!project) return;
  try {
    const info = await api.put(`/api/projects/${enc(project)}/settings`, patch);
    if (S.project === project) set({ info });
    refreshProjects();
    return info;
  } catch (e) { fail(e); }
}
export const setConfig = (config) => updateSettings({ config });
export async function setSdk(version) {
  let info;
  await rewriting(S.singleFile ? ['global.json'] : [PROJECT_FILE, 'global.json'], async (project) => { info = await updateSettings({ sdk: version }, project); });
  if (info) toast(`Project now targets ${info.tfm} (SDK ${version}). Packages are restored on the next run.`, 'ok');
}

// ───────────── tabs & files ─────────────
export function openFile(path) {
  const id = 'file:' + path;
  if (!S.tabs.some((t) => t.id === id)) S.tabs = [...S.tabs, { kind: 'file', id, path }];
  S.active = id;
  persistTabs(); notify();
}
export function openSql(conn, label, sql) {
  const id = 'sql:' + conn;
  const existing = S.tabs.find((t) => t.id === id);
  if (!existing) S.tabs = [...S.tabs, { kind: 'sql', id, conn, label, sql, nonce: Date.now() }];
  else if (sql) S.tabs = S.tabs.map((t) => (t.id === id ? { ...t, sql, nonce: Date.now() } : t));
  S.active = id;
  persistTabs(); notify();
}
// The console is rebuilt every time its tab shows, so what must outlive that is kept on the tab.
/** The query a click in the Databases panel asked for, once: from then on the tab shows what was typed in it. */
export function takeSql(id) {
  const tab = S.tabs.find((t) => t.id === id);
  const sql = tab?.sql;
  delete tab?.sql;
  return sql;
}
let runs = 0;
/** Marks the tab as waiting for an answer and returns the run's number, for endRun. */
export function startRun(id, path) {
  const tab = S.tabs.find((t) => t.id === id);
  if (!tab) return 0;
  tab.run = ++runs;
  tab.busy = path;
  notify();
  return tab.run;
}
/** Keeps the answer, unless something was asked after it, and shows it even if the console was rebuilt meanwhile. */
export function endRun(id, run, res) {
  const tab = S.tabs.find((t) => t.id === id);
  if (!tab || tab.run !== run) return;
  tab.res = res;
  tab.busy = '';
  notify();
}
export function activateTab(id) { S.active = id; persistTabs(); notify(); }
export async function closeTab(id) {
  const t = S.tabs.find((x) => x.id === id);
  if (!t) return;
  if (t.kind === 'file' && S.dirty[t.path]) await saveFile(t.path);
  const idx = S.tabs.indexOf(t);
  S.tabs = S.tabs.filter((x) => x.id !== id);
  if (S.active === id) S.active = (S.tabs[idx] || S.tabs[idx - 1])?.id || null;
  persistTabs(); notify();
}

// Editor buffers live in Monaco models; the editor registers a reader so saves always use the latest text.
let readBuffer = () => null;
export const registerBufferReader = (fn) => { readBuffer = fn; };
let reloadBuffer = async () => {};
export const registerBufferReloader = (fn) => { reloadBuffer = fn; };

// The whole of a single-file project. Its "#:" lines are its packages.
const ENTRY = 'Program.cs';
const PROJECT_FILE = 'app.csproj';
let savedDirectives = '';

// Keyed by project too: a change goes on after the project is left.
const lockKey = (project, path) => `${project}/${path}`;
export const isLocked = (path) => S.locked.includes(lockKey(S.project, path));
// A stale buffer still holds the text from before a change the server made: saving it would undo the change.
export const isStale = (path) => S.stale.includes(path);
async function reread(path) {
  const project = S.project;
  try {
    await reloadBuffer(path);
    delete S.dirty[path];
    set({ stale: S.stale.filter((p) => p !== path) });
  } catch (e) {
    if (S.project !== project) return; // its buffers went with it
    if (!isStale(path)) set({ stale: [...S.stale, path] });
    toast(`${path} is read-only until it can be read again (${S.platform === 'mac' ? '⌘S' : 'Ctrl+S'} tries again). ${e.message}`, 'err');
  }
}

const saveTimers = {};
export function markDirty(path) {
  S.dirty[path] = true;
  clearTimeout(saveTimers[path]);
  saveTimers[path] = setTimeout(() => saveFile(path), 700);
  notify();
}
export async function saveFile(path) {
  clearTimeout(saveTimers[path]);
  if (isStale(path)) return reread(path);
  // The server is rewriting it: a buffer with nothing new in it would put the old text back.
  if (isLocked(path) && !S.dirty[path]) return;
  const content = readBuffer(path);
  if (content == null) return;
  try {
    await api.put(`/api/projects/${enc(S.project)}/file`, { path, content });
    const now = readBuffer(path);
    if (now == null || now === content) delete S.dirty[path]; // typed meanwhile: still to be saved
    notify();
    if (S.singleFile && path === ENTRY && !S.pkgBusy) {
      const directives = `${S.project}\n${content.match(/^[ \t]*#:.*$/gm)?.join('\n') || ''}`;
      if (directives !== savedDirectives) { savedDirectives = directives; await reloadProject(); } // a package typed by hand
    }
    // The same in app.csproj. Half typed, it does not parse, and that is not worth a message.
    if (!S.singleFile && path === PROJECT_FILE && !isLocked(path)) reloadProject().catch(() => {});
  } catch (e) { fail(e); }
}
export function setRunOnSave(on) { set({ runOnSave: on }); prefs.set('pg.runOnSave', on); }

/** Cmd/Ctrl+S. With "run on save" it also runs; the autosave while typing never does. */
export async function saveAndRun(path) {
  await saveFile(path);
  // A package change skips the save and leaves the project half restored: nothing to run yet.
  if (S.runOnSave && !S.pkgBusy && !isLocked(path) && !isStale(path) && !S.dirty[path]) await run();
}

export async function saveAll() { await Promise.all(Object.keys(S.dirty).map(saveFile)); }

export async function newFile() {
  const path = await promptDialog({ title: 'New file', label: 'File name (folders allowed: Models/User.cs)', value: 'NewFile.cs', confirm: 'Create' });
  if (!path) return;
  try {
    S.files = await api.post(`/api/projects/${enc(S.project)}/files`, { path });
    openFile(path);
  } catch (e) { fail(e); }
}
export async function deleteFile(path) {
  const ok = await confirmDialog({ title: `Delete ${path}?`, body: 'The file is removed from disk and cannot be recovered.', confirm: 'Delete', danger: true });
  if (!ok) return;
  try {
    await closeTab('file:' + path);
    S.files = await api.del(`/api/projects/${enc(S.project)}/file?path=${enc(path)}`);
    window.__pgDisposeModel?.(path);
    notify();
  } catch (e) { fail(e); }
}
export async function renameFile(path) {
  const to = await promptDialog({ title: 'Rename file', label: 'New path', value: path, confirm: 'Rename' });
  if (!to || to === path) return;
  try {
    await saveFile(path);
    S.files = await api.post(`/api/projects/${enc(S.project)}/file/rename`, { from: path, to });
    window.__pgDisposeModel?.(path);
    S.tabs = S.tabs.map((t) => (t.path === path ? { ...t, path: to, id: 'file:' + to } : t));
    if (S.active === 'file:' + path) S.active = 'file:' + to;
    persistTabs(); notify();
  } catch (e) { fail(e); }
}

// ───────────── files the server rewrites ─────────────
// What was typed in them is saved first, their buffers are read-only meanwhile (locked), and then take the server's
// text, which after a failed change is the one from before. While that cannot be read they stay read-only (stale).
async function rewriting(paths, change) {
  const project = S.project, keys = paths.map((path) => lockKey(project, path));
  set({ locked: [...S.locked, ...keys] });
  try {
    for (const path of paths) {
      if (S.dirty[path]) await saveFile(path);
      if (S.dirty[path]) return; // not saved: rewriting the file now would lose it
    }
    try { await change(project); }
    finally { if (S.project === project) for (const path of paths) await reread(path); }
  } finally {
    const locked = [...S.locked];
    for (const key of keys) locked.splice(locked.indexOf(key), 1); // once each: another change may hold it too
    set({ locked });
    reloadProject().catch(() => {}); // the save before the change did not: the buffers were locked already
  }
}

// ───────────── packages ─────────────
async function changePackages(busy, change, removing = false) {
  if (S.pkgBusy) return; // one at a time: each change rewrites and restores the same project file
  set({ pkgBusy: busy, pkgRemoving: removing }); // pkgRemoving only means something while pkgBusy
  try {
    await rewriting([S.singleFile ? ENTRY : PROJECT_FILE], change);
  } catch (e) { fail(e); } finally { set({ pkgBusy: null }); }
}
export async function addPackage(id, version) {
  await changePackages(id, async (project) => {
    const r = await api.post(`/api/projects/${enc(project)}/packages`, { id, version });
    set({ packages: r.packages });
    toast(`Added ${id} ${r.version} · restored in ${(r.restoreMs / 1000).toFixed(1)}s`, 'ok');
  });
}
export async function removePackage(id) {
  await changePackages(id, async (project) => {
    set({ packages: await api.del(`/api/projects/${enc(project)}/packages/${enc(id)}`) });
    toast(`Removed ${id}`);
  }, true);
}

// ───────────── SDKs ─────────────
export async function refreshSdks() {
  try { const r = await api.get('/api/sdks'); set({ sdks: r.installed, defaultSdk: r.defaultSdk }); } catch (e) { fail(e); }
}

// ───────────── databases ─────────────
export async function refreshConnections() { try { set({ connections: await api.get('/api/db/connections') }); } catch { /* optional */ } }
/** The Refresh button: what can change from outside the app, open table lists included. */
export function reloadDatabases() {
  set({ schemaRev: S.schemaRev + 1 });
  return refreshDatabases();
}
export async function refreshDatabases() {
  refreshConnections();
  reloadProject().catch(() => {}); // the server links and unlinks databases: a stale list would be saved back
  try {
    const [docker, kinds] = await Promise.all([api.get('/api/docker/status'), api.get('/api/docker/kinds')]);
    set({ docker, dockerKinds: kinds });
    if (docker.running) set({ containers: await api.get('/api/docker/containers') });
  } catch (e) { fail(e); }
}
/** The linked connection Pg.Connection() returns: a server template only takes its own kind (see DbService.EnvFor). */
export function defaultConnection(info, connections, templates) {
  const db = templates.find((t) => t.id === info?.template)?.db;
  const kind = ['postgres', 'mysql', 'sqlserver'].includes(db) ? db : null;
  return (info?.connections || []).find((id) => connections.some((c) => c.id === id && (!kind || c.provider === kind)));
}
export async function toggleLink(connId) {
  const cur = S.info?.connections || [];
  await updateSettings({ connections: cur.includes(connId) ? cur.filter((c) => c !== connId) : [...cur, connId] });
}

// ───────────── run ─────────────
export async function pinBaseline(baseline) {
  try {
    await api.put(`/api/projects/${enc(S.project)}/baseline`, { baseline });
    set({ baseline });
    toast(baseline ? 'This run is now the baseline for comparisons' : 'Comparing with the previous run again', 'ok');
  } catch (e) { fail(e); }
}

let controller = null;

export async function run(opts = {}) {
  if (!S.project) return;
  if (S.run.status === 'building' || S.run.status === 'running') return;
  await saveAll();
  // Snapshot before the run: the history fetched afterwards already contains the run being compared.
  S.run = { ...freshRun(), status: 'building', startedAt: performance.now(), earlier: S.history };
  S.bottom = 'output';
  if (S.bottomState === 'closed') S.bottomState = 'open';
  window.__pgClearMarkers?.();
  notify();

  controller = new AbortController();
  try {
    await api.stream(`/api/projects/${enc(S.project)}/run`, { config: opts.config, rebuild: !!opts.rebuild }, onRunEvent, controller.signal);
  } catch (e) {
    if (e.name !== 'AbortError') { S.run.out.push({ k: 'e', s: `\n${e.message}\n` }); S.run.status = 'failed'; fail(e); }
  }
  controller = null;
  if (S.run.status === 'building' || S.run.status === 'running') S.run.status = 'failed';
  notify();
  try { S.history = await api.get(`/api/projects/${enc(S.project)}/history`); notify(); } catch { /* optional */ }
  refreshProjects();
}

export async function stop() {
  if (!S.project) return;
  try { await api.post(`/api/projects/${enc(S.project)}/stop`); } catch { /* ignore */ }
}

export async function sendInput(text, eof = false) {
  S.run.out.push({ k: 'i', s: text ? text + '\n' : '' });
  S.run.seq++; notify();
  try { await api.post(`/api/projects/${enc(S.project)}/stdin`, { text, eof }); } catch { /* ignore */ }
}

function onRunEvent(ev) {
  const r = S.run;
  r.seq++;
  switch (ev.t) {
    case 'start': r.meta = ev; break;
    case 'phase':
      r.phases[ev.name] = ev;
      if (ev.name === 'run' && ev.state === 'start') r.status = 'running';
      break;
    case 'out': r.out.push({ k: 'o', s: ev.s }); break;
    case 'err': r.out.push({ k: 'e', s: ev.s }); break;
    case 'log': r.out.push({ k: 'l', s: ev.s }); break;
    case 'diag': r.diags.push(ev); break;
    case 'm': onMetric(r, ev.k, ev.d); break;
    case 'done': {
      r.done = ev;
      r.status = ev.cancelled ? 'cancelled' : ev.ok ? 'done' : 'failed';
      const errors = r.diags.filter((d) => d.sev === 'error').length;
      window.__pgApplyDiagnostics?.();
      if (!ev.ok && errors > 0 && !r.userTab) S.bottom = 'problems';
      else if (ev.ok && !r.userTab && (r.benches.length || r.times.length) && S.bottom === 'output') S.bottom = 'metrics';
      else if (ev.ok && !r.userTab && r.sqls.length && !r.benches.length && S.bottom === 'output') S.bottom = 'queries';
      break;
    }
  }
  notify();
}

function onMetric(r, kind, d) {
  switch (kind) {
    case 'env': r.env = d; break;
    case 'bench': r.benches.push(d); break;
    case 'time': r.times.push(d); break;
    case 'table': r.tables.push({ ...d, kind: 'table' }); break;
    case 'dump': r.tables.push({ ...d, kind: 'dump' }); break;
    case 'sql': r.sqls.push({ ...d, at: performance.now() - r.startedAt }); break;
    case 'proc': r.proc = d; break;
    case 'section': break;
  }
}
