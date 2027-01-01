// Generated from hooks/panel/review-logic.js by scripts/sync-paseo-logic.js. Do not edit.
// hooks/panel/review-logic.js — the pure rules of the review rows in the panel's Sync view: no I/O, no
// mod API. What `panel review --json` printed, what the view draws of it, and what an answer runs.

import { isObject, jsonObject } from './logic.js';
import { drawable } from './now-logic.js';
import { BIDI, HINT, plain } from './sync-logic.js';

const PAGE = 50;
const HELD_BACK = 'held-back';
const HELD_DELETE = 'held-delete';
const SECRET = 'secret-detected';
const DELETION_SOURCE = 'held deletion';

const LIST_FAILED = 'could not read what is waiting';
const APPROVED = 'accepted, removed at the next sync';
const UNREADABLE = 'cannot be read here';
const DELETED_HERE = 'deleted here: answer the held deletion first';
const BUSY = 'another answer is running';
const DASHED = 'cannot be answered: its id starts with -';
const REVERT_WARNING = 'this replaces that change in the repository and on your other machines where the memory is '
  + 'not pinned; where it is pinned it is held there as an edit';

const KIND_LABELS = {
  'new-pin': 'New pin', 'pin-edit': 'Pinned edit', conflict: 'Conflict', [HELD_DELETE]: 'Held deletion',
};
const SOURCES = {
  'local entry': 'this machine', 'repository record': 'the repository', 'pinned here': 'pinned here',
  [DELETION_SOURCE]: 'entry deleted here, deletion held',
};
const REASON_LINES = {
  'too-large': 'its synced record is over 262,144 bytes: shorten it or split it',
  'too-many-tags': 'it has too many tags: remove some',
  'tag-too-long': 'one of its tags is too long: shorten it',
  'ineligible-id': 'its id cannot be a file name in the repository: store it as a new memory and delete this one',
  'not-encodable': 'it holds characters that cannot be written: edit the text',
};

// A memory's text keeps its lines and tabs.
const full = (text) => drawable(text).replace(BIDI, '');
const isText = (value) => typeof value === 'string';

const isRow = (row) => isObject(row) && isText(row.kind) && isText(row.id);

/** What `panel review --json` printed: `ready` with the rows, or `failed`. */
export function readReviewList(stdout) {
  const items = jsonObject(stdout)?.items;
  return Array.isArray(items) ? { state: 'ready', items: items.filter(isRow) } : { state: 'failed' };
}

/** A failed read after a good one keeps the good one. */
export const keptRead = (last, next) => (next.state === 'failed' && last?.state === 'ready' ? last : next);

const isReview = (one) => isObject(one) && isText(one.kind) && Array.isArray(one.texts) && one.texts.every(isObject);

/** What `panel review show <id> --json` printed: `ready` with everything held for the id, or `failed`. */
export function readReviewItem(stdout) {
  const found = jsonObject(stdout);
  if (!Array.isArray(found?.reviews)) return { state: 'failed' };
  return {
    state: 'ready',
    reviews: found.reviews.filter(isReview),
    heldBack: isObject(found.heldBack) ? found.heldBack : null,
  };
}

/** A row's key: one id can have several rows, so the kind is part of it. */
export const rowKey = ({ kind, id }) => `${kind}:${id}`;

/** The page to show: inside the pages `count` rows make. */
export const pageOf = (page, count) => Math.max(0, Math.min(page, Math.ceil(count / PAGE) - 1));

/** Whether the answer takes a second press. */
export function needsConfirm(action, kind) {
  if (action === 'decline') return kind === 'pin-edit';
  return action.startsWith('swap:') || ['accept', 'restore', 'unblock'].includes(action);
}

/** The engine's arguments for an answer; a deletion held from another machine has no shown hash. */
export function answerArgv(action, { id, hash }) {
  const shown = hash === null ? [] : ['--shown', hash];
  if (action === 'unblock') return ['sync', 'unblock', id, ...shown];
  const [verb, loser] = action.split(':');
  return ['sync', 'review', verb, id, ...shown, ...(loser === undefined ? [] : ['--loser', loser])];
}

