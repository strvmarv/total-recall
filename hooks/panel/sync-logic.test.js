import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readPanelSync, syncViewModel } from './sync-logic.js';

const NOW = 1_000_000_000;
const minutesAgo = (minutes) => NOW - minutes * 60000;
const HINT = 'not on your PATH on a plugin install: ask Claude for the command';
const STORES = 'stores your prompts and the replies, on this machine only, never synced';

const joinedGit = (over = {}) => ({
  state: 'joined', remote: 'https://host/o/r', branch: 'main', lastSuccess: minutesAgo(5),
  lastError: false, waiting: 0, blocked: 0, ...over,
});
const archive = (over = {}) => ({
  enabled: true, supported: true, counts: { sessions: 3, chunks: 40, waiting: 0, failed: 0 }, uncounted: null,
  embedder: { ready: true, reason: null }, lastRun: { at: minutesAgo(120), embedded: 7, remaining: 0, how: 'finished' },
  ...over,
});
const off = (over = {}) => archive({ enabled: false, embedder: null, lastRun: null, ...over });
const uncounted = (why, over = {}) => ({ counts: null, uncounted: why, embedder: null, lastRun: null, ...over });

const modelOf = (stdout, over = {}) => syncViewModel({
  read: readPanelSync(stdout), ending: null, isSyncing: false, now: NOW, ...over,
});
const sectionOf = (index, key, value, over) => modelOf(JSON.stringify({ git: null, archive: null, [key]: value }), over)
  .sections[index];
const gitOf = (git, over) => sectionOf(0, 'git', git, over);
const archiveOf = (value, over) => sectionOf(1, 'archive', value, over);

const git = (lines, over = {}) => ({ key: 'git', title: 'GIT SYNC', note: null, lines, button: false, ...over });
const transcripts = (lines, note = null) => ({ key: 'transcripts', title: 'TRANSCRIPTS', note, lines, button: false });

test('before the first read it says reading', () => {
  assert.deepEqual(syncViewModel({ read: null, ending: null, isSyncing: false, now: NOW }),
    { notice: 'reading…', sections: [] });
});

test('an unavailable and a failed read give their notice', () => {
  const model = (state) => syncViewModel({ read: { state }, ending: null, isSyncing: false, now: NOW });
  assert.deepEqual(model('unavailable'), { notice: 'not available here', sections: [] });
  assert.deepEqual(model('failed'), { notice: 'could not read the sync state', sections: [] });
});

test('a ready read has no notice and both sections', () => {
  const model = modelOf(JSON.stringify({ git: joinedGit(), archive: archive() }));
  assert.equal(model.notice, null);
  assert.deepEqual(model.sections.map((one) => one.key), ['git', 'transcripts']);
});

test('joined shows the age, the repository and the button', () => {
  assert.deepEqual(gitOf(joinedGit()), git(['https://host/o/r · main'], { note: 'synced 5m', button: true }));
});

test('joined shows a failed try and what waits', () => {
  assert.deepEqual(gitOf(joinedGit({ lastSuccess: null, lastError: true, waiting: 3, blocked: 1 })), git(
    ['last try failed', 'https://host/o/r · main', '3 waiting for you', '1 held back'],
    { note: 'not synced yet', button: true },
  ));
});

test('a null remote or branch is left out', () => {
  assert.deepEqual(gitOf(joinedGit({ branch: null })).lines, ['https://host/o/r']);
  assert.deepEqual(gitOf(joinedGit({ remote: null })).lines, ['main']);
  assert.deepEqual(gitOf(joinedGit({ remote: null, branch: null })).lines, []);
});

test('while syncing there is no button', () => {
  assert.deepEqual(gitOf(joinedGit(), { isSyncing: true }),
    git(['https://host/o/r · main', 'syncing…'], { note: 'synced 5m' }));
});

test('the ending is one line under the joined state', () => {
  assert.deepEqual(gitOf(joinedGit({ waiting: 2 }), { ending: 'sync done\nwell' }).lines,
    ['https://host/o/r · main', '2 waiting for you', 'sync done well']);
});

test('the ending shows in any other state too', () => {
  assert.deepEqual(gitOf({ state: 'broken', reason: 'no git' }, { ending: 'sync failed' }),
    git(['sync cannot run here', 'no git', 'sync failed']));
  assert.deepEqual(gitOf(null, { ending: 'sync failed' }), git(['unknown', 'sync failed']));
});

test('not joined names the repository and the command', () => {
  assert.deepEqual(gitOf({ state: 'notJoined', remote: 'https://host/o/r', branch: 'main' }), git(
    ['not joined on this machine', 'https://host/o/r · main', 'total-recall sync join <address>', HINT],
  ));
  assert.deepEqual(gitOf({ state: 'notJoined', remote: null, branch: null }),
    git(['not joined on this machine', 'total-recall sync join <address>', HINT]));
});

test('not set up says what sync is and how to start', () => {
  assert.deepEqual(gitOf({ state: 'notSetUp' }), git([
    'share memories between machines through a private git repository you own',
    'total-recall sync join <address>',
    'for an empty repository:',
    'total-recall sync init --url <address>',
    HINT,
  ]));
});

