// Bottom panels: Output, Metrics, Queries, Tables, Problems.
import { html, icon, cx, useRef, useEffect, useState, useMemo, fmtNs, fmtMs, fmtBytes, fmtRate, fmtInt } from './ui.js';
import { S, set, notify, run, sendInput, toast, pinBaseline } from './store.js';
import { gotoLocation } from './editor.js';
import { loadMonaco } from './editor.js';
import { api, enc } from './api.js';
import { keyOf, baselineFor, snapshot, change } from './compare.js';

// ═════════════════════════ Output ═════════════════════════
function Step({ name, label, phase, active }) {
  if (!phase) return null;
  const st = phase.state;
  const cls = st === 'start' ? 'active' : st === 'ok' ? 'ok' : st === 'fail' ? 'fail' : st === 'cached' ? 'cached' : '';
  return html`<span class=${cx('step', cls)}>
    ${st === 'start' ? html`<span class="spinner"></span>` : st === 'ok' || st === 'cached' ? icon('check') : st === 'fail' ? icon('x') : null}
    ${label}${st === 'cached' ? ' · cached' : ''}
    ${phase.ms != null && st !== 'cached' ? html`<span class="t">${fmtMs(phase.ms)}</span>` : null}
  </span>`;
}

export function OutputPanel() {
  const r = S.run;
  const pre = useRef(null);
  const rendered = useRef(0);
  const owner = useRef(null);
  const input = useRef(null);

  useEffect(() => {
    const el = pre.current;
    if (!el) return;
    if (owner.current !== r.out) { el.textContent = ''; rendered.current = 0; owner.current = r.out; }
    const stick = el.scrollHeight - el.scrollTop - el.clientHeight < 60;
    for (; rendered.current < r.out.length; rendered.current++) {
      const c = r.out[rendered.current];
      if (c.k === 'o') el.appendChild(document.createTextNode(c.s));
      else { const sp = document.createElement('span'); sp.className = c.k === 'e' ? 'e' : c.k === 'l' ? 'l' : ''; sp.textContent = c.s; el.appendChild(sp); }
    }
    if (stick) el.scrollTop = el.scrollHeight;
  });

  const p = r.phases;
  const idle = r.status === 'idle';
  const done = r.done;
  return html`<div class="out">
    ${!idle && html`<div class="pipeline">
      <${Step} name="restore" label="Restore" phase=${p.restore} />
      ${p.restore && p.build ? html`<span class="arrow">→</span>` : null}
      <${Step} name="build" label="Build" phase=${p.build} />
      ${p.build && p.run ? html`<span class="arrow">→</span>` : null}
      <${Step} name="run" label="Run" phase=${p.run} />
      ${done && html`<span class="grow"></span><span class=${cx('pill', done.cancelled ? 'warn' : done.ok ? 'ok' : 'err')}>
        ${done.cancelled ? 'Stopped' : done.ok ? 'Finished' : 'Failed'} · ${fmtMs(done.totalMs)}${done.exitCode ? ` · exit ${done.exitCode}` : ''}</span>`}
    </div>`}
    ${idle && r.out.length === 0 && html`<div class="hint"><b>Ready when you are</b>Press <code>▶ Run</code> or <code>${S.platform === 'mac' ? '⌘' : 'Ctrl'} ↵</code>. Console output streams here.</div>`}
    <pre ref=${pre} style=${{ display: idle && r.out.length === 0 ? 'none' : 'block' }}></pre>
    ${r.status === 'running' && html`<div class="stdin">
      <span class="muted mono">stdin ›</span>
      <input ref=${input} placeholder="Type input for Console.ReadLine() and press Enter" onKeyDown=${(e) => { if (e.key === 'Enter') { sendInput(e.currentTarget.value); e.currentTarget.value = ''; } }} />
      <button class="btn sm" onClick=${() => sendInput('', true)} title="Close standard input (Ctrl+D)">EOF</button>
    </div>`}
  </div>`;
}

