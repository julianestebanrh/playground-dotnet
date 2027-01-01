// Dialogs, command palette and toasts.
import { html, icon, cx, useState, useEffect, useRef, useMemo } from './ui.js';
import { api, enc } from './api.js';
import {
  S, set, notify, toast, closeDialog, createProject, refreshDatabases, reloadProject, refreshSdks, setSdk, run, stop, toggleTheme, setConfig, setView, setBottom,
  openProject, openFile, newFile, revealProject, cleanProject, renameProject, deleteProject, openSql,
} from './store.js';
import { LogBox } from './widgets.js';

function Dialog({ title, onClose, size, children, footer }) {
  useEffect(() => {
    const k = (e) => { if (e.key === 'Escape') onClose(); };
    document.addEventListener('keydown', k);
    return () => document.removeEventListener('keydown', k);
  }, []);
  return html`<div class="overlay" onMouseDown=${(e) => e.target === e.currentTarget && onClose()}>
    <div class=${cx('dialog', size)} role="dialog">
      <div class="dialog-h"><h2 class="grow">${title}</h2><button class="btn ghost icon sm" onClick=${onClose}>${icon('x')}</button></div>
      <div class="dialog-b">${children}</div>
      ${footer && html`<div class="dialog-f">${footer}</div>`}
    </div>
  </div>`;
}

// ───────────── generic confirm / prompt ─────────────
function Confirm({ d }) {
  const ok = () => closeDialog(true);
  useEffect(() => { const k = (e) => e.key === 'Enter' && !e.repeat && ok(); document.addEventListener('keydown', k); return () => document.removeEventListener('keydown', k); }, []);
  return html`<${Dialog} title=${d.title} size="sm" onClose=${() => closeDialog(false)} footer=${html`
    <button class="btn" onClick=${() => closeDialog(false)}>Cancel</button>
    <button class=${cx('btn', d.danger ? 'stop' : 'primary')} onClick=${ok}>${d.confirm || 'OK'}</button>`}>
    <div class="t2">${d.body}</div><//>`;
}

function Prompt({ d }) {
  const [v, setV] = useState(d.value || '');
  const ref = useRef(null);
  useEffect(() => { ref.current?.focus(); ref.current?.select(); }, []);
  const ok = () => v.trim() && closeDialog(v.trim());
  return html`<${Dialog} title=${d.title} size="sm" onClose=${() => closeDialog(null)} footer=${html`
    <button class="btn" onClick=${() => closeDialog(null)}>Cancel</button><button class="btn primary" onClick=${ok}>${d.confirm || 'OK'}</button>`}>
    <label class="lbl" style="margin-top:0">${d.label}</label>
    <input class="field" ref=${ref} value=${v} onInput=${(e) => setV(e.currentTarget.value)} onKeyDown=${(e) => e.key === 'Enter' && ok()} />
  <//>`;
}

// ───────────── new project ─────────────
export function TemplateGrid({ selected, onPick, onDouble }) {
  const [q, setQ] = useState('');
  const list = S.templates.filter((t) => !q || (t.name + t.description + t.tags.join(' ')).toLowerCase().includes(q.toLowerCase()));
  return html`<div>
    <div class="search" style="margin-bottom:12px">${icon('search', 15)}<input placeholder="Filter templates…" value=${q} onInput=${(e) => setQ(e.currentTarget.value)} /></div>
    <div class="grid-cards">${list.map((t) => html`<button key=${t.id} class=${cx('tpl', selected === t.id && 'on')} onClick=${() => onPick(t.id)} onDblClick=${() => onDouble?.(t.id)}>
      <div class="ic">${icon(t.icon === 'elephant' ? 'database' : t.icon)}</div><b>${t.name}</b><span class="d">${t.description}</span>
      <div class="tags">${t.tags.map((g) => html`<span class="tag" key=${g}>${g}</span>`)}</div></button>`)}</div>
  </div>`;
}

