// Shared by the tests that render a view: the site path resolver and a minimal DOM.
import assert from 'node:assert/strict';
import { register } from 'node:module';

export const root = new URL('../../src/Playground.App/wwwroot/', import.meta.url);

// The UI imports its vendored libraries by site path (/lib/…), which only the server resolves.
register(`data:text/javascript,export const resolve = (s, context, next) => next(s.startsWith('/lib/') ? new URL('.' + s, '${root.href}').href : s, context);`);

// Just enough of a DOM for Preact to render a view into, and for a test to click what it rendered.
export class FakeNode {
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
  addEventListener() {},
  removeEventListener() {},
};

export async function until(condition, what) {
  for (let i = 0; i < 200; i++) {
    if (condition()) return;
    await new Promise((r) => setTimeout(r, 5));
  }
  assert.fail(`never happened: ${what}`);
}
