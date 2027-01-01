import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const css = readFileSync(new URL('../../src/Playground.App/wwwroot/css/app.css', import.meta.url), 'utf8').replace(/\/\*[\s\S]*?\*\//g, '');

// Declarations of the rules with exactly this selector list, later rules winning.
const rule = (selector) => Object.fromEntries([...css.matchAll(/(?:^|[{}])\s*([^{}]+?)\s*\{([^{}]*)\}/gm)]
  .filter((m) => m[1] === selector)
  .flatMap((m) => m[2].split(';').filter((d) => d.includes(':')).map((d) => [d.slice(0, d.indexOf(':')).trim(), d.slice(d.indexOf(':') + 1).trim()])));

function luminance(hex) {
  const full = hex.length === 4 ? hex.replace(/[0-9a-f]/gi, '$&$&') : hex;
  const [r, g, b] = [1, 3, 5].map((i) => parseInt(full.slice(i, i + 2), 16) / 255).map((c) => (c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4));
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}
const contrast = (a, b) => { const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x); return (hi + 0.05) / (lo + 0.05); };

const dark = { ...rule(':root'), ...rule(':root, [data-theme="dark"]') };
const themes = { dark, light: { ...dark, ...rule('[data-theme="light"]') } };

// Create, Create & start, Install and the SQL console's Run show the spinner on the accent colour.
for (const [name, tokens] of Object.entries(themes)) {
  test(`the spinner stands out on a primary button in the ${name} theme`, () => {
    const color = (value) => value.replace(/var\((--[\w-]+)\)/, (_, token) => tokens[token]);
    const arc = color({ ...rule('.spinner'), ...rule('.btn.primary .spinner') }['border-top-color'] ?? rule('.spinner').border.split(' ').pop());
    const button = color(rule('.btn.primary').background);
    assert.ok(contrast(arc, button) >= 3, `arc ${arc} on ${button}: ${contrast(arc, button).toFixed(2)}:1, needs 3:1`);
  });
}
