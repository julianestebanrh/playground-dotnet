// Shared UI primitives: Preact+htm re-exports, icons and number formatting.
import { h, html, render, useState, useEffect, useRef, useMemo, useCallback, Component } from '/lib/preact-htm.js';
export { h, html, render, useState, useEffect, useRef, useMemo, useCallback, Component };

const P = {
  play: '<path d="M7 4.5v15l12-7.5z" fill="currentColor"/>',
  square: '<rect x="6" y="6" width="12" height="12" rx="2.5" fill="currentColor"/>',
  folder: '<path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/>',
  file: '<path d="M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8z"/><path d="M14 3v5h5"/>',
  files: '<path d="M15 3H8a2 2 0 0 0-2 2v11a2 2 0 0 0 2 2h8a2 2 0 0 0 2-2V6z"/><path d="M15 3v3h3"/><path d="M4 8v11a2 2 0 0 0 2 2h8"/>',
  package: '<path d="m7.5 4.3 9 5.1"/><path d="M21 8a2 2 0 0 0-1-1.7l-7-4a2 2 0 0 0-2 0l-7 4A2 2 0 0 0 3 8v8a2 2 0 0 0 1 1.7l7 4a2 2 0 0 0 2 0l7-4a2 2 0 0 0 1-1.7z"/><path d="m3.3 7 8.7 5 8.7-5M12 22V12"/>',
  database: '<ellipse cx="12" cy="5.5" rx="8" ry="3"/><path d="M4 5.5v6c0 1.7 3.6 3 8 3s8-1.3 8-3v-6"/><path d="M4 11.5v6c0 1.7 3.6 3 8 3s8-1.3 8-3v-6"/>',
  cpu: '<rect x="5" y="5" width="14" height="14" rx="2"/><rect x="9" y="9" width="6" height="6" rx="1"/><path d="M9 2v3M15 2v3M9 19v3M15 19v3M2 9h3M2 15h3M19 9h3M19 15h3"/>',
  search: '<circle cx="11" cy="11" r="7"/><path d="m20 20-3.5-3.5"/>',
  plus: '<path d="M12 5v14M5 12h14"/>',
  x: '<path d="M18 6 6 18M6 6l12 12"/>',
  chevdown: '<path d="m6 9 6 6 6-6"/>',
  chevright: '<path d="m9 6 6 6-6 6"/>',
  check: '<path d="M20 6 9 17l-5-5"/>',
  alert: '<path d="M12 3.5 2.5 20h19z"/><path d="M12 10v4.5M12 17.6v.1"/>',
  terminal: '<path d="m4 17 6-6-6-6"/><path d="M12 19h8"/>',
  chart: '<path d="M5 20V11M12 20V4M19 20v-6"/>',
  table: '<rect x="3" y="4" width="18" height="16" rx="2"/><path d="M3 10h18M9 4v16"/>',
  zap: '<path d="M13 2 4 14h7l-1 8 9-12h-7z"/>',
  sparkles: '<path d="M12 3l1.8 4.7L18.5 9.5l-4.7 1.8L12 16l-1.8-4.7L5.5 9.5l4.7-1.8z"/><path d="M19 15l.8 2.2L22 18l-2.2.8L19 21l-.8-2.2L16 18l2.2-.8z"/>',
  gauge: '<path d="M4 18a9 9 0 1 1 16 0"/><path d="m12 14 4-5"/>',
  workflow: '<rect x="3" y="3" width="6" height="6" rx="1"/><rect x="15" y="15" width="6" height="6" rx="1"/><path d="M9 6h4a2 2 0 0 1 2 2v7"/>',
  server: '<rect x="3" y="4" width="18" height="7" rx="2"/><rect x="3" y="13" width="18" height="7" rx="2"/><path d="M7 7.5h.01M7 16.5h.01"/>',
  trash: '<path d="M4 7h16M10 11v6M14 11v6M6 7l1 13h10l1-13M9 7V4h6v3"/>',
  copy: '<rect x="9" y="9" width="11" height="11" rx="2"/><path d="M5 15V6a2 2 0 0 1 2-2h9"/>',
  refresh: '<path d="M20 11a8 8 0 1 0-2.3 5.7"/><path d="M20 4v7h-7"/>',
  sliders: '<path d="M4 6h10M18 6h2M4 12h2M10 12h10M4 18h12M20 18h0"/><circle cx="16" cy="6" r="2"/><circle cx="8" cy="12" r="2"/><circle cx="18" cy="18" r="2"/>',
  command: '<path d="M9 6a3 3 0 1 0-3 3h12a3 3 0 1 0-3-3v12a3 3 0 1 0 3-3H6a3 3 0 1 0 3 3z"/>',
  sun: '<circle cx="12" cy="12" r="4"/><path d="M12 2v2M12 20v2M4.9 4.9l1.4 1.4M17.7 17.7l1.4 1.4M2 12h2M20 12h2M4.9 19.1l1.4-1.4M17.7 6.3l1.4-1.4"/>',
  moon: '<path d="M20 14.5A8 8 0 0 1 9.5 4 8 8 0 1 0 20 14.5z"/>',
  external: '<path d="M14 4h6v6M20 4l-9 9M18 14v5a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V7a1 1 0 0 1 1-1h5"/>',
  upload: '<path d="M12 16V5m0 0-4 4m4-4 4 4M5 20h14"/>',
  download: '<path d="M12 4v11m0 0-4-4m4 4 4-4M5 20h14"/>',
  container: '<path d="M3 13h18v1.5a5.5 5.5 0 0 1-5.5 5.5h-7A5.5 5.5 0 0 1 3 14.5z"/><path d="M6 13V9h3v4M9 9V5.5h3V9M12 9V5.5h3V9M15 13V9h3v4"/>',
  activity: '<path d="M3 12h4l3-8 4 16 3-8h4"/>',
  layers: '<path d="m12 3 9 5-9 5-9-5z"/><path d="m3 13 9 5 9-5"/>',
  more: '<circle cx="5" cy="12" r="1.3"/><circle cx="12" cy="12" r="1.3"/><circle cx="19" cy="12" r="1.3"/>',
  edit: '<path d="M4 20h4L19 9l-4-4L4 16z"/>',
  clock: '<circle cx="12" cy="12" r="9"/><path d="M12 7v5l3 2"/>',
  info: '<circle cx="12" cy="12" r="9"/><path d="M12 11v5M12 8v.1"/>',
  link: '<path d="M10 14a4 4 0 0 0 5.7 0l3-3a4 4 0 0 0-5.7-5.7l-1 1"/><path d="M14 10a4 4 0 0 0-5.7 0l-3 3a4 4 0 0 0 5.7 5.7l1-1"/>',
  broom: '<path d="M14 4l6 6M3 21l5-1 9-9-4-4-9 9z"/>',
  bug: '<rect x="8" y="8" width="8" height="11" rx="4"/><path d="M12 8V5M5 12h3M16 12h3M6 18l2-2M18 18l-2-2M6 7l2 2M18 7l-2 2"/>',
  expand: '<path d="M4 9V4h5M20 9V4h-5M4 15v5h5M20 15v5h-5"/>',
  minimize: '<path d="M9 4v5H4M15 4v5h5M9 20v-5H4M15 20v-5h5"/>',
  panel: '<rect x="3" y="4" width="18" height="16" rx="2"/><path d="M3 15h18"/>',
  bolt: '<path d="m13 3-8 11h6l-1 7 8-11h-6z"/>',
};

