// Sidebar views: Files, Projects, Packages, Databases, SDKs.
import { html, icon, cx, useState, useEffect, useRef, fileIcon, timeAgo } from './ui.js';
import { api, enc } from './api.js';
import {
  S, set, notify, toast, openFile, openSql, newFile, deleteFile, renameFile, openProject, deleteProject, renameProject, duplicateProject, exportProject, importProject,
  revealProject, cleanProject, updateSettings, addPackage, removePackage, refreshDatabases, reloadDatabases, refreshConnections, toggleLink, defaultConnection, refreshSdks, setSdk, confirmDialog,
} from './store.js';
import { Dropdown, Switch, Empty } from './widgets.js';

const Head = ({ title, children }) => html`<div class="side-head"><span class="grow">${title}</span>${children}</div>`;
const IconBtn = ({ icn, title, onClick, cls, disabled, busy }) => html`<button class=${cx('btn ghost icon sm', cls)} title=${title} disabled=${disabled} onClick=${(e) => { e.stopPropagation(); onClick(e); }}>${busy ? '...' : icon(icn, 15)}</button>`;

// ═════════════════════════ Files ═════════════════════════
function buildTree(files) {
  const root = { dirs: new Map(), files: [] };
  for (const f of files) {
    const parts = f.path.split('/');
    let node = root;
    for (const d of parts.slice(0, -1)) { if (!node.dirs.has(d)) node.dirs.set(d, { dirs: new Map(), files: [] }); node = node.dirs.get(d); }
    node.files.push(f);
  }
  return root;
}

function TreeNode({ node, depth, prefix, closed, toggle }) {
  return html`<${Frag}>
    ${[...node.dirs.entries()].map(([name, child]) => {
      const key = prefix + name;
      const isClosed = closed.has(key);
      return html`<${Frag} key=${key}>
        <div class="item" style=${{ paddingLeft: 8 + depth * 14 }} onClick=${() => toggle(key)}>
          <span style=${{ transform: isClosed ? 'none' : 'rotate(90deg)', transition: 'transform .12s', display: 'inline-flex' }}>${icon('chevright', 13)}</span>${icon('folder', 15)}<span>${name}</span></div>
        ${!isClosed && html`<${TreeNode} node=${child} depth=${depth + 1} prefix=${key + '/'} closed=${closed} toggle=${toggle} />`}
      <//>`;
    })}
    ${node.files.map((f) => {
      const name = f.path.split('/').pop();
      const on = S.active === 'file:' + f.path;
      return html`<div key=${f.path} class=${cx('item', on && 'on')} style=${{ paddingLeft: 8 + depth * 14 + 4 }} onClick=${() => openFile(f.path)}>
        ${fileIcon(f.path)}<span class="ellipsis">${name}</span>
        ${S.dirty[f.path] && html`<span class="pill warn" style="height:16px;padding:0 6px;font-size:9px">●</span>`}
        <span class="acts">${name !== 'app.csproj' && !(S.singleFile && f.path === 'Program.cs') && html`<${IconBtn} icn="edit" title="Rename" onClick=${() => renameFile(f.path)} /><${IconBtn} icn="trash" title="Delete" onClick=${() => deleteFile(f.path)} />`}</span>
      </div>`;
    })}
  <//>`;
}
function Frag({ children }) { return children; }

export function FilesView() {
  const [closed, setClosed] = useState(new Set());
  const toggle = (k) => { const n = new Set(closed); n.has(k) ? n.delete(k) : n.add(k); setClosed(n); };
  if (!S.project) return html`<${Head} title="Files" /><${Empty} icn="folder" title="No project open">Create one to get started.<//>`;
  const tree = buildTree(S.files);
  const info = S.info;
  return html`<${Head} title="Files">
      <${IconBtn} icn="plus" title="New file" onClick=${newFile} />
      <${IconBtn} icn="external" title="Reveal in ${S.platform === 'mac' ? 'Finder' : 'Explorer'}" onClick=${() => revealProject()} />
    <//>
    <div class="side-body">
      <div class="section-label">${S.project}</div>
      <${TreeNode} node=${tree} depth=${0} prefix="" closed=${closed} toggle=${toggle} />

      <div class="section-label">Run settings</div>
      <div class="card col" style="gap:10px">
        <div><label class="lbl" style="margin:0 0 5px">Command-line arguments</label>
          <input class="field" placeholder='e.g. --verbose "hello world"' value=${info?.args || ''} onChange=${(e) => updateSettings({ args: e.currentTarget.value })} /></div>
        <div class="row"><span class="t2 grow">Target framework</span><span class="pill accent mono">${info?.tfm}</span></div>
        <div class="row"><span class="t2 grow">SDK</span><span class="pill mono">${info?.sdk || '—'}</span></div>
        <button class="btn sm" onClick=${cleanProject}>${icon('broom', 14)} Clear build cache</button>
      </div>
    </div>`;
}

