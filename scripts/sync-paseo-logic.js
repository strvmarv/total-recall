// scripts/sync-paseo-logic.js: copies the Claude Code panel's pure logic into the Paseo plugin. ESM, zero deps.
//
//   node scripts/sync-paseo-logic.js [--check] [--root <dir>]
//
// The plugin is installed from paseo/ alone, so it cannot import from hooks/panel/. Run this after a
// change to either source; --check writes nothing and exits 1 when a copy differs or is missing.

import fs from 'node:fs';
import path from 'node:path';
import { parseArgs } from 'node:util';
import { fileURLToPath } from 'node:url';

const NAMES = ['logic.js', 'now-logic.js', 'search-logic.js', 'stats-logic.js', 'archive-logic.js', 'sync-logic.js', 'review-logic.js'];

function main(argv) {
  const { values } = parseArgs({
    args: argv,
    options: { check: { type: 'boolean', default: false }, root: { type: 'string' } },
  });
  const root = values.root ?? path.join(path.dirname(fileURLToPath(import.meta.url)), '..');
  let status = 0;
  for (const name of NAMES) {
    const rel = `paseo/shared/panel/${name}`;
    const target = path.join(root, rel);
    const wanted = Buffer.concat([
      Buffer.from(`// Generated from hooks/panel/${name} by scripts/sync-paseo-logic.js. Do not edit.\n`),
      fs.readFileSync(path.join(root, 'hooks/panel', name)),
    ]);
    if (!values.check) {
      fs.mkdirSync(path.dirname(target), { recursive: true });
      fs.writeFileSync(target, wanted);
    } else if (!fs.existsSync(target) || !fs.readFileSync(target).equals(wanted)) {
      process.stderr.write(`${rel} is not in step with hooks/panel/${name}: run node scripts/sync-paseo-logic.js\n`);
      status = 1;
    }
  }
  return status;
}

try {
  process.exitCode = main(process.argv.slice(2));
} catch (error) {
  process.stderr.write(`${error.message}\n`);
  process.exitCode = 1;
}
