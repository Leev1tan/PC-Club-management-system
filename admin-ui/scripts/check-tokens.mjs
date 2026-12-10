// Design-token check of the admin UI: every colour lives in app/themes.css (one block per theme and mode).
// Fails (exit 1) and lists file:line for a literal colour (#hex, rgb(), rgba(), hsl(), hsla()) in any other
// app/**/*.css, *.tsx or *.ts file. Allowed everywhere: transparent, currentColor, var(--…) and
// color-mix(in srgb, var(--…) …, transparent). app/palettes.ts holds colours that are data (zone and game colours
// that staff pick and the server stores), not the look of a theme, so it is not checked.
// Second part (styles phase 1): app/themes.css has one token block for every style of app/styles.json (both modes of a
// club theme, the one mode of a new style), every block defines the same full token list, and the text colours of
// every block reach 4.5:1 on every surface and on their own 20 % fill (the rule of ThemeTokensParityTests.cs).
//   node scripts/check-tokens.mjs            (from admin-ui/)
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join, relative, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('..', import.meta.url));
const app = join(root, 'app');
const allowed = new Set(['app/themes.css', 'app/palettes.ts']);
const literal = /(?<![\w&$])#(?:[0-9a-fA-F]{8}|[0-9a-fA-F]{6}|[0-9a-fA-F]{3,4})(?![\w-])|\b(?:rgba?|hsla?)\(/g;

function* files(dir) {
  for (const name of readdirSync(dir)) {
    const path = join(dir, name);
    if (statSync(path).isDirectory()) yield* files(path);
    else if (/\.(css|tsx|ts)$/.test(name)) yield path;
  }
}

const problems = [];
let checked = 0;
for (const path of files(app)) {
  const rel = relative(root, path).split(sep).join('/');
  if (allowed.has(rel)) continue;
  checked++;
  readFileSync(path, 'utf8').split('\n').forEach((line, i) => {
    const found = line.match(literal);
    if (found) problems.push(`${rel}:${i + 1}: ${found.join(' ')}  | ${line.trim().slice(0, 120)}`);
  });
}
if (problems.length) {
  console.log(problems.join('\n'));
  console.log(`TOKENS_FAIL: ${problems.length} line(s) with a literal colour outside app/themes.css (${checked} files checked)`);
  process.exit(1);
}
console.log(`TOKENS_OK: no literal colour outside app/themes.css (${checked} files checked)`);

