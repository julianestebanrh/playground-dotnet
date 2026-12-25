// Application shell: top bar, rail, sidebar, editor area, bottom panel, status bar.
import { html, icon, cx, useState, useEffect, useRef, fileIcon, fmtMs } from './ui.js';
import {
  S, set, notify, useStore, run, stop, setView, setConfig, setSdk, openProject, activateTab, closeTab, setBottom, setBottomH, setSidebarW, toggleTheme, revealProject, saveAndRun, setRunOnSave,
} from './store.js';
import { EditorView } from './editor.js';
import { SqlConsole } from './sqlconsole.js';
import { OutputPanel, MetricsPanel, QueriesPanel, TablesPanel, ProblemsPanel } from './panels.js';
import { FilesView, ProjectsView, PackagesView, DatabasesView, SdksView } from './views.js';
import { Dialogs, TemplateGrid } from './dialogs.js';
import { Dropdown, Switch } from './widgets.js';
import { createProject } from './store.js';

const mod = () => (S.platform === 'mac' ? '⌘' : 'Ctrl');

// ───────────── top bar ─────────────
function Topbar() {
  const busy = S.run.status === 'building' || S.run.status === 'running';
  const info = S.info;
  return html`<header class="topbar">
    <div class="brand"><div class="logo">.N</div><div>Playground<small> .NET</small></div></div>
    <div class="sep"></div>

    <${Dropdown} trigger=${() => html`<button class="select-btn">${icon('layers', 15)}<span class="ellipsis">${S.project || 'No project'}</span>${icon('chevdown', 13)}</button>`}>
      ${(close) => html`<div class="menu-title">Projects</div>
        ${S.projects.map((p) => html`<button class=${cx('menu-item', p.name === S.project && 'on')} key=${p.name} onClick=${() => { close(); openProject(p.name); }}>${p.name}<span class="sub">${p.tfm}</span></button>`)}
        ${S.projects.length > 0 && html`<div class="menu-sep"></div>`}
        <button class="menu-item" onClick=${() => { close(); set({ dialog: { type: 'newProject' } }); }}>${icon('plus', 15)} New project…</button>`}
    <//>

    ${info && html`
      <${Dropdown} trigger=${() => html`<button class="select-btn" title="SDK used to build this project">${icon('cpu', 15)}<span class="lbl">SDK</span><span class="mono">${info.sdk || 'default'}</span>${icon('chevdown', 13)}</button>`}>
        ${(close) => html`<div class="menu-title">Installed SDKs</div>
          ${S.sdks.map((s) => html`<button key=${s.version} class=${cx('menu-item', s.version === info.sdk && 'on')} onClick=${() => { close(); if (s.version !== info.sdk) setSdk(s.version); }}>
            <span class="mono">${s.version}</span>${s.lts && html`<span class="pill accent">LTS</span>`}${s.preview && html`<span class="pill warn">preview</span>`}<span class="sub">net${s.channel}</span></button>`)}
          <div class="menu-sep"></div>
          <button class="menu-item" onClick=${() => { close(); setView('sdks'); }}>${icon('download', 15)} Install another SDK…</button>`}
      <//>
      <div class="seg" title="Release is optimized and required for meaningful benchmarks">
        <button class=${info.config === 'Release' ? 'on' : ''} onClick=${() => setConfig('Release')}>Release</button>
        <button class=${cx(info.config === 'Debug' && 'on warnish')} onClick=${() => setConfig('Debug')}>Debug</button>
      </div>`}

    <div class="grow"></div>
    ${info && html`<label class="row t2" style="font-size:12px;cursor:pointer" title=${`Also run when you save with ${mod()}S`}>
      <${Switch} on=${S.runOnSave} onChange=${setRunOnSave} /> Run on save</label>`}
    ${busy
      ? html`<button class="btn stop" onClick=${stop}>${icon('square', 14)} Stop</button>`
      : html`<button class="btn run" disabled=${!S.project} onClick=${() => run()} title=${`Run (${mod()}↵)`}>${icon('play', 14)} Run <span class="kbd">${mod()}↵</span></button>`}
    <button class="btn ghost" onClick=${() => set({ palette: true })} title="Command palette">${icon('command', 15)} <span class="kbd">${mod()}K</span></button>
  </header>`;
}

// ───────────── rail ─────────────
function Rail() {
  const items = [['files', 'files', 'Files'], ['projects', 'layers', 'Projects'], ['packages', 'package', 'NuGet packages'], ['dbs', 'database', 'Databases & Docker'], ['sdks', 'cpu', '.NET SDKs']];
  const nPkg = S.packages.length;
  return html`<nav class="rail">
    ${items.map(([id, icn, title]) => html`<button key=${id} class=${cx('rail-btn', S.view === id && S.sidebarOpen && 'on')} title=${title} onClick=${() => setView(id)}>
      ${icon(icn)}${id === 'packages' && nPkg > 0 && html`<span class="badge">${nPkg}</span>`}</button>`)}
    <div class="grow"></div>
    <button class="rail-btn" title=${S.theme === 'dark' ? 'Switch to light theme' : 'Switch to dark theme'} onClick=${toggleTheme}>${icon(S.theme === 'dark' ? 'sun' : 'moon')}</button>
  </nav>`;
}

