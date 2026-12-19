// Tests for scripts/release-tag-message.js: the annotated tag message built from a CHANGELOG section.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

import {
  parseChangelogSection,
  subjectOf,
  buildSummary,
  buildTagMessage,
  main,
} from './release-tag-message.js';
import { buildReleaseNotes, parseTagMessage } from './release-notes.js';

const REPO = 'https://github.com/strvmarv/total-recall';
const SHA = 'abc1234abc1234abc1234abc1234abc1234abc12';
const bullet = (scope, text, pr, sha = SHA) =>
  `* ${scope ? `**${scope}:** ` : ''}${text} ([#${pr}](${REPO}/issues/${pr})) ([${sha.slice(0, 7)}](${REPO}/commit/${sha}))`;

const CHANGELOG = [
  '# Changelog',
  '',
  'All notable changes to this project will be documented in this file.',
  '',
  `## [4.14.0](${REPO}/compare/v4.13.0...v4.14.0) (2026-12-19)`,
  '',
  '### ⚠ BREAKING CHANGES',
  '',
  '* **config:** the `storage.legacy` setting is removed',
  '',
  '### Added',
  '',
  bullet('panel', 'show tokens', 246),
  `* **sync:** retry a failed push after a network pause ([#247](${REPO}/issues/247))`,
  '  and keep the clone clean',
  '',
  '### Fixed',
  '',
  bullet('hooks', 'stop the floor firing twice', 248),
  '',
  '### Documentation',
  '',
  bullet('docs', 'describe the release flow', 249),
  '',
  '## 4.13.0 (2026-12-18)',
  '',
  '### Added',
  '',
  '* **panel:** the tokens rows',
  '',
  `## [4.12.0](${REPO}/compare/v4.11.0...v4.12.0) (2026-12-17)`,
  '',
  '### Changed',
  '',
  '* **panel:** a shorter sidebar',
  '',
].join('\n');

test('parseChangelogSection finds a heading with a link and stops at the next ## heading', () => {
  const s = parseChangelogSection(CHANGELOG, '4.14.0');
  assert.deepEqual(s.breaking, ['**config:** the `storage.legacy` setting is removed']);
  assert.equal(s.added.length, 2);
  assert.equal(s.added[0], `**panel:** show tokens ([#246](${REPO}/issues/246)) ([abc1234](${REPO}/commit/${SHA}))`);
  assert.deepEqual(s.changed, []);
  assert.equal(s.fixed.length, 1);
});

test('parseChangelogSection takes a version literally: regular expression characters match only themselves', () => {
  const text = '## [4x1x0](u) (2026-01-01)\n\n### Added\n\n* wrong ([a](b))\n\n## [4.1.0](u) (2026-01-02)\n\n### Added\n\n* right ([a](b))\n';
  assert.deepEqual(parseChangelogSection(text, '4.1.0').added, ['right ([a](b))']);
  assert.equal(parseChangelogSection(text, '4.*'), null);
  assert.equal(parseChangelogSection(text, '(4.1.0'), null);
  assert.equal(parseChangelogSection(text, '[4.1.0'), null);
});

test('parseChangelogSection joins a continuation line to its bullet with one space', () => {
  const s = parseChangelogSection(CHANGELOG, '4.14.0');
  assert.equal(s.added[1], `**sync:** retry a failed push after a network pause ([#247](${REPO}/issues/247)) and keep the clone clean`);
});

test('parseChangelogSection finds a heading without a link', () => {
  const s = parseChangelogSection(CHANGELOG, '4.13.0');
  assert.deepEqual(s, { breaking: [], added: ['**panel:** the tokens rows'], changed: [], fixed: [] });
});

test('parseChangelogSection finds the last section and the hand-written "## v - date" shape', () => {
  assert.deepEqual(parseChangelogSection(CHANGELOG, '4.12.0').changed, ['**panel:** a shorter sidebar']);
  assert.deepEqual(parseChangelogSection('## 4.2.0 - 2026-08-17\n\n### Fixed\n\n- **A fix.** Detail.\n', '4.2.0').fixed, ['**A fix.** Detail.']);
});

