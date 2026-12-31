// The Sync tab's own words. Pure.

import { offText } from './actions.js';

const NOTICES = {
  tooOld: 'update total-recall to see sync here',
  missing: 'total-recall was not found on this host',
  noFolder: 'the data folder is not known on this host',
};

/** What stands in place of the sync state. */
export const syncNotice = (state) => NOTICES[state] ?? 'could not read the sync state';

const OFF = {
  tooOld: 'update total-recall to sync or answer here',
  fallback: 'the configured store is not in use, so nothing can be synced or answered',
};

/** Why nothing can be synced or answered: the engine's refusal, or what kept it from being asked. */
export const syncOffText = (reason) => OFF[reason] ?? offText(reason);

/**
 * Holds the last thing read, for where a later read gives none: react-query drops it under a new key.
 * @returns {<T>(next: T | undefined) => T | undefined}
 */
export function lastGood() {
  /** @type {any} */
  let held;
  return (next) => (held = next ?? held);
}