// ── Part 2: every style defines every token ──
const registry = JSON.parse(readFileSync(join(app, 'styles.json'), 'utf8'));
const expected = [
  ...Object.keys(registry.themes).flatMap(id => ['dark', 'light'].map(mode => `${id}/${mode}`)),
  ...Object.entries(registry.styles).map(([id, s]) => `${id}/${s.mode}`),
];
const css = readFileSync(join(app, 'themes.css'), 'utf8').replace(/\/\*[\s\S]*?\*\//g, '');
const blocks = new Map();
for (const rule of css.matchAll(/([^{}]+)\{([^{}]*)\}/g)) {
  const sel = rule[1].match(/\[data-theme="([a-z0-9-]+)"\]\[data-mode="(dark|light)"\]/);
  if (!sel || /\[data-mode="(dark|light)"\]\s*[.#a-z]/.test(rule[1])) continue;
  const key = `${sel[1]}/${sel[2]}`;
  if (blocks.has(key)) problems.push(`two token blocks for ${key}`);
  blocks.set(key, Object.fromEntries([...rule[2].matchAll(/(--[a-z0-9-]+)\s*:\s*([^;]+);/g)].map(m => [m[1], m[2].trim()])));
}
for (const key of expected) if (!blocks.has(key)) problems.push(`style ${key}: no token block in app/themes.css`);
for (const key of blocks.keys()) if (!expected.includes(key)) problems.push(`token block ${key} is not a style of app/styles.json`);
const reference = blocks.get('cyber/dark') ?? {};
const names = Object.keys(reference);
for (const [key, tokens] of blocks) {
  const missing = names.filter(n => !(n in tokens));
  const extra = Object.keys(tokens).filter(n => !(n in reference));
  if (missing.length) problems.push(`${key} misses ${missing.join(', ')}`);
  if (extra.length) problems.push(`${key} defines tokens that cyber/dark does not: ${extra.join(', ')}`);
}
// WCAG 2.x contrast, the same formula as Cms.Shared.ColorContrast
const hex = v => /^#[0-9a-fA-F]{6}$/.test(v) ? v : null;
const resolve = (tokens, v, depth = 0) => {
  const m = /^var\((--[a-z0-9-]+)\)$/.exec(v ?? '');
  return m && depth < 5 ? resolve(tokens, tokens[m[1]], depth + 1) : v;
};
const lum = h => [1, 3, 5].map(i => parseInt(h.slice(i, i + 2), 16) / 255)
  .map(c => (c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4))
  .reduce((sum, c, i) => sum + c * [0.2126, 0.7152, 0.0722][i], 0);
const ratio = (a, b) => { const [x, y] = [lum(a), lum(b)].sort((p, q) => q - p); return (x + 0.05) / (y + 0.05); };
const mix = (fg, bg, w) => '#' + [1, 3, 5].map(i => Math.round(parseInt(fg.slice(i, i + 2), 16) * w + parseInt(bg.slice(i, i + 2), 16) * (1 - w))
  .toString(16).padStart(2, '0')).join('');
const surfaces = ['--bg-abyss', '--bg-dark', '--bg-panel', '--bg-card', '--bg-elevated'];
const texts = ['--text-primary', '--text-secondary', '--text-muted', '--accent-text', '--ok', '--warn', '--danger', '--info', '--event', '--soon'];
let contrastChecks = 0;
for (const [key, tokens] of blocks) {
  for (const text of texts) {
    const fg = hex(resolve(tokens, tokens[text]));
    if (!fg) { problems.push(`${key}: ${text} is not a #rrggbb colour (${tokens[text]})`); continue; }
    for (const surface of surfaces) {
      const bg = hex(resolve(tokens, tokens[surface]));
      if (!bg) { problems.push(`${key}: ${surface} is not a #rrggbb colour (${tokens[surface]})`); continue; }
      contrastChecks++;
      const r = ratio(fg, bg);
      if (r < 4.5) problems.push(`${key}: ${text} ${fg} on ${surface} ${bg} is ${r.toFixed(2)}:1`);
      if (text.startsWith('--text-')) continue;
      const tint = mix(fg, bg, 0.2);
      const rt = ratio(fg, tint);
      if (rt < 4.5) problems.push(`${key}: ${text} ${fg} on its 20 % fill over ${surface} (${tint}) is ${rt.toFixed(2)}:1`);
    }
  }
}
// Text on the signature fill and on the 10-minute fill (a red tag, a yellow keycap, a flap tile)
for (const [key, tokens] of blocks) {
  for (const [ink, fill] of [['--sig-ink', '--sig'], ['--soon-ink', '--soon-fill'], ['--accent-contrast', '--accent']]) {
    const a = hex(resolve(tokens, tokens[ink])), b = hex(resolve(tokens, tokens[fill]));
    if (!a || !b) { problems.push(`${key}: ${ink} or ${fill} is not a #rrggbb colour`); continue; }
    contrastChecks++;
    const r = ratio(a, b);
    if (r < 4.5) problems.push(`${key}: ${ink} ${a} on ${fill} ${b} is ${r.toFixed(2)}:1`);
  }
}
if (problems.length) {
  console.log(problems.join('\n'));
  console.log(`STYLES_FAIL: ${problems.length} problem(s) in the style token blocks of app/themes.css`);
  process.exit(1);
}
console.log(`STYLES_OK: ${blocks.size} token blocks for ${expected.length} style modes, ${names.length} tokens each, ${contrastChecks} contrast pairs pass 4.5:1`);
