// The committed catalog.json is the tools/list the shim serves before the engine is ready, so it
// must declare what the engine declares.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';

const catalog = JSON.parse(fs.readFileSync(new URL('../../catalog.json', import.meta.url), 'utf8'));
const LARGE_ANSWER_TOOLS = ['session_start', 'session_refresh', 'memory_get', 'insights', 'panel_search', 'sync_review'];
const SIZE_META = { 'anthropic/maxResultSizeChars': 500000 };
// panel_search is for the desktop panel, so it also asks hosts to keep it from the model.
const EXPECTED_META = { panel_search: { ...SIZE_META, ui: { visibility: ['app'] } } };

test('catalog.json declares the large result limit on the large answer tools only', () => {
  let limited = 0;
  for (const tool of catalog.tools) {
    if (LARGE_ANSWER_TOOLS.includes(tool.name)) {
      assert.deepEqual(tool._meta, EXPECTED_META[tool.name] ?? SIZE_META, tool.name);
      limited += 1;
    } else {
      assert.equal(Object.hasOwn(tool, '_meta'), false, `${tool.name} must not carry _meta`);
    }
  }
  assert.equal(limited, LARGE_ANSWER_TOOLS.length);
});