test('parseChangelogSection returns null for an absent version and does not match a prefix', () => {
  assert.equal(parseChangelogSection(CHANGELOG, '9.9.9'), null);
  assert.equal(parseChangelogSection(CHANGELOG, '4.1.0'), null);
  assert.equal(parseChangelogSection(CHANGELOG, '4.14'), null);
  assert.equal(parseChangelogSection('## [4.14.0-beta.1](x) (2026-01-01)\n\n### Added\n\n* a\n', '4.14.0'), null);
  assert.equal(parseChangelogSection(CHANGELOG, '4.14.0.1'), null);
  assert.equal(parseChangelogSection(CHANGELOG, '4x14x0'), null);
});

test('subjectOf drops the scope, the PR reference and the commit link', () => {
  assert.equal(subjectOf(bullet('panel', 'show tokens', 246).slice(2)), 'show tokens');
  assert.equal(subjectOf(bullet('panel', 'show tokens', 246)), 'show tokens');
});

test('subjectOf drops (#12) and reduces plain links to their text', () => {
  assert.equal(subjectOf('**fix:** handle [the docs](https://example.com/a) case (#12)'), 'handle the docs case');
  assert.equal(subjectOf('no scope here (#12) ([abcdef1](https://x/y))'), 'no scope here');
});

test('subjectOf keeps a bold sentence of a hand-written bullet as plain text', () => {
  assert.equal(subjectOf('**The panel shows tokens.** On Claude Code, rows.'), 'The panel shows tokens. On Claude Code, rows');
});

test('buildSummary orders breaking, added, fixed, changed and ends with a full stop', () => {
  const s = buildSummary({ breaking: ['**c:** remove x'], added: ['**p:** add a (#1)'], changed: ['**p:** change c'], fixed: ['**h:** fix b'] });
  assert.equal(s, 'Breaking: remove x; add a; fix b; change c.');
});

test('buildSummary lists an item that is both breaking and in its type section once', () => {
  const s = buildSummary({ breaking: ['**c:** remove x'], added: [], changed: ['**c:** remove x ([#5](https://x/5))'], fixed: [] });
  assert.equal(s, 'Breaking: remove x.');
});

test('buildSummary capitalises the first letter', () => {
  assert.equal(buildSummary({ breaking: [], added: ['**p:** show tokens'], changed: [], fixed: [] }), 'Show tokens.');
});

test('buildSummary keeps whole items only and says how many were dropped', () => {
  const many = Array.from({ length: 100 }, (_, i) => `**s:** item number ${i}`);
  const s = buildSummary({ breaking: [], added: many, changed: [], fixed: [] });
  assert.ok(s.length <= 200, `length ${s.length}`);
  assert.match(s, /\(\+\d+ more\)\.$/);
  const k = (s.match(/item number/gi) ?? []).length;
  assert.match(s, new RegExp(`\\(\\+${100 - k} more\\)\\.$`));
  assert.ok(s.startsWith('Item number 0; item number 1;'));
  // the largest k: one more item would not have fit
  const next = `${s.split(' (+')[0]}; item number ${k} (+${100 - k - 1} more).`;
  assert.ok(next.length > 200 || k === 100);
});

test('buildSummary cuts one 400-character subject at a word', () => {
  const long = Array.from({ length: 60 }, (_, i) => `word${i}`).join(' ').slice(0, 400);
  assert.equal(long.length, 400);
  const s = buildSummary({ breaking: [], added: [`**s:** ${long}`], changed: [], fixed: [] });
  assert.ok(s.length <= 200, `length ${s.length}`);
  assert.ok(s.endsWith('.'));
  assert.ok(!s.endsWith(' .'));
  assert.match(s, /^Word0 word1 /);
});

test('buildSummary of a long first item followed by more says how many more', () => {
  const long = Array.from({ length: 60 }, (_, i) => `word${i}`).join(' ');
  const s = buildSummary({ breaking: [], added: [`**s:** ${long}`, '**s:** other'], changed: [], fixed: [] });
  assert.ok(s.length <= 200);
  assert.match(s, / \(\+1 more\)\.$/);
});

test('buildSummary of 100 short subjects fits in 200 characters', () => {
  const s = buildSummary({ breaking: [], added: [], changed: Array.from({ length: 100 }, (_, i) => `**a:** s${i}`), fixed: [] });
  assert.ok(s.length <= 200);
  assert.ok(s.endsWith('.'));
});

