// Finds the DELETE and UPDATE statements of a script that have no WHERE, so they reach every row. It is a warning
// for the SQL console, not a security guard: it reads words, it does not parse SQL.

const VERBS = new Set(['select', 'insert', 'update', 'delete', 'merge', 'replace']);
const SKIP = new Set(['from', 'only', 'or', 'rollback', 'abort', 'replace', 'fail', 'ignore', 'low_priority', 'quick']);

// Comments, strings and quoted names, matched together so that none is read inside another.
function noise(provider) {
  const mysql = provider === 'mysql'; // the only one with backslash escapes and # comments
  const text = mysql ? String.raw`'(?:\\[\s\S]|''|[^'\\])*'` : String.raw`'(?:''|[^'])*'`;
  const comment = String.raw`--[^\n]*|\/\*[\s\S]*?(?:\*\/|$)` + (mysql ? String.raw`|#[^\n]*` : '');
  const name = '"(?:""|[^"])*"|`[^`]*`|\\[[^\\]\\n]*\\]';
  return new RegExp(`(${comment})|(${text}|(\\$\\w*\\$)[\\s\\S]*?\\3)|(${name})`, 'g');
}

export function unfiltered(sql, provider) {
  const names = [];
  const plain = sql.replace(noise(provider), (match, comment, string, tag, name) => (name ? `\u0001${names.push(name) - 1}` : ' '));
  const found = [];
  const restore = (word) => word.replace(/\u0001(\d+)/g, (_, i) => names[i]);

  // One scope per statement and per parenthesis: a WHERE only filters the statement it is written in.
  const check = (words, analyzed) => {
    const skipsVerb = words[0]?.toLowerCase() === 'with' || (words[0]?.toLowerCase() === 'explain' && analyzed);
    const at = skipsVerb ? words.findIndex((w) => VERBS.has(w.toLowerCase())) : 0;
    const verb = words[at]?.toLowerCase();
    if (verb !== 'delete' && verb !== 'update') return;
    if (words.slice(at).some((w) => w.toLowerCase() === 'where')) return;
    const table = words.slice(at + 1).find((w) => !SKIP.has(w.toLowerCase()));
    if (table) found.push({ verb: verb.toUpperCase(), table: restore(table) });
  };

  for (const statement of plain.split(';')) {
    const analyzed = /\banalyze\b/i.test(statement);
    const scopes = [[]];
    for (const token of statement.match(/[()]|[^\s(),=<>+*/]+/g) || []) {
      if (token === '(') scopes.push([]);
      else if (token === ')') { if (scopes.length > 1) check(scopes.pop(), analyzed); }
      else scopes[scopes.length - 1].push(token);
    }
    while (scopes.length) check(scopes.pop(), analyzed);
  }
  return found;
}