// ═════════════════════════ Projects ═════════════════════════
export function ProjectsView() {
  const tplIcon = (id) => S.templates.find((t) => t.id === id)?.icon || 'file';
  return html`<${Head} title="Projects">
      <${IconBtn} icn="upload" title="Import a project (.zip)" onClick=${importProject} />
      <${IconBtn} icn="plus" title="New project" onClick=${() => set({ dialog: { type: 'newProject' } })} />
    <//>
    <div class="side-body">
      ${S.projects.length === 0 && html`<${Empty} icn="layers" title="No projects yet"><button class="btn primary" onClick=${() => set({ dialog: { type: 'newProject' } })}>${icon('plus')} New project</button><//>`}
      ${S.projects.map((p) => html`<div key=${p.name} class=${cx('item', S.project === p.name && 'on')} onClick=${() => openProject(p.name)}>
        ${icon(tplIcon(p.template), 16)}<div class="grow"><div class="ellipsis">${p.name}</div><div class="muted" style="font-size:11px">${p.tfm} · ${timeAgo(p.updated)}</div></div>
        <span class="acts"><${IconBtn} icn="copy" title="Duplicate" onClick=${() => duplicateProject(p.name)} /><${IconBtn} icn="download" title="Export as .zip" onClick=${() => exportProject(p.name)} /><${IconBtn} icn="edit" title="Rename" onClick=${() => renameProject(p.name)} /><${IconBtn} icn="trash" title="Delete" onClick=${() => deleteProject(p.name)} /></span>
      </div>`)}
      <div style="padding:10px 4px"><button class="btn sm ghost" onClick=${() => revealProject(null)}>${icon('folder', 14)} Open projects folder</button></div>
    </div>`;
}

// ═════════════════════════ Packages ═════════════════════════
function VersionMenu({ id, current }) {
  const [versions, setVersions] = useState(null);
  return html`<${Dropdown} trigger=${() => html`<button class="btn sm ghost mono" title="Change version" disabled=${!!S.pkgBusy} onClick=${() => !versions && api.get(`/api/nuget/${enc(id)}/versions`).then(setVersions).catch(() => setVersions([]))}>${current} ${icon('chevdown', 12)}</button>`}>
    ${(close) => html`<div class="menu-title">Versions</div>${versions === null ? html`<div class="menu-item muted">Loading…</div>`
      : versions.length === 0 ? html`<div class="menu-item muted">Could not load versions (offline?)</div>`
      : versions.map((v) => html`<button key=${v} class=${cx('menu-item mono', v === current && 'on')} onClick=${() => { close(); if (v !== current) addPackage(id, v); }}>${v}</button>`)}`}
  <//>`;
}

