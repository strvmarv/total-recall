// opencode/plugin.js — total-recall as an OpenCode 2 server plugin.
//
// OpenCode 2 loads a plugin's default export, `{ id, setup(ctx) }` (a plain object works; `Plugin.define`
// from @opencode/plugin only type-checks it). setup registers:
//   - the MCP server, through ctx.mcp.transform, unless a server of that name is already there
//     (a server the user configured by hand under the same name replaces it, because OpenCode applies
//     config after plugin setup);
//   - the total-recall skills, through ctx.skill.transform;
//   - a prompt hook that puts two session instruction entries: the startup instructions (once per
//     session in this process; put is idempotent, so a restart announces nothing new) and the pinned
//     floor, when the engine's throttle produces one. Entries render as <context key="..."> blocks,
//     persist across restarts, forks and compaction, and keep the prompt cache; a changed value is
//     announced as a <system-update> at the next step boundary. Observed on OpenCode 2.6.7: an entry put
//     in the prompt hook reaches the model in the reply to that same prompt.
//
// Nothing here may throw into OpenCode: every step is guarded, and a failing step only loses itself.

import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { resolveEngine as realResolveEngine, runFloor as realRunFloor } from '../pi/floor.js';

export const PLUGIN_ID = 'total-recall';
export const MCP_SERVER_NAME = 'total-recall';
export const HOST_ID = 'opencode';
export const STARTUP_KEY = 'total-recall';
export const FLOOR_KEY = 'total-recall-floor';
/** The skills this plugin registers: the package folder under skills/, and the id OpenCode shows. */
export const SKILLS = [
  { dir: 'commands', id: 'total-recall-commands' },
  { dir: 'using-total-recall', id: 'using-total-recall' },
];

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');

/** The text of a Markdown file without its YAML front matter, and the front matter's `name` and `description`. */
export function splitFrontMatter(text) {
  const m = /^---\r?\n([\s\S]*?)\r?\n---\r?\n?/.exec(text);
  if (!m) return { body: text, name: undefined, description: undefined };
  const field = (key) => {
    const line = m[1].split(/\r?\n/).find((l) => l.startsWith(`${key}:`));
    return line === undefined ? undefined : line.slice(key.length + 1).trim().replace(/^(["'])(.*)\1$/, '$2');
  };
  return { body: text.slice(m[0].length), name: field('name'), description: field('description') };
}

/**
 * The node executable for the MCP command. OpenCode runs plugins under Bun, so process.execPath is
 * OpenCode itself, never node. The install script writes the absolute path of the node that ran it into
 * the loader; a path that no longer exists (nvm moved on, say) falls back to `node` on PATH.
 */
export function nodeCommand(nodePath, exists = fs.existsSync) {
  try {
    if (typeof nodePath === 'string' && nodePath !== '' && exists(nodePath)) return nodePath;
  } catch {
    // fall through
  }
  return 'node';
}

/** The MCP server entry: the package's launcher, which provisions and proxies the engine. No cwd: OpenCode's default is the workspace, which project scope needs. */
export function mcpServerConfig({ rootDir = ROOT, nodePath, exists } = {}) {
  return {
    type: 'local',
    command: [nodeCommand(nodePath, exists), path.join(rootDir, 'bin', 'start.js')],
    environment: { TOTAL_RECALL_HOST: HOST_ID },
  };
}

/** The startup instructions: skills/commands/SKILL.md without its front matter, plus how to run the CLI here. */
export function startupText({ rootDir = ROOT, nodePath, readFile = fs.readFileSync, exists } = {}) {
  let body;
  try {
    body = splitFrontMatter(readFile(path.join(rootDir, 'skills', 'commands', 'SKILL.md'), 'utf8')).body.trim();
  } catch {
    return undefined;
  }
  if (body === '') return undefined;
  const cli = `"${nodeCommand(nodePath, exists)}" "${path.join(rootDir, 'bin', 'start.js')}"`;
  return [
    body,
    '',
    '---',
    'OpenCode note: this host has no `/total-recall:commands` slash command; the commands above are run as',
    `CLI commands instead. The \`total-recall\` command may not be on PATH in this session: run the CLI as \`${cli} <args>\``,
    '(for example `compact --run` or `ui`).',
  ].join('\n');
}

/** The skill definitions for ctx.skill.transform, read once at setup. A skill that cannot be read is left out. */
export function loadSkills({ rootDir = ROOT, readFile = fs.readFileSync } = {}) {
  const out = [];
  for (const s of SKILLS) {
    const file = path.join(rootDir, 'skills', s.dir, 'SKILL.md');
    try {
      const { body, name, description } = splitFrontMatter(readFile(file, 'utf8'));
      if (!description) continue; // OpenCode does not advertise a skill without one
      out.push({ id: s.id, name: name ?? s.id, description, path: file, content: body.trim() });
    } catch {
      // skip this skill
    }
  }
  return out;
}

export function createPlugin({
  rootDir = ROOT,
  nodePath,
  readFile = fs.readFileSync,
  exists = fs.existsSync,
  resolveEngine = realResolveEngine,
  runFloor = realRunFloor,
} = {}) {
  async function setup(ctx) {
    try {
      await ctx.mcp.transform((editor) => {
        if (editor.get(MCP_SERVER_NAME) === undefined) {
          editor.set(MCP_SERVER_NAME, mcpServerConfig({ rootDir, nodePath, exists }));
        }
      });
    } catch {
      // The user can still configure the server by hand.
    }

    try {
      const skills = loadSkills({ rootDir, readFile });
      if (skills.length > 0) {
        await ctx.skill.transform((editor) => {
          for (const s of skills) if (editor.get(s.id) === undefined) editor.add({ ...s });
        });
      }
    } catch {
      // The skills are a convenience.
    }

    const startup = startupText({ rootDir, nodePath, readFile, exists });
    // Sessions that already got the startup entry from this process.
    const started = new Set();
    // The floor text last put per session, so an unchanged floor makes no call.
    const lastFloor = new Map();

    const put = async (sessionID, key, value) => {
      await ctx.session.instructions.entry.put({ sessionID, key, value });
    };

    try {
      await ctx.session.hook('prompt', async (event) => {
        try {
          const sessionID = event?.sessionID;
          if (typeof sessionID !== 'string' || sessionID === '') return;
          if (startup !== undefined && !started.has(sessionID)) {
            try {
              await put(sessionID, STARTUP_KEY, startup);
              started.add(sessionID);
            } catch {
              // Tried again on the next prompt.
            }
          }
          const engine = resolveEngine();
          if (!engine) return; // not provisioned yet: the MCP launcher does that on first start
          const floor = await runFloor({
            binaryPath: engine,
            payload: { session_id: sessionID, cwd: ctx.location?.directory ?? process.cwd() },
          });
          if (typeof floor !== 'string' || floor.trim() === '' || lastFloor.get(sessionID) === floor) return;
          await put(sessionID, FLOOR_KEY, floor);
          lastFloor.set(sessionID, floor);
        } catch {
          // A prompt must never fail because of this plugin.
        }
      });
    } catch {
      // Without the hook the MCP tools and skills still work.
    }
  }

  return { id: PLUGIN_ID, setup };
}

export default createPlugin();