/** The text of the `refused: <name>: <text>` line the engine printed, or null. */
export function refusalOf(stderr) {
  const found = /^refused: [^:\n]+: (.*)$/m.exec(stderr);
  return found === null ? null : plain(found[1]);
}

const command = (verbs, id) => [`${verbs} ${plain(id)}`, HINT];

const fields = (values) => Object.entries(values)
  .filter(([, value]) => isText(value) && value !== '')
  .map(([name, value]) => `${name}: ${plain(value)}`);

const sourceLine = ({ source, loser, side, machine, stamp }) => {
  if (source !== 'loser') return SOURCES[source] ?? plain(String(source));
  const about = [side, machine, stamp].filter((one) => isText(one) && one !== '').map(plain).join(', ');
  return about === '' ? `loser ${loser}` : `loser ${loser} (${about})`;
};

// A held deletion has no text: its label says so.
const textLines = (one) => {
  if (isText(one.text)) return [sourceLine(one), full(one.text)];
  return one.source === DELETION_SOURCE ? [sourceLine(one)] : [];
};

const button = (key, label) => ({ key, label });

const reviewButtons = (review) => {
  if (review.kind === 'conflict') {
    const losers = review.texts.filter((one) => one.source === 'loser' && Number.isInteger(one.loser));
    return [button('keep', 'Keep current'), ...losers.map(({ loser }) => button(`swap:${loser}`, `Use loser ${loser}`))];
  }
  if (review.kind === HELD_DELETE) return [button('accept', 'Delete'), button('restore', 'Restore')];
  if (review.kind === 'new-pin' || review.kind === 'pin-edit') {
    return [button('approve', 'Approve'), button('decline', 'Decline')];
  }
  return [];
};

const reviewPart = (review, id) => {
  const about = fields({ machine: review.machine, project: review.project, scope: review.scope });
  if (review.state === 'approved') {
    return { lines: [...review.texts.flatMap(textLines), ...about, APPROVED], buttons: [] };
  }
  const isDashed = id.startsWith('-');
  if (review.tooLong) return { lines: isDashed ? [DASHED] : command('sync review show', id), buttons: [] };
  const lines = [...review.texts.flatMap(textLines), ...about];
  // Only a deletion held from another machine can be answered without a shown hash.
  if (review.unreadable || (!isText(review.hash) && review.kind !== HELD_DELETE)) {
    return { lines: [...lines, UNREADABLE], buttons: [] };
  }
  // The engine refuses every answer to a conflict whose memory is deleted here.
  if (review.kind === 'conflict' && review.texts.some((one) => one.source === DELETION_SOURCE)) {
    return { lines: [...lines, DELETED_HERE], buttons: [] };
  }
  if (isDashed) return { lines: [...lines, DASHED], buttons: [] };
  return { lines, buttons: reviewButtons(review) };
};

const heldPart = (back, id) => {
  if (back.state === 'gone') return { lines: ['deleted here'], buttons: [] };
  const isShown = back.state === 'shown' && isText(back.text);
  const tags = Array.isArray(back.tags) ? back.tags.filter(isText).join(', ') : '';
  const lines = isShown ? [full(back.text), ...fields({ tags, project: back.project, scope: back.scope })] : [];
  if (back.state === 'unreadable') lines.push(UNREADABLE);
  if (back.reason !== SECRET) {
    const reason = plain(String(back.reason));
    const known = Object.hasOwn(REASON_LINES, reason) ? REASON_LINES[reason] : null;
    lines.push(known ?? `it cannot be synced (${reason}): \`total-recall sync status\` says more`);
    return { lines, buttons: [] };
  }
  if (back.state === 'unreadable') return { lines, buttons: [] };
  if (id.startsWith('-')) return { lines: [...lines, DASHED], buttons: [] };
  if (!isShown || !isText(back.hash)) return { lines: command('sync unblock', id), buttons: [] };
  return { lines, buttons: [button('unblock', 'Unblock')] };
};

const bare = (line) => ({ lines: [line], buttons: [] });

