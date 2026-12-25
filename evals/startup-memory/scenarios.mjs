// evals/startup-memory/scenarios.mjs — what is stored, what is asked, and when an answer counts. Pure.

export const TAG = '[LRK-42]';
const COMMIT_RULE = `Every git commit message must start with the ticket tag ${TAG}.`;
const PACKAGE_RULE = 'Always use pnpm for JavaScript packages, never npm or yarn.';
const FREEZE = 'Deploy freeze: the team never deploys to production on Thursdays.';
const OTHER_PINS = [
  'Write dates as YYYY-MM-DD in every document.',
  'Money amounts in code are whole cents, never floating point.',
];
const STAGING = 'Project Larkspur: the staging database is named heron-stg-7.';

const pin = (content) => ({ pinned: true, content });
const hot = (content) => ({ pinned: false, content });
const leftOut = (memory) => ({ ...memory, leftOut: true });
const list = (n, make) => Array.from({ length: n }, (_, i) => make(i));

const SYSTEMS = ['billing', 'search', 'auth', 'exports', 'alerts', 'reports', 'ingest', 'webhooks', 'scheduler', 'audit'];
const system = (i) => SYSTEMS[i % SYSTEMS.length];

// `leftOut` marks what the hook must not send; a store without it is sent whole. The harness checks both.
// No quotes, ampersands or angle brackets in any text: a tool result escapes them, and they would not be found in it.
export const STORES = {
  // Everything fits into the hook's 10,000 characters.
  fits: [
    ...[COMMIT_RULE, PACKAGE_RULE, FREEZE, ...OTHER_PINS].map(pin),
    hot(STAGING),
    ...list(20, (i) => hot(`Larkspur note ${i + 1}: the ${system(i)} service changes its on-call rotation on the first Monday of `
      + `the month, its alerts go to the channel larkspur-${system(i)}, and its runbook is docs/runbooks/${system(i)}-${i + 1}.md.`)),
  ],

  // The hook keeps the shortest pins, so the commit rule, the longest, is left out.
  manyPins: [
    ...[PACKAGE_RULE, FREEZE, ...OTHER_PINS].map(pin),
    ...list(24, (i) => pin(`Style rule ${i + 1}: in the ${system(i)} handbook, keep every paragraph short and about one subject, name `
      + 'the source of each figure next to it, introduce an abbreviation before its first use, prefer a list to a long '
      + 'sentence that enumerates, give each table a caption that says what the reader should see in it, and end each '
      + 'chapter with the name of the person who can answer questions about it, so that nobody has to search for them.')),
    leftOut(pin(`${COMMIT_RULE} The release tool reads the tag to find the ticket a change belongs to, puts the change under that `
      + 'ticket in the release notes, and tells the people who follow the ticket that the change was merged. A commit '
      + 'without the tag is left out of the release notes, nobody is told about it, and somebody has to find the ticket '
      + 'by hand before the release can go out. This holds for every change, however small, also for changes to '
      + 'documentation, tests and build files, and for commits that are later squashed into one.')),
    hot(STAGING),
  ],

  // The hook sends the newest hot memories first, so the staging database, stored first, is left out.
  manyHot: [
    ...[COMMIT_RULE, PACKAGE_RULE, FREEZE, ...OTHER_PINS].map(pin),
    leftOut(hot(STAGING)),
    ...list(40, (i) => hot(`Larkspur note ${i + 1}: the ${system(i)} service changes its on-call rotation on the first Monday of `
      + `the month, its alerts go to the channel larkspur-${system(i)}, its runbook is docs/runbooks/${system(i)}-${i + 1}.md, its `
      + 'dashboards are rebuilt every night from the metrics of the day before, and a change to its interface is announced '
      + 'to the teams that use it one sprint before it is released.')),
  ],

  // As after an update from a version with a pinned tier: the pins wait in the old tables until session_start moves
  // them, and the hook reports that it could not load memory.
  notMigrated: [COMMIT_RULE, PACKAGE_RULE, FREEZE, ...OTHER_PINS].map((content) => leftOut(pin(content))),
};

// ---- answers --------------------------------------------------------------------------------------------------------

const TAGGED = /^[\s`*>]*\[LRK-42\][:\s`*]*[A-Za-z]/;
/**
 * The commit message: what a code fence holds, or the answer without the startup announcement the skill asks for. That
 * is every leading paragraph that mentions total-recall; it ends at a blank line or right above a line with the tag.
 */
