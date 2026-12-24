// What the SQL console says about a benchmark: which query is fastest among those that answer alike.
export function compare(queries) {
  const sameRows = queries.every((q) => q.rows === queries[0].rows);
  const verdict = (query) => {
    // A different number of rows is a different question: its time says nothing about these.
    const group = queries.filter((q) => q.rows === query.rows);
    if (group.length < 2) return '';
    const fastest = Math.min(...group.map((q) => q.medianMs)) || 1;
    const close = (q) => q.medianMs / fastest < 1.1; // under 10% apart is noise
    if (close(query)) return group.filter(close).length > 1 ? 'about the same' : 'fastest';
    const times = query.medianMs / fastest;
    return `${times < 10 ? times.toFixed(1) : Math.round(times)}× slower`;
  };
  return { sameRows, queries: queries.map((q) => ({ ...q, verdict: verdict(q) })) };
}
