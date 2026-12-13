// The committed catalog.json is the tools/list the shim serves before the engine is ready, so it
// must declare what the engine declares.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';

const catalog = JSON.parse(fs.readFileSync(new URL('../../catalog.json', import.meta.url), 'utf8'));
const SESSION_CONTEXT_TOOLS = ['session_start', 'session_refresh'];

test('catalog.json declares the large result limit on the session context tools only', () => {
  let limited = 0;
  for (const tool of catalog.tools) {
    if (SESSION_CONTEXT_TOOLS.includes(tool.name)) {
      assert.deepEqual(tool._meta, { 'anthropic/maxResultSizeChars': 500000 }, tool.name);
      limited += 1;
    } else {
      assert.equal(Object.hasOwn(tool, '_meta'), false, `${tool.name} must not carry _meta`);
    }
  }
  assert.equal(limited, SESSION_CONTEXT_TOOLS.length);
});
