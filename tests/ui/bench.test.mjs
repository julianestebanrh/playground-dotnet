import { test } from 'node:test';
import assert from 'node:assert/strict';
import { compare } from '../../src/Playground.App/wwwroot/js/bench.js';

const query = (medianMs, rows = 2) => ({ medianMs, rows });
const verdicts = (...queries) => compare(queries).queries.map((q) => q.verdict);

test('the fastest query is named and the others say how many times slower they are', () => {
  assert.deepEqual(verdicts(query(3), query(1), query(25)), ['3.0× slower', 'fastest', '25× slower']);
});

test('queries within 10% of the fastest are about the same', () => {
  assert.deepEqual(verdicts(query(1), query(1.05), query(2)), ['about the same', 'about the same', '2.0× slower']);
});

test('one query alone is not compared', () => {
  assert.deepEqual(verdicts(query(5)), ['']);
});

test('only queries that bring the same number of rows are compared with each other', () => {
  const result = compare([query(1, 1), query(5, 100), query(4, 100), query(9, 7)]);

  assert.equal(result.sameRows, false);
  assert.deepEqual(result.queries.map((q) => q.verdict), ['', '1.3× slower', 'fastest', '']);
});

test('a query the time limit cut short is not ranked, and one that never finished has no row count to differ', () => {
  const measured = (medianMs) => ({ medianMs, rows: 2, runs: 3 });
  const firstRunOnly = { medianMs: 0.5, rows: 2, runs: 0 };
  const unfinished = { medianMs: null, rows: null, runs: 0 };

  const result = compare([measured(1), measured(5), firstRunOnly, unfinished]);

  assert.deepEqual(result.queries.map((q) => q.verdict), ['fastest', '5.0× slower', '', '']);
  assert.equal(result.sameRows, true);
});
