// pi/breadcrumb.js — the note pi's agent gets after a compaction while the transcript archive is on.
//
// The text is the one hooks/compaction-breadcrumb/run.sh prints for Claude Code (decision 11 of the
// transcript archive design), word for word: pi/breadcrumb.test.js compares the two. The note is owed
// from a compaction until a `total-recall-context` message follows it in the active branch, a rule
// read from the session itself, so a reload, a resume or a /tree move needs no memory of what was said.
// Plain ESM, no dependency, no I/O.

export const BREADCRUMB_TEXT = [
  'total-recall: this conversation was just compacted, but the full text of this session is archived and searchable.',
  'To recall what the summary left out, call transcript_search with scope "session" and a query for the topic; the answer\'s currentSession says how the session was found.',
  'Read around a hit with transcript_get, passing the id of the result.',
  'If the answer says the current session is not known here, search again without scope.',
].join('\n');

/** True when the branch has a `compaction` entry and no entry of `contextType` after the last one. */
export function noteOwed(branch, contextType = 'total-recall-context') {
  if (!Array.isArray(branch)) return false;
  let lastCompaction = -1;
  for (let i = 0; i < branch.length; i++) {
    if (branch[i]?.type === 'compaction') lastCompaction = i;
  }
  if (lastCompaction < 0) return false;
  for (let i = lastCompaction + 1; i < branch.length; i++) {
    if (branch[i]?.customType === contextType) return false;
  }
  return true;
}