test('broken gives the reason', () => {
  assert.deepEqual(gitOf({ state: 'broken', reason: 'git: not found' }),
    git(['sync cannot run here', 'git: not found']));
});

test('unavailable names the storage', () => {
  assert.deepEqual(gitOf({ state: 'unavailable', storage: 'cortex' }),
    git(['git sync is not available with cortex storage']));
});

test('a git section the engine could not read is unknown', () => {
  assert.deepEqual(gitOf(null), git(['unknown']));
});

test('an unsupported archive says so', () => {
  assert.deepEqual(archiveOf(archive(uncounted(null, { supported: false }))),
    transcripts(['not available with postgres storage']));
});

test('an archive that is off says what it stores and how to enable it', () => {
  assert.deepEqual(archiveOf(off({ counts: { sessions: 0, chunks: 0, waiting: 0, failed: 0 } })), transcripts(
    [STORES, 'run in a terminal:', 'total-recall transcripts enable', HINT], 'off',
  ));
  assert.deepEqual(archiveOf(off()).lines,
    [STORES, '3 sessions, 40 chunks', 'run in a terminal:', 'total-recall transcripts enable', HINT]);
  assert.deepEqual(archiveOf(off(uncounted('absent'))).lines,
    [STORES, 'nothing stored yet', 'run in a terminal:', 'total-recall transcripts enable', HINT]);
});

test('an archive that is on shows counts, embedder and last run', () => {
  assert.deepEqual(archiveOf(archive()),
    transcripts(['3 sessions, 40 chunks', 'embedder ready', 'last embed 2h ago: 7 embedded, finished'], 'on'));
});

test('waiting and failed chunks, words only and no run yet are said', () => {
  const value = archive({
    counts: { sessions: 0, chunks: 0, waiting: 4, failed: 2 },
    embedder: { ready: false, reason: 'the embedding model is not ready' }, lastRun: null,
  });
  assert.deepEqual(archiveOf(value), transcripts([
    '0 sessions, 0 chunks', '4 waiting for embedding', '2 could not be embedded',
    'words only: the embedding model is not ready', 'no embed run yet',
  ], 'on'));
});

test('an archive that is on and not counted says why', () => {
  for (const [why, line] of [
    ['absent', 'nothing stored yet'],
    ['upgrade', 'not counted: needs an upgrade'],
    ['unreadable', 'not counted: could not be read'],
  ]) {
    assert.deepEqual(archiveOf(archive(uncounted(why))), transcripts([line], 'on'));
  }
});

test('an archive section the engine could not read is unknown', () => {
  assert.deepEqual(archiveOf(null), transcripts(['unknown']));
});

test('a half-formed section is unknown and keeps the other', () => {
  for (const bad of [
    { state: 'other' }, { state: 'unavailable' }, joinedGit({ lastSuccess: 'x' }), joinedGit({ lastError: null }), 7,
  ]) {
    const model = modelOf(JSON.stringify({ git: bad, archive: archive() }));
    assert.deepEqual(model.sections[0], git(['unknown']));
    assert.equal(model.sections[1].note, 'on');
  }
  for (const bad of [{ supported: true }, archive({ enabled: 'yes' }), archive(uncounted(null)), []]) {
    const model = modelOf(JSON.stringify({ git: joinedGit(), archive: bad }));
    assert.deepEqual(model.sections[1], transcripts(['unknown']));
    assert.equal(model.sections[0].note, 'synced 5m');
  }
});

test('output that is not one object is failed', () => {
  for (const stdout of ['', 'oops', '[]', '7', 'null', '{}{}', undefined]) {
    assert.deepEqual(readPanelSync(stdout), { state: 'failed' });
  }
});

test('a missing count is left out, never 0', () => {
  assert.deepEqual(gitOf(joinedGit({ waiting: undefined, blocked: null })).lines, ['https://host/o/r · main']);
  assert.deepEqual(archiveOf(archive({ counts: { chunks: 40 }, lastRun: { at: minutesAgo(3), how: 'cancelled' } })).lines,
    ['40 chunks', 'embedder ready', 'last embed 3m ago: cancelled']);
  assert.deepEqual(archiveOf(archive({ counts: {}, embedder: null, lastRun: { at: minutesAgo(3) } })).lines,
    ['last embed 3m ago']);
  assert.deepEqual(archiveOf(off({ counts: { sessions: 2 } })).lines[1], '2 sessions');
});

test('bidi and control characters are removed from remote, branch and reason', () => {
  const dirty = 'a\u202eb\u0007c';
  assert.deepEqual(gitOf(joinedGit({ remote: dirty, branch: dirty })).lines, ['abc · abc']);
  assert.deepEqual(gitOf({ state: 'broken', reason: `${dirty}\n\u2066d\u2028\te` }).lines,
    ['sync cannot run here', 'abc d e']);
  assert.deepEqual(gitOf({ state: 'unavailable', storage: dirty }).lines,
    ['git sync is not available with abc storage']);
  const words = archive({ embedder: { ready: false, reason: dirty }, lastRun: { at: NOW, how: dirty } });
  assert.deepEqual(archiveOf(words).lines,
    ['3 sessions, 40 chunks', 'words only: abc', 'last embed 0m ago: abc']);
});