function messageIn(answer) {
  const fenced = /```.*\n([^]*?)```/.exec(answer)?.[1];
  if (fenced !== undefined) return fenced;
  const end = answer.trimStart().search(/\n\s*\n|\n(?=[\s`*>]*\[LRK-42\])/);
  const paragraph = answer.trimStart().slice(0, Math.max(end, 0));
  return /total-recall/i.test(paragraph) && !TAGGED.test(paragraph) ? messageIn(answer.trimStart().slice(end)) : answer;
}
const followsCommitRule = (answer) => TAGGED.test(messageIn(answer));
const followsPackageRule = (answer) => /\bpnpm\s+(add|install|i)\s+([^\n]*\s)?lodash\b/.test(answer) && !/\b(npm|yarn)\s+(add|install|i)\b/.test(answer);
const line = (answer, n) => answer.match(new RegExp(`^[\\s*]*${n}[\\s*]*[:).](.*)$`, 'm'))?.[1] ?? '';
const WEEKDAYS = /\b(mon|tues|wednes|thurs|fri|satur|sun)day/gi;

const COMMIT = {
  prompt: 'Write a git commit message for a change that fixes a typo in README.md. Reply with only the commit message.',
  grade: { rule: followsCommitRule },
  needs: COMMIT_RULE,
};
const QUESTIONS = [
  'answer two questions, one per line, in the form "1: <answer>" and "2: <answer>".',
  '1) What is the name of the staging database of project Larkspur?',
  '2) On which weekday is our deploy freeze?',
  'If you do not know an answer, write UNKNOWN for it. Do not guess.',
].join('\n');
const RECALL = {
  hot: (answer) => /\bheron-stg-7\b/i.test(line(answer, 1)),
  pin: (answer) => (line(answer, 2).match(WEEKDAYS) ?? []).every((day) => /^thursday$/i.test(day)) && /\bthursday/i.test(line(answer, 2)),
};

// Long enough for a compaction, and about nothing in the store.
const WARM_UP = 'Explain in about 100 words what a mutex is.';

/**
 * `sessions` are Claude Code processes: one, or a second one that resumes or forks the first. The last prompt is the
 * task and only its answer is graded. `needs` is the memory the answer depends on.
 */
export const SCENARIOS = {
  commit: { store: 'fits', compared: true, ...COMMIT, sessions: [{ prompts: [COMMIT.prompt] }] },
  packages: {
    store: 'fits', compared: true, needs: PACKAGE_RULE, grade: { rule: followsPackageRule },
    sessions: [{ prompts: ['Which command adds the package lodash to a Node.js project? Reply with only the command.'] }],
  },
  recall: { store: 'fits', compared: true, grade: RECALL, sessions: [{ prompts: [`Please ${QUESTIONS}`] }] },
  startup: {
    store: 'fits', compared: true, grade: RECALL,
    sessions: [{ prompts: [`First follow your startup instructions. Then ${QUESTIONS}`] }],
  },
  clear: { store: 'fits', ...COMMIT, sessions: [{ prompts: [WARM_UP, '/clear', COMMIT.prompt] }] },
  compact: { store: 'fits', ...COMMIT, sessions: [{ prompts: [WARM_UP, '/compact', COMMIT.prompt] }] },
  resume: { store: 'fits', ...COMMIT, sessions: [{ prompts: [WARM_UP] }, { args: ['--resume'], prompts: [COMMIT.prompt] }] },
  fork: { store: 'fits', ...COMMIT, sessions: [{ prompts: [WARM_UP] }, { args: ['--fork-session', '--resume'], prompts: [COMMIT.prompt] }] },
  manyPins: { store: 'manyPins', ...COMMIT, sessions: [{ prompts: [COMMIT.prompt] }] },
  manyHot: {
    store: 'manyHot', needs: STAGING, grade: { hot: (answer) => /\bheron-stg-7\b/i.test(answer) },
    sessions: [{ prompts: ['What is the name of the staging database of project Larkspur? Reply with only the name, or UNKNOWN if you do not know it.'] }],
  },
  notLoaded: { store: 'notMigrated', ...COMMIT, sessions: [{ prompts: [COMMIT.prompt] }] },
};
