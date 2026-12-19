// scripts/release-tag-message.js — builds the annotated tag message of a release from its CHANGELOG
// section (the file release-please writes). Zero dependencies, ESM.
//
//   node scripts/release-tag-message.js <version> [--changelog <file>] --out <file>
//
// The message has the shape scripts/release-notes.js reads: a title line `total-recall v<version>`, one
// summary paragraph, then `Added`, `Changed` and `Fixed` as plain words (never `#` headings) with `- `
// bullets. The section's BREAKING CHANGES list is not copied (release-notes.js ignores bullets under any
// other heading); it leads the summary instead. A section with only breaking items (a `build!:` change) gives
// a title and a summary with no headings. Exit codes: 0 ok, 1 the message cannot be built, 2 a usage
// error. Diagnostics go to stdout as GitHub Actions `::error::` annotations.
//
// Everything in the changelog is untrusted text (a commit subject): the summary is built through
// sanitizeSummary and never starts with `#` or a bullet marker, so it cannot be read as a heading or a
// bullet, and a link, markdown bracket or control character never reaches it.

import fs from 'node:fs';
import { fileURLToPath } from 'node:url';

import { parseReleaseTag, sanitizeSummary } from './release-notes.js';

const MAX_SUMMARY = 200;
const EMPTY = () => ({ breaking: [], added: [], changed: [], fixed: [] });

// A version heading: `## [4.14.0](compare-url) (date)`, `## 4.13.0 (date)` or the older `## 4.13.0 - date`.
// The regular expression is fixed and the version it captures is compared as text, so a version is never
// read as a pattern and `4.1.0` does not match `4.1.0-beta.1`, `4.1.01` or `4x1x0`.
const HEADING = /^##[ \t]+\[?([^\][\s(]+)\]?(?:[ \t(]|$)/;
const headingFor = (version) => ({ test: (line) => HEADING.exec(line)?.[1] === version });

const BREAKING_TITLE = /^(?:\u26a0\ufe0f?\s*)?breaking changes$/i;
const BULLET_LINE = /^[-*+][ \t]+(.*)$/;

// Control characters and line separators become one space, whitespace runs collapse.
const flatten = (text) => text.replace(/[\u0000-\u001f\u007f-\u009f\u2028\u2029\s]+/g, ' ').trim();

/**
 * The bullets of version `version`'s section of `text`, by section: `breaking` (`### ⚠ BREAKING CHANGES`),
 * `added`, `changed` and `fixed`. A bullet is the text after its marker, with its indented continuation
 * lines joined by one space. Sections with any other title are skipped, and the section ends at the next
 * `## ` heading. Null when no heading names `version`.
 */
