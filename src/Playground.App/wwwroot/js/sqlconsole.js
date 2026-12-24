// SQL console tab: Monaco (sql) on top, result grids below. Works for project SQLite files, Docker containers and saved connections.
import { html, icon, cx, useRef, useEffect, useState, fmtMs, fmtInt } from './ui.js';
import { api } from './api.js';
import { S, toast, takeSql, keepResult } from './store.js';
import { loadMonaco } from './editor.js';
import { prefs } from './prefs.js';
import { DataGrid } from './panels.js';

const providerOf = (id) => (id.startsWith('sqlite:') ? 'sqlite' : S.connections.find((c) => c.id === id)?.provider || 'sqlite');
const DEFAULT = '-- Ctrl/⌘ + Enter runs the selection (or everything)\nselect 1 as hello;';

export function SqlConsole({ tab }) {
  const host = useRef(null);
  const ed = useRef(null);
  const [res, setRes] = useState(tab.res);
  const [busy, setBusy] = useState(false);
  const key = `pg.sql.${tab.conn}`;

  const exec = async (path = '/api/db/query') => {
    const e = ed.current;
    if (!e) return;
    const sel = e.getSelection();
    let text = sel && !sel.isEmpty() ? e.getModel().getValueInRange(sel) : e.getValue();
    if (!text.trim()) return;
    setBusy(true);
    let next;
    try { next = { ...await api.post(path, { id: tab.conn, sql: text, maxRows: 500 }), plan: path === '/api/db/explain' }; } catch (err) { next = { error: err.message, sets: [], ms: 0 }; }
    keepResult(tab.id, next);
    setRes(next);
    setBusy(false);
  };

  useEffect(() => {
    let disposed = false;
    loadMonaco().then((m) => {
      if (disposed || !host.current) return;
      const asked = takeSql(tab.id);
      const initial = asked || prefs.get(key, '') || DEFAULT;
      ed.current = m.editor.create(host.current, {
        value: initial, language: 'sql', theme: S.theme === 'light' ? 'pg-light' : 'pg-dark', automaticLayout: true, minimap: { enabled: false },
        fontFamily: '"JetBrains Mono", ui-monospace, Menlo, Consolas, monospace', fontSize: 13, lineHeight: 21, scrollBeyondLastLine: false,
        padding: { top: 12, bottom: 12 }, renderLineHighlight: 'gutter', fixedOverflowWidgets: true,
      });
      prefs.set(key, initial);
      ed.current.onDidChangeModelContent(() => prefs.set(key, ed.current.getValue(), 500));
      ed.current.addCommand(m.KeyMod.CtrlCmd | m.KeyCode.Enter, () => exec());
      if (asked) exec();
    });
    return () => { disposed = true; if (ed.current) { prefs.flush(); ed.current.dispose(); ed.current = null; } };
  }, [tab.conn]);

  useEffect(() => {
    if (!ed.current) return; // still loading: the effect above picks the query up
    const asked = takeSql(tab.id);
    if (asked) { ed.current.setValue(asked); exec(); }
  }, [tab.nonce]);

  const provider = providerOf(tab.conn);

  return html`<div class="sql-split">
    <div class="sql-ed" ref=${host}></div>
    <div class="sql-bar">
      <button class="btn sm primary" disabled=${busy} onClick=${() => exec()}>${busy ? html`<span class="spinner"></span>` : icon('play', 12)} Run</button>
      ${provider !== 'sqlserver' && html`<button class="btn sm" disabled=${busy} onClick=${() => exec('/api/db/explain')} title="Show the plan of a single statement, selected or alone in the editor. It is not run.">${icon('activity', 13)} Explain</button>`}
      <span class="muted">${tab.label || tab.conn} · ${provider}</span><span class="grow"></span>
      ${res && !res.error && html`<span class="pill ok">${fmtMs(res.ms)}</span>`}
    </div>
    <div class="sql-results">
      ${!res && html`<div class="hint"><b>Run a query</b>Results appear here. Click a table in the Databases panel to preview its rows.</div>`}
      ${res?.error && html`<div class="banner err">${icon('alert')}<div class="sel">${res.error}</div></div>`}
      ${res?.sets?.map((s, i) => html`<div key=${i}>
        ${res.plan && s.columns.length === 1
          // A plan in one column is a tree drawn with indents, which table cells would collapse.
          ? html`<pre class="sqlfull">${s.rows.map((r) => r[0]).join('\n')}</pre>`
          : s.columns.length > 0
          ? html`<div class="row muted" style="margin-bottom:6px;font-size:11.5px">${fmtInt(s.rows.length)} row${s.rows.length === 1 ? '' : 's'}${s.truncated ? ' (first 500 shown)' : ''}</div><${DataGrid} columns=${s.columns} rows=${s.rows} />`
          : html`<div class="banner info">${icon('check')}<div>${s.affected >= 0 ? `${fmtInt(s.affected)} row${s.affected === 1 ? '' : 's'} affected` : 'Statement executed'}</div></div>`}
      </div>`)}
    </div>
  </div>`;
}
