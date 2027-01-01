import { test } from 'node:test';
import assert from 'node:assert/strict';
import { root, FakeNode, until } from './fakedom.mjs';

test('a removed connection leaves the project, and linking another one does not save it back', async () => {
  const json = (body) => new Response(JSON.stringify(body));
  const sqlite = (id) => ({ id, name: id, provider: 'sqlite', connectionString: `Data Source=${id}.db` });
  let connections = [sqlite('vieja'), sqlite('otra')];
  let linked = ['vieja']; // what playground.json holds
  globalThis.fetch = async (path, init) => {
    if (init?.method === 'DELETE') {
      connections = connections.filter((c) => c.id !== 'vieja');
      linked = linked.filter((id) => id !== 'vieja'); // the server unlinks it
      return new Response(null, { status: 204 });
    }
    if (init?.method === 'PUT') { linked = JSON.parse(init.body).connections; return json({ connections: linked }); }
    if (path === '/api/projects/demo') return json({ info: { connections: linked }, files: [], packages: [] });
    if (path === '/api/db/connections') return json(connections);
    if (path === '/api/docker/status') return json({ running: false });
    return json([]);
  };
  const { html, render } = await import(new URL('js/ui.js', root));
  const { S, useStore, refreshConnections } = await import(new URL('js/store.js', root));
  const { DatabasesView } = await import(new URL('js/views.js', root));
  const { Dialogs } = await import(new URL('js/dialogs.js', root));
  Object.assign(S, { project: 'demo', info: { connections: ['vieja'] } });
  await refreshConnections();
  const page = new FakeNode('div');
  render(html`<${Reactive} />`, page);
  function Reactive() { useStore(); return html`<div><${DatabasesView} /><${Dialogs} /></div>`; }

  const switches = () => page.all((n) => n.role === 'switch');
  const button = (match) => page.all((n) => n.localName === 'button' && match(n))[0];
  button((n) => n.class === 'btn sm ghost danger').click(); // the first card: "vieja"
  const confirm = () => button((n) => n.textContent.trim() === 'Remove');
  await until(() => confirm(), 'the confirmation opened');
  confirm().click();
  await until(() => switches().length === 1 && !S.info.connections.includes('vieja'), 'the project forgot the removed connection');

  switches()[0].click();
  await until(() => switches()[0].class === 'switch on', 'the other connection got linked');
  assert.deepEqual(linked, ['otra']);
});
