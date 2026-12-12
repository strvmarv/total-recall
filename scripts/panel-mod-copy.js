// scripts/panel-mod-copy.js — a copy of the plugin with the panel mod switched on. ESM, zero deps.
//
//   node scripts/panel-mod-copy.js <dest>
//
// The shipped hooks/hooks.json and .claude-plugin/plugin.json do not load the mod yet, so tests and
// live checks (`claude plugin validate|test <dest>`, `claude --plugin-dir <dest>`) use a copy that
// does. The copy holds what the npm package would, with two differences: models/ is a link to the
// root's (it is large and only read), and binaries/ starts empty, so an engine published into the
// copy never reaches the root.

import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const REPO_ROOT = path.join(path.dirname(fileURLToPath(import.meta.url)), '..');

// The real path of `target`, which need not exist: its nearest existing ancestor is resolved. The
// native call gives the case the names have on disk, so two spellings of a directory compare equal
// on a filesystem that ignores case.
function realPath(target) {
  const abs = path.resolve(target);
  try {
    return fs.realpathSync.native(abs);
  } catch (error) {
    if (error.code !== 'ENOENT' || path.dirname(abs) === abs) throw error;
    return path.join(realPath(path.dirname(abs)), path.basename(abs));
  }
}

function isInside(dir, target) {
  const rel = path.relative(dir, target);
  return rel !== '..' && !rel.startsWith(`..${path.sep}`) && !path.isAbsolute(rel);
}

function addEntry(file, entry) {
  const json = JSON.parse(fs.readFileSync(file, 'utf8'));
  fs.writeFileSync(file, `${JSON.stringify({ ...json, ...entry }, null, 2)}\n`);
}

export function makeModCopy(dest, { root = REPO_ROOT } = {}) {
  if (isInside(realPath(root), realPath(dest))) throw new Error(`dest is inside the plugin root: ${dest}`);
  fs.mkdirSync(dest, { recursive: true });
  if (fs.readdirSync(dest).length > 0) throw new Error(`dest is not empty: ${dest}`);

  const { files } = JSON.parse(fs.readFileSync(path.join(root, 'package.json'), 'utf8'));
  for (const listed of ['package.json', ...files]) {
    const rel = listed.replace(/\/+$/, '');
    const from = path.join(root, rel);
    const to = path.join(dest, rel);
    if (rel === 'binaries') fs.mkdirSync(to);
    else if (!fs.existsSync(from)) continue;
    else if (rel === 'models') fs.symlinkSync(path.resolve(from), to, 'junction');
    else fs.cpSync(from, to, { recursive: true, filter: (source) => path.basename(source) !== 'node_modules' });
  }

  addEntry(path.join(dest, 'hooks', 'hooks.json'), { modules: ['./panel/register.tsx'] });
  addEntry(path.join(dest, '.claude-plugin', 'plugin.json'), { types: './types/index.d.ts' });
}

function isMainModule() {
  try {
    return fs.realpathSync(process.argv[1]) === fs.realpathSync(fileURLToPath(import.meta.url));
  } catch {
    return false;
  }
}

if (isMainModule()) {
  const [dest, ...rest] = process.argv.slice(2);
  if (!dest || rest.length > 0) {
    process.stderr.write('Usage: node scripts/panel-mod-copy.js <dest>\n');
    process.exitCode = 2;
  } else {
    try {
      makeModCopy(dest);
    } catch (error) {
      process.stderr.write(`${error.message}\n`);
      process.exitCode = 1;
    }
  }
}
