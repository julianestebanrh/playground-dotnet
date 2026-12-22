// UI preferences. The server keeps them under PG_HOME and writes them into the page: the app listens on a
// new port at every launch, so anything left in localStorage belongs to an origin that never comes back.
import { api } from './api.js';

export function createPrefs(initial, send) {
  const data = { ...initial };
  let pending = null;
  let busy = false;

  // One request at a time keeps writes in order; changes made meanwhile (a panel being dragged) go together.
  async function flush() {
    if (busy || !pending) return;
    busy = true;
    const patch = pending;
    pending = null;
    try { await send(patch); } catch { /* a lost preference is not worth interrupting the user */ }
    busy = false;
    flush();
  }

  return {
    get: (key, fallback) => data[key] ?? fallback,
    set(key, value) {
      if (JSON.stringify(data[key]) === JSON.stringify(value)) return;
      data[key] = value;
      pending = { ...pending, [key]: value };
      flush();
    },
  };
}

function fromPage() {
  try { return JSON.parse(document.getElementById('pg-prefs').textContent); } catch { return {}; }
}

export const prefs = createPrefs(fromPage(), (patch) => api.put('/api/prefs', patch));