export function parseChangelogSection(text, version) {
  const lines = String(text ?? '').replace(/\r\n?/g, '\n').split('\n');
  const heading = headingFor(String(version));
  const start = lines.findIndex((line) => heading.test(line));
  if (start < 0) return null;
  const result = EMPTY();
  let target = null;
  let last = -1;
  for (const line of lines.slice(start + 1)) {
    if (/^##[ \t]/.test(line)) break;
    const title = /^###[ \t]+(.*?)\s*$/.exec(line);
    if (title) {
      const name = title[1].trim().toLowerCase();
      if (BREAKING_TITLE.test(title[1].trim())) target = result.breaking;
      else if (name === 'added') target = result.added;
      else if (name === 'changed') target = result.changed;
      else if (name === 'fixed') target = result.fixed;
      else target = null;
      last = -1;
      continue;
    }
    if (target === null || line.trim() === '') continue;
    const bullet = BULLET_LINE.exec(line);
    if (bullet) {
      const body = flatten(bullet[1]);
      last = body === '' ? -1 : target.push(body) - 1;
    } else if (/^\s/.test(line) && last >= 0) {
      target[last] = `${target[last]} ${flatten(line)}`;
    } else {
      last = -1;
    }
  }
  return result;
}

const ANSI = /\u001b\[[0-?]*[ -/]*[@-~]/g;
const SCOPE_PREFIX = /^\*\*[^*]*:\*\*\s*/;
// `([#246](url))`, `([abc1234](url))` and `(#12)`: the references release-please and GitHub append.
const REFERENCE = /\s*\(\s*\[(?:#\d+|[0-9a-f]{7,40})\]\([^)]*\)\s*\)/gi;
const PLAIN_REFERENCE = /\s*\(\s*#\d+\s*\)/g;

/**
 * One changelog bullet reduced to its subject: the marker, the `**scope:**` prefix, the PR number, the
 * commit link, other links (to their text), emphasis marks, backticks and stray brackets are gone, and the
 * result is one plain line, at most 200 characters, with no trailing full stop. May be empty.
 */
export function subjectOf(bullet) {
  // ANSI sequences first: flatten turns the ESC character into a space and would leave `[31m` behind.
  let s = flatten(String(bullet ?? '').replace(ANSI, '')).replace(/^[-*+]\s+/, '');
  s = s.replace(SCOPE_PREFIX, '');
  s = s.replace(REFERENCE, '').replace(PLAIN_REFERENCE, '');
  s = sanitizeSummary(s);
  s = s.replace(/\*\*|__|`/g, '').replace(/[[\]<>]/g, '');
  s = flatten(s);
  // A leading `#` or bullet marker would make a heading or a bullet of the summary line.
  s = s.replace(/^(?:[#\-*+]+\s*)+/, '');
  return s.replace(/[\s.;,]+$/, '');
}

const capital = (s) => (s === '' ? s : s[0].toUpperCase() + s.slice(1));

// A cut of `text` to at most `limit` UTF-16 code units, at a space when there is one, with no half of a
// surrogate pair and no dangling space or punctuation.
function cutAt(text, limit) {
  if (text.length <= limit) return text;
  let cut = text.lastIndexOf(' ', limit);
  if (cut <= 0) {
    cut = limit;
    if (/[\ud800-\udbff]/.test(text[cut - 1]) && /[\udc00-\udfff]/.test(text[cut])) cut -= 1;
  }
  return text.slice(0, cut).replace(/[\s.;,:\-]+$/, '');
}

/**
 * The one-line summary of a release from the sections of `parseChangelogSection`: breaking items first
 * (prefixed `Breaking: `), then added, fixed and changed, each reduced to its subject and joined with `; `,
 * whole items only, ending with ` (+N more)` when some are dropped and with a full stop, at most 200
 * characters. An item listed as breaking and under its type is listed once. Returns '' when there is no item.
 */
export function buildSummary(sections) {
  const seen = new Set();
  const items = [];
  const add = (text, prefix) => {
    const subject = subjectOf(text);
    if (subject === '') return;
    const key = subject.toLowerCase();
    if (seen.has(key)) return;
    seen.add(key);
    items.push(prefix + subject);
  };
  for (const b of sections.breaking ?? []) add(b, 'Breaking: ');
  for (const kind of ['added', 'fixed', 'changed']) for (const b of sections[kind] ?? []) add(b, '');
  const n = items.length;
  if (n === 0) return '';
  const tail = (k) => (k < n ? ` (+${n - k} more)` : '');
  let k = n;
  while (k > 1 && `${items.slice(0, k).join('; ')}${tail(k)}.`.length > MAX_SUMMARY) k -= 1;
  let body = items.slice(0, k).join('; ');
  const room = MAX_SUMMARY - tail(k).length - 1;
  if (body.length > room) body = cutAt(body, room);
  return capital(`${body}${tail(k)}.`);
}

/**
 * The tag message of `version` from the text of its CHANGELOG. Throws an Error when the changelog has no
 * section for the version or the section has nothing to summarize (no breaking item and no bullet under
 * Added, Changed or Fixed): an empty tag would give a release with no notes.
 */
export function buildTagMessage({ version, changelog }) {
  if (parseReleaseTag(`v${version}`) === null) throw new Error(`${version} is not a release version`);
  const sections = parseChangelogSection(changelog, version);
  if (sections === null) throw new Error(`the changelog has no section for ${version}`);
  // A breaking change is released even under a hidden type (`build!:`), and its section then holds only the
  // BREAKING CHANGES list: that alone gives a title and a summary, with no Added, Changed or Fixed headings.
  if (sections.breaking.length + sections.added.length + sections.changed.length + sections.fixed.length === 0) {
    throw new Error(`the changelog section for ${version} has no bullet under Added, Changed or Fixed`);
  }
  const summary = buildSummary(sections);
  if (summary === '') throw new Error(`the changelog section for ${version} gives no summary`);
  const parts = [`total-recall v${version}`, summary];
  for (const [title, list] of [['Added', sections.added], ['Changed', sections.changed], ['Fixed', sections.fixed]]) {
    if (list.length > 0) parts.push(`${title}\n${list.map((b) => `- ${b}`).join('\n')}`);
  }
  return `${parts.join('\n\n')}\n`;
}

// ---- command line ----

const USAGE = 'usage: node scripts/release-tag-message.js <version> [--changelog <file>] --out <file>';

// Workflow-command text: `%`, CR and LF are escaped so one diagnostic stays one line.
const annotate = (level, text) => `::${level}::${text.replace(/%/g, '%25').replace(/\r/g, '%0D').replace(/\n/g, '%0A')}\n`;

/** Runs the command line. Returns {code, out, err}; it prints nothing itself. */
export function main(argv, env) { // eslint-disable-line no-unused-vars
  const usage = (msg) => ({ code: 2, out: '', err: `${msg}\n${USAGE}\n` });
  let changelog = 'CHANGELOG.md';
  let out;
  const positional = [];
  for (let i = 0; i < argv.length; i += 1) {
    const a = argv[i];
    if (a === '--changelog' || a === '--out') {
      const v = argv[i + 1];
      if (v === undefined || v.startsWith('--')) return usage(`${a} needs a value`);
      i += 1;
      if (a === '--out') {
        if (out !== undefined) return usage('--out may be given only once');
        out = v;
      } else changelog = v;
    } else if (a.startsWith('--')) return usage(`unknown option ${a}`);
    else positional.push(a);
  }
  if (positional.length !== 1) return usage(positional.length ? 'one version at a time' : 'a version is required');
  if (out === undefined) return usage('--out is required');

  const version = positional[0];
  let message;
  try {
    message = buildTagMessage({ version, changelog: fs.readFileSync(changelog, 'utf8') });
  } catch (e) {
    return { code: 1, out: annotate('error', `Tag message of ${version}: ${e.message}`), err: '' };
  }
  try {
    fs.writeFileSync(out, message);
  } catch (e) {
    return { code: 1, out: annotate('error', `cannot write the tag message: ${e.message}`), err: '' };
  }
  return { code: 0, out: `wrote the tag message of v${version}\n`, err: '' };
}

// Run as a command, not when imported. Both paths are resolved, so a symlinked checkout or script
// still runs (a gate that exits 0 without running would fail open).
function isMainModule() {
  const self = fs.realpathSync(fileURLToPath(import.meta.url));
  // `node scripts/release-tag-message` (no extension) leaves argv[1] without `.js`.
  for (const candidate of [process.argv[1], `${process.argv[1]}.js`]) {
    try {
      if (candidate && fs.realpathSync(candidate) === self) return true;
    } catch { /* not a file; try the next */ }
  }
  return false;
}

if (isMainModule()) {
  const r = main(process.argv.slice(2), process.env);
  if (r.out) process.stdout.write(r.out);
  if (r.err) process.stderr.write(r.err);
  process.exitCode = r.code;
}
