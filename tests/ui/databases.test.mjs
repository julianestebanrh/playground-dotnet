import { test } from 'node:test';
import assert from 'node:assert/strict';
import { root, FakeNode, until } from './fakedom.mjs';

test('a new container shows as linked, and linking another database keeps it', async () => {
  const json = (body) => new Response(JSON.stringify(body));
  const connections = [{ id: 'otra', name: 'otra', provider: 'sqlite', connectionString: 'Data Source=otra.db' }];
  let linked = []; // what playground.json holds
  globalThis.fetch = async (path, init) => {
    if (path === '/api/docker/create') {
      connections.push({ id: 'c8ui', name: 'c8ui', provider: 'sqlserver', connectionString: 'Server=127.0.0.1', docker: { container: 'pg-c8ui', port: 1433 } });
      linked = [...linked, 'c8ui']; // the server links the new database itself
      return new Response('{"t":"done","ok":true}\n');
    }
    if (init?.method === 'PUT') { linked = JSON.parse(init.body).connections; return json({ connections: linked }); }
    if (path === '/api/projects/demo') return json({ info: { connections: linked }, files: [], packages: [] });
    if (path === '/api/db/connections') return json(connections);
    if (path === '/api/docker/status') return json({ running: false });
    return json([]);
  };
  const { html, render } = await import(new URL('js/ui.js', root));
  const { S, set, useStore, refreshConnections } = await import(new URL('js/store.js', root));
  const { DatabasesView } = await import(new URL('js/views.js', root));
  const { Dialogs } = await import(new URL('js/dialogs.js', root));
  Object.assign(S, { project: 'demo', info: { connections: [] } });
  await refreshConnections();
  const page = new FakeNode('div');
  render(html`<${Reactive} />`, page);
  function Reactive() { useStore(); return html`<div><${DatabasesView} /><${Dialogs} /></div>`; }

  const switches = () => page.all((n) => n.role === 'switch');
  set({ dialog: { type: 'createContainer', kind: { kind: 'sqlserver', label: 'SQL Server', image: 'mssql' } } });
  const create = () => page.all((n) => n.localName === 'button' && n.textContent.trim() === 'Create & start')[0];
  await until(() => create(), 'the dialog opened');

  create().click();
  await until(() => S.dialog === null && switches().length === 2, 'the container was created');
  await until(() => switches()[1].class === 'switch on', 'the new connection shows as linked');

  switches()[0].click();
  await until(() => switches()[0].class === 'switch on', 'the other connection got linked');
  assert.deepEqual(linked, ['c8ui', 'otra']);
});