// ═════════════════════════ Problems ═════════════════════════
export function ProblemsPanel() {
  const diags = S.run.diags;
  if (diags.length === 0) return html`<div class="hint"><b>No problems</b>Build errors and warnings appear here and as squiggles in the editor.</div>`;
  const order = { error: 0, warning: 1 };
  const sorted = [...diags].sort((a, b) => (order[a.sev] ?? 2) - (order[b.sev] ?? 2));
  return html`<div>${sorted.map((d, i) => html`<div class="diag" key=${i} onClick=${() => d.file && gotoLocation(d.file, d.line, d.col)}>
    <span class=${d.sev === 'error' ? 'err' : 'warn'}>${icon(d.sev === 'error' ? 'x' : 'alert')}</span>
    <div class="grow sel"><span class="code">${d.code}</span> ${d.msg}</div>
    ${d.file && html`<span class="loc">${d.file}:${d.line}:${d.col}</span>`}
  </div>`)}</div>`;
}

// ═════════════════════════ Metrics ═════════════════════════
// Differences against the baseline run; "up" is worse for both time and allocations.
function Delta({ cur, base, field, fmt }) {
  const c = base && change(cur, base[field]);
  if (!c) return null;
  const vs = `vs ${base.pinned ? 'pinned baseline' : 'run'} of ${fmtWhen(base.at)} (${fmt(base[field])})`;
  if (c.dir === 'same') return html`<span class="delta flat" title=${vs}>≈ same</span>`;
  return html`<span class=${cx('delta', c.dir)} title=${vs}>${c.dir === 'up' ? '▲' : '▼'} ${c.pct === null ? 'new' : `${c.pct.toFixed(0)}%`}</span>`;
}

