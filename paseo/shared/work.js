// The rules of the Work tab: what a card says, what is put in a prompt, and what the filter keeps.

import { issueMark, plainTitle, pullMark } from './panel/logic.js';

export const DEFAULT_TEMPLATES = {
  issue: 'Work on issue #{number}: {url}',
  pull: 'Review pull request #{number}: {url}',
};

const PULL_STATES = {
  '📝': 'draft', '❌': 'checks failed', '💥': 'merge conflict', '🔁': 'changes requested',
  '🟠': 'checks running', '✅': 'approved', '👀': 'in review',
};
const ISSUE_STATES = { '🔗': 'has a pull request', '👤': 'assigned' };

const KINDS = {
  issue: { path: 'issues', state: (node) => ISSUE_STATES[issueMark(node)] ?? null },
  pull: { path: 'pull', state: (node) => PULL_STATES[pullMark(node)] ?? null },
};

const loginOf = (user) => (typeof user?.login === 'string' ? user.login : null);

/** The cards of one list, from the nodes of a search answer. `repo` is a checked `owner/name`. */
export function rowsOf(nodes, repo, kind) {
  const { path, state } = KINDS[kind];
  return nodes
    .filter((node) => Number.isSafeInteger(node?.number) && node.number >= 1 && typeof node.title === 'string')
    .map((node) => {
      const updatedAt = Date.parse(node.updatedAt);
      const isOwnBranch = kind === 'pull' && node.isCrossRepository === false && typeof node.headRefName === 'string';
      return {
        kind,
        number: node.number,
        title: plainTitle(node.title),
        // built here, never taken from an answer
        url: `https://github.com/${repo}/${path}/${node.number}`,
        person: loginOf(node.assignees?.nodes?.[0]) ?? loginOf(node.author),
        updatedAt: Number.isFinite(updatedAt) ? updatedAt : null,
        state: state(node),
        branch: isOwnBranch ? node.headRefName : null,
      };
    });
}

/** The prompt for a card. What is put in is not read again, so a title cannot add a placeholder. */
export function fillTemplate(template, row) {
  return template.replace(/\{(number|url|title)\}/g, (_, name) => (name === 'title' ? plainTitle(row.title) : String(row[name])));
}

/** The cards whose title, number or person holds `text`. */
export function filterRows(rows, text) {
  const wanted = text.trim().toLowerCase();
  if (!wanted) return rows;
  return rows.filter((row) => `#${row.number} ${row.title} ${row.person ?? ''}`.toLowerCase().includes(wanted));
}

export function ageText(at, now) {
  if (at === null) return null;
  const minutes = Math.floor((now - at) / 60_000);
  if (minutes < 1) return 'now';
  if (minutes < 60) return `${minutes}m`;
  if (minutes < 24 * 60) return `${Math.floor(minutes / 60)}h`;
  return `${Math.floor(minutes / (24 * 60))}d`;
}
