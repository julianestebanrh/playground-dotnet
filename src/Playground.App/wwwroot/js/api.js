// Thin fetch wrapper. Errors carry the server message so the UI can show it as-is.
async function request(method, path, body, signal) {
  const res = await fetch(path, {
    method,
    signal,
    headers: body !== undefined ? { 'content-type': 'application/json' } : undefined,
    body: body !== undefined ? JSON.stringify(body) : undefined,
  });
  if (res.status === 204) return null;
  const text = await res.text();
  let data = null;
  try { data = text ? JSON.parse(text) : null; } catch { /* not json */ }
  if (!res.ok) throw new Error((data && data.error) || text || `${res.status} ${res.statusText}`);
  return data;
}

export const api = {
  get: (p) => request('GET', p),
  post: (p, b, signal) => request('POST', p, b ?? {}, signal),
  put: (p, b) => request('PUT', p, b ?? {}),
  del: (p) => request('DELETE', p),

  /** POST and read a newline-delimited JSON stream, calling onEvent for each object. */
  async stream(path, body, onEvent, signal) {
    const res = await fetch(path, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body ?? {}), signal });
    if (!res.ok) {
      const t = await res.text();
      let msg = t;
      try { msg = JSON.parse(t).error || t; } catch { /* plain */ }
      throw new Error(msg);
    }
    const reader = res.body.getReader();
    const dec = new TextDecoder();
    let buf = '';
    for (;;) {
      const { value, done } = await reader.read();
      if (done) break;
      buf += dec.decode(value, { stream: true });
      let i;
      while ((i = buf.indexOf('\n')) >= 0) {
        const line = buf.slice(0, i);
        buf = buf.slice(i + 1);
        if (line.trim()) { try { onEvent(JSON.parse(line)); } catch { /* ignore partial garbage */ } }
      }
    }
  },
};

export const enc = encodeURIComponent;
