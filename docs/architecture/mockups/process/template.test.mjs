// node --test docs/architecture/mockups/process/template.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { readFileSync } from 'node:fs';
const T = createRequire(import.meta.url)('./template.js');
for (const e of JSON.parse(readFileSync(new URL('./template.examples.json', import.meta.url)))) test(e.name, () => {
  const r = T.render(T.read(e.template), e.data, { parts: e.parts, as: 'text' });
  assert.equal(r.body, e.text);
  if (e.title) assert.equal(r.title, e.title);
  if (e.summary) assert.equal(r.summary, e.summary);
  const wanted = e.problems ?? [];
  assert.equal(r.problems.length, wanted.length, JSON.stringify(r.problems));
  wanted.forEach(p => assert.ok(r.problems.some(x => x.text.includes(p)), `${p} in ${JSON.stringify(r.problems)}`));
  if (e.line) assert.equal(r.problems[0].line, e.line);
});
const html = (t, d, parts) => T.render(T.read(t), d, { parts });
test('html from data is shown, never used', () => {
  const x = '<img src=x onerror=alert(1)>"\'', b = html('input a text\ninput l list\ninput n number\nsection {{a}}\n  text {{a}}\n  note {{a}}\n  facts\n    {{a}} = {{a}}\n  figures\n    {{a}} = {{a}}\n  table l\n    {{a}} = {{item}}\n  bar n of n {{a}}\n  link {{a}} to https://example.com/{{n}}', { a: x, l: [x], n: 1 });
  assert.deepEqual(b.problems, []); assert.ok(!/<img|onerror=alert\(1\)>/.test(b.body), b.body); assert.equal((b.body.match(/&#60;img/g) ?? []).length, 11);
});
test('html in a template is shown, never used', () => assert.equal(html('text <script>x</script>', {}).body, '<p class="t-text">&#60;script&#62;x&#60;/script&#62;</p>'));
test('a link can’t leave its attribute', () => assert.ok(html('input u text\nlink a to {{u}}', { u: 'https://x.y/" onclick="z' }).problems.length));
test('a part that uses itself ends', () => { const r = html('use a', {}, { a: 'text x\nuse a' }); assert.match(r.problems[0].text, /5 deep/); assert.equal((r.body.match(/<p/g)).length, 5); });
test('many parts in many rows end soon', () => { const l = Array(200).fill(1), t = performance.now(), r = html('input l list\neach l\n  each l\n    each l\n      text x', { l }); assert.match(r.problems[0].text, /2000 blocks/); assert.ok(performance.now() - t < 3000); });
test('a long list is cut and says so', () => assert.match(html('input l list\ntable l\n  N = {{item}}', { l: Array(1000).fill(1) }).body, /And 800 more/));
test('check finds names without data', () => { const c = T.check(T.read('input a text\ntext {{b}}\nwhen c > 1\n  use p x=a\n  use q'), { p: 'input y text\ntext {{y}}' }).map(p => p.line + ' ' + p.text); assert.deepEqual(c.map(x => x.slice(0, 26)), ['2 “b” isn’t an input. Add “', '3 “c” isn’t an input. Add “', '4 the part “p” has no inpu', '4 the part “p” also needs ', '5 there is no part “q”'].map(x => x.slice(0, 26))); });
test('check trusts names inside a list', () => assert.deepEqual(T.check(T.read('input l list\ntable l\n  N = {{name}}\neach l\n  text {{name}}')), []));
test('broken lines are named and the rest still shows', () => { const r = html('text {{a\ntext ok\nfigures\n  no equals\nwhen\notherwise\n  text x', {}); assert.match(r.body, /ok/); assert.deepEqual(r.problems.map(p => p.line), [1, 4, 5, 6]); });
test('deep nesting is refused, not a crash', () => {
  for (const c of ['('.repeat(9000) + 'a', 'not '.repeat(4900) + 'a']) assert.match(html(`input a text\nwhen ${c}\n  text x`, { a: 1 }).problems[0].text, /nested too deeply/);
  let t = 'input a text\n'; for (let i = 0; i < 100; i++) t += ' '.repeat(i) + 'when a\n'; assert.match(html(t + ' '.repeat(100) + 'text x', { a: 'x' }).problems[0].text, /nested too deeply/);
});
test('a page that gets too long stops', () => { const l = Array(200).fill('x'.repeat(5000)), r = html('input l list\neach l\n  table l\n    A = {{item}}\n    B = {{item}}', { l }); assert.ok(r.body.length < 700000); assert.match(r.problems[0].text, /too long/); });
test('many open brackets are read quickly', () => { const t = performance.now(); html('text ' + '{{'.repeat(9900), {}); assert.ok(performance.now() - t < 500); });
