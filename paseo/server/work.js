// The open pull requests and issues of a workspace's github.com repository, read with the person's own `gh`.

import { execFile } from 'node:child_process';
import path from 'node:path';
import { repoOf } from '../shared/panel/logic.js';
import { rowsOf } from '../shared/work.js';

const SHOWN = 50;
const MINE = ['author:@me', 'assignee:@me'];

const KINDS = {
  pull: {
    term: 'is:pr', page: 'pulls',
    fields: '...on PullRequest{number title updatedAt isDraft reviewDecision mergeable headRefName isCrossRepository '
      + 'author{login} assignees(first:1){totalCount nodes{login}} '
      + 'latestOpinionatedReviews(first:10,writersOnly:true){nodes{state}} '
      + 'commits(last:1){nodes{commit{statusCheckRollup{state}}}}}',
  },
  issue: {
    term: 'is:issue', page: 'issues',
    fields: '...on Issue{number title updatedAt author{login} assignees(first:1){totalCount nodes{login}} '
      + 'closedByPullRequestsReferences(first:1){totalCount}}',
  },
};

/**
 * Runs `git` or `gh` from the home folder, so that neither is taken from a project's own. Never rejects.
 * `code` is the exit code, `ENOENT` for a command that is not there, or null for any other failure.
 * @param {{ home?: string, env: Record<string, string | undefined> }} options
 */
export function runCommand({ home, env }) {
  const options = {
    cwd: home,
    env: { ...env, GH_PROMPT_DISABLED: '1' },
    timeout: 20000,
    killSignal: 'SIGKILL',
    maxBuffer: 8 * 1024 * 1024,
    windowsHide: true,
  };
  return (file, args) => new Promise((resolve) => {
    try {
      execFile(file, args, options, (error, stdout) => {
        const code = !error ? 0 : typeof error.code === 'number' || error.code === 'ENOENT' ? error.code : null;
        resolve({ code, stdout: String(stdout) });
      });
    } catch { // an argument that no process can be given
      resolve({ code: null, stdout: '' });
    }
  });
}

/** @param {{ run: (file: string, args: string[]) => Promise<{ code: number | string | null, stdout: string }> }} options */
export function createWork({ run }) {
  return {
    /**
     * @param {{ projectDir: string, mine: boolean, issues: boolean, pulls: boolean }} ask
     * @returns {Promise<any>} the output of work.lists, which Paseo checks
     */
    async lists({ projectDir, mine, issues, pulls }) {
      const kinds = [...(pulls ? ['pull'] : []), ...(issues ? ['issue'] : [])];
      if (kinds.length === 0) return { state: 'off' };
      // git would take a relative or empty folder from where it runs
      if (!path.isAbsolute(projectDir)) return { state: 'noRepo' };
      const origin = await run('git', ['-C', projectDir, 'remote', 'get-url', 'origin']);
      if (origin.code === 'ENOENT') return { state: 'noGit' };
      const repo = origin.code === 0 ? repoOf(origin.stdout) : null;
      if (repo === null) return { state: 'noRepo' };

      const searches = kinds.flatMap((kind) => (mine ? MINE : ['']).map((who, i) => ({
        kind,
        name: `${kind}${i}`,
        text: [`repo:${repo}`, KINDS[kind].term, 'is:open', 'sort:updated-desc', who].filter(Boolean).join(' '),
      })));
      const answer = await run('gh', argsOf(repo, searches));
      if (answer.code === 'ENOENT') return { state: 'noGh' };
      // 4 is gh with no sign-in; one that has expired is told by GitHub's answer
      if (answer.code === 4 || isExpired(answer.stdout)) return { state: 'signedOut' };
      if (isUnseen(answer.stdout)) return { state: 'noAccess' };
      const data = answer.code === 0 ? dataOf(answer.stdout, searches) : null;
      if (data === null) return { state: 'failed' };

      const listOf = (kind) => (kinds.includes(kind)
        ? merged(searches.filter((one) => one.kind === kind).map((one) => data[one.name]), repo, kind, mine)
        : null);
      return { state: 'ready', repo, pulls: listOf('pull'), issues: listOf('issue') };
    },
  };
}

// Each search is a variable, so that nothing in it is read as part of the query.
function argsOf(repo, searches) {
  const [owner, repository] = repo.split('/');
  const declared = ['$owner', '$name', ...searches.map(({ name }) => `$${name}`)].map((one) => `${one}:String!`).join(',');
  const asked = searches
    .map(({ name, kind }) => `${name}:search(query:$${name},type:ISSUE,first:${SHOWN}){issueCount nodes{${KINDS[kind].fields}}}`)
    .join(' ');
  return ['api', 'graphql', '--hostname', 'github.com',
    '-f', `owner=${owner}`, '-f', `name=${repository}`,
    ...searches.flatMap(({ name, text }) => ['-f', `${name}=${text}`]),
    // a search of a repository that cannot be seen finds nothing and says nothing; asking for it does
    '-f', `query=query(${declared}){repository(owner:$owner,name:$name){id} ${asked}}`];
}

function isExpired(text) {
  try {
    return JSON.parse(text).status === '401';
  } catch {
    return false;
  }
}

function isUnseen(text) {
  try {
    return JSON.parse(text).errors.some((one) => one.type === 'NOT_FOUND' && one.path?.[0] === 'repository');
  } catch {
    return false;
  }
}

function dataOf(text, searches) {
  try {
    const { data, errors } = JSON.parse(text);
    return errors === undefined && searches.every(({ name }) => Array.isArray(data?.[name]?.nodes)) ? data : null;
  } catch {
    return null;
  }
}

function merged(results, repo, kind, mine) {
  const byNumber = new Map(results.flatMap((result) => rowsOf(result.nodes, repo, kind)).map((row) => [row.number, row]));
  const all = [...byNumber.values()];
  if (mine) all.sort((a, b) => (b.updatedAt ?? 0) - (a.updatedAt ?? 0));
  const rows = all.slice(0, SHOWN);
  const href = `https://github.com/${repo}/${KINDS[kind].page}`;
  if (mine) {
    // the two searches overlap, so how many are left out is not known
    const isCut = all.length > rows.length || results.some((result) => result.issueCount > result.nodes.length);
    return { rows, more: isCut ? { count: null, href } : null };
  }
  const left = results[0].issueCount - rows.length;
  return { rows, more: left > 0 ? { count: left, href } : null };
}
