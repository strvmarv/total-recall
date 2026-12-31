import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readPanelSync, setupArgv, setupEnding, syncViewModel } from './sync-logic.js';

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

const SYNC_NOW = [{ key: 'sync-now', label: 'Sync now' }];
const BACKFILL = { key: 'archive-backfill', label: 'Backfill' };
const EMBED = { key: 'archive-embed', label: 'Embed' };
const TURN_OFF = { key: 'archive-off', label: 'Turn off' };
const TERMINAL = [
  'run in a terminal:',
  'total-recall transcripts prune --older-than 90d',
  'total-recall transcripts forget --session <host>:<id> (or --project <key>, or --all)',
  'total-recall transcripts embed --rebuild',
  HINT,
];
const LEAVE = { key: 'sync-leave', label: 'Leave' };
const git = (lines, over = {}) => ({ key: 'git', title: 'GIT SYNC', note: null, lines, buttons: [], form: null, ...over });
const transcripts = (lines, note = null, buttons = []) => ({
  key: 'transcripts', title: 'TRANSCRIPTS', note, lines, buttons,
});
const onSection = (lines, buttons) => transcripts([...lines, ...TERMINAL], 'on', buttons);
const run = (over = {}) => ({
  job: null, ending: null, isConfirmingOff: false, isOffFailed: false, ...over,
});
// The lines of an archive that is on, without the terminal commands it ends with.
const onLinesOf = (section) => {
  assert.deepEqual(section.lines.slice(-TERMINAL.length), TERMINAL);
  return section.lines.slice(0, -TERMINAL.length);
};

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
  assert.deepEqual(gitOf(joinedGit()), git(['https://host/o/r · main'], { note: 'synced 5m', buttons: [...SYNC_NOW, LEAVE] }));
});

test('joined shows a failed try and what waits', () => {
  assert.deepEqual(gitOf(joinedGit({ lastSuccess: null, lastError: true, waiting: 3, blocked: 1 })), git(
    ['last try failed', 'https://host/o/r · main', '3 waiting for you', '1 held back'],
    { note: 'not synced yet', buttons: [...SYNC_NOW, LEAVE] },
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
    git(['sync cannot run here', 'no git', 'sync failed'], { buttons: [LEAVE] }));
  assert.deepEqual(gitOf(null, { ending: 'sync failed' }), git(['unknown', 'sync failed']));
});

test('not joined names the repository and the command', () => {
  assert.deepEqual(gitOf({ state: 'notJoined', remote: 'https://host/o/r', branch: 'main' }), git(
    ['not joined on this machine', 'https://host/o/r · main', 'total-recall sync join <address>', HINT],
    { buttons: [LEAVE] },
  ));
  assert.deepEqual(gitOf({ state: 'notJoined', remote: null, branch: null }),
    git(['not joined on this machine', 'total-recall sync join <address>', HINT], { buttons: [LEAVE] }));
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
    git(['sync cannot run here', 'git: not found'], { buttons: [LEAVE] }));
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
    onSection(['3 sessions, 40 chunks', 'embedder ready', 'last embed 2h ago: 7 embedded, finished'],
      [BACKFILL, EMBED, TURN_OFF]));
});

test('waiting and failed chunks, words only and no run yet are said', () => {
  const value = archive({
    counts: { sessions: 0, chunks: 0, waiting: 4, failed: 2 },
    embedder: { ready: false, reason: 'the embedding model is not ready' }, lastRun: null,
  });
  assert.deepEqual(archiveOf(value), onSection([
    '0 sessions, 0 chunks', '4 waiting for embedding', '2 could not be embedded',
    'words only: the embedding model is not ready', 'no embed run yet',
  ], [BACKFILL, EMBED, TURN_OFF]));
});