function NewProject() {
  const [tpl, setTpl] = useState(S.templates[0]?.id || 'hello');
  const [name, setName] = useState('');
  const [sdk, setSdkV] = useState(S.defaultSdk || '');
  const [busy, setBusy] = useState(false);
  const t = S.templates.find((x) => x.id === tpl);
  const go = async (id = tpl) => {
    setBusy(true);
    const tt = S.templates.find((x) => x.id === id);
    await createProject({ name: name.trim() || tt.name, template: id, sdk });
    setBusy(false);
    closeDialog();
  };
  return html`<${Dialog} title="New project" onClose=${() => closeDialog()} footer=${html`
    <input class="field" style="width:220px" placeholder=${t?.name || 'Project name'} value=${name} onInput=${(e) => setName(e.currentTarget.value)} onKeyDown=${(e) => e.key === 'Enter' && go()} />
    <select class="field" style="width:190px" value=${sdk} onChange=${(e) => setSdkV(e.currentTarget.value)}>${S.sdks.map((s) => html`<option value=${s.version} key=${s.version}>SDK ${s.version}${s.preview ? ' (preview)' : ''}</option>`)}</select>
    <button class="btn primary" disabled=${busy} onClick=${() => go()}>${busy ? html`<span class="spinner"></span>` : icon('plus')} Create</button>`}>
    <${TemplateGrid} selected=${tpl} onPick=${setTpl} onDouble=${go} />
  <//>`;
}

// ───────────── add connection ─────────────
const EXAMPLES = {
  postgres: 'Host=localhost;Port=5432;Database=mydb;Username=postgres;Password=…',
  mysql: 'Server=localhost;Port=3306;Database=mydb;User=root;Password=…',
  sqlserver: 'Server=localhost,1433;Database=master;User Id=sa;Password=…;TrustServerCertificate=True',
  sqlite: 'Data Source=/path/to/file.db',
};
function AddConnection() {
  const [f, setF] = useState({ name: '', provider: 'postgres', connectionString: '' });
  const [test, setTest] = useState(null);
  const [busy, setBusy] = useState(false);
  const up = (k, v) => { setF({ ...f, [k]: v }); setTest(null); };
  const doTest = async () => {
    setBusy(true);
    try { setTest(await api.post('/api/db/test', { provider: f.provider, connectionString: f.connectionString })); } catch (e) { setTest({ ok: false, error: e.message }); }
    setBusy(false);
  };
  const save = async () => {
    try { await api.post('/api/db/connections', f); await refreshDatabases(); toast(`Saved “${f.name}”`, 'ok'); closeDialog(); } catch (e) { toast(e.message, 'err'); }
  };
  const valid = f.name.trim() && f.connectionString.trim();
  return html`<${Dialog} title="Add database connection" size="md" onClose=${() => closeDialog()} footer=${html`
    <button class="btn" disabled=${!valid || busy} onClick=${doTest}>${busy ? html`<span class="spinner"></span>` : icon('activity', 14)} Test</button>
    <button class="btn primary" disabled=${!valid} onClick=${save}>Save</button>`}>
    <label class="lbl" style="margin-top:0">Name</label><input class="field" placeholder="e.g. staging-db" value=${f.name} onInput=${(e) => up('name', e.currentTarget.value)} />
    <label class="lbl">Provider</label>
    <div class="seg">${['postgres', 'mysql', 'sqlserver', 'sqlite'].map((p) => html`<button key=${p} class=${f.provider === p ? 'on' : ''} onClick=${() => up('provider', p)}>${{ postgres: 'PostgreSQL', mysql: 'MySQL', sqlserver: 'SQL Server', sqlite: 'SQLite' }[p]}</button>`)}</div>
    <label class="lbl">Connection string</label>
    <textarea class="field" rows="3" placeholder=${EXAMPLES[f.provider]} value=${f.connectionString} onInput=${(e) => up('connectionString', e.currentTarget.value)}></textarea>
    <div class="muted" style="margin-top:8px;font-size:11.5px">Stored in plain text under <span class="mono">${S.home}/.data</span>. Use a development database, not production credentials.</div>
    ${test && html`<div class=${cx('banner', test.ok ? 'info' : 'err')} style="margin-top:12px">${icon(test.ok ? 'check' : 'alert')}<div>${test.ok ? `Connected in ${test.ms.toFixed(0)} ms · server ${test.version}` : test.error}</div></div>`}
  <//>`;
}