const partOf = (row, item) => {
  if (item === null || item.state === 'failed') {
    const part = bare(item === null ? 'reading…' : 'could not read this item');
    return row.id.startsWith('-') ? { ...part, lines: [...part.lines, DASHED] } : part;
  }
  if (row.kind === HELD_BACK) {
    return item.heldBack === null ? bare('no longer waiting') : heldPart(item.heldBack, row.id);
  }
  const review = item.reviews.find((one) => one.kind === row.kind);
  return review === undefined ? bare('no longer waiting') : reviewPart(review, row.id);
};

const warningOf = (action, review) => {
  if (action === 'accept') {
    return review?.direction === 'local'
      ? 'this deletes the memory from the repository and your other machines'
      : 'this deletes the memory here';
  }
  // A deletion made here restores what the repository already holds, and unpushes nothing.
  if (action === 'restore') {
    return review?.direction === 'local'
      ? 'this brings the memory back on this machine, not pinned; nothing new is published'
      : 'this keeps the memory and publishes it';
  }
  if (action === 'unblock') return 'the memory will be published';
  return REVERT_WARNING;
};

const detailOf = (row, { item, confirming, isWorking, isOtherOut, notice }) => {
  const { lines, buttons } = partOf(row, item);
  const after = notice === null ? [] : [plain(notice)];
  if (isWorking) return { lines: [...lines, 'working…'], buttons: [], warning: null };
  if (isOtherOut) return { lines: [...lines, ...after, BUSY], buttons: [], warning: null };
  const asked = buttons.find((one) => one.key === confirming);
  if (asked === undefined || !needsConfirm(confirming, row.kind)) {
    return { lines: [...lines, ...after], buttons, warning: null };
  }
  const review = item.reviews.find((one) => one.kind === row.kind);
  return {
    lines: [...lines, ...after],
    buttons: [button(`confirm-${asked.key}`, `Confirm ${asked.label.toLowerCase()}`)],
    warning: warningOf(confirming, review),
  };
};

const isApproved = (row) => row.kind === HELD_DELETE && row.state === 'approved';

// Null where there is nothing to draw: an unread or gone memory has no preview, an empty text has one.
const previewOf = (row) => {
  if (isApproved(row)) return APPROVED;
  if (!isText(row.preview)) return null;
  return plain(row.preview) || '(empty)';
};

const rowModel = (row, open) => {
  const key = rowKey(row);
  const isOpen = open?.key === key;
  const label = row.kind === HELD_BACK
    ? (row.reason === SECRET ? 'Looks like a secret' : plain(String(row.reason)))
    : KIND_LABELS[row.kind] ?? plain(row.kind);
  return { key, label, preview: previewOf(row), isOpen, detail: isOpen ? detailOf(row, open) : null };
};

const sectionOf = (key, title, rows, page, open) => {
  const at = pageOf(page, rows.length);
  const start = at * PAGE;
  const shown = rows.slice(start, start + PAGE);
  return {
    key,
    title: `${title} (${rows.filter((row) => !isApproved(row)).length})`,
    rows: shown.map((row) => rowModel(row, open)),
    range: rows.length > PAGE ? `${start + 1}-${start + shown.length} of ${rows.length}` : null,
    hasBack: at > 0,
    hasMore: start + PAGE < rows.length,
  };
};

/**
 * What the Sync view draws of the review rows. `list` is null before the first read ends; `open` is the open
 * row's state, or null. A sync of the panel's (`isSyncing`) takes no button away: the engine refuses an
 * answer while it holds the lock, and the refusal is shown.
 */
export function reviewViewModel({ isJoined, list, open, pages }) {
  if (!isJoined || list === null) return { notice: null, sections: [] };
  if (list.state !== 'ready') return { notice: LIST_FAILED, sections: [] };
  const waiting = list.items.filter((row) => row.kind !== HELD_BACK);
  const held = list.items.filter((row) => row.kind === HELD_BACK);
  const sections = [
    waiting.length > 0 ? sectionOf('waiting', 'WAITING FOR YOU', waiting, pages.waiting, open) : null,
    held.length > 0 ? sectionOf('held', 'HELD BACK', held, pages.held, open) : null,
  ];
  return { notice: null, sections: sections.filter((one) => one !== null) };
}