test('an archive that is on and not counted says why', () => {
  for (const [why, line, buttons] of [
    ['absent', 'nothing stored yet', [TURN_OFF]],
    ['upgrade', 'not counted: needs an upgrade', [BACKFILL, EMBED, TURN_OFF]],
    ['unreadable', 'not counted: could not be read', [TURN_OFF]],
  ]) {
    assert.deepEqual(archiveOf(archive(uncounted(why))), onSection([line], buttons));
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
  assert.deepEqual(onLinesOf(archiveOf(archive({ counts: { chunks: 40 }, lastRun: { at: minutesAgo(3), how: 'cancelled' } }))),
    ['40 chunks', 'embedder ready', 'last embed 3m ago: cancelled']);
  assert.deepEqual(onLinesOf(archiveOf(archive({ counts: {}, embedder: null, lastRun: { at: minutesAgo(3) } }))),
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
  assert.deepEqual(onLinesOf(archiveOf(words)),
    ['3 sessions, 40 chunks', 'words only: abc', 'last embed 0m ago: abc']);
});

const DESC = 'share memories between machines through a private git repository you own';
const KEEP = 'keep the repository private: it holds your memories in plain text';
const REMOTE = 'https://host/o/r';
const desk = { isDesktop: true };
const controls = (state, over, extra = {}) => {
  const found = gitOf({ state, ...over }, extra);
  return { form: found.form ?? null, leave: leaveOf(found) };
};
// 'leave', 'confirm' or null, by the button offered.
const leaveOf = ({ buttons }) => {
  if (buttons.some((one) => one.key === 'sync-leave-confirm')) return 'confirm';
  return buttons.some((one) => one.key === 'sync-leave') ? 'leave' : null;
};
const keysOf = ({ buttons }) => buttons.map((one) => one.key);
const GIT_STATES = [
  ['notSetUp', {}, { value: '' }, null],
  ['notJoined', { remote: REMOTE, branch: 'main' }, { value: REMOTE }, 'leave'],
  ['joined', joinedGit(), null, 'leave'],
  ['broken', { reason: 'why' }, null, 'leave'],
  ['unavailable', { storage: 'postgres' }, null, null],
];

test('the field is the desktop\'s alone, and Leave is on both surfaces', () => {
  for (const [state, over, form, leave] of GIT_STATES) {
    assert.deepEqual(controls(state, over, desk), { form, leave }, `desktop ${state}`);
    assert.deepEqual(controls(state, over), { form: null, leave }, `terminal ${state}`);
  }
  assert.deepEqual(controls('nonsense', {}, desk), { form: null, leave: null });
});

test('the desktop shows the description in the place of the commands', () => {
  assert.deepEqual(gitOf({ state: 'notSetUp' }, desk).lines, [DESC]);
  assert.deepEqual(gitOf({ state: 'notJoined', remote: REMOTE, branch: 'main' }, desk).lines, [
    'not joined on this machine', `${REMOTE} · main`, DESC,
  ]);
});

test('a masked or cut remote does not fill the field', () => {
  for (const remote of ['https://***@host/o/r', 'h'.repeat(500)]) {
    assert.deepEqual(controls('notJoined', { remote, branch: null }, desk).form, { value: '' });
  }
  assert.deepEqual(controls('notJoined', { remote: 'h'.repeat(499), branch: null }, desk).form,
    { value: 'h'.repeat(499) });
});

test('what was typed is what the field holds, also when it is empty', () => {
  for (const typed of ['git@host:o/r.git', '']) {
    assert.deepEqual(controls('notJoined', { remote: REMOTE, branch: null }, { ...desk, typed }).form, { value: typed });
  }
});

test('a pending Leave asks to be confirmed and says what is kept', () => {
  const found = gitOf({ state: 'broken', reason: 'why' }, { leaveConfirm: true });
  assert.equal(leaveOf(found), 'confirm');
  assert.deepEqual(found.lines, ['sync cannot run here', 'why', 'memories and the repository are kept']);
});

test('a setup run says so and takes the field and every button away', () => {
  for (const running of ['joining', 'starting', 'leaving']) {
    const found = gitOf(joinedGit(), { ...desk, setup: { running, lines: [] } });
    assert.deepEqual([found.buttons, found.form], [[], null]);
    assert.equal(found.lines.at(-1), `${running}…`);
  }
});

test('a sync of the panel\'s takes the setup controls away', () => {
  const found = gitOf(joinedGit(), { isSyncing: true });
  assert.deepEqual(found.buttons, []);
});

test('how a setup run ended is shown before how the sync did', () => {
  const found = gitOf(joinedGit({ remote: null, branch: null }),
    { setup: { running: null, lines: ['joined', KEEP] }, ending: 'total-recall: sync finished' });
  assert.deepEqual(found.lines, ['joined', KEEP, 'total-recall: sync finished']);
});

test('setupArgv gives the command, and none for a blank address', () => {
  assert.deepEqual(setupArgv('join', '  git@host:o/r.git '), ['sync', 'join', 'git@host:o/r.git', '--no-sync']);
  assert.deepEqual(setupArgv('start', REMOTE), ['sync', 'init', '--url', REMOTE, '--no-sync']);
  for (const blank of ['', '   ', '\n']) {
    assert.equal(setupArgv('join', blank), null);
    assert.equal(setupArgv('start', blank), null);
  }
});

const ran = (exitCode, stdout = '', stderr = '') => ({ exitCode, stdout, stderr });

test('a success says what was done, then the notes of both streams', () => {
  const result = ran(0, 'joined the repository\nnote: one\n', 'fetching\r\nnote: two\r\n');
  assert.deepEqual(setupEnding('join', result), { ok: true, lines: ['joined', KEEP, 'note: one', 'note: two'] });
  assert.deepEqual(setupEnding('start', ran(0)), { ok: true, lines: ['started', KEEP] });
  assert.deepEqual(setupEnding('leave', ran(0, 'note: kept\n')), { ok: true, lines: ['left git sync', 'note: kept'] });
});

test('a refusal is the engine\'s line and notes, without controls', () => {
  const result = ran(1, '', 'progress\nrefused: public: the repo\u202e is public\nnote: a clone was kept at /x\n');
  assert.deepEqual(setupEnding('join', result),
    { ok: false, lines: ['public: the repo is public', 'note: a clone was kept at /x'] });
});

test('a refusal with its own exit code is shown as any other', () => {
  for (const code of [6, 7, 8, 9]) {
    assert.deepEqual(setupEnding('join', ran(code, '', 'refused: needs-auth: sign in\n')),
      { ok: false, lines: ['needs-auth: sign in'] }, `${code}`);
  }
});

test('a usage error, a silent failure and a run that did not end', () => {
  assert.deepEqual(setupEnding('join', ran(2, '', 'sync join: unknown option\nusage')),
    { ok: false, lines: ['that is not a repository address'] });
  assert.deepEqual(setupEnding('start', ran(1, '', 'boom')), { ok: false, lines: ['it failed'] });
  assert.deepEqual(setupEnding('leave', null), { ok: false, lines: ['did not finish'] });
});

test('a setup run still out after a reset takes the field and every button away, and says nothing', () => {
  const found = gitOf(joinedGit(), { ...desk, isSettingUp: true });
  assert.deepEqual([found.buttons, found.form], [[], null]);
  assert.doesNotMatch(found.lines.join('\n'), /ing…/);
});

const BASE = ['3 sessions, 40 chunks', 'embedder ready', 'last embed 2h ago: 7 embedded, finished'];
const withRun = (value, over) => archiveOf(value, { archiveRun: run(over) });

test('an archive that is on and counted offers all three buttons', () => {
  assert.deepEqual(withRun(archive()), onSection(BASE, [BACKFILL, EMBED, TURN_OFF]));
  assert.deepEqual(withRun(archive(uncounted('upgrade'))).buttons, [BACKFILL, EMBED, TURN_OFF]);
});

test('with nothing to count only Turn off is offered', () => {
  for (const why of ['absent', 'unreadable']) {
    assert.deepEqual(withRun(archive(uncounted(why))).buttons, [TURN_OFF]);
  }
});

test('no transcripts button without a supported archive or one that is on', () => {
  assert.deepEqual(withRun(null).buttons, []);
  assert.deepEqual(withRun(archive(uncounted(null, { supported: false }))).buttons, []);
  assert.deepEqual(withRun(off()).buttons, []);
});

test('a job takes Backfill and Embed away and says its progress', () => {
  const job = { kind: 'backfill', progress: { type: 'sessions', host: 'pi', done: 3, total: 12 } };
  assert.deepEqual(withRun(archive(), { job }), onSection(
    [...BASE, 'backfilling… 3/12 sessions', 'Turn off does not stop it: the running job will finish'], [TURN_OFF],
  ));
});

test('a job of this panel says nothing of a run that is already active', () => {
  const section = withRun(archive({ running: true }), { job: { kind: 'embed', progress: null } });
  assert.deepEqual(onLinesOf(section),
    [...BASE, 'embedding…', 'Turn off does not stop it: the running job will finish']);
});

test('a run another process holds takes Embed away', () => {
  assert.deepEqual(withRun(archive({ running: true })),
    onSection([...BASE, 'embedding is already running'], [BACKFILL, TURN_OFF]));
  for (const running of [false, null, 'yes']) {
    assert.deepEqual(withRun(archive({ running })), onSection(BASE, [BACKFILL, EMBED, TURN_OFF]));
  }
});

test('the second press is asked for in the label and a line', () => {
  assert.deepEqual(withRun(archive(), { isConfirmingOff: true }), onSection(
    [...BASE, 'what is stored is kept; press Turn off again'],
    [BACKFILL, EMBED, { key: 'archive-off', label: 'Turn off (press again)' }],
  ));
});

test('a failed turn off follows the read it lands on', () => {
  const failed = { isOffFailed: true };
  assert.equal(onLinesOf(withRun(archive(), failed)).at(-1), 'did not fully turn off; press Turn off again');
  assert.equal(withRun(off(), failed).lines.at(-1), 'off; the next engine start finishes turning it off');
  assert.deepEqual(withRun(null, failed).lines, ['unknown', 'did not fully turn off; press Turn off again']);
});

test('the ending is a clean line, on and off', () => {
  const ending = 'embed finished\n\u202enow';
  assert.equal(onLinesOf(withRun(archive(), { ending })).at(-1), 'embed finished now');
  assert.equal(withRun(off(), { ending }).lines.at(-1), 'embed finished now');
});

test('a job keeps its line when the archive is off', () => {
  const job = { kind: 'embed', progress: { type: 'embed', embedded: 16, total: 40, remaining: 24 } };
  assert.deepEqual(withRun(off(), { job }), transcripts(
    [STORES, '3 sessions, 40 chunks', 'run in a terminal:', 'total-recall transcripts enable', HINT,
      'embedding… embedded 16 of 40'], 'off',
  ));
});

// A setup run or a sync takes GIT SYNC's buttons alone, and an archive job the archive's two alone.
test('the two sections\' runs do not take each other\'s buttons', () => {
  const read = { state: 'ready', git: joinedGit(), archive: archive() };
  const drawn = (extra) => syncViewModel({ read, ending: null, isSyncing: false, now: NOW, ...extra }).sections.map(keysOf);
  const all = ['archive-backfill', 'archive-embed', 'archive-off'];
  assert.deepEqual(drawn({}), [['sync-now', 'sync-leave'], all]);
  assert.deepEqual(drawn({ isSettingUp: true }), [[], all]);
  assert.deepEqual(drawn({ isSyncing: true }), [[], all]);
  assert.deepEqual(drawn({ archiveRun: run({ job: { kind: 'backfill', progress: null } }) }),
    [['sync-now', 'sync-leave'], ['archive-off']]);
});

test('the desktop form comes with Join and Start', () => {
  assert.deepEqual(keysOf(gitOf({ state: 'notSetUp' }, desk)), ['sync-join', 'sync-start']);
  assert.deepEqual(keysOf(gitOf({ state: 'notJoined', remote: REMOTE, branch: null }, desk)),
    ['sync-join', 'sync-start', 'sync-leave']);
});