function Resizer({ axis, onDrag }) {
  const [drag, setDrag] = useState(false);
  const start = (e) => {
    e.preventDefault();
    setDrag(true);
    const move = (ev) => onDrag(ev);
    const up = () => { setDrag(false); window.removeEventListener('pointermove', move); window.removeEventListener('pointerup', up); document.body.style.cursor = ''; };
    window.addEventListener('pointermove', move);
    window.addEventListener('pointerup', up);
    document.body.style.cursor = axis === 'v' ? 'col-resize' : 'row-resize';
  };
  return html`<div class=${cx(axis === 'v' ? 'resizer-v' : 'resizer-h', drag && 'drag')} onPointerDown=${start}></div>`;
}

function Sidebar() {
  const v = S.view;
  return html`<aside class="side">
    ${v === 'files' && html`<${FilesView} />`}${v === 'projects' && html`<${ProjectsView} />`}${v === 'packages' && html`<${PackagesView} />`}
    ${v === 'dbs' && html`<${DatabasesView} />`}${v === 'sdks' && html`<${SdksView} />`}
    <${Resizer} axis="v" onDrag=${(e) => setSidebarW(Math.min(560, Math.max(240, e.clientX - 52)))} />
  </aside>`;
}

// ───────────── welcome ─────────────
function Welcome() {
  const [busy, setBusy] = useState(false);
  const start = async (id) => { if (busy) return; setBusy(true); await createProject({ template: id, sdk: S.defaultSdk }); setBusy(false); };
  return html`<div class="welcome">
    <h1>Write, run and measure .NET code. Instantly.</h1>
    <p class="lead">Pick a template to start. Each project is a real .NET project on disk, with any SDK you have installed, NuGet packages, databases and built-in performance metrics for code, LINQ and queries.</p>
    ${S.projects.length > 0 && html`<div class="h">Recent</div><div class="recent">${S.projects.slice(0, 6).map((p) => html`<button key=${p.name} class="btn" onClick=${() => openProject(p.name)}>${icon('layers', 14)} ${p.name} <span class="muted">${p.tfm}</span></button>`)}</div>`}
    <div class="h">Start with a template ${busy && html`<span class="spinner"></span>`}</div>
    <${TemplateGrid} selected=${null} onPick=${start} />
    ${S.sdks.length === 0 && html`<div class="banner warn" style="margin-top:20px">${icon('alert')}<div><b>No .NET SDK detected.</b> Open <b>.NET SDKs</b> in the left rail and install one. It takes a minute and needs no admin rights.</div></div>`}
  </div>`;
}

// ───────────── editor area ─────────────
function EditorArea() {
  if (!S.project) return html`<section class="editor-area"><${Welcome} /></section>`;
  const active = S.tabs.find((t) => t.id === S.active);
  const fileActive = active?.kind === 'file';
  return html`<section class="editor-area">
    <div class="tabs">${S.tabs.map((t) => {
      const on = t.id === S.active;
      const name = t.kind === 'file' ? t.path.split('/').pop() : `SQL · ${t.label || t.conn.replace('sqlite:', '')}`;
      return html`<div key=${t.id} class=${cx('tab', on && 'on')} onClick=${() => activateTab(t.id)} onAuxClick=${() => closeTab(t.id)} title=${t.path || t.conn}>
        ${t.kind === 'file' ? fileIcon(t.path) : icon('database', 14)}<span>${name}</span>
        ${t.kind === 'file' && S.dirty[t.path] ? html`<span class="dirty"></span>` : html`<span class="x" onClick=${(e) => { e.stopPropagation(); closeTab(t.id); }}>${icon('x', 13)}</span>`}
      </div>`;
    })}</div>
    <${EditorView} visible=${fileActive} />
    ${active?.kind === 'sql' && html`<${SqlConsole} key=${active.id} tab=${active} />`}
    ${!active && html`<div class="hint" style="margin:auto"><b>No file open</b>Pick a file from the explorer or press ${mod()}K.</div>`}
  </section>`;
}

