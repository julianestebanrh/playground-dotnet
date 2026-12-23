import { test } from 'node:test';
import assert from 'node:assert/strict';
import { keyOf, baselineFor, snapshot, change } from '../../src/Playground.App/wwwroot/js/compare.js';

const run = (at, config, benches, extra = {}) => ({ at, config, sdk: '10.0.100', benches, ...extra });
const bench = (name, mean, alloc = 0, group = '') => ({ name, group, mean, alloc });

test('compares with the latest earlier run of the same configuration that measured that benchmark', () => {
  const history = [
    run('1', 'Release', [bench('a', 100)]),
    run('2', 'Release', [bench('a', 120)]),
    run('3', 'Debug', [bench('a', 900)]), // another configuration
    run('4', 'Release', []), // measured nothing, e.g. the code changed for a moment
  ];
  assert.equal(baselineFor(history, keyOf(bench('a', 0)), 'Release').mean, 120);
  assert.equal(baselineFor(history, keyOf(bench('b', 0)), 'Release'), null);
});

test('a pinned run wins over newer history, and groups keep equal names apart', () => {
  const pinned = snapshot({ at: '0', config: 'Release', sdk: '10.0.100' }, [{ name: 'a', group: 'sort', meanNs: 50, allocBytesPerOp: 8 }]);
  const history = [run('1', 'Release', [bench('a', 100, 0, 'sort')])];
  const key = keyOf({ name: 'a', group: 'sort' });
  assert.deepEqual(baselineFor(history, key, 'Release', pinned), { mean: 50, alloc: 8, at: '0', sdk: '10.0.100', pinned: true });
  assert.equal(baselineFor(history, keyOf({ name: 'a', group: 'other' }), 'Release', pinned), null);
});

test('a pinned run of another configuration is ignored', () => {
  const pinned = snapshot({ at: '0', config: 'Debug', sdk: '10.0.100' }, [{ name: 'a', group: '', meanNs: 900, allocBytesPerOp: 0 }]);
  assert.equal(baselineFor([run('1', 'Release', [bench('a', 100)])], '|a', 'Release', pinned).mean, 100);
});

test('change reports direction and treats noise as the same', () => {
  assert.equal(change(105, 100).dir, 'same');
  assert.deepEqual(change(150, 100), { dir: 'up', pct: 50 });
  assert.deepEqual(change(50, 100), { dir: 'down', pct: 50 });
  assert.equal(change(0, 0).dir, 'same'); // allocation-free before and after
  assert.deepEqual(change(64, 0), { dir: 'up', pct: null }); // started allocating: no percentage to give
  assert.equal(change(1, null), null);
});