test('buildSummary neutralises a hostile subject', () => {
  const s = buildSummary({
    breaking: [],
    added: ['#91 fix the thing', '- [bold](https://x) <https://x/y> done\u0007\u001b[31m red\u001b[0m', '## # heading', '* + star'],
    changed: [],
    fixed: [],
  });
  assert.ok(!/^[#\-*+]/.test(s));
  assert.ok(!/[\u0000-\u001f\u007f]/.test(s));
  assert.ok(!/[<>[\]]/.test(s));
  assert.ok(!s.includes('#'));
  assert.ok(!s.includes('31m'));
  assert.ok(!s.includes(']('));
  assert.equal(parseTagMessage(`total-recall v1.0.0\n\n${s}\n`).summary, s);
});

test('buildSummary skips a subject that is empty after cleaning', () => {
  assert.equal(buildSummary({ breaking: [], added: ['#', '**s:** real'], changed: [], fixed: [] }), 'Real.');
});

test('buildTagMessage produces a message release-notes.js accepts, with matching summary and counts', () => {
  const message = buildTagMessage({ version: '4.14.0', changelog: CHANGELOG });
  const { notes, warnings } = buildReleaseNotes({ tag: 'v4.14.0', message, tags: ['v4.13.0', 'v4.14.0'] });
  assert.deepEqual(warnings, []);
  assert.equal(notes.previous, '4.13.0');
  assert.equal(notes.summary, parseTagMessage(message).summary);
  assert.equal(notes.summary, 'Breaking: the storage.legacy setting is removed; show tokens; retry a failed push after a network pause and keep the clone clean; stop the floor firing twice.');
  assert.equal(notes.sections.added.length, 2);
  assert.equal(notes.sections.fixed.length, 1);
  assert.equal(notes.sections.changed.length, 0);
  assert.ok(message.startsWith('total-recall v4.14.0\n\n'));
  assert.ok(!message.split('\n').some((l) => l.startsWith('#')));
  assert.ok(!message.includes('BREAKING'));
  assert.ok(!message.includes('storage.legacy` setting is removed\n'));
  assert.ok(!message.includes('Documentation'));
  assert.ok(!message.includes('describe the release flow'));
  assert.ok(!/^Changed$/m.test(message));
  assert.ok(/^Added\n- /m.test(message));
  assert.ok(/^Fixed\n- /m.test(message));
  assert.ok(message.endsWith('\n'));
});

test('buildTagMessage writes every bullet on one line', () => {
  const message = buildTagMessage({ version: '4.14.0', changelog: CHANGELOG });
  assert.ok(message.includes(`- **sync:** retry a failed push after a network pause ([#247](${REPO}/issues/247)) and keep the clone clean\n`));
});

test('buildTagMessage throws for a missing version, an unusable version and a section with no usable bullets', () => {
  assert.throws(() => buildTagMessage({ version: '9.9.9', changelog: CHANGELOG }), /9\.9\.9/);
  assert.throws(() => buildTagMessage({ version: 'not-a-version', changelog: CHANGELOG }), /version/);
  const docsOnly = '## 1.0.0 (2026-01-01)\n\n### Documentation\n\n* **docs:** words\n';
  assert.throws(() => buildTagMessage({ version: '1.0.0', changelog: docsOnly }), /Added, Changed or Fixed/);
  const choresOnly = '## 1.0.0 (2026-01-01)\n\n### Chores\n\n* release 1.0.0\n';
  assert.throws(() => buildTagMessage({ version: '1.0.0', changelog: choresOnly }), /Added, Changed or Fixed/);
  assert.throws(() => buildTagMessage({ version: '1.0.0', changelog: '## 1.0.0 (2026-01-01)\n\n' }), /Added, Changed or Fixed/);
});

test('buildTagMessage of a breaking change under a hidden type (only breaking items) is a title and a summary', () => {
  // `build!: drop node 18` gives a major release whose section holds only BREAKING CHANGES and Build.
  const changelog = '## [5.0.0](x) (2026-12-19)\n\n### ⚠ BREAKING CHANGES\n\n* **build:** drop node 18 ([#9](https://x/9))\n\n### Build\n\n* **build:** drop node 18\n';
  const message = buildTagMessage({ version: '5.0.0', changelog });
  assert.equal(message, 'total-recall v5.0.0\n\nBreaking: drop node 18.\n');
  const { notes, warnings } = buildReleaseNotes({ tag: 'v5.0.0', message, tags: ['v4.13.0'] });
  assert.deepEqual(warnings, []);
  assert.equal(notes.summary, 'Breaking: drop node 18.');
  assert.deepEqual(notes.sections, { added: [], changed: [], fixed: [] });
  assert.ok(notes.summary.length <= 200);
  assert.ok(!message.split('\n').some((l) => l.startsWith('#')));
  assert.ok(!/^(Added|Changed|Fixed)$/m.test(message));
});

test('buildTagMessage with nothing to summarize still throws, with the fixed message', () => {
  const hidden = '## [5.0.0](x) (2026-12-19)\n\n### Build\n\n* **build:** drop node 18\n';
  assert.throws(() => buildTagMessage({ version: '5.0.0', changelog: hidden }), /has no bullet under Added, Changed or Fixed/);
  // A breaking heading with no usable bullet is nothing to summarize either.
  const emptyBreaking = '## [5.0.0](x) (2026-12-19)\n\n### ⚠ BREAKING CHANGES\n\n* \n';
  assert.throws(() => buildTagMessage({ version: '5.0.0', changelog: emptyBreaking }), /Added, Changed or Fixed/);
});

test('buildTagMessage works for a section with only Fixed', () => {
  const message = buildTagMessage({ version: '1.0.1', changelog: '## [1.0.1](x) (2026-01-02)\n\n### Fixed\n\n* **a:** b ([#1](https://x/1))\n' });
  assert.equal(message, 'total-recall v1.0.1\n\nB.\n\nFixed\n- **a:** b ([#1](https://x/1))\n');
});

test('buildTagMessage of a prerelease version passes release-notes.js', () => {
  const message = buildTagMessage({ version: '4.15.0-beta.1', changelog: '## [4.15.0-beta.1](x) (2026-01-02)\n\n### Added\n\n* **a:** b\n' });
  const { notes } = buildReleaseNotes({ tag: 'v4.15.0-beta.1', message, tags: [] });
  assert.equal(notes.summary, 'B.');
});

function tmp() {
  return fs.mkdtempSync(path.join(os.tmpdir(), 'tag-message-'));
}

test('main writes the file and exits 0', () => {
  const dir = tmp();
  const log = path.join(dir, 'CHANGELOG.md');
  const out = path.join(dir, 'msg.txt');
  fs.writeFileSync(log, CHANGELOG);
  const r = main(['4.14.0', '--changelog', log, '--out', out], {});
  assert.equal(r.code, 0, r.out + r.err);
  assert.equal(fs.readFileSync(out, 'utf8'), buildTagMessage({ version: '4.14.0', changelog: CHANGELOG }));
});

test('main defaults the changelog to CHANGELOG.md in the working directory', () => {
  const dir = tmp();
  fs.writeFileSync(path.join(dir, 'CHANGELOG.md'), CHANGELOG);
  const out = path.join(dir, 'msg.txt');
  const cwd = process.cwd();
  process.chdir(dir);
  try {
    assert.equal(main(['4.13.0', '--out', out], {}).code, 0);
  } finally {
    process.chdir(cwd);
  }
  assert.ok(fs.readFileSync(out, 'utf8').startsWith('total-recall v4.13.0\n'));
});

test('main exits 1 with an ::error:: line for a missing version and writes no file', () => {
  const dir = tmp();
  const log = path.join(dir, 'CHANGELOG.md');
  const out = path.join(dir, 'msg.txt');
  fs.writeFileSync(log, CHANGELOG);
  const r = main(['9.9.9', '--changelog', log, '--out', out], {});
  assert.equal(r.code, 1);
  assert.match(r.out, /^::error::/);
  assert.equal(fs.existsSync(out), false);
});

test('main exits 1 for an unreadable changelog', () => {
  const r = main(['1.0.0', '--changelog', path.join(tmp(), 'none.md'), '--out', path.join(tmp(), 'o')], {});
  assert.equal(r.code, 1);
  assert.match(r.out, /^::error::/);
});

test('main exits 2 for usage errors', () => {
  assert.equal(main([], {}).code, 2);
  assert.equal(main(['1.0.0'], {}).code, 2);
  assert.equal(main(['1.0.0', '--out'], {}).code, 2);
  assert.equal(main(['1.0.0', '--out', 'x', '--bogus'], {}).code, 2);
  assert.equal(main(['1.0.0', '2.0.0', '--out', 'x'], {}).code, 2);
  assert.equal(main(['1.0.0', '--out', 'a', '--out', 'b'], {}).code, 2);
});