const fmtWhen = (at) => new Date(at).toLocaleString('en', { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit' });

function copyMarkdown(groups) {
  const lines = [];
  for (const [g, items] of groups) {
    if (g) lines.push(`### ${g}`, '');
    lines.push('| Method | Median | Mean | p95 | ops/s | Alloc/op |', '|---|---:|---:|---:|---:|---:|');
    for (const b of items) lines.push(`| ${b.name} | ${fmtNs(b.medianNs)} | ${fmtNs(b.meanNs)} | ${fmtNs(b.p95Ns)} | ${fmtRate(b.opsPerSec)} | ${fmtBytes(b.allocBytesPerOp)} |`);
    lines.push('');
  }
  navigator.clipboard?.writeText(lines.join('\n')).then(() => toast('Benchmark table copied as Markdown', 'ok'));
}

function Stat({ k, v, unit, s, icn }) {
  return html`<div class="stat"><div class="k">${icn && icon(icn, 13)}${k}</div><div class="v">${v}${unit && html`<small>${unit}</small>`}</div>${s && html`<div class="s">${s}</div>`}</div>`;
}

function History() {
  const items = S.history.slice(-24);
  if (items.length < 2) return null;
  const vals = items.map((h) => h.runMs || 0);
  const max = Math.max(...vals, 1);
  return html`<div>
    <div class="h">Run history <span class="sub">program run time, last ${items.length} runs</span></div>
    <div class="card"><div class="spark">${items.map((h, i) => html`<i key=${i} class=${i === items.length - 1 ? 'cur' : ''} style=${{ height: `${Math.max(4, (h.runMs || 0) / max * 100)}%` }}
      title=${`${fmtMs(h.runMs)} · ${h.config} · ${h.sdk}${h.ok ? '' : ' · failed'}`}></i>`)}</div></div>
  </div>`;
}

export function MetricsPanel() {
  const r = S.run;
  const hasData = r.proc || r.benches.length || r.times.length || r.done;
  if (!hasData) {
    if (r.status === 'building' || r.status === 'running') return html`<div class="hint"><span class="spinner"></span><b style="margin-top:10px">Collecting metrics…</b>Results appear as soon as your code reports them.</div>`;
    return html`<div class="hint"><b>No metrics yet</b>Run your project. You get build and run time, CPU, memory and GC for free; add
      <code>Pg.Bench("name", () => …)</code> or <code>Pg.Time(…)</code> to measure specific code.</div>`;
  }

  const debug = r.env && r.env.optimized === false || r.meta?.config === 'Debug';
  const done = r.done, p = r.proc;
  const config = r.meta?.config;
  const pinned = S.baseline;
  const earlier = r.earlier || [];
  const baselines = new Map(r.benches.map((b) => [keyOf(b), baselineFor(earlier, keyOf(b), config, pinned)]));
  const compared = [...baselines.values()].find(Boolean);

  const groups = useMemo(() => {
    const m = new Map();
    for (const b of r.benches) { const g = b.group || ''; if (!m.has(g)) m.set(g, []); m.get(g).push(b); }
    return [...m.entries()];
  }, [r.benches.length]);

  const timeGroups = useMemo(() => {
    const m = new Map();
    for (const t of r.times) { const g = t.group || ''; if (!m.has(g)) m.set(g, []); m.get(g).push(t); }
    return [...m.entries()];
  }, [r.times.length]);

  const cpu = p ? p.userMs + p.kernelMs : null;
  return html`<div class="metrics fade-in">
    ${debug && html`<div class="banner warn">${icon('alert')}<div><b>Debug build.</b> The compiler skips optimizations, so benchmark numbers are not representative. Switch to <b>Release</b> in the toolbar.</div></div>`}

    <div class="stats">
      <${Stat} icn="clock" k="Total" v=${done ? fmtMs(done.totalMs) : '…'} s=${done ? `${done.cached ? 'build cached' : `build ${fmtMs(done.buildMs)}`}${done.restoreMs ? ` · restore ${fmtMs(done.restoreMs)}` : ''}` : ''} />
      <${Stat} icn="play" k="Run" v=${done ? fmtMs(done.runMs) : '…'} s=${r.env ? r.env.runtime : ''} />
      ${p && html`<${Stat} icn="cpu" k="CPU time" v=${fmtMs(cpu)} s=${`${(cpu / Math.max(p.wallMs, 1)).toFixed(1)} cores busy on average of ${r.env?.cores ?? '?'}`} />`}
      ${p && html`<${Stat} icn="layers" k="Peak memory" v=${p.peakMb >= 1 ? p.peakMb.toFixed(0) : '<1'} unit="MB" s=${`heap at exit ${p.heapMb.toFixed(1)} MB`} />`}
      ${p && html`<${Stat} icn="activity" k="Allocated" v=${p.allocMb >= 100 ? p.allocMb.toFixed(0) : p.allocMb.toFixed(1)} unit="MB" s=${`GC ${p.gc0} / ${p.gc1} / ${p.gc2} · paused ${fmtMs(p.pauseMs)}`} />`}
      ${p && html`<${Stat} icn="zap" k="JIT" v=${fmtMs(p.jitMs)} s=${`${fmtInt(p.jitMethods)} methods compiled`} />`}
    </div>

    ${groups.length > 0 && html`<div>
      <div class="h">Benchmarks <span class="sub">steady state · median of ${groups[0][1][0].samples}+ samples</span>
        <span class="grow"></span>
        ${compared && html`<span class="sub">${compared.pinned ? 'vs pinned baseline' : 'vs previous run'} · ${fmtWhen(compared.at)} · SDK ${compared.sdk}</span>`}
        ${pinned && html`<button class="btn sm ghost" onClick=${() => pinBaseline(null)}>Unpin baseline</button>`}
        ${done && html`<button class="btn sm ghost" title="Compare later runs with this one" onClick=${() => pinBaseline(snapshot({ at: new Date().toISOString(), config, sdk: r.meta?.sdk }, r.benches))}>Pin as baseline</button>`}
        <button class="btn sm ghost" onClick=${() => copyMarkdown(groups)}>${icon('copy', 13)} Copy as Markdown</button></div>
      <div class="col" style="gap:12px">${groups.map(([g, items]) => {
        const best = Math.min(...items.map((b) => b.medianNs));
        const worst = Math.max(...items.map((b) => b.medianNs));
        return html`<div class="grp" key=${g}>
          ${g && html`<div class="grp-h">${icon('gauge', 14)} ${g}</div>`}
          <table class="t"><thead><tr><th>Method</th><th class="barcell"></th><th>Median</th><th>Mean ± σ</th><th>p95</th><th>ops/s</th><th>Alloc/op</th><th>GC 0/1/2</th></tr></thead>
          <tbody>${items.map((b) => {
            const ratio = b.medianNs / best;
            const isBest = items.length > 1 && b.medianNs === best;
            const base = baselines.get(keyOf(b));
            return html`<tr key=${b.name}>
              <td><span class="sel">${b.name}</span>${items.length > 1 && (isBest ? html` <span class="pill ok" style="margin-left:6px">fastest</span>` : ratio >= 1.15 ? html` <span class="pill warn" style="margin-left:6px">${ratio.toFixed(ratio < 10 ? 2 : 0)}× slower</span>` : null)}</td>
              <td class="barcell"><div class=${cx('bar', isBest && 'best', ratio > 3 && 'slow')}><i style=${{ width: `${Math.max(2, b.medianNs / worst * 100)}%` }}></i></div></td>
              <td><b>${fmtNs(b.medianNs)}</b><${Delta} cur=${b.meanNs} base=${base} field="mean" fmt=${fmtNs} /></td>
              <td class="t2">${fmtNs(b.meanNs)} <span class="muted">± ${fmtNs(b.stdDevNs)}</span>${b.meanNs > 0 && b.stdDevNs / b.meanNs > 0.2 ? html` <span class="warn" title="High variance: close other apps or increase the budget">⚠</span>` : null}</td>
              <td class="t2">${fmtNs(b.p95Ns)}</td>
              <td class="t2">${fmtRate(b.opsPerSec)}</td>
              <td class=${b.allocBytesPerOp > 1024 * 100 ? 'warn' : 't2'}>${fmtBytes(b.allocBytesPerOp)}<${Delta} cur=${b.allocBytesPerOp} base=${base} field="alloc" fmt=${fmtBytes} /></td>
              <td class="t2">${b.gen0}/${b.gen1}/${b.gen2}</td>
            </tr>`;
          })}</tbody></table>
        </div>`;
      })}</div>
    </div>`}

    ${timeGroups.length > 0 && html`<div>
      <div class="h">Timings <span class="sub">single call, includes JIT and cold caches</span></div>
      <div class="col" style="gap:12px">${timeGroups.map(([g, items]) => {
        const max = Math.max(...items.map((t) => t.ms));
        return html`<div class="grp" key=${g}>
          ${g && html`<div class="grp-h">${icon('clock', 14)} ${g}</div>`}
          <table class="t"><thead><tr><th>Step</th><th class="barcell"></th><th>Time</th><th>Allocated</th><th>GC 0/1/2</th></tr></thead>
          <tbody>${items.map((t, i) => html`<tr key=${i}>
            <td class="sel">${t.name}</td>
            <td class="barcell"><div class="bar"><i style=${{ width: `${Math.max(2, t.ms / max * 100)}%` }}></i></div></td>
            <td><b>${fmtMs(t.ms)}</b></td><td class="t2">${fmtBytes(t.allocBytes)}</td><td class="t2">${t.gc0}/${t.gc1}/${t.gc2}</td>
          </tr>`)}</tbody></table>
        </div>`;
      })}</div>
    </div>`}

    ${!groups.length && !timeGroups.length && r.done?.ok && html`<div class="banner info">${icon('info')}<div>Add <code class="mono">Pg.Bench("name", () => …)</code> to benchmark an expression with warm-up and statistics, or <code class="mono">Pg.Time("name", () => …)</code> for a single timed call.</div></div>`}

    <${History} />
  </div>`;
}

// ═════════════════════════ Queries ═════════════════════════
function normalize(sql) {
  return sql.replace(/\s+/g, ' ').trim().replace(/'(?:[^']|'')*'/g, '?').replace(/\b\d+(?:\.\d+)?\b/g, '?');
}

function SqlHighlight({ text }) {
  const [out, setOut] = useState(null);
  useEffect(() => {
    let live = true;
    loadMonaco().then((m) => m.editor.colorize(text, 'sql', { tabSize: 2 })).then((h) => { if (live) setOut(h); }).catch(() => {});
    return () => { live = false; };
  }, [text]);
  return out ? html`<pre class="sqlfull" dangerouslySetInnerHTML=${{ __html: out }}></pre>` : html`<pre class="sqlfull">${text}</pre>`;
}

/** Asks the database that ran the query how it would run it. The query itself is not executed. */
function QueryActions({ q }) {
  const [plan, setPlan] = useState(null);
  const [busy, setBusy] = useState(false);
  const explain = async (e) => {
    e.stopPropagation();
    setBusy(true);
    try { setPlan(await api.post(`/api/projects/${enc(S.project)}/explain`, { sql: q.text, target: q.target, args: q.args, paramCount: q.paramCount })); }
    catch (err) { setPlan({ error: err.message }); }
    setBusy(false);
  };
  return html`<div style="padding:0 14px 10px;text-align:left">
    <div class="row" style="gap:8px">
      <button class="btn sm" onClick=${(e) => { e.stopPropagation(); navigator.clipboard?.writeText(q.text); toast('SQL copied', 'ok'); }}>${icon('copy', 13)} Copy SQL</button>
      ${q.target && html`<button class="btn sm" disabled=${busy} onClick=${explain} title="Show the estimated plan. The query is not run.">${busy ? html`<span class="spinner"></span>` : icon('activity', 13)} Explain</button>`}
    </div>
    ${plan?.error && html`<div class="banner warn" style="margin-top:8px">${icon('alert')}<div class="sel">${plan.error}</div></div>`}
    ${plan?.columns && html`<div style="margin-top:8px" onClick=${(e) => e.stopPropagation()}>${plan.columns.length === 1
      ? html`<pre class="sqlfull">${plan.rows.map((r) => r[0]).join('\n')}</pre>`
      : html`<${DataGrid} columns=${plan.columns} rows=${plan.rows} />`}</div>`}
  </div>`;
}

export function QueriesPanel() {
  const r = S.run;
  const [mode, setMode] = useState('grouped');
  const [open, setOpen] = useState(null);

  const groups = useMemo(() => {
    const m = new Map();
    for (const q of r.sqls) {
      const k = normalize(q.text);
      let g = m.get(k);
      if (!g) m.set(k, g = { key: k, sample: q, count: 0, total: 0, max: 0, errors: 0, params: new Set() });
      g.count++; g.total += q.ms; g.max = Math.max(g.max, q.ms);
      if (q.error) g.errors++;
      if (q.parameters) g.params.add(q.parameters);
    }
    return [...m.values()].sort((a, b) => b.total - a.total);
  }, [r.sqls.length]);

  if (r.sqls.length === 0) {
    return html`<div class="hint"><b>No queries captured</b>
      With EF Core call <code>.UsePgProfiler()</code> on your options; with Dapper / ADO.NET wrap the connection: <code>conn.Profile()</code>. Every command then shows up here with timings and N+1 warnings.</div>`;
  }

  const totalMs = r.sqls.reduce((s, q) => s + q.ms, 0);
  const slowest = Math.max(...r.sqls.map((q) => q.ms));
  const nPlus = groups.filter((g) => g.count >= 5 && /^\s*select/i.test(g.sample.text) && g.params.size > 1);
  const repeated = groups.filter((g) => g.count >= 3 && !nPlus.includes(g) && /^\s*select/i.test(g.sample.text) && g.params.size <= 1);
  const slow = groups.filter((g) => g.total / g.count >= 50);
  const failing = groups.filter((g) => g.errors > 0);
  const runMs = r.done?.runMs || r.sqls.at(-1).at;

  return html`<div class="metrics fade-in">
    <div class="stats">
      <${Stat} icn="database" k="Queries" v=${r.sqls.length} s=${`${groups.length} distinct`} />
      <${Stat} icn="clock" k="DB time" v=${fmtMs(totalMs)} s=${r.done ? `${(totalMs / Math.max(runMs, 1) * 100).toFixed(0)}% of run time` : ''} />
      <${Stat} icn="zap" k="Slowest" v=${fmtMs(slowest)} />
      <${Stat} icn="activity" k="Average" v=${fmtMs(totalMs / r.sqls.length)} />
    </div>

    ${nPlus.map((g) => html`<div class="banner err" key=${g.key}>${icon('alert')}<div><b>Possible N+1:</b> the same query ran <b>${g.count}×</b> with different parameters (${fmtMs(g.total)} total).
      Load the related data in one query with <code class="mono">Include</code>, a projection or a join.<br/><span class="mono muted">${g.key.slice(0, 160)}</span></div></div>`)}
    ${repeated.map((g) => html`<div class="banner warn" key=${g.key}>${icon('alert')}<div><b>Repeated query:</b> identical SELECT executed <b>${g.count}×</b>. Cache or reuse the result.<br/><span class="mono muted">${g.key.slice(0, 160)}</span></div></div>`)}
    ${slow.map((g) => html`<div class="banner warn" key=${g.key}>${icon('clock')}<div><b>Slow query:</b> averages ${fmtMs(g.total / g.count)}. Check indexes and the execution plan.<br/><span class="mono muted">${g.key.slice(0, 160)}</span></div></div>`)}
    ${failing.map((g) => html`<div class="banner err" key=${g.key}>${icon('x')}<div><b>Failed:</b> ${g.sample.error}<br/><span class="mono muted">${g.key.slice(0, 160)}</span></div></div>`)}

    <div>
      <div class="h">Commands <span class="grow"></span>
        <div class="seg"><button class=${mode === 'grouped' ? 'on' : ''} onClick=${() => setMode('grouped')}>Grouped</button><button class=${mode === 'timeline' ? 'on' : ''} onClick=${() => setMode('timeline')}>Timeline</button></div>
      </div>
      <div class="grp">
        ${mode === 'grouped' ? html`<table class="t"><thead><tr><th>SQL</th><th>Count</th><th>Total</th><th>Avg</th><th>Max</th><th></th></tr></thead><tbody>
          ${groups.map((g) => html`<${Fragment}>
            <tr class="qrow" key=${g.key} onClick=${() => setOpen(open === g.key ? null : g.key)}>
              <td><span class="sqltext">${g.key.slice(0, 140)}</span></td><td>${g.count}</td><td><b>${fmtMs(g.total)}</b></td><td class="t2">${fmtMs(g.total / g.count)}</td><td class="t2">${fmtMs(g.max)}</td>
              <td>${nPlus.includes(g) ? html`<span class="pill err">N+1</span>` : g.errors ? html`<span class="pill err">error</span>` : g.total / g.count >= 50 ? html`<span class="pill warn">slow</span>` : null}</td>
            </tr>
            ${open === g.key && html`<tr key=${g.key + 'x'}><td colspan="6" style="padding:0"><${SqlHighlight} text=${g.sample.text} />
              ${g.sample.parameters && html`<div class="mono t2" style="padding:6px 14px 10px;text-align:left;font-size:11.5px">params: ${g.sample.parameters}</div>`}
              <${QueryActions} q=${g.sample} /></td></tr>`}
          <//>`)}
        </tbody></table>` : html`<table class="t"><thead><tr><th>#</th><th>At</th><th class="barcell">Duration</th><th>ms</th><th>SQL</th></tr></thead><tbody>
          ${r.sqls.map((q, i) => html`<tr key=${i}><td class="muted">${i + 1}</td><td class="t2">+${fmtMs(q.at)}</td>
            <td class="barcell"><div class=${cx('bar', q.error && 'slow')}><i style=${{ width: `${Math.max(2, q.ms / slowest * 100)}%` }}></i></div></td>
            <td><b>${fmtMs(q.ms)}</b></td><td style="text-align:left"><span class="sqltext">${q.text.replace(/\s+/g, ' ').slice(0, 120)}</span></td></tr>`)}
        </tbody></table>`}
      </div>
    </div>
  </div>`;
}
function Fragment({ children }) { return children; }

// ═════════════════════════ Tables ═════════════════════════
export function DataGrid({ columns, rows, types }) {
  return html`<div class="grid-wrap"><table class="dgrid"><thead><tr><th class="rn">#</th>${columns.map((c, i) => html`<th key=${i}>${typeof c === 'string' ? c : c.name}${typeof c !== 'string' && c.type ? html`<small>${c.type}</small>` : null}</th>`)}</tr></thead>
    <tbody>${rows.map((row, ri) => html`<tr key=${ri}><td class="rn">${ri + 1}</td>${row.map((v, ci) =>
      v === null || v === undefined ? html`<td key=${ci} class="null">null</td>`
        : typeof v === 'number' ? html`<td key=${ci} class="n">${v}</td>`
        : typeof v === 'boolean' ? html`<td key=${ci} class="n">${String(v)}</td>`
        : html`<td key=${ci} title=${String(v)}>${String(v)}</td>`)}</tr>`)}</tbody></table></div>`;
}

export function TablesPanel() {
  const items = S.run.tables;
  if (items.length === 0) return html`<div class="hint"><b>Nothing to show yet</b>Call <code>.Dump()</code> on any value or sequence, or <code>Pg.Table(rows, "title")</code>, and the data appears here as a grid.</div>`;
  return html`<div class="metrics fade-in" style="gap:16px">${items.map((t, i) => html`<div key=${i}>
    <div class="h">${icon(t.kind === 'table' ? 'table' : 'file', 14)} ${t.title || t.label || (t.kind === 'table' ? 'Table' : 'Value')}
      <span class="sub">${t.kind === 'table' ? `${fmtInt(t.total)} row${t.total === 1 ? '' : 's'}${t.shown < t.total ? ` · showing first ${t.shown}` : ''}` : t.type || ''}</span></div>
    ${t.kind === 'table' ? html`<${DataGrid} columns=${t.columns} rows=${t.rows} />` : html`<pre class="jsonpre">${t.json}</pre>`}
  </div>`)}</div>`;
}