export function PackagesView() {
  const [q, setQ] = useState('');
  const [pre, setPre] = useState(false);
  const [res, setRes] = useState({ loading: true, online: true, hits: [] });
  const seq = useRef(0);
  const [updates, setUpdates] = useState({});
  const installedKey = S.packages.map((p) => `${p.id}@${p.version}`).join();

  useEffect(() => {
    let live = true;
    setUpdates({});
    if (S.project && installedKey) {
      api.get(`/api/projects/${enc(S.project)}/packages/updates`)
        .then((list) => live && setUpdates(Object.fromEntries(list.map((u) => [u.id, u.latest])))).catch(() => {});
    }
    return () => { live = false; };
  }, [S.project, installedKey]);

  useEffect(() => {
    const my = ++seq.current;
    setRes((r) => ({ ...r, loading: true }));
    const t = setTimeout(() => {
      api.get(`/api/nuget/search?q=${enc(q)}&pre=${pre}`).then((r) => { if (my === seq.current) setRes({ loading: false, ...r }); })
        .catch(() => { if (my === seq.current) setRes({ loading: false, online: false, hits: [] }); });
    }, q ? 280 : 0);
    return () => clearTimeout(t);
  }, [q, pre]);

  if (!S.project) return html`<${Head} title="Packages" /><${Empty} icn="package" title="No project open">Open a project to manage its NuGet packages.<//>`;
  const installed = new Map(S.packages.map((p) => [p.id.toLowerCase(), p]));
  const adding = S.pkgRemoving ? null : S.pkgBusy, removing = S.pkgRemoving ? S.pkgBusy : null;
  return html`<${Head} title="NuGet packages" />
    <div class="side-body">
      ${S.pkgBusy && html`<div class="banner info" role="status" style="margin:4px 0"><span class="spinner"></span>
        <div class="grow"><b>${removing ? 'Removing' : 'Installing'} ${S.pkgBusy}…</b><div>${removing ? 'Updating the project references.' : 'Downloading and restoring. The first time can take a minute.'}</div>
          <div class="progress indeterminate" style="margin-top:8px"><i></i></div></div></div>`}
      <div class="section-label">Installed · ${S.packages.length}</div>
      ${S.problem && html`<div class="banner warn" role="alert" style="margin:4px 0">${icon('info')}<div>${S.problem}</div></div>`}
      ${S.packages.length === 0 && !S.problem && html`<div class="muted" style="padding:2px 8px 8px">No packages yet. Search below to add one.</div>`}
      ${S.packages.map((p) => html`<div key=${p.id}>
        <div class="item">${icon('package', 15)}<span class="grow ellipsis" title=${p.id}>${p.id}</span><${VersionMenu} id=${p.id} current=${p.version} />
          <span class=${cx('acts', removing === p.id && 'busy')} style="margin-left:0"><${IconBtn} icn="x" title="Remove" busy=${removing === p.id} disabled=${!!S.pkgBusy} onClick=${() => removePackage(p.id)} /></span></div>
        ${updates[p.id] && html`<button class="btn sm ghost" style="margin:0 0 4px 27px" title=${`Update ${p.id} from ${p.version} to ${updates[p.id]}`} disabled=${!!S.pkgBusy} onClick=${() => addPackage(p.id, updates[p.id])}>
          ${adding === p.id ? html`<span class="spinner"></span>` : icon('upload', 13)} Update to <span class="mono">${updates[p.id]}</span></button>`}
      </div>`)}

      <div class="section-label">${q ? 'Search results' : 'Popular on nuget.org'}</div>
      <div class="search">${icon('search', 15)}<input placeholder="Search packages…" value=${q} onInput=${(e) => setQ(e.currentTarget.value)} /></div>
      <label class="row t2" style="margin:8px 4px 4px;font-size:12px;cursor:pointer"><${Switch} on=${pre} onChange=${setPre} /> Include prereleases</label>
      ${!res.online && html`<div class="banner info" style="margin:8px 0">${icon('info')}<div>You appear to be offline. Installed packages still work from the local NuGet cache.</div></div>`}
      ${res.loading && res.hits.length === 0 && [1, 2, 3, 4].map((i) => html`<div class="pkg" key=${i}><div class="skeleton" style="width:60%"></div><div class="skeleton" style="width:90%"></div></div>`)}
      ${res.hits.map((h) => {
        const have = installed.get(h.id.toLowerCase());
        return html`<div class="pkg" key=${h.id}>
          <div class="name"><span class="ellipsis grow">${h.id}</span>${h.verified && html`<span class="info" title="Verified owner">${icon('check', 13)}</span>`}
            ${have ? html`<span class="pill ok">added</span>` : html`<button class="btn sm primary" disabled=${!!S.pkgBusy} onClick=${() => addPackage(h.id)}>${adding === h.id ? '...' : html`${icon('plus', 13)} Add`}</button>`}</div>
          <div class="desc">${h.description || ''}</div>
          <div class="row muted" style="font-size:11px"><span class="mono">${h.version}</span><span>·</span><span>${compact(h.downloads)} downloads</span></div>
        </div>`;
      })}
    </div>`;
}
const compact = (n) => (n >= 1e9 ? `${(n / 1e9).toFixed(1)}B` : n >= 1e6 ? `${(n / 1e6).toFixed(1)}M` : n >= 1e3 ? `${(n / 1e3).toFixed(0)}K` : `${n}`);