export function icon(name, size) {
  const style = size ? `width:${size}px;height:${size}px` : '';
  return html`<svg class="i" viewBox="0 0 24 24" style=${style} dangerouslySetInnerHTML=${{ __html: P[name] || P.file }}></svg>`;
}

export const cx = (...a) => a.filter(Boolean).join(' ');

// ───────────── formatting ─────────────
export function fmtNs(ns) {
  if (ns == null || Number.isNaN(ns)) return '–';
  const a = Math.abs(ns);
  if (a < 1e3) return `${trim(ns, a < 10 ? 2 : 1)} ns`;
  if (a < 1e6) return `${trim(ns / 1e3, a < 1e4 ? 2 : 1)} µs`;
  if (a < 1e9) return `${trim(ns / 1e6, a < 1e7 ? 2 : 1)} ms`;
  return `${trim(ns / 1e9, 2)} s`;
}
export function fmtMs(ms) {
  if (ms == null) return '–';
  if (ms < 1) return `${(ms * 1000).toFixed(0)} µs`;
  if (ms < 1000) return `${trim(ms, ms < 10 ? 1 : 0)} ms`;
  return `${trim(ms / 1000, ms < 10000 ? 2 : 1)} s`;
}
export function fmtBytes(b) {
  if (b == null) return '–';
  const a = Math.abs(b);
  if (a < 0.5) return '0 B';
  if (a < 1024) return `${trim(b, 1)} B`;
  if (a < 1048576) return `${trim(b / 1024, 1)} KB`;
  if (a < 1073741824) return `${trim(b / 1048576, 1)} MB`;
  return `${trim(b / 1073741824, 2)} GB`;
}
export function fmtRate(r) {
  if (r == null || !Number.isFinite(r)) return '∞';
  if (r >= 1e9) return `${trim(r / 1e9, 2)}G`;
  if (r >= 1e6) return `${trim(r / 1e6, 2)}M`;
  if (r >= 1e3) return `${trim(r / 1e3, 1)}k`;
  return `${trim(r, r < 10 ? 2 : 0)}`;
}
export const fmtInt = (n) => (n == null ? '–' : Math.round(n).toLocaleString('en-US'));
function trim(n, d) { return Number(n.toFixed(d)).toString(); }

export function timeAgo(iso) {
  const s = (Date.now() - new Date(iso).getTime()) / 1000;
  if (s < 60) return 'just now';
  if (s < 3600) return `${Math.floor(s / 60)}m ago`;
  if (s < 86400) return `${Math.floor(s / 3600)}h ago`;
  return `${Math.floor(s / 86400)}d ago`;
}

export function extOf(path) { const i = path.lastIndexOf('.'); return i < 0 ? '' : path.slice(i + 1).toLowerCase(); }
export function fileIcon(path) {
  const e = extOf(path);
  const label = { cs: 'C#', csproj: 'PRJ', json: '{}', md: 'MD', sql: 'SQL', xml: '<>', razor: 'RZ', html: 'HTM', css: 'CSS', js: 'JS', props: 'PRP', targets: 'TGT', yml: 'YML', yaml: 'YML', txt: 'TXT' }[e] || e.slice(0, 3).toUpperCase();
  return html`<span class=${cx('file-ic', e)}>${label}</span>`;
}
