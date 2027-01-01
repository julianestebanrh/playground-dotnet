import { test } from 'node:test';
import assert from 'node:assert/strict';
import { register } from 'node:module';

const root = new URL('../../src/Playground.App/wwwroot/', import.meta.url);

// The UI imports its vendored libraries by site path (/lib/…), which only the server resolves.
register(`data:text/javascript,export const resolve = (s, context, next) => next(s.startsWith('/lib/') ? new URL('.' + s, '${root.href}').href : s, context);`);

// Just enough of a DOM for Preact to render a view into, and for a test to click what it rendered.
class FakeNode {
  constructor(name, data) { Object.assign(this, { localName: name, data, childNodes: [], parentNode: null, style: {}, attributes: [], on: {} }); }
  get firstChild() { return this.childNodes[0] ?? null; }
  get nextSibling() { return this.parentNode?.childNodes[this.parentNode.childNodes.indexOf(this) + 1] ?? null; }
  get textContent() { return this.data ?? this.childNodes.map((c) => c.textContent).join(''); }
  insertBefore(child, before) {
    child.parentNode?.removeChild(child);
    this.childNodes.splice(before ? this.childNodes.indexOf(before) : this.childNodes.length, 0, child);
    child.parentNode = this;
    return child;
  }
  appendChild(child) { return this.insertBefore(child, null); }
  removeChild(child) { this.childNodes.splice(this.childNodes.indexOf(child), 1); child.parentNode = null; }
  setAttribute(name, value) { this[name] = value; }
  removeAttribute(name) { delete this[name]; }
  addEventListener(type, listener) { this.on[type] = listener; }
  removeEventListener(type) { delete this.on[type]; }
  click() { for (const [type, listener] of Object.entries(this.on)) if (type.toLowerCase() === 'click') listener.call(this, { type, stopPropagation() {} }); }
  all(match) { return [...(match(this) ? [this] : []), ...this.childNodes.flatMap((c) => c.all(match))]; }
}

globalThis.matchMedia = () => ({ matches: false });
globalThis.document = {
  getElementById: () => null,
  createElement: (name) => new FakeNode(name),
  createElementNS: (_, name) => new FakeNode(name),
  createTextNode: (data) => new FakeNode('#text', data),
};

async function until(condition, what) {
  for (let i = 0; i < 200; i++) {
    if (condition()) return;
    await new Promise((r) => setTimeout(r, 5));
  }
  assert.fail(`never happened: ${what}`);
}

test('the clicked Add button reads "..." until the package is added or refused', async () => {
  const json = (body, status = 200) => new Response(JSON.stringify(body), { status });
  let answer;
  let S;
  globalThis.fetch = async (path, init) => {
    if (init?.method === 'POST') return new Promise((r) => { answer = r; });
    if (path.startsWith('/api/nuget/search')) return json({ online: true, hits: ['Humanizer', 'Dapper'].map((id) => ({ id, version: '1.0.0', downloads: 1 })) });
    if (path === '/api/projects/demo') return json({ files: [], packages: S.packages }); // reloaded after each change
    return json([]);
  };
  const { html, render } = await import(new URL('js/ui.js', root));
  const store = await import(new URL('js/store.js', root));
  const { useStore } = store;
  S = store.S;
  const { PackagesView } = await import(new URL('js/views.js', root));
  S.project = 'demo';
  const page = new FakeNode('div');
  render(html`<${Reactive} />`, page);
  // The app re-renders the view on every store change; here a parent does it.
  function Reactive() { useStore(); return html`<${PackagesView} />`; }

  const buttons = () => page.all((n) => n.localName === 'button' && n.class === 'btn sm primary');
  const labels = () => buttons().map((b) => b.textContent.trim());
  await until(() => buttons().length === 2, 'both search results offer Add');

  buttons()[0].click();
  await until(() => answer && buttons()[0].disabled, 'the add started');
  assert.deepEqual(labels(), ['...', 'Add']);

  answer(json({ error: 'no such package' }, 400));
  await until(() => !buttons()[0].disabled, 'the refused add ended');
  assert.deepEqual(labels(), ['Add', 'Add']);

  answer = null;
  buttons()[0].click();
  await until(() => answer && buttons()[0].disabled, 'the second add started');
  assert.deepEqual(labels(), ['...', 'Add']);

  answer(json({ packages: [{ id: 'Humanizer', version: '1.0.0' }], version: '1.0.0', restoreMs: 10 }));
  await until(() => S.pkgBusy === null && buttons().length === 1, 'the add ended');
  assert.deepEqual(labels(), ['Add']);
  assert.equal(page.all((n) => n.class === 'pill ok').length, 1);
});

test('removing a package says so and the clicked X reads "..." until it is gone', async () => {
  const json = (body, status = 200) => new Response(JSON.stringify(body), { status });
  const installed = ['Humanizer', 'Dapper'].map((id) => ({ id, version: '1.0.0' }));
  let answer;
  globalThis.fetch = async (path, init) => {
    if (init?.method === 'DELETE') return new Promise((r) => { answer = r; });
    if (path.startsWith('/api/nuget/search')) return json({ online: true, hits: [{ id: 'Humanizer', version: '1.0.0', downloads: 1 }] });
    if (path === '/api/projects/demo/packages/updates') return json(installed.map((p) => ({ id: p.id, latest: '2.0.0' })));
    if (path === '/api/projects/demo') return json({ files: [], packages: S.packages }); // reloaded after each change
    return json([]);
  };
  const { html, render } = await import(new URL('js/ui.js', root));
  const { S, useStore, registerBufferReloader } = await import(new URL('js/store.js', root));
  const { PackagesView } = await import(new URL('js/views.js', root));
  let reread;
  registerBufferReloader(() => new Promise((r) => { reread = r; })); // the project file is read back after the change
  Object.assign(S, { project: 'demo', packages: installed });
  const page = new FakeNode('div');
  render(html`<${Reactive} />`, page);
  function Reactive() { useStore(); return html`<${PackagesView} />`; }

  const all = (cls) => page.all((n) => n.class === cls);
  const removes = () => page.all((n) => n.title === 'Remove');
  const updates = () => page.all((n) => n.localName === 'button' && n.title?.startsWith('Update '));
  const spinnersIn = (node) => node.all((n) => n.class === 'spinner').length;
  await until(() => updates().length === 2, 'both packages offer an update');

  removes()[0].click();
  await until(() => answer && removes()[0].disabled, 'the removal started');
  const banner = () => all('banner info')[0].textContent;
  assert.match(banner(), /Removing Humanizer…/);
  assert.doesNotMatch(banner(), /Install|Download/);
  assert.deepEqual(removes().map((b) => b.textContent.trim()), ['...', '']);
  assert.equal(removes()[0].parentNode.class, 'acts busy', 'stays visible without hovering the row');
  assert.equal(removes()[1].parentNode.class, 'acts');
  assert.deepEqual(updates().map(spinnersIn), [0, 0]);

  answer(json([installed[1]]));
  await until(() => reread && removes().length === 1, 'the package left the list');
  assert.match(banner(), /Removing Humanizer…/);
  assert.equal(page.all((n) => n.class === 'btn sm primary')[0].textContent.trim(), 'Add');

  reread();
  await until(() => S.pkgBusy === null && !removes()[0].disabled, 'the removal ended');
  assert.equal(all('banner info').length, 0);
  assert.equal(removes()[0].textContent.trim(), '');
});