// ───────────── bottom panel ─────────────
function Bottom() {
  const r = S.run;
  const errors = r.diags.filter((d) => d.sev === 'error').length;
  const warnings = r.diags.length - errors;
  const tabs = [
    ['output', 'terminal', 'Output', null],
    ['metrics', 'chart', 'Metrics', r.benches.length + r.times.length || null],
    ['queries', 'database', 'Queries', r.sqls.length || null],
    ['tables', 'table', 'Tables', r.tables.length || null],
    ['problems', 'alert', 'Problems', errors || warnings || null],
  ];
  const state = S.bottomState;
  return html`<section class="bottom">
    <${Resizer} axis="h" onDrag=${(e) => { const h = window.innerHeight - e.clientY - 26; setBottomH(Math.min(window.innerHeight - 220, Math.max(120, h))); if (S.bottomState !== 'open') set({ bottomState: 'open' }); }} />
    <div class="btabs">
      ${tabs.map(([id, icn, label, count]) => html`<button key=${id} class=${cx('btab', S.bottom === id && 'on')} onClick=${() => setBottom(id)}>
        ${icon(icn, 14)}${label}${count != null && html`<span class=${cx('c', id === 'problems' && (errors ? 'err' : 'warn'), id !== 'problems' && 'accent')}>${count}</span>`}</button>`)}
      <div class="grow"></div>
      ${S.project && html`<button class="btn ghost icon sm" title="Reveal project folder" onClick=${() => revealProject()}>${icon('folder', 14)}</button>`}
      <button class="btn ghost icon sm" title=${state === 'max' ? 'Restore' : 'Maximize panel'} onClick=${() => set({ bottomState: state === 'max' ? 'open' : 'max' })}>${icon(state === 'max' ? 'minimize' : 'expand', 14)}</button>
      <button class="btn ghost icon sm" title=${state === 'closed' ? 'Show panel' : 'Hide panel'} onClick=${() => set({ bottomState: state === 'closed' ? 'open' : 'closed' })}>${icon('chevdown', 14)}</button>
    </div>
    ${state !== 'closed' && html`<div class="bbody">
      ${S.bottom === 'output' && html`<${OutputPanel} />`}${S.bottom === 'metrics' && html`<${MetricsPanel} />`}
      ${S.bottom === 'queries' && html`<${QueriesPanel} />`}${S.bottom === 'tables' && html`<${TablesPanel} />`}${S.bottom === 'problems' && html`<${ProblemsPanel} />`}
    </div>`}
  </section>`;
}

// ───────────── status bar ─────────────
function Statusbar() {
  const r = S.run;
  const dot = r.status === 'building' || r.status === 'running' ? 'busy' : r.status === 'failed' ? 'err' : 'ok';
  const text = r.status === 'building' ? 'Building…' : r.status === 'running' ? 'Running…' : r.status === 'done' ? `Done in ${fmtMs(r.done?.totalMs)}` : r.status === 'failed' ? 'Failed' : r.status === 'cancelled' ? 'Stopped' : 'Ready';
  return html`<footer class="statusbar">
    <span><span class=${cx('dot', dot)}></span>${text}</span>
    ${S.info && html`<span class="mono">${S.info.tfm} · ${S.info.config}</span>`}
    ${S.info && html`<span class="mono" title="Projects folder">${S.project}</span>`}
    <span class="grow"></span>
    <span>${S.os}${S.cores ? ` · ${S.cores} cores` : ''}</span>
  </footer>`;
}

// ───────────── root ─────────────
export function App() {
  useStore();
  useEffect(() => {
    const onKey = (e) => {
      const m = e.metaKey || e.ctrlKey;
      if (m && e.key === 'Enter') { e.preventDefault(); run(); }
      else if (m && e.key.toLowerCase() === 'k') { e.preventDefault(); set({ palette: !S.palette }); }
      else if (m && e.key.toLowerCase() === 's') { e.preventDefault(); const t = S.tabs.find((x) => x.id === S.active); if (t?.kind === 'file') saveAndRun(t.path); }
      else if (m && e.key.toLowerCase() === 'b') { e.preventDefault(); setView(S.view); }
      else if (m && e.key.toLowerCase() === 'j') { e.preventDefault(); set({ bottomState: S.bottomState === 'closed' ? 'open' : 'closed' }); }
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, []);

  if (!S.ready) return html`<div style="height:100%;display:grid;place-items:center"><div class="col" style="align-items:center"><div class="logo" style="width:46px;height:46px;font-size:16px">.N</div><span class="spinner"></span></div></div>`;
  if (S.error) return html`<div class="hint" style="padding-top:20vh"><b>Could not reach the Playground server</b>${S.error}</div>`;

  const bs = S.bottomState;
  return html`<div class=${cx('shell', !S.sidebarOpen && 'no-sidebar')} style=${{ '--sidebar-w': `${S.sidebarW}px`, '--bottom-h': `${S.bottomH}px` }}>
    <${Topbar} />
    <${Rail} />
    ${S.sidebarOpen && html`<${Sidebar} />`}
    <main class=${cx('main', bs === 'closed' && 'bottom-closed', bs === 'max' && 'bottom-max')}>
      <${EditorArea} />
      <${Bottom} />
    </main>
    <${Statusbar} />
    <${Dialogs} />
  </div>`;
}
