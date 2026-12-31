import test from 'node:test';
import assert from 'node:assert/strict';
import { offText } from './actions.js';
import { lastGood, syncNotice, syncOffText } from './sync.js';

test('what stands in place of the sync state', () => {
  assert.equal(syncNotice('tooOld'), 'update total-recall to see sync here');
  assert.equal(syncNotice('missing'), 'total-recall was not found on this host');
  assert.equal(syncNotice('noFolder'), 'the data folder is not known on this host');
  assert.equal(syncNotice('failed'), 'could not read the sync state');
});

test('why nothing can be synced or answered, in the words of this tab', () => {
  assert.equal(syncOffText('tooOld'), 'update total-recall to sync or answer here');
  assert.equal(syncOffText('fallback'), 'the configured store is not in use, so nothing can be synced or answered');
  for (const reason of ['missing', 'noFolder', 'noDatabase', 'version', 'embedder', 'postgres', 'locked', 'slow', 'failed']) {
    assert.equal(syncOffText(reason), offText(reason), reason);
  }
});

test('the last list read stays when a later read gives none', () => {
  const keep = lastGood();
  assert.equal(keep(undefined), undefined);
  assert.equal(keep('first'), 'first');
  assert.equal(keep(undefined), 'first');
  assert.equal(keep('second'), 'second');
});
