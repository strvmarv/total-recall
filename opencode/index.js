// The plugin directory entry point: OpenCode loads `index.js` from a local plugin directory that has no
// package.json. Use this directory in `plugins` when the install script did not write the loader:
//   "plugins": ["<npm root -g>/@strvmarv/total-recall/opencode"]
export { default } from './plugin.js';
