import { test } from 'node:test';
import assert from 'node:assert/strict';
import { unfiltered } from '../../src/Playground.App/wwwroot/js/sqlguard.js';

const found = (sql, provider = 'sqlite') => unfiltered(sql, provider).map((s) => `${s.verb} ${s.table}`);

test('a DELETE or UPDATE with no WHERE is named with its table', () => {
  assert.deepEqual(found('delete from orders;'), ['DELETE orders']);
  assert.deepEqual(found('UPDATE orders SET total = 0'), ['UPDATE orders']);
  assert.deepEqual(found('update or ignore "order items" set qty = 1'), ['UPDATE "order items"']);
  assert.deepEqual(found('delete from main.orders returning id'), ['DELETE main.orders']);
});

test('each statement of a script is checked on its own', () => {
  assert.deepEqual(found('delete from a where id = 1; delete from b; select * from c where x = 1'), ['DELETE b']);
  assert.deepEqual(found('with old as (select id from a where x = 1) delete from b'), ['DELETE b']);
  assert.deepEqual(found('with gone as (delete from a returning *) select * from gone where id = 1', 'postgres'), ['DELETE a']);
});

test('a WHERE that only belongs to a subquery does not filter the statement', () => {
  assert.deepEqual(found('update a set n = (select count(*) from b where b.a_id = a.id)'), ['UPDATE a']);
});

test('a WHERE in a comment or a string does not count', () => {
  assert.deepEqual(found('delete from a -- where id = 1'), ['DELETE a']);
  assert.deepEqual(found("update a /* where */ set note = 'where; delete from b'"), ['UPDATE a']);
  assert.deepEqual(found("update a set path = 'C:\\' where id = 1"), []);
  assert.deepEqual(found("update a set note = 'it\\'s where' # where", 'mysql'), ['UPDATE a']);
});

test('filtered statements and statements that only mention the words are left alone', () => {
  for (const sql of [
    'delete from a where id = 1',
    'update a set x = 1 where id in (select id from b)',
    'select * from a for update',
    'insert into a (id) values (1) on conflict (id) do update set x = 2',
    'create table b (a_id int references a (id) on delete cascade on update cascade)',
    "select 'delete from a'",
    '-- delete from a',
    'explain delete from a',
  ]) assert.deepEqual(found(sql), [], sql);
});

test('EXPLAIN ANALYZE runs the statement, so it is checked', () => {
  assert.deepEqual(found('explain analyze delete from a', 'postgres'), ['DELETE a']);
  assert.deepEqual(found('explain (analyze, buffers) delete from a', 'postgres'), ['DELETE a']);
});