// ═════════════════════════ Databases ═════════════════════════
function SchemaTree({ connId }) {
  const [state, setState] = useState({ loading: true, tables: [], error: null });
  useEffect(() => {
    let live = true;
    api.get(`/api/db/schema?id=${enc(connId)}`).then((t) => live && setState({ loading: false, tables: t, error: null })).catch((e) => live && setState({ loading: false, tables: [], error: e.message }));
    return () => { live = false; };
  }, [connId, S.schemaRev, S.run.status === 'done' ? S.run.seq : 0]);
  if (state.loading) return html`<div class="skeleton" style="margin:6px 10px;width:70%"></div>`;
  if (state.error) return html`<div class="muted" style="padding:4px 12px;font-size:11.5px">${state.error}</div>`;
  if (state.tables.length === 0) return html`<div class="muted" style="padding:4px 12px;font-size:11.5px">No tables yet. Run a project that creates some.</div>`;
  return html`<div style="padding-left:14px">${state.tables.map((t) => html`<div key=${t.name} class="item" style="min-height:26px" title=${t.columns.map((c) => `${c.name}: ${c.type}`).join('\n')}
    onClick=${() => openSql(connId, undefined, selectAll(connId, t.name))}>
    ${icon('table', 14)}<span class="ellipsis grow">${t.name}</span><span class="meta">${t.columns.length}</span></div>`)}</div>`;
}
const providerOf = (id) => (id.startsWith('sqlite:') ? 'sqlite' : S.connections.find((c) => c.id === id)?.provider || 'sqlite');
const selectAll = (id, name) => (providerOf(id) === 'sqlserver' ? `select top 100 * from ${quote(id, name)};` : `select * from ${quote(id, name)} limit 100;`);
const quote = (id, name) => (providerOf(id) === 'sqlserver' ? `[${name.replace('.', '].[')}]` : providerOf(id) === 'mysql' ? `\`${name}\`` : `"${name.replace('.', '"."')}"`);