// ───────────── create docker container ─────────────
function CreateContainer({ d }) {
  const k = d.kind;
  const [name, setName] = useState(k.kind);
  const [eula, setEula] = useState(false);
  const [log, setLog] = useState('');
  const [state, setState] = useState('idle'); // idle | running | done | failed
  const start = async () => {
    setState('running'); setLog('');
    let ok = false;
    try {
      await api.stream('/api/docker/create', { kind: k.kind, name, acceptEula: eula, project: S.project }, (ev) => {
        if (ev.t === 'log') setLog((l) => l + ev.s);
        if (ev.t === 'done') ok = ev.ok;
      });
    } catch (e) { setLog((l) => l + e.message + '\n'); }
    setState(ok ? 'done' : 'failed');
    await Promise.all([refreshDatabases(), reloadProject().catch(() => {})]); // the server linked the new database
    if (ok) { toast(`${k.label} is ready and linked to this project`, 'ok'); closeDialog(); }
  };
  return html`<${Dialog} title=${`New ${k.label} container`} size="md" onClose=${() => state !== 'running' && closeDialog()} footer=${html`
    <button class="btn" disabled=${state === 'running'} onClick=${() => closeDialog()}>Close</button>
    <button class="btn primary" disabled=${state === 'running' || (k.needsEula && !eula) || !name.trim()} onClick=${start}>${state === 'running' ? html`<span class="spinner"></span>` : icon('play', 13)} ${state === 'failed' ? 'Retry' : 'Create & start'}</button>`}>
    <div class="t2" style="margin-bottom:10px">Runs <span class="mono">${k.image}</span> bound to <span class="mono">127.0.0.1</span> on a free port, with a persistent Docker volume. The first run downloads the image.</div>
    <label class="lbl">Name</label><input class="field" value=${name} disabled=${state === 'running'} onInput=${(e) => setName(e.currentTarget.value.toLowerCase())} />
    ${k.note && html`<div class="banner warn" style="margin-top:12px">${icon('alert')}<div>${k.note}</div></div>`}
    ${k.needsEula && html`<label class="row" style="margin-top:14px;cursor:pointer"><input type="checkbox" checked=${eula} onChange=${(e) => setEula(e.currentTarget.checked)} />
      <span>I accept the <a class="info" href="https://go.microsoft.com/fwlink/?linkid=857698" target="_blank" rel="noreferrer">Microsoft SQL Server license terms</a> (EULA).</span></label>`}
    ${log && html`<div style="margin-top:14px"><${LogBox} text=${log} /></div>`}
  <//>`;
}

// ───────────── install sdk ─────────────
function InstallBar({ progress, seconds }) {
  const { phase, bytes = 0, total } = progress || {};
  const mb = (n) => `${Math.round(n / 1048576)} MB`;
  const downloading = phase === 'downloading' && bytes > 0;
  const percent = downloading && total ? Math.min(100, Math.round((bytes * 100) / total)) : null;
  const label = phase === 'extracting' ? 'Extracting and installing…'
    : downloading ? `Downloading ${mb(bytes)}${total ? ` of ${mb(total)} · ${percent}%` : ''}`
      : phase === 'downloading' ? 'Downloading…' : 'Preparing…';
  return html`<div style="margin-top:14px">
    <div class=${cx('progress', percent === null && 'indeterminate')} role="progressbar" aria-label=${label} aria-valuenow=${percent}>
      <i style=${percent === null ? '' : `width:${percent}%`}></i></div>
    <div class="row muted" style="margin-top:6px;font-size:11.5px"><span class="grow">${label}</span>
      <span class="mono">${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')}</span></div>
  </div>`;
}

