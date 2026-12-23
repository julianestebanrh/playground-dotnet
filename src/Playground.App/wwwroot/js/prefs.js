// UI preferences. The server keeps them under PG_HOME and writes them into the page: the app listens on a
// new port at every launch, so anything left in localStorage belongs to an origin that never comes back.
import { api } from './api.js';

export function createPrefs(initial, send) {
  const data = { ...initial };
  let pending = null;
  let busy = false;
  let timer = null;
  let report = () => {};
  let saved = () => {};

  // One request at a time keeps writes in order; changes made meanwhile (a panel being dragged) go together.
  async function flush() {
    clearTimeout(timer);
    timer = null;
    if (busy || !pending) return;
    busy = true;
    const patch = pending;
    pending = null;
    try { await send(patch); saved(); } catch (e) { report(e); }
    busy = false;
    if (!timer) flush(); // a running timer will send what is waiting for it
  }

  return {
    get: (key, fallback) => data[key] ?? fallback,
    /** A delay groups frequent changes, such as typing, into one write per delay. */
    set(key, value, delay = 0) {
      if (JSON.stringify(data[key]) === JSON.stringify(value)) return;
      data[key] = value;
      pending = { ...pending, [key]: value };
      if (delay) timer ??= setTimeout(flush, delay);
      else flush();
    },
    flush,
    onError(listener) { report = listener; },
    onSaved(listener) { saved = listener; },
  };
}

function fromPage() {
  try { return JSON.parse(document.getElementById('pg-prefs').textContent); } catch { return {}; }
}

export const prefs = createPrefs(fromPage(), (patch) => api.put('/api/prefs', patch));