function ConnRow({ c, container }) {
  const [open, setOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const linked = (S.info?.connections || []).includes(c.id);
  const running = !c.docker || container?.state === 'running';
  const act = async (action) => {
    setBusy(true);
    try { const r = await api.post(`/api/docker/${enc(c.docker.container)}/${action}`); if (!r.ok) toast(r.output || 'Docker command failed', 'err'); await refreshDatabases(); } catch (e) { toast(e.message, 'err'); }
    setBusy(false);
  };
  const test = async () => {
    setBusy(true);
    try { const r = await api.post('/api/db/test', { id: c.id }); toast(r.ok ? `Connected in ${r.ms.toFixed(0)} ms · ${r.version}` : `Could not connect: ${r.error}`, r.ok ? 'ok' : 'err'); } catch (e) { toast(e.message, 'err'); }
    setBusy(false);
  };
  const del = async () => {
    const msg = c.docker ? `This removes the “${c.docker.container}” container and its data volume.` : 'Only the saved connection is removed; the database itself is untouched.';
    if (!(await confirmDialog({ title: `Remove “${c.name}”?`, body: msg, confirm: 'Remove', danger: true }))) return;
    try { if (c.docker) await api.post(`/api/docker/${enc(c.docker.container)}/remove`); else await api.del(`/api/db/connections/${enc(c.id)}`); await refreshDatabases(); } catch (e) { toast(e.message, 'err'); }
  };
  return html`<div class="card" style="padding:10px;margin-bottom:8px">
    <div class="row" style="gap:8px">
      <button class="btn ghost icon sm" onClick=${() => setOpen(!open)}>${icon(open ? 'chevdown' : 'chevright', 14)}</button>
      <div class="grow"><div class="row"><b class="ellipsis">${c.name}</b><span class=${cx('pill', running ? 'ok' : '')}>${c.docker ? (running ? 'running' : 'stopped') : c.provider}</span></div>
        <div class="muted mono" style="font-size:10.5px">${c.docker ? `${c.provider} · 127.0.0.1:${c.docker.port}` : c.provider}</div></div>
      <${Switch} on=${linked} onChange=${() => toggleLink(c.id)} title="Use in this project (Pg.Connection)" />
    </div>
    <div class="row" style="margin-top:8px;flex-wrap:wrap;gap:6px">
      <button class="btn sm" disabled=${!running} onClick=${() => openSql(c.id, c.name)}>${icon('terminal', 13)} SQL</button>
      <button class="btn sm" disabled=${busy} onClick=${test}>${busy ? html`<span class="spinner"></span>` : icon('activity', 13)} Test</button>
      ${c.docker && (running ? html`<button class="btn sm" disabled=${busy} onClick=${() => act('stop')}>${icon('square', 12)} Stop</button>` : html`<button class="btn sm" disabled=${busy} onClick=${() => act('start')}>${icon('play', 12)} Start</button>`)}
      <button class="btn sm ghost" onClick=${() => { navigator.clipboard?.writeText(c.connectionString); toast('Connection string copied', 'ok'); }}>${icon('copy', 13)}</button>
      <button class="btn sm ghost danger" onClick=${del}>${icon('trash', 13)}</button>
    </div>
    ${linked && html`<div class="muted" style="font-size:11px;margin-top:8px">In code: <span class="mono">Pg.Connection(${defaultConnection(S.info, S.connections, S.templates) === c.id ? '' : `"${c.name}"`})</span></div>`}
    ${open && running && html`<div style="margin-top:6px"><${SchemaTree} connId=${c.id} /></div>`}
  </div>`;
}

export function DatabasesView() {
  const sqliteId = S.project ? `sqlite:${S.project}` : null;
  const [sqliteOpen, setSqliteOpen] = useState(false);
  const d = S.docker;
  return html`<${Head} title="Databases">
      <${IconBtn} icn="refresh" title="Refresh" onClick=${reloadDatabases} />
      <${IconBtn} icn="plus" title="Add connection" onClick=${() => set({ dialog: { type: 'addConnection' } })} />
    <//>
    <div class="side-body">
      ${S.project && html`<div class="section-label">SQLite · this project</div>
        <div class="card" style="padding:10px">
          <div class="row"><button class="btn ghost icon sm" onClick=${() => setSqliteOpen(!sqliteOpen)}>${icon(sqliteOpen ? 'chevdown' : 'chevright', 14)}</button>
            <div class="grow"><b>data.db</b><div class="muted mono ellipsis" style="font-size:10.5px" title="Pg.SqliteConnectionString">Pg.SqliteConnectionString</div></div>
            <button class="btn sm" onClick=${() => openSql(sqliteId, 'data.db')}>${icon('terminal', 13)} SQL</button></div>
          ${sqliteOpen && html`<div style="margin-top:6px"><${SchemaTree} connId=${sqliteId} /></div>`}
        </div>`}

      <div class="section-label">Docker containers</div>
      ${!d && html`<div class="skeleton" style="width:80%;margin:6px 8px"></div>`}
      ${d && !d.running && html`<div class="banner info" style="margin-bottom:8px">${icon('container')}<div>${d.error}<div style="margin-top:8px"><button class="btn sm" onClick=${refreshDatabases}>${icon('refresh', 13)} Check again</button></div></div></div>`}
      ${d?.running && html`<div class="row" style="flex-wrap:wrap;gap:6px;margin:0 0 10px"><span class="pill ok">Docker ${d.version}</span>
        ${S.dockerKinds.map((k) => html`<button key=${k.kind} class="btn sm" onClick=${() => set({ dialog: { type: 'createContainer', kind: k } })}>${icon('plus', 13)} ${k.label.replace(/ [\d.]+$/, '')}</button>`)}</div>`}

      ${S.connections.length === 0 && d?.running && html`<div class="muted" style="padding:4px 8px 10px">One click creates a database bound to 127.0.0.1 with a persistent volume.</div>`}
      <div class="section-label">Connections</div>
      ${S.connections.length === 0 && html`<div class="muted" style="padding:2px 8px">None saved. Create a container above or add your own connection string.</div>`}
      ${S.connections.map((c) => html`<${ConnRow} key=${c.id} c=${c} container=${S.containers.find((x) => x.name === c.docker?.container)} />`)}
    </div>`;
}

// ═════════════════════════ SDKs ═════════════════════════
export function SdksView() {
  const [avail, setAvail] = useState({ loading: true, channels: [], offline: false });
  useEffect(() => { api.get('/api/sdks/available').then((r) => setAvail({ loading: false, ...r })).catch(() => setAvail({ loading: false, channels: [], offline: true })); }, [S.sdks.length]);
  const uninstall = async (s) => {
    if (!(await confirmDialog({ title: `Remove SDK ${s.version}?`, body: 'Projects pinned to this version will not run until you pick another SDK for them, unless a newer patch of it is installed.', confirm: 'Remove', danger: true }))) return;
    try { set({ sdks: await api.del(`/api/sdks/${enc(s.version)}`) }); } catch (e) { toast(e.message, 'err'); }
  };
  const channelRow = (c) => html`<div class="item" key=${c.channel}>${icon('download', 15)}<div class="grow"><div><b>.NET ${c.channel}</b> <span class="muted">${c.releaseType.toUpperCase()} · ${c.support}</span></div>
    <div class="muted mono" style="font-size:11px">SDK ${c.latestSdk}</div></div>
    ${c.installed ? html`<span class="pill ok">installed</span>` : null}
    <button class="btn sm" onClick=${() => set({ dialog: { type: 'installSdk', channel: c } })}>${c.installed ? 'Update' : 'Install'}</button></div>`;
  return html`<${Head} title=".NET SDKs"><${IconBtn} icn="refresh" title="Rescan" onClick=${refreshSdks} /><//>
    <div class="side-body">
      <div class="section-label">Installed · ${S.sdks.length}</div>
      ${S.sdks.length === 0 && html`<div class="banner warn">${icon('alert')}<div>No SDK found. Install one below to build and run code.</div></div>`}
      ${S.sdks.map((s) => html`<div key=${s.version} class=${cx('item', S.info?.sdk === s.version && 'on')} onClick=${() => S.project && s.version !== S.info?.sdk && setSdk(s.version)} title=${s.dotnet}>
        ${icon('cpu', 15)}<div class="grow"><div class="mono">${s.version}</div><div class="muted" style="font-size:11px">net${s.channel} · ${s.managed ? 'installed by Playground' : 'system'}</div></div>
        ${s.lts && html`<span class="pill accent">LTS</span>`}${s.preview && html`<span class="pill warn">preview</span>`}
        ${S.info?.sdk === s.version ? html`<span class="pill ok">in use</span>` : null}
        ${s.managed && html`<span class="acts"><${IconBtn} icn="trash" title="Remove" onClick=${() => uninstall(s)} /></span>`}
      </div>`)}
      <div class="muted" style="padding:6px 8px;font-size:11.5px">Click an SDK to make the current project use it. The project's target framework follows the SDK.</div>

      <div class="section-label">Available to install</div>
      ${avail.loading && [1, 2, 3].map((i) => html`<div class="skeleton" key=${i} style="margin:8px"></div>`)}
      ${avail.offline && html`<div class="banner info" style="margin-bottom:8px">${icon('info')}<div>Couldn't reach the .NET release feed${avail.channels.length ? '; showing the last known list' : ''}.</div></div>`}
      ${avail.channels.filter((c) => c.support !== 'eol').map(channelRow)}
      ${avail.channels.some((c) => c.support === 'eol') && html`<details>
        <summary class="section-label" style="cursor:pointer">Out of support</summary>
        <div class="muted" style="padding:0 8px 6px;font-size:11.5px">No more security fixes. Use them only to run or reproduce older code.</div>
        ${avail.channels.filter((c) => c.support === 'eol').map(channelRow)}
      </details>`}
      <div class="muted" style="padding:10px 8px;font-size:11.5px">SDKs are installed with Microsoft's official <span class="mono">dotnet-install</span> script into <span class="mono">${S.home}/.data/dotnet</span>. No admin rights; your system install is untouched.</div>
    </div>`;
}