function InstallSdk({ d }) {
  const c = d.channel;
  const [log, setLog] = useState('');
  const [state, setState] = useState('idle');
  const [progress, setProgress] = useState(null);
  const [upToDate, setUpToDate] = useState(false);
  const [seconds, setSeconds] = useState(0);
  useEffect(() => {
    if (state !== 'running') return undefined;
    const timer = setInterval(() => setSeconds((n) => n + 1), 1000);
    return () => clearInterval(timer);
  }, [state]);
  const start = async () => {
    setState('running'); setLog(''); setSeconds(0); setUpToDate(false); setProgress({ phase: 'preparing' });
    let ok = false;
    try {
      await api.stream('/api/sdks/install', { request: c.channel, preview: c.support === 'preview' }, (ev) => {
        if (ev.t === 'log') setLog((l) => l + ev.s);
        if (ev.t === 'progress') setProgress(ev);
        if (ev.t === 'done') { ok = ev.ok; setUpToDate(!!ev.upToDate); if (ev.installed) set({ sdks: ev.installed }); }
      });
    } catch (e) { setLog((l) => l + e.message + '\n'); }
    setState(ok ? 'done' : 'failed');
    await refreshSdks();
  };
  const latest = S.sdks.find((s) => s.managed && s.channel === c.channel);
  return html`<${Dialog} title=${`Install .NET ${c.channel} SDK`} size="md" onClose=${() => state !== 'running' && closeDialog()} footer=${html`
    ${state === 'done' && S.project && latest && html`<button class="btn" onClick=${() => { setSdk(latest.version); closeDialog(); }}>Use ${latest.version} in “${S.project}”</button>`}
    <button class="btn" disabled=${state === 'running'} onClick=${() => closeDialog()}>${state === 'done' ? 'Done' : 'Cancel'}</button>
    ${state !== 'done' && html`<button class="btn primary" disabled=${state === 'running'} onClick=${start}>${state === 'running' ? html`<span class="spinner"></span>` : icon('download', 14)} ${state === 'failed' ? 'Retry' : 'Install'}</button>`}`}>
    <div class="t2">Installs the latest <b>${c.channel}</b> SDK (<span class="mono">${c.latestSdk}</span>) into <span class="mono">${S.home}/.data/dotnet</span> using Microsoft's <span class="mono">dotnet-install</span> script from dot.net. The download is between 200 and 350 MB and needs no administrator rights.</div>
    ${state === 'running' && html`<${InstallBar} progress=${progress} seconds=${seconds} />`}
    ${state === 'done' && html`<div class="banner info" style="margin-top:12px">${icon('check')}<div>${upToDate
      ? 'Already up to date: the latest version of this channel is installed, so there was nothing to download.'
      : 'Installed. You can pin any project to it from the toolbar.'}</div></div>`}
    ${state === 'failed' && html`<div class="banner warn" style="margin-top:12px">${icon('alert')}<div>The installation did not finish. The log below says why.</div></div>`}
    ${log && html`<div style="margin-top:14px"><${LogBox} text=${log} /></div>`}
  <//>`;
}

