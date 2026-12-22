import { test } from 'node:test';
import assert from 'node:assert/strict';
import { register } from 'node:module';

const root = new URL('../../src/Playground.App/wwwroot/', import.meta.url);

// The UI imports its vendored libraries by site path (/lib/…), which only the server resolves.
register(`data:text/javascript,export const resolve = (s, context, next) => next(s.startsWith('/lib/') ? new URL('.' + s, '${root.href}').href : s, context);`);

test('a restored Databases view loads Docker without another click', async () => {
  const requested = [];
  globalThis.matchMedia = () => ({ matches: false });
  globalThis.document = { getElementById: () => ({ textContent: JSON.stringify({ 'pg.view': 'dbs' }) }) };
  globalThis.fetch = async (path) => {
    requested.push(path);
    return new Response(JSON.stringify(path === '/api/docker/status' ? { running: false } : []));
  };

  const { boot } = await import(new URL('js/store.js', root));
  await boot();
  await new Promise((r) => setTimeout(r, 50));

  assert.ok(requested.includes('/api/docker/status'), `requested only ${requested.join(', ')}`);
});
