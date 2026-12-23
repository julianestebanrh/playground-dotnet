// Benchmark comparison: which earlier numbers a result is measured against, and how it changed.
// Pure functions (no DOM, no imports) so `node --test tests/ui/*.test.mjs` can cover them.

/** Differences below this are measurement noise on a desktop machine. */
const NOISE_PCT = 8;

export const keyOf = (b) => `${b.group || ''}|${b.name}`;

/** A run reduced to what a later comparison needs; stored when the user pins a baseline. */
export function snapshot(meta, benches) {
  return {
    at: meta.at, config: meta.config, sdk: meta.sdk,
    benches: benches.map((b) => ({ name: b.name, group: b.group || '', mean: b.meanNs, alloc: b.allocBytesPerOp })),
  };
}

/**
 * The numbers to compare a benchmark with: the pinned run when it has that benchmark, otherwise the most recent earlier
 * run that does. Only runs of the same configuration count, because Debug and Release numbers are not comparable.
 */
export function baselineFor(history, key, config, pinned = null) {
  const from = (run, isPinned) => {
    if (!run || run.config !== config) return null;
    const b = (run.benches || []).find((x) => keyOf(x) === key);
    return b ? { mean: b.mean, alloc: b.alloc, at: run.at, sdk: run.sdk, pinned: isPinned } : null;
  };
  const chosen = from(pinned, true);
  if (chosen) return chosen;
  for (let i = history.length - 1; i >= 0; i--) {
    const found = from(history[i], false);
    if (found) return found;
  }
  return null;
}

/** { dir: 'up' | 'down' | 'same', pct } or null without a reference. pct is null when the reference was zero. */
export function change(current, previous) {
  if (previous == null || current == null) return null;
  if (previous === 0) return current === 0 ? { dir: 'same', pct: 0 } : { dir: 'up', pct: null };
  const pct = ((current - previous) / previous) * 100;
  if (Math.abs(pct) < NOISE_PCT) return { dir: 'same', pct: Math.abs(pct) };
  return { dir: pct > 0 ? 'up' : 'down', pct: Math.abs(pct) };
}
