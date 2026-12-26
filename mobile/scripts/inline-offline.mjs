// Puts offline.js and offline-player.js inside index.html. Android serves only that one page when a
// server cannot be reached, so a script beside it cannot be loaded.

/** @param {string} source */
const moduleUrl = (source) =>
  `data:text/javascript;base64,${Buffer.from(source, 'utf8').toString('base64')}`;

/** @param {string} text @param {string} from @param {string} to */
function replaceOnce(text, from, to) {
  if (text.split(from).length !== 2) throw new Error(`Expected ${from} exactly once`);
  return text.replace(from, () => to);
}

/** @param {string} html @param {string} offline @param {string} player */
export function inlineOffline(html, offline, player) {
  const withPlayer = replaceOnce(
    offline,
    "from './offline-player.js';",
    `from '${moduleUrl(player)}';`
  );
  return replaceOnce(html, "import('./offline.js')", `import('${moduleUrl(withPlayer)}')`);
}
