import { test } from 'node:test';
import assert from 'node:assert/strict';
import { cutOffText, endingText, progressText, readProgressLine, splitLines, turnOffFailedText } from './archive-logic.js';

const end = (over = {}) => ({
  type: 'end', state: 'done', reason: null, failedFiles: null, embedded: null, remaining: null, couldNotEmbed: null,
  ...over,
});

test('a piece split inside an object waits for the rest', () => {
  const first = splitLines('', '{"type":"emb');
  assert.deepEqual(first, { lines: [], rest: '{"type":"emb' });
  assert.deepEqual(splitLines(first.rest, 'ed"}\n'), { lines: ['{"type":"embed"}'], rest: '' });
});

test('two objects in one piece are two lines, and a tail is kept', () => {
  assert.deepEqual(splitLines('', '{"a":1}\r\n{"a":2}\n{"a'), { lines: ['{"a":1}', '{"a":2}'], rest: '{"a' });
});

test('a sessions line and an embed line are read', () => {
  assert.deepEqual(readProgressLine('{"type":"sessions","host":"pi","done":3,"total":12}'),
    { type: 'sessions', host: 'pi', done: 3, total: 12 });
  assert.deepEqual(readProgressLine('{"type":"embed","embedded":16,"total":40,"remaining":24}'),
    { type: 'embed', embedded: 16, total: 40, remaining: 24 });
});

test('an end line is read, a count that is not one as null', () => {
  assert.deepEqual(
    readProgressLine('{"type":"end","state":"done","failedFiles":0,"embedded":-1,"remaining":1.5,"couldNotEmbed":"2"}'),
    end({ failedFiles: 0 }),
  );
  for (const state of ['done', 'busy', 'interrupted', 'failed']) {
    assert.deepEqual(readProgressLine(JSON.stringify({ type: 'end', state, reason: 'why' })),
      end({ state, reason: 'why' }));
  }
});

test('anything else is no progress line', () => {
  for (const line of [
    'not json', '', '[1]', '7', 'null', '{}', '{"type":"other"}', '{"type":"end","state":"odd"}', '{"type":"end"}',
  ]) {
    assert.equal(readProgressLine(line), null, line);
  }
});

test('progress is said by its type, after the job\'s verb', () => {
  const sessions = { type: 'sessions', host: 'pi', done: 3, total: 12 };
  const embed = { type: 'embed', embedded: 16, total: 40, remaining: 24 };
  assert.equal(progressText('backfill', sessions), 'backfilling… 3/12 sessions');
  assert.equal(progressText('backfill', embed), 'backfilling… embedded 16 of 40');
  assert.equal(progressText('embed', embed), 'embedding… embedded 16 of 40');
  assert.equal(progressText('backfill', null), 'backfilling…');
  assert.equal(progressText('embed', null), 'embedding…');
  assert.equal(progressText('backfill', { ...sessions, total: null }), 'backfilling…');
  assert.equal(progressText('embed', { ...embed, embedded: null }), 'embedding…');
});

test('a job with no end did not finish', () => {
  assert.equal(endingText('backfill', null, 1), 'backfill did not finish; run it again');
  assert.equal(endingText('embed', null, 0), 'embed did not finish; run it again');
});

test('each state has its head', () => {
  for (const [kind, state, line] of [
    ['backfill', 'done', 'backfill finished'],
    ['embed', 'done', 'embed finished'],
    ['backfill', 'busy', 'backfill imported; an embed run is already active'],
    ['embed', 'busy', 'an embed run is already active'],
    ['embed', 'interrupted', 'embed was interrupted; run it again'],
    ['backfill', 'failed', 'backfill failed'],
  ]) {
    assert.equal(endingText(kind, end({ state }), 0), line);
  }
});

test('the counts above zero and the reason follow the head', () => {
  const counts = { failedFiles: 3, embedded: 16, remaining: 24, couldNotEmbed: 2 };
  const parts = '3 files failed, 16 embedded, 24 wait for embedding, 2 could not be embedded';
  assert.equal(endingText('backfill', end(counts), 0), `backfill finished: ${parts}`);
  assert.equal(endingText('backfill', end({ ...counts, state: 'failed', reason: 'no disk' }), 1),
    `backfill failed: ${parts} (no disk)`);
  assert.equal(endingText('embed', end({ failedFiles: 0, embedded: 0, remaining: 0, couldNotEmbed: 0 }), 0),
    'embed finished');
  assert.equal(endingText('embed', end({ state: 'failed', reason: '' }), 1), 'embed failed');
});

test('one failed file is said in the singular', () => {
  assert.equal(endingText('backfill', end({ failedFiles: 1 }), 0), 'backfill finished: 1 file failed');
});

test('a reason is one clean line of at most 200 characters', () => {
  const line = endingText('embed', end({ state: 'failed', reason: `a\u202eb\nc${'x'.repeat(300)}` }), 1);
  assert.equal(line, `embed failed (ab c${'x'.repeat(196)})`);
});

test('a cut reason keeps no half of a character', () => {
  const line = endingText('embed', end({ state: 'failed', reason: `${'x'.repeat(199)}\u{1f600}` }), 1);
  assert.equal(line, `embed failed (${'x'.repeat(199)})`);
});

test('a cut-off job says which button continues it', () => {
  assert.equal(cutOffText('backfill'), 'the last backfill was cut off; press Backfill to continue');
  assert.equal(cutOffText('embed'), 'the last embed was cut off; press Embed to continue');
});

test('a failed turn off follows what the read shows', () => {
  assert.equal(turnOffFailedText(false), 'off; the next engine start finishes turning it off');
  assert.equal(turnOffFailedText(true), 'did not fully turn off; press Turn off again');
  assert.equal(turnOffFailedText(undefined), 'did not fully turn off; press Turn off again');
});
