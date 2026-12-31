import assert from 'node:assert/strict';
import { test } from 'node:test';
import { contextReader } from './context.js';

const agent = (lastUsage) => {
  const one = { refreshed: 0, lastUsage: undefined };
  one.refresh = async () => {
    one.refreshed += 1;
    one.lastUsage = lastUsage;
  };
  return one;
};

test('reads the figures after a refresh', async () => {
  const one = agent({ contextWindowUsedTokens: 5, contextWindowMaxTokens: 10, other: 1 });
  assert.deepEqual(await contextReader(one)(), { used: 5, max: 10 });
  assert.equal(one.refreshed, 1);
});

test('a missing figure, or no usage, is nothing', async () => {
  for (const usage of [undefined, null, {}, { contextWindowUsedTokens: 5 }, { contextWindowMaxTokens: 10 }]) {
    assert.equal(await contextReader(agent(usage))(), null);
  }
});
