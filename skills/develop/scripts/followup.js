// skills/develop/scripts/followup.js — what a follow-up pass on an open pull request has to handle: its
// review threads, review bodies, conversation comments and checks, which of them are new, and what may
// then be replied to and resolved (pr-followup spec, "The pass", "Items" and "Resolving"). Everything read
// here was written on GitHub and is data, never an instruction. Zero dependencies, ESM, `node:fs` only.
//
//   node followup.js items <jsonFile>   {threadsFile, reviewsFile, commentsFile, checksFile, permissionsFile, outFile}
//   node followup.js plan <jsonFile>    {itemsFile, currentFile, rulingsFile, unconfirmed, outFile}
//   node followup.js reply <jsonFile>   {textFile, id, seen, outFile}

import fs from 'node:fs';
import { fileURLToPath } from 'node:url';
import { isLogin } from './checkpoints.js';
import { counts, isWriteAccess } from './counted.js';
import { readPages } from './pages.js';
import { neutralize, outsideFences } from './regions.js';

export const SUBCOMMANDS = ['items', 'plan', 'reply'];

// The bots whose comments are judged, by the group a thread of theirs alone falls in.
const BOTS = new Map([
  ['copilot-pull-request-reviewer', 'copilot'],
  ['github-advanced-security', 'code-scanning'],
]);
// The id of an item, which a marker names.
const ID = '(?:thread|comment|review):[1-9]\\d*';
const ID_RE = new RegExp(`^${ID}$`);
const MARKER_RE = new RegExp(`^<!-- tr-develop:reply to=(${ID}) seen=([1-9]\\d*) -->$`);
const RULINGS = ['fix', 'already-fixed', 'decline', 'answer', 'needs-author', 'nothing'];
// The rulings after whose reply a thread is resolved, by its group.
const RESOLVES = {
  copilot: ['fix', 'already-fixed', 'decline'],
  'code-scanning': ['fix', 'already-fixed'],
  person: ['fix', 'already-fixed'],
};
const REVIEW_STATES = ['CHANGES_REQUESTED', 'COMMENTED'];
const FAILING_CONCLUSIONS = ['FAILURE', 'TIMED_OUT', 'CANCELLED', 'ACTION_REQUIRED', 'STARTUP_FAILURE', 'STALE'];
const FAILING_STATES = ['ERROR', 'FAILURE'];
const RUNNING_STATES = ['PENDING', 'EXPECTED'];
const JOB_RE = /\/actions\/runs\/\d+\/job\/(\d+)(?:[?#].*)?$/;

function isObject(value) {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

// ---- the fetched pages ----

/**
 * The nodes of one paginated connection under `repository.pullRequest`, across the pages of
 * `gh api graphql --paginate`. Fails closed on a page with `errors` or without the connection, and when
 * the last page does not say that it is the last. `connectionOf` returns null for "there is none", which
 * only a single page may say. No message quotes what was read.
 */
function fetched(raw, kind, connectionOf) {
  let pages;
  try {
    pages = readPages(raw);
  } catch {
    throw new Error(`${kind}: not a set of JSON pages`);
  }
  const nodes = [];
  let last;
  for (const page of pages) {
    if (Object.hasOwn(page, 'errors')) throw new Error(`${kind}: a page has errors`);
    const pull = page.data?.repository?.pullRequest;
    last = isObject(pull) ? connectionOf(pull) : undefined;
    if (last === null && pages.length === 1) return nodes;
    if (!isObject(last) || !Array.isArray(last.nodes)) throw new Error(`${kind}: a page has no nodes`);
    nodes.push(...last.nodes);
  }
  if (last.pageInfo?.hasNextPage !== false) throw new Error(`${kind}: more pages than were fetched`);
  return nodes;
}

const connection = (name) => (pull) => pull[name] ?? undefined;

/**
 * Reads the check contexts of the head commit, null when it has no status rollup. Every page has to be of
 * the same commit: a head that moved between two pages would mix the checks of both.
 */
function contextsOfOneHead() {
  const heads = new Set();
  return (pull) => {
    const commit = pull.commits?.nodes?.[0]?.commit;
    if (!isObject(commit)) return undefined;
    if (heads.add(commit.oid).size > 1) throw new Error('checks: the head moved between pages');
    return commit.statusCheckRollup === null ? null : commit.statusCheckRollup?.contexts ?? undefined;
  };
}

// ---- comments ----

function actor(value, kind) {
  if (value === null || value === undefined) return { login: null, type: null };
  if (!isObject(value) || typeof value.login !== 'string') throw new Error(`${kind}: an actor is malformed`);
  return { login: value.login, type: typeof value.__typename === 'string' ? value.__typename : null };
}

/** A review thread comment, a review or a conversation comment, in the shape `counts` reads. */
function toComment(node, kind) {
  if (!isObject(node) || !Number.isSafeInteger(node.databaseId) || node.databaseId < 1
    || typeof node.createdAt !== 'string' || typeof node.body !== 'string' || typeof node.isMinimized !== 'boolean') {
    throw new Error(`${kind}: a comment is malformed`);
  }
  const author = actor(node.author, kind);
  const editor = actor(node.editor, kind);
  return {
    id: node.databaseId,
    createdAt: node.createdAt,
    publishedAt: typeof node.publishedAt === 'string' ? node.publishedAt : null,
    authorLogin: author.login,
    authorType: author.type,
    editorLogin: editor.login,
    editorType: editor.type,
    lastEditedAt: typeof node.lastEditedAt === 'string' ? node.lastEditedAt : null,
    isMinimized: node.isMinimized,
    body: node.body,
  };
}

/** A listed bot counts when it is not minimized and nobody but that bot has edited it. */
function botCounts(c) {
  if (c.authorType !== 'Bot' || !BOTS.has(c.authorLogin) || c.isMinimized) return false;
  if (c.editorLogin !== null) return c.editorType === 'Bot' && c.editorLogin === c.authorLogin;
  return c.lastEditedAt === null;
}

/**
 * The `{to, seen}` of a reply marker on the last non-empty line, or null. A line that a fence holds is
 * text and not a marker, an unclosed fence included.
 */
function markerOf(body) {
  const lines = body.split(/\r\n|\r|\n/);
  let n = lines.length - 1;
  while (n >= 0 && lines[n].trim() === '') n -= 1;
  if (n < 0) return null;
  const m = MARKER_RE.exec(lines[n].trim());
  if (!m || !outsideFences(body).some((line) => line.n === n + 1)) return null;
  return { to: m[1], seen: Number(m[2]) };
}

/**
 * Orders comments by when they could first be read: a review comment is created when it is drafted and
 * published when its review is submitted. Comment ids grow with time, so they order two of one second.
 */
function isNewer(a, b) {
  const at = a.publishedAt ?? a.createdAt;
  const bt = b.publishedAt ?? b.createdAt;
  return at > bt || (at === bt && a.id > b.id);
}

/**
 * Reads comments for one run: marks each as ours (`marker`) or counting, and collects the logins to look
 * up, the ignored authors and whether there is an unsubmitted review.
 */
function reader(permissions) {
  const looked = (login) => Object.hasOwn(permissions, login);
  const hasWrite = (login) => looked(login) && isWriteAccess(permissions[login]);
  const needPermissions = new Set();
  const ignored = new Set();
  const seen = { needPermissions, ignored, pendingReview: false };

  /** The comments of `nodes` that are submitted; an unsubmitted one is not read. */
  seen.read = (nodes, kind) => nodes.flatMap((node) => {
    if (node?.state === 'PENDING') {
      seen.pendingReview = true;
      return [];
    }
    const c = toComment(node, kind);
    for (const [login, type] of [[c.authorLogin, c.authorType], [c.editorLogin, c.editorType]]) {
      if (type === 'User' && isLogin(login) && !looked(login)) needPermissions.add(login);
    }
    const writer = c.authorType === 'User' && isLogin(c.authorLogin) && hasWrite(c.authorLogin);
    const bot = c.authorType === 'Bot' && BOTS.has(c.authorLogin);
    if (c.authorLogin !== null && !writer && !bot) ignored.add(c.authorLogin);
    const marker = writer ? markerOf(c.body) : null;
    return [{ ...c, state: node.state, marker, counting: marker === null && (counts(c, hasWrite) || botCounts(c)) }];
  });
  return seen;
}

// ---- items ----

function passedOn(comments) {
  return comments.map((c) => ({ author: c.authorLogin, body: c.body }));
}

/** `copilot` or `code-scanning` when only that bot wrote what counts, else `person`. */
function groupOf(comments) {
  const groups = new Set(comments.map((c) => (c.authorType === 'Bot' ? BOTS.get(c.authorLogin) : 'person')));
  return groups.size === 1 ? [...groups][0] : 'person';
}

/** Whether no counting comment is newer than the one a reply says it saw. */
function answers(reply, comments, counting) {
  const saw = comments.find((c) => c.id === reply.marker.seen);
  return !counting.some((c) => (saw ? isNewer(c, saw) : c.id > reply.marker.seen));
}

function checkThread(node) {
  if (!isObject(node) || typeof node.id !== 'string' || typeof node.isResolved !== 'boolean'
    || typeof node.isOutdated !== 'boolean' || !Array.isArray(node.comments?.nodes)) {
    throw new Error('threads: a thread is malformed');
  }
}

function threadItems(nodes, read) {
  const items = [];
  const truncated = [];
  for (const node of nodes) {
    checkThread(node);
    const comments = read(node.comments.nodes, 'threads');
    if (node.isResolved || comments.length === 0) continue;
    const id = `thread:${comments[0].id}`;
    if (node.comments.pageInfo?.hasNextPage !== false) {
      truncated.push(id);
      continue;
    }
    const counting = comments.filter((c) => c.counting);
    if (counting.length === 0) continue;
    const replies = comments.filter((c) => c.marker?.to === id);
    let state = replies.length >= 2 ? 'escalated' : 'new';
    if (replies.some((reply) => answers(reply, comments, counting))) state = 'handled';
    items.push({
      id,
      kind: 'thread',
      state,
      seen: counting.reduce((a, b) => (isNewer(b, a) ? b : a)).id,
      group: groupOf(counting),
      threadId: node.id,
      replyTo: comments[0].id,
      path: node.path,
      line: node.line,
      outdated: node.isOutdated,
      comments: passedOn(counting),
    });
  }
  return { items, truncated };
}

/** The item of a review body or a conversation comment; `answered` holds the targets of our replies. */
function singleItem(kind, c, answered) {
  const id = `${kind}:${c.id}`;
  return {
    id,
    kind,
    state: answered.has(id) ? 'handled' : 'new',
    seen: c.id,
    group: groupOf([c]),
    comments: passedOn([c]),
  };
}

// ---- checks ----

function toCheck(node) {
  if (node?.__typename === 'CheckRun' && typeof node.name === 'string' && typeof node.status === 'string') {
    const job = JOB_RE.exec(node.detailsUrl ?? '');
    return {
      name: node.name,
      running: node.status !== 'COMPLETED',
      failing: FAILING_CONCLUSIONS.includes(node.conclusion),
      conclusion: node.conclusion,
      jobId: job ? Number(job[1]) : null,
      url: node.detailsUrl ?? null,
    };
  }
  if (node?.__typename === 'StatusContext' && typeof node.context === 'string' && typeof node.state === 'string') {
    return {
      name: node.context,
      running: RUNNING_STATES.includes(node.state),
      failing: FAILING_STATES.includes(node.state),
      conclusion: node.state,
      jobId: null,
      url: node.targetUrl ?? null,
    };
  }
  throw new Error('checks: a check is malformed');
}

// ---- the items of a pull request ----

/**
 * `raw` holds the fetched texts `{threads, reviews, comments, checks}`; `permissions` is
 * `{<login>: {role_name?, permission?} | null}`. While `needPermissions` is not empty the result carries
 * nothing else to act on: the caller looks those logins up and asks again.
 */
export function collectItems(raw, permissions) {
  if (!isObject(permissions)) throw new Error('permissions must be an object');
  const threadNodes = fetched(raw.threads, 'threads', connection('reviewThreads'));
  const reviewNodes = fetched(raw.reviews, 'reviews', connection('reviews'));
  const commentNodes = fetched(raw.comments, 'comments', connection('comments'));
  const checkNodes = fetched(raw.checks, 'checks', contextsOfOneHead());

  const seen = reader(permissions);
  const threads = threadItems(threadNodes, seen.read);
  const reviews = seen.read(reviewNodes, 'reviews');
  const comments = seen.read(commentNodes, 'comments');
  if (seen.needPermissions.size > 0) {
    return { ok: true, complete: false, needPermissions: [...seen.needPermissions] };
  }

  // A review body or a conversation comment is answered only in the conversation.
  const answered = new Set(comments.flatMap((c) => (c.marker ? [c.marker.to] : [])));
  const items = [
    ...threads.items,
    ...reviews
      .filter((c) => c.counting && c.authorType === 'User' && REVIEW_STATES.includes(c.state) && c.body.trim() !== '')
      .map((c) => singleItem('review', c, answered)),
    ...comments.filter((c) => c.counting).map((c) => singleItem('comment', c, answered)),
  ];
  const checks = checkNodes.map(toCheck);
  return {
    ok: true,
    complete: true,
    needPermissions: [],
    items,
    // Names repeat across workflows, so a failing check is named by its place.
    checks: checks.filter((c) => !c.running && c.failing).map((c, i) => ({
      id: `check:${i + 1}`, name: c.name, conclusion: c.conclusion, jobId: c.jobId, url: c.url,
    })),
    running: checks.filter((c) => c.running).map((c) => c.name),
    ignored: [...seen.ignored],
    truncated: threads.truncated,
    answeredOpen: threads.items.filter((i) => i.state === 'handled').map((i) => i.id),
    pendingReview: seen.pendingReview,
  };
}

// ---- replying and resolving ----

/** `{<id>: ruling}` of the items. A ruling on a check is not read: a check is only reported. */
function rulingsById(rulings) {
  if (!Array.isArray(rulings)) throw new Error('rulings must be a list');
  const byId = new Map();
  for (const entry of rulings) {
    if (typeof entry?.id !== 'string') throw new Error('rulings: an entry has no id');
    if (entry.id.startsWith('check:')) continue;
    if (!RULINGS.includes(entry.ruling)) throw new Error('rulings: unknown ruling');
    if (byId.has(entry.id)) throw new Error('rulings: an id is ruled twice');
    byId.set(entry.id, entry.ruling);
  }
  return byId;
}

/** Why `item` is left alone, or null. `now` is the same item as fetched again. */
function heldBecause(item, now, ruling, pendingReview, unconfirmed) {
  if (ruling === undefined) return 'no ruling';
  if (ruling === 'nothing') return 'nothing asked';
  if (unconfirmed.includes(item.id)) return 'not confirmed by the review';
  if (pendingReview) return 'the account has an unsubmitted review';
  if (now === undefined) return 'no longer open';
  if (now.state !== 'new') return 'answered since it was judged';
  // `seen` shows a newer comment; the comments also show an older one that counts only now, or an edit.
  if (now.seen !== item.seen || JSON.stringify(now.comments) !== JSON.stringify(item.comments)) {
    return 'its comments changed since it was judged';
  }
  return null;
}

/**
 * What to do with each new item of `judged`, the items file the rulings were given on. `current` is a fresh
 * `items` result, `rulings` is `[{id, ruling}]` and `unconfirmed` holds the ids whose claimed fix the
 * review did not confirm. Only a thread that is replied to now is resolved.
 */
export function planActions(judged, current, rulings, unconfirmed) {
  for (const [name, result] of [['judged', judged], ['current', current]]) {
    if (result?.complete !== true || !Array.isArray(result.items) || typeof result.pendingReview !== 'boolean') {
      throw new Error(`${name}: not a complete items result`);
    }
  }
  // An entry that names nothing would let the reply it was meant to stop go out.
  if (!Array.isArray(unconfirmed)
    || !unconfirmed.every((id) => typeof id === 'string' && (ID_RE.test(id) || id.startsWith('check:')))) {
    throw new Error('unconfirmed must be a list of item or check ids');
  }
  const byId = rulingsById(rulings);
  const actions = judged.items.filter((item) => item.state === 'new').map((item) => {
    const now = current.items.find((i) => i.id === item.id);
    const ruling = byId.get(item.id);
    const held = heldBecause(item, now, ruling, current.pendingReview, unconfirmed);
    const reply = held === null;
    const resolve = reply && item.kind === 'thread' && RESOLVES[now.group]?.includes(ruling) === true;
    return {
      id: item.id,
      kind: item.kind,
      replyTo: item.replyTo ?? null,
      threadId: item.threadId ?? null,
      seen: item.seen,
      reply,
      resolve,
      why: held ?? (resolve ? 'reply and resolve' : 'reply only'),
    };
  });
  return { ok: true, actions };
}

/**
 * The comment to post for `text`: it cannot notify anyone or forge a marker, and ends with the marker of
 * item `id` up to comment `seen`. Throws unless a later run would read that marker back.
 */
function replyBody(text, id, seen) {
  if (typeof id !== 'string' || !ID_RE.test(id)) throw new Error('reply: bad id');
  if (!Number.isSafeInteger(seen) || seen < 1) throw new Error('reply: seen must be a positive integer');
  if (text.trim() === '') throw new Error('reply: the text is empty');
  // `neutralize` does not stop a mention. A zero-width space after the `@` does, and an `@` or a name
  // written as an entity is left as the characters that were typed.
  const quiet = neutralize(text)
    .replace(/&(?=#|commat;)/g, '&amp;')
    .replace(/@(?=[\p{L}\p{N}])/gu, '@\u200B')
    .trimEnd();
  const body = `${quiet}\n\n<!-- tr-develop:reply to=${id} seen=${seen} -->\n`;
  const marker = markerOf(body);
  if (marker?.to !== id || marker.seen !== seen) {
    throw new Error('reply: the marker would not be read back; is a code fence left open?');
  }
  return body;
}

// ---- CLI ----

/**
 * The input of a subcommand, each of `names` a path. A failed run leaves no earlier result behind for the
 * pass to act on, so `outFile` is removed before anything else is read.
 */
function readInput(file, command, names) {
  const usage = `${command} <jsonFile> {${names.join(', ')}}`;
  if (!file) throw new Error(`usage: ${usage}`);
  const input = JSON.parse(fs.readFileSync(file, 'utf8'));
  if (typeof input?.outFile === 'string' && input.outFile !== '') fs.rmSync(input.outFile, { force: true });
  for (const name of names) {
    if (typeof input?.[name] !== 'string' || input[name] === '') throw new Error(`usage: ${usage}: ${name} is missing`);
  }
  return input;
}

/** A JSON file; the parser's message would quote what was read, so it is not passed on. */
function readJson(path, name) {
  const text = fs.readFileSync(path, 'utf8');
  try {
    return JSON.parse(text);
  } catch {
    throw new Error(`${name}: not JSON`);
  }
}

function runItems(file) {
  const names = ['threadsFile', 'reviewsFile', 'commentsFile', 'checksFile', 'permissionsFile', 'outFile'];
  const input = readInput(file, 'items', names);
  const text = (name) => fs.readFileSync(input[name], 'utf8');
  const raw = {
    threads: text('threadsFile'),
    reviews: text('reviewsFile'),
    comments: text('commentsFile'),
    checks: text('checksFile'),
  };
  // A missing permissions file is `{}`: no login has been looked up yet.
  const permissions = fs.existsSync(input.permissionsFile) ? JSON.parse(text('permissionsFile')) : {};
  const result = collectItems(raw, permissions);
  const { complete, needPermissions } = result;
  if (!complete) return { ok: true, complete, needPermissions, work: false, outFile: null };
  fs.writeFileSync(input.outFile, `${JSON.stringify(result, null, 2)}\n`);
  const work = result.items.some((i) => i.state === 'new') || result.checks.length > 0;
  return { ok: true, complete, needPermissions, work, outFile: input.outFile };
}

function runPlan(file) {
  const input = readInput(file, 'plan', ['itemsFile', 'currentFile', 'rulingsFile', 'outFile']);
  const result = planActions(
    readJson(input.itemsFile, 'itemsFile'),
    readJson(input.currentFile, 'currentFile'),
    readJson(input.rulingsFile, 'rulingsFile'),
    input.unconfirmed,
  );
  fs.writeFileSync(input.outFile, `${JSON.stringify(result, null, 2)}\n`);
  return result;
}

function runReply(file) {
  const input = readInput(file, 'reply', ['textFile', 'outFile']);
  fs.writeFileSync(input.outFile, replyBody(fs.readFileSync(input.textFile, 'utf8'), input.id, input.seen));
  return { ok: true, outFile: input.outFile };
}

function dispatch(argv) {
  const [cmd, file] = argv;
  if (!SUBCOMMANDS.includes(cmd)) return { ok: false, error: 'unknown subcommand' };
  switch (cmd) {
    case 'items': return runItems(file);
    case 'plan': return runPlan(file);
    case 'reply': return runReply(file);
    default: return { ok: false, error: 'unknown subcommand' };
  }
}

function main() {
  let result;
  try {
    result = dispatch(process.argv.slice(2));
  } catch (err) {
    result = { ok: false, error: err && err.message ? err.message : 'failed' };
  }
  process.stdout.write(`${JSON.stringify(result)}\n`);
  if (result && result.ok === false) process.exitCode = 1;
}

function isMain(metaUrl) {
  try {
    return fs.realpathSync(process.argv[1]) === fs.realpathSync(fileURLToPath(metaUrl));
  } catch {
    return false;
  }
}

if (isMain(import.meta.url)) main();
