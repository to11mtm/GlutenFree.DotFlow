// The templating engine of the mock-up: a template says what to show, the engine decides how it looks.
// Template.read(text) -> model; Template.check(model, parts) -> problems; Template.render(model, data, options) -> what to show.
// A template can't contain HTML or code. It always ends: the only repetition is over a list that was given.
(function (root) {
  const LIMITS = { rows: 200, blocks: 2000, depth: 5, text: 20000, nesting: 20, size: 500000 };
  const TYPES = ['text', 'number', 'list', 'yes/no', 'group'];
  const esc = s => String(s).replace(/[&<>"']/g, c => '&#' + c.charCodeAt(0) + ';');
  const own = (o, k) => o != null && typeof o == 'object' && Object.prototype.hasOwnProperty.call(o, k);
  const fail = m => { throw new Error(m); };
  const num = v => { const n = typeof v == 'number' ? v : typeof v == 'string' && /^\s*-?\d+(\.\d+)?\s*$/.test(v) ? Number(v) : NaN; return Number.isFinite(n) ? n : fail(`“${show(v)}” is not a number`); };
  const show = v => v == null ? '' : v === true ? 'yes' : v === false ? 'no' : typeof v == 'number' ? String(v) : typeof v == 'string' ? v : Array.isArray(v) ? v.map(show).join(', ') : fail('a group can’t be shown as text, choose one of its values');
  const grouped = (n, d = 0, most = 6) => { const s = Math.abs(n).toLocaleString('en-GB', { minimumFractionDigits: d, maximumFractionDigits: most }); return (n < 0 && /[1-9]/.test(s) ? '−' : '') + s; };
  const digits = d => Number.isInteger(num(d)) && num(d) >= 0 && num(d) <= 6 ? num(d) : fail('use 0 to 6 decimals');
  const round = n => Math.round(n * 1e6) / 1e6;

  // name: [fewest arguments, most arguments, what it does]
  const FORMATS = {
    number: [0, 1, (v, d) => d == null ? grouped(num(v)) : grouped(num(v), digits(d), digits(d))],
    money: [0, 1, (v, c = '€') => { const n = num(v), d = Number.isInteger(n) ? 0 : 2; const s = grouped(n, d, d); return s[0] == '−' ? '−' + show(c) + s.slice(1) : show(c) + s; }],
    percent: [0, 0, v => grouped(num(v) * 100, 0, 1) + '%'],
    days: [0, 0, v => { const d = num(v); if (!Number.isInteger(d)) fail('a number of days has to be whole'); return d > 1 ? `in ${d} days` : d == 1 ? 'tomorrow' : d == 0 ? 'today' : d == -1 ? 'yesterday' : `${-d} days ago`; }],
    plus: [1, 1, (v, x) => round(num(v) + num(x))],
    minus: [1, 1, (v, x) => round(num(v) - num(x))],
    times: [1, 1, (v, x) => round(num(v) * num(x))],
    count: [0, 0, v => Array.isArray(v) ? v.length : fail('only a list can be counted')],
    join: [0, 1, (v, s = ', ') => Array.isArray(v) ? v.map(show).join(show(s)) : fail('only a list can be joined')],
    plural: [2, 2, (v, one, many) => grouped(num(v)) + ' ' + (num(v) == 1 ? show(one) : show(many))],
    default: [1, 1, v => v],
  };

  // ---------- values and conditions
  const TOKEN = /\s*(?:'([^']*)'|(-?\d+(?:\.\d+)?)(?![\w.])|(>=|<=|!=|=|>|<|\||\(|\))|([A-Za-z_][\w-]*(?:\.[\w-]+)*))/y;
  function tokens(text) {
    const r = []; TOKEN.lastIndex = 0;
    while (TOKEN.lastIndex < text.trimEnd().length) {
      const at = TOKEN.lastIndex, m = TOKEN.exec(text);
      if (!m) fail(`I don’t understand “${text.slice(at).trim()}”`);
      r.push(m[1] != null ? { v: m[1] } : m[2] != null ? { v: Number(m[2]) } : m[3] ? { op: m[3] } : { path: m[4] });
    }
    return r;
  }
  function operand(t) { const x = t.shift(); return x && !x.op ? x : fail(x ? `a value is missing before “${x.op}”` : 'a value is missing'); }
  function value(t) {
    const x = { of: operand(t), formats: [] };
    while (t[0]?.op == '|') {
      t.shift(); const f = t.shift(), name = f?.path, args = [];
      if (!own(FORMATS, name)) fail(`there is no format “${name ?? '?'}”. There are: ${Object.keys(FORMATS).join(', ')}`);
      while (t.length && !t[0].op && !['and', 'or'].includes(t[0].path)) args.push(t.shift());
      const [min, max] = FORMATS[name];
      if (args.length < min || args.length > max) fail(`“${name}” needs ${min == max ? min : `${min} to ${max}`} value${max == 1 ? '' : 's'} after it`);
      x.formats.push({ name, args });
    }
    return x;
  }
  const whole = text => { const t = tokens(text), v = value(t); return t.length ? fail(`I don’t understand “${t[0].op ?? t[0].path ?? t[0].v}” here`) : v; };
  function condition(text) {
    let deep = 0; const t = tokens(text), word = w => t[0]?.path == w && t.shift();
    const one = () => { if (++deep > LIMITS.nesting) fail('this condition is nested too deeply'); try { return single(); } finally { deep--; } };
    const single = () => {
      if (word('not')) return { not: one() };
      if (word('has')) return { has: operand(t) };
      if (t[0]?.op == '(') { t.shift(); const c = any(); if (t.shift()?.op != ')') fail('a “)” is missing'); return c; }
      const a = value(t), op = t[0]?.op;
      return op && op != ')' ? (t.shift(), { a, op, b: value(t) }) : { a };
    };
    const all = () => { let c = one(); while (word('and')) c = { and: [c, one()] }; return c; }, any = () => { let c = all(); while (word('or')) c = { or: [c, all()] }; return c; };
    const c = any(); return t.length ? fail(`I don’t understand “${t[0].op ?? t[0].path ?? t[0].v}” here`) : c;
  }
  // Text with {{…}} in it: a list of plain text and values.
  function mixed(text) {
    const r = []; let at = 0;
    for (let from; (from = text.indexOf('{{', at)) >= 0;) { const to = text.indexOf('}}', from); if (to < 0) fail('a “}}” is missing'); if (from > at) r.push(text.slice(at, from)); r.push(whole(text.slice(from + 2, to))); at = to + 2; }
    if (at < text.length) r.push(text.slice(at)); return r;
  }

  // ---------- reading
  const pair = (s, what) => { const i = s.search(/\s=\s/); return i < 0 ? fail(`write “${what}”`) : [mixed(s.slice(0, i).trim()), mixed(s.slice(i).trim().slice(1).trim())]; };
  const lineRows = (n, what) => n.kids.length ? n.kids.map(k => { try { const [label, v] = pair(k.text, what); if (k.kids.length) fail('nothing can be below this line'); return { label, value: v, line: k.line }; } catch (e) { e.line ??= k.line; throw e; } }) : fail(`add lines below, such as “${what}”`);
  const leaf = f => (rest, n) => n.kids.length ? fail('nothing can be below this line') : f(rest, n);
  const BLOCKS = {
    text: leaf(rest => ({ text: mixed(rest || fail('write the text after “text”')) })),
    note: leaf(rest => ({ text: mixed(rest || fail('write the text after “note”')) })),
    link: leaf(rest => { const i = rest.indexOf(' to '); return i < 1 ? fail('write “link The offer to {{url}}”') : { text: mixed(rest.slice(0, i).trim()), to: mixed(rest.slice(i + 4).trim()) }; }),
    bar: leaf(rest => { const m = /^(\S+)\s+of\s+(\S+)\s+(.+)$/.exec(rest) ?? fail('write “bar amount of budget Share of the budget”'); return { value: whole(m[1]), max: whole(m[2]), label: mixed(m[3]) }; }),
    figures: (rest, n) => ({ rows: lineRows(n, 'cost = {{amount | money}}') }),
    facts: (rest, n) => ({ rows: lineRows(n, 'Supplier = {{supplier}}') }),
    table: (rest, n) => { const m = /^(\S+)(?:\s+first\s+(\d+))?$/.exec(rest) ?? fail('write “table items” or “table items first 5”'); return { list: whole(m[1]), first: m[2] ? Number(m[2]) : null, rows: lineRows(n, 'Article = {{name}}') }; },
    section: (rest, n, body) => ({ title: mixed(rest || fail('write a heading after “section”')), body: body(n) }),
    each: (rest, n, body) => ({ list: whole(rest || fail('write “each items”')), body: body(n) }),
    when: (rest, n, body) => ({ if: condition(rest || fail('write a condition, such as “when amount > 1000”')), body: body(n), other: [] }),
    use: leaf(rest => {
      const m = /^([\w-]+)(?:\s+(.*))?$/.exec(rest) ?? fail('write “use budget amount=amount”'), given = {};
      for (const g of (m[2] ?? '').match(/'[^']*'|[^\s']+(?:'[^']*')?/g) ?? []) { const i = g.indexOf('='); if (i < 1) fail(`write “${g}=…”`); given[g.slice(0, i)] = whole(g.slice(i + 1)); }
      return { part: m[1], given };
    }),
  };
  function read(text) {
    const doc = { title: [], summary: [], inputs: {}, body: [], problems: [] }, bad = (line, e) => doc.problems.push({ line, text: e.message ?? e });
    if (text.length > LIMITS.text) { bad(1, `a template can have ${LIMITS.text} characters`); return doc; }
    const top = { kids: [], indent: -1 }, open = [top];
    text.replace(/\r/g, '').split('\n').forEach((raw, i) => {
      if (!raw.trim() || raw.trim()[0] == '#') return;
      const indent = raw.replace(/\t/g, '  ').search(/\S/), n = { text: raw.trim(), line: i + 1, indent, kids: [] };
      while (open.at(-1).indent >= indent) open.pop();
      open.at(-1).kids.push(n); open.push(n);
    });
    let deep = 0;
    const body = parent => { if (++deep > LIMITS.nesting) fail('this is nested too deeply'); try { return lines(parent); } finally { deep--; } };
    const lines = parent => {
      const r = []; if (!parent.kids.length) fail('add something below this line, two spaces further in');
      for (const n of parent.kids) {
        const [, word, rest] = /^(\S+)\s*(.*)$/.exec(n.text);
        try {
          if (word == 'otherwise') { const w = r.at(-1); if (rest || w?.kind != 'when' || w.other.length) fail('“otherwise” belongs right after a “when”'); w.other = body(n); continue; }
          if (parent == top && word == 'input') { const m = /^([A-Za-z_][\w-]*)\s+(\S+)$/.exec(rest); if (!m || !TYPES.includes(m[2])) fail(`write “input amount number”. Kinds: ${TYPES.join(', ')}`); if (own(doc.inputs, m[1])) fail(`“${m[1]}” is there twice`); doc.inputs[m[1]] = m[2]; continue; }
          if (parent == top && (word == 'title' || word == 'summary')) { doc[word] = mixed(rest); continue; }
          if (!own(BLOCKS, word)) fail(`I don’t know “${word}”. A line starts with: ${[...Object.keys(BLOCKS), 'otherwise'].join(', ')}${parent == top ? ', input, title, summary' : ''}`);
          r.push({ kind: word, line: n.line, ...BLOCKS[word](rest, n, body) });
        } catch (e) { bad(e.line ?? n.line, e); }
      }
      return r;
    };
    if (top.kids.length) doc.body = body(top); else bad(1, 'the template is empty');
    return doc;
  }

  // ---------- rendering
  function render(doc, data, { parts = {}, as = 'html' } = {}) {
    const problems = [...doc.problems], seen = new Set(); let blocks = 0, size = 0;
    const note = (line, text) => { const k = line + text; if (!seen.has(k)) { seen.add(k); problems.push({ line, text }); } };
    const look = (path, scopes) => { const [first, ...rest] = path.split('.'); for (const s of scopes) if (own(s, first)) { let v = s[first]; for (const k of rest) { if (!own(v, k)) return; v = v[k]; } return v ?? undefined; } };
    const given = (x, scopes) => 'v' in x ? x.v : look(x.path, scopes);
    const NONE = Symbol('missing');
    const calc = (x, scopes, line) => {
      let v = given(x.of, scopes);
      for (const f of x.formats) {
        const args = f.args.map(a => given(a, scopes));
        if (f.name == 'default') { v = v === undefined || v === '' ? args[0] : v; continue; }
        if (v === undefined) continue;
        const i = args.indexOf(undefined); if (i >= 0) { note(line, `“${f.args[i].path}” wasn’t given`); return NONE; }
        try { v = FORMATS[f.name][2](v, ...args); } catch (e) { note(line, e.message); return NONE; }
      }
      if (v === undefined) { note(line, `“${x.of.path}” wasn’t given`); return NONE; }
      return v;
    };
    const full = () => size > LIMITS.size;
    const words = (list, scopes, line) => { if (full()) return ''; const s = put(list, scopes, line); size += s.length + 1; if (full()) note(line, 'this page is too long'); return s; };
    const put = (list, scopes, line) => list.map(x => { if (typeof x == 'string') return x; const v = calc(x, scopes, line); if (v === NONE) return '(missing)'; try { return show(v); } catch (e) { note(line, e.message); return '(missing)'; } }).join('');
    const same = (a, b) => { if (typeof a != 'number' && typeof b != 'number') return show(a) == show(b); try { return num(a) == num(b); } catch { return false; } };
    const holds = (c, s, line) => {
      if (c.not) return !holds(c.not, s, line);
      if (c.and) return holds(c.and[0], s, line) && holds(c.and[1], s, line);
      if (c.or) return holds(c.or[0], s, line) || holds(c.or[1], s, line);
      if (c.has) { const v = given(c.has, s); return v !== undefined && v !== '' && !(Array.isArray(v) && !v.length); }
      const a = calc(c.a, s, line); if (a === NONE) return false;
      if (!c.op) return Array.isArray(a) ? a.length > 0 : a !== false && a !== '' && a !== 0;
      const b = calc(c.b, s, line); if (b === NONE) return false;
      try { if (c.op == '=') return same(a, b); if (c.op == '!=') return !same(a, b); const x = num(a), y = num(b); return c.op == '>' ? x > y : c.op == '<' ? x < y : c.op == '>=' ? x >= y : x <= y; } catch (e) { note(line, e.message); return false; }
    };
    const rowsOf = (x, s, line, first) => {
      const v = calc(x, s, line); if (v === NONE) return null;
      if (!Array.isArray(v)) { note(line, 'this isn’t a list'); return null; }
      const most = Math.min(first ?? LIMITS.rows, LIMITS.rows);
      return { items: v.slice(0, most).map(i => i != null && typeof i == 'object' && !Array.isArray(i) ? { ...i, item: i } : { item: i }), more: Math.max(0, v.length - most) };
    };
    const O = as == 'text' ? TEXT : HTML;
    const run = (body, scopes, depth) => body.map(b => {
      if (full()) return '';
      if (++blocks > LIMITS.blocks) { if (blocks == LIMITS.blocks + 1) note(b.line, `a page can show ${LIMITS.blocks} blocks`); return ''; }
      const w = (x, line = b.line, s = scopes) => words(x, s, line);
      switch (b.kind) {
        case 'text': return O.text(w(b.text));
        case 'note': return O.note(w(b.text));
        case 'link': { const u = w(b.to); if (!/^https:\/\/[^\s"'<>]+$/i.test(u)) { note(b.line, 'a link has to start with https://'); return O.text(w(b.text)); } return O.link(w(b.text), u); }
        case 'bar': { const v = calc(b.value, scopes, b.line), m = calc(b.max, scopes, b.line); if (v === NONE || m === NONE) return ''; try { const p = num(m) > 0 ? num(v) / num(m) : fail('the whole has to be more than 0'); return O.bar(w(b.label), p); } catch (e) { note(b.line, e.message); return ''; } }
        case 'figures': case 'facts': return O[b.kind](b.rows.map(r => [w(r.label, r.line), w(r.value, r.line)]));
        case 'table': { const l = rowsOf(b.list, scopes, b.line, b.first); if (!l) return ''; return l.items.length ? O.table(b.rows.map(r => w(r.label, r.line)), l.items.map(i => full() ? [] : b.rows.map(r => w(r.value, r.line, [i, ...scopes]))).filter(x => x.length), l.more) : O.text('Nothing to show.'); }
        case 'section': return O.section(w(b.title), run(b.body, scopes, depth));
        case 'each': { const l = rowsOf(b.list, scopes, b.line); return l ? l.items.map(i => full() ? '' : run(b.body, [i, ...scopes], depth)).join('') + (l.more ? O.text(`And ${l.more} more.`) : '') : ''; }
        case 'when': return run(holds(b.if, scopes, b.line) ? b.body : b.other, scopes, depth);
        case 'use': {
          if (!own(parts, b.part)) { note(b.line, `there is no part “${b.part}”`); return ''; }
          if (depth >= LIMITS.depth) { note(b.line, `parts can be ${LIMITS.depth} deep`); return ''; }
          const p = typeof parts[b.part] == 'string' ? read(parts[b.part]) : parts[b.part], inner = {};
          for (const k in b.given) { const v = calc(b.given[k], scopes, b.line); if (v !== NONE) inner[k] = v; }
          const before = problems.length, out = run(p.body, [inner], depth + 1);
          // The author sees a line of this template, not one of the part.
          const inside = [...p.problems.map(x => `line ${x.line}: ${x.text}`), ...problems.splice(before).map(x => { seen.delete(x.line + x.text); return x.text; })];
          inside.forEach(x => note(b.line, x.startsWith('in the part “') ? x : `in the part “${b.part}”: ${x}`));
          return out;
        }
      }
    }).join('');
    for (const k in doc.inputs) { const v = data?.[k], t = doc.inputs[k]; if (v == null) continue; const ok = t == 'text' ? typeof v != 'object' : t == 'number' ? typeof v == 'number' : t == 'list' ? Array.isArray(v) : t == 'yes/no' ? typeof v == 'boolean' : typeof v == 'object' && !Array.isArray(v); if (!ok) note(0, `“${k}” should be ${t == 'yes/no' ? 'yes or no' : 'a ' + t}`); }
    const s = [data ?? {}], body = run(doc.body, s, 0);
    return { title: words(doc.title, s, 0), summary: words(doc.summary, s, 0), body: as == 'text' ? body.trim() : body, problems };
  }

  // Finds what can be found without data: unknown parts and names that aren't an input.
  function check(doc, parts = {}) {
    const r = [...doc.problems], add = (line, text) => r.some(p => p.line == line && p.text == text) || r.push({ line, text });
    const name = (x, line, inner) => { const n = x?.path?.split('.')[0]; if (n && !inner && !own(doc.inputs, n)) add(line, `“${n}” isn’t an input. Add “input ${n} text” or correct the name`); };
    const val = (x, line, inner) => { if (typeof x == 'string') return; name(x.of, line, inner); x.formats.forEach(f => f.args.forEach(a => name(a, line, inner))); };
    const cond = (c, line, inner) => c.not ? cond(c.not, line, inner) : c.and || c.or ? (c.and ?? c.or).forEach(x => cond(x, line, inner)) : c.has ? name(c.has, line, inner) : [c.a, c.b].forEach(x => x && val(x, line, inner));
    const walk = (body, inner) => body.forEach(b => {
      const go = (l, line = b.line, i = inner) => l?.forEach(x => val(x, line, i));
      [b.text, b.label, b.to, b.title].forEach(l => go(l)); [b.value, b.max, b.list].forEach(x => x && val(x, b.line, inner));
      b.rows?.forEach(x => { go(x.label, x.line); go(x.value, x.line, inner || b.kind == 'table'); });
      if (b.if) cond(b.if, b.line, inner);
      if (b.part) { for (const k in b.given) val(b.given[k], b.line, inner); if (!own(parts, b.part)) add(b.line, `there is no part “${b.part}”`); else { const p = read(typeof parts[b.part] == 'string' ? parts[b.part] : ''); for (const k in b.given) { if (!own(p.inputs, k)) add(b.line, `the part “${b.part}” has no input “${k}”`); } for (const k in p.inputs) if (!own(b.given, k)) add(b.line, `the part “${b.part}” also needs “${k}=…”`); } }
      if (b.body) walk(b.body, inner || b.kind == 'each'); if (b.other) walk(b.other, inner);
    });
    [doc.title, doc.summary].forEach(l => l.forEach(x => val(x, 1, false))); walk(doc.body, false);
    return r.sort((a, b) => a.line - b.line);
  }

  // ---------- how it looks
  const HTML = {
    text: t => `<p class="t-text">${esc(t)}</p>`, note: t => `<p class="note">${esc(t)}</p>`,
    link: (t, u) => `<p class="t-text"><a href="${esc(u)}" rel="noopener noreferrer" target="_blank">${esc(t)}</a></p>`,
    bar: (l, p) => `<div class="t-bar${p > 1 ? ' over' : ''}"><span>${esc(l)}</span> <b>${esc(FORMATS.percent[2](p))}</b><i><i style="width:${Math.max(0, Math.min(100, p * 100)).toFixed(1)}%"></i></i></div>`,
    figures: r => `<div class="figs">${r.map(([l, v]) => `<div><b>${esc(v)}</b><small>${esc(l)}</small></div>`).join('')}</div>`,
    facts: r => `<dl class="t-facts">${r.map(([l, v]) => `<div><dt>${esc(l)}</dt><dd>${esc(v)}</dd></div>`).join('')}</dl>`,
    table: (h, r, more) => `<div class="t-scroll"><table><thead><tr>${h.map(x => `<th scope="col">${esc(x)}</th>`).join('')}</tr></thead><tbody>${r.map(c => `<tr>${c.map(x => `<td>${esc(x)}</td>`).join('')}</tr>`).join('')}</tbody></table></div>${more ? `<p class="s">And ${more} more.</p>` : ''}`,
    section: (t, b) => `<section class="sec"><h3>${esc(t)}</h3>${b}</section>`,
  };
  const TEXT = {
    text: t => t + '\n\n', note: t => `Please note: ${t}\n\n`, link: (t, u) => `${t}: ${u}\n\n`, bar: (l, p) => `${l}: ${FORMATS.percent[2](p)}\n\n`,
    figures: r => r.map(([l, v]) => `${l}: ${v}\n`).join('') + '\n', facts: r => TEXT.figures(r),
    table: (h, r, more) => r.map(c => '- ' + c.map((x, i) => `${h[i]}: ${x}`).join(', ') + '\n').join('') + (more ? `- and ${more} more\n` : '') + '\n',
    section: (t, b) => `${t}\n${b}`,
  };
  const api = { read, check, render, blocks: Object.keys(BLOCKS), formats: Object.keys(FORMATS), limits: LIMITS };
  if (typeof module == 'object' && module.exports) module.exports = api; else root.Template = api;
})(this);
