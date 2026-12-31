// SQL console tab: Monaco (sql) on top, result grids below. Works for project SQLite files, Docker containers and saved connections.
import { html, icon, cx, useRef, useEffect, fmtMs, fmtInt } from './ui.js';
import { api } from './api.js';
import { S, toast, takeSql, startRun, endRun, confirmDialog } from './store.js';
import { loadMonaco } from './editor.js';
import { prefs } from './prefs.js';
import { DataGrid } from './panels.js';
import { compare } from './bench.js';
import { unfiltered } from './sqlguard.js';

const providerOf = (id) => (id.startsWith('sqlite:') ? 'sqlite' : S.connections.find((c) => c.id === id)?.provider || 'sqlite');
const DEFAULT = '-- Ctrl/⌘ + Enter runs the selection (or everything)\nselect 1 as hello;';

const noWhere = ({ verb, table }) => `${verb} on ${table} has no WHERE: it ${verb === 'DELETE' ? 'deletes' : 'changes'} every row.`;

const Warning = (text, key) => html`<div key=${key} class="banner warn">${icon('alert')}<div class="sel">${text}</div></div>`;

function Benchmark({ result }) {
  const { sameRows, queries } = compare(result.queries);
  return html`<div style="display:flex;flex-direction:column;gap:10px">
    ${result.timedOut && Warning('The benchmark ran out of time, so these timings are incomplete. A query with only its first run is not ranked.')}
    ${result.notice && Warning(result.notice)}
    ${!sameRows && Warning('These queries return different numbers of rows, so only those that return the same number are compared.')}
    <div class="grid-wrap"><table class="dgrid">
      <thead><tr><th>#</th><th>Query</th><th>Median</th><th></th><th>Rows</th><th>Min</th><th>95%</th><th>Runs</th></tr></thead>
      <tbody>${queries.map((q, i) => html`<tr key=${i}>
        <td>${i + 1}</td><td title=${q.sql} style="white-space:normal;min-width:170px;max-width:240px;word-break:break-word">${q.sql.replace(/\s+/g, ' ')}</td>
        <td><b>${fmtMs(q.medianMs)}</b></td>
        <td>${q.runs === 0 ? html`<span class="pill">${q.rows == null ? 'not measured' : 'first run only'}</span>`
          : q.verdict && html`<span class=${cx('pill', q.verdict === 'fastest' && 'ok')}>${q.verdict}</span>`}</td>
        <td>${q.rows == null ? '–' : fmtInt(q.rows)}</td><td>${q.runs ? fmtMs(q.minMs) : '–'}</td><td>${q.runs ? fmtMs(q.p95Ms) : '–'}</td><td>${q.runs}</td></tr>`)}</tbody>
    </table></div>
    ${queries.map((q, i) => q.warnings.map((w, n) => Warning(queries.length > 1 ? `Query ${i + 1}: ${w}` : w, `${i}-${n}`)))}
    ${queries.map((q, i) => html`<details key=${i}><summary class="muted">Plan of query ${i + 1}</summary><pre class="sqlfull">${q.plan}</pre></details>`)}
    <div class="muted" style="font-size:11.5px">Measured on this computer with this data${queries.some((q) => q.runs && q.runs < 5) ? ', and slow queries ran only a few times' : ''}. A small table may be read whole even with an index, and what is fast with few rows may not be with many.</div>
  </div>`;
}

export function SqlConsole({ tab }) {
  const host = useRef(null);
  const ed = useRef(null);
  // Kept on the tab, so that a console rebuilt while a request is in flight still gets its answer.
  const res = tab.res;
  const busy = tab.busy || '';
  const key = `pg.sql.${tab.conn}`;

  const exec = async (path = '/api/db/query') => {
    const e = ed.current;
    if (!e) return;
    const sel = e.getSelection();
    let text = sel && !sel.isEmpty() ? e.getModel().getValueInRange(sel) : e.getValue();
    if (!text.trim()) return;
    const risky = unfiltered(text, providerOf(tab.conn));
    if (path === '/api/db/query' && risky.length) {
      document.activeElement?.blur(); // so that typing in the editor cannot run it again behind the dialog
      const body = `${risky.map(noWhere).join(' ')} This cannot be undone.`;
      if (!(await confirmDialog({ title: 'Run without WHERE?', body, confirm: 'Run anyway', danger: true }))) return;
    }
    const run = startRun(tab.id, path);
    let next;
    try { next = { ...await api.post(path, { id: tab.conn, sql: text, maxRows: 500 }), plan: path === '/api/db/explain' }; } catch (err) { next = { error: err.message, sets: [], ms: 0 }; }
    if (next.plan && !next.error && risky.length) next.warnings = [...risky.map(noWhere), ...(next.warnings || [])];
    endRun(tab.id, run, next);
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
      <button class="btn sm primary" disabled=${!!busy} onClick=${() => exec()}>${busy === '/api/db/query' ? html`<span class="spinner"></span>` : icon('play', 12)} Run</button>
      ${provider !== 'sqlserver' && html`<button class="btn sm" disabled=${!!busy} onClick=${() => exec('/api/db/explain')} title="Show the plan of a single statement, selected or alone in the editor. It is not run.">${icon('activity', 13)} Explain</button>
      <button class="btn sm" disabled=${!!busy} onClick=${() => exec('/api/db/benchmark')} title="Time each SELECT in the selection or the editor many times and compare them. Separate several with ';'. Only reads run.">${busy === '/api/db/benchmark' ? html`<span class="spinner"></span>` : icon('gauge', 13)} Benchmark</button>`}
      <span class="muted">${tab.label || tab.conn} · ${provider}</span><span class="grow"></span>
      ${res && !res.error && !res.queries && html`<span class="pill ok">${fmtMs(res.ms)}</span>`}
    </div>
    <div class="sql-results">
      ${!res && html`<div class="hint"><b>Run a query</b>Results appear here. Click a table in the Databases panel to preview its rows.</div>`}
      ${res?.error && html`<div class="banner err">${icon('alert')}<div class="sel">${res.error}</div></div>`}
      ${res?.queries && html`<${Benchmark} result=${res} />`}
      ${res?.plan && res.warnings?.map(Warning)}
      ${res?.plan && !res.error && !res.warnings?.length && html`<div class="banner info">${icon('check')}<div>No full table scan or extra sort in this plan.</div></div>`}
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