// ───────────── command palette ─────────────
function buildCommands() {
  const mod = S.platform === 'mac' ? '⌘' : 'Ctrl+';
  const cmds = [
    { t: 'Run project', sub: `${mod}↵`, icn: 'play', f: () => run() },
    { t: 'Run with a clean rebuild', icn: 'refresh', f: () => run({ rebuild: true }) },
    { t: 'Stop', icn: 'square', f: stop },
    { t: 'New project…', icn: 'plus', f: () => set({ dialog: { type: 'newProject' } }) },
    { t: 'New file…', icn: 'file', f: newFile },
    { t: 'Add NuGet package…', icn: 'package', f: () => setView('packages') },
    { t: 'Manage .NET SDKs', icn: 'cpu', f: () => setView('sdks') },
    { t: 'Databases & Docker', icn: 'database', f: () => setView('dbs') },
    { t: 'Add database connection…', icn: 'link', f: () => set({ dialog: { type: 'addConnection' } }) },
    { t: 'Toggle light / dark theme', icn: 'sun', f: toggleTheme },
    { t: 'Switch to Release build', icn: 'gauge', f: () => setConfig('Release') },
    { t: 'Switch to Debug build', icn: 'bug', f: () => setConfig('Debug') },
    { t: 'Show Output', icn: 'terminal', f: () => setBottom('output') },
    { t: 'Show Metrics', icn: 'chart', f: () => setBottom('metrics') },
    { t: 'Show Queries', icn: 'database', f: () => setBottom('queries') },
    { t: 'Show Tables', icn: 'table', f: () => setBottom('tables') },
    { t: 'Show Problems', icn: 'alert', f: () => setBottom('problems') },
    { t: 'Clear build cache', icn: 'broom', f: cleanProject },
    { t: 'Reveal project folder', icn: 'folder', f: () => revealProject() },
    { t: 'Rename project…', icn: 'edit', f: () => renameProject(S.project) },
    { t: 'Delete project…', icn: 'trash', f: () => deleteProject(S.project) },
  ].filter((c) => S.project || !/Run|Stop|file|package|Rename|Delete|Clear|Reveal|Release|Debug/.test(c.t));
  for (const p of S.projects) cmds.push({ t: `Open project: ${p.name}`, sub: p.tfm, icn: 'layers', f: () => openProject(p.name) });
  for (const f of S.files) cmds.push({ t: `Open file: ${f.path}`, icn: 'file', f: () => openFile(f.path) });
  return cmds;
}

function Palette() {
  const [q, setQ] = useState('');
  const [i, setI] = useState(0);
  const ref = useRef(null);
  const all = useMemo(buildCommands, []);
  const list = all.filter((c) => !q || q.toLowerCase().split(' ').every((w) => c.t.toLowerCase().includes(w))).slice(0, 40);
  useEffect(() => { ref.current?.focus(); }, []);
  const close = () => set({ palette: false });
  const exec = (c) => { close(); c && setTimeout(c.f, 0); };
  return html`<div class="overlay" onMouseDown=${(e) => e.target === e.currentTarget && close()}>
    <div class="palette">
      <input ref=${ref} placeholder="Type a command, project or file…" value=${q} onInput=${(e) => { setQ(e.currentTarget.value); setI(0); }}
        onKeyDown=${(e) => {
          if (e.key === 'Escape') close();
          else if (e.key === 'ArrowDown') { e.preventDefault(); setI(Math.min(i + 1, list.length - 1)); }
          else if (e.key === 'ArrowUp') { e.preventDefault(); setI(Math.max(i - 1, 0)); }
          else if (e.key === 'Enter') exec(list[i]);
        }} />
      <div class="list">${list.length === 0 && html`<div class="hint">No matches</div>`}${list.map((c, n) => html`<div key=${c.t} class=${cx('it', n === i && 'on')} onMouseEnter=${() => setI(n)} onClick=${() => exec(c)}>
        ${icon(c.icn, 16)}<span>${c.t}</span><span class="sub mono">${c.sub || ''}</span></div>`)}</div>
    </div>
  </div>`;
}

export function Dialogs() {
  const d = S.dialog;
  return html`<${Fragment}>
    ${d?.type === 'confirm' && html`<${Confirm} d=${d} />`}
    ${d?.type === 'prompt' && html`<${Prompt} d=${d} />`}
    ${d?.type === 'newProject' && html`<${NewProject} />`}
    ${d?.type === 'addConnection' && html`<${AddConnection} />`}
    ${d?.type === 'createContainer' && html`<${CreateContainer} d=${d} />`}
    ${d?.type === 'installSdk' && html`<${InstallSdk} d=${d} />`}
    ${S.palette && html`<${Palette} />`}
    <div class="toasts">${S.toasts.map((t) => html`<div key=${t.id} class=${cx('toast', t.kind)}><span class=${t.kind === 'err' ? 'err' : t.kind === 'ok' ? 'ok' : 'info'}>${icon(t.kind === 'err' ? 'alert' : t.kind === 'ok' ? 'check' : 'info')}</span><div class="grow sel">${t.message}</div></div>`)}</div>
  <//>`;
}
function Fragment({ children }) { return children; }
