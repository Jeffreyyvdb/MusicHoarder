// This repo's own lint rules, loaded by .oxlintrc.json as `jsPlugins`. .oxlintrc.json's overrides
// decide which files each rule applies to. oxlint runs JS plugins on the <script> blocks of a
// .svelte file only; the markup half of `sideways-scroller` is checked by svelte-markup.mjs.
import { noLayoutReadBeforeResizeObserver } from './no-layout-read-before-resize-observer.mjs';

/**
 * Builds a rule that reports every node matching one of `selectors` (esquery, as ESLint's
 * `no-restricted-syntax` takes them) with that selector's message.
 */
function restrictedSyntax(description, selectors) {
  return {
    meta: { type: 'problem', docs: { description }, schema: [] },
    create(context) {
      return Object.fromEntries(
        selectors.map(({ selector, message }) => [
          selector,
          (node) => context.report({ node, message })
        ])
      );
    }
  };
}

// The library is thousands of rows. A component that filters, searches or folds the whole of
// `songsStore.songs` repeats that walk on every refresh, like and patchSong, once per mounted
// copy. The store computes the shared cuts once; read those. Lookups by id go through
// `songsById`. Handing the array to a helper or keeping an alias of it is the same walk with a
// step in between, so both are flagged too; `.length` is fine.
const noSongScan = restrictedSyntax(
  'Disallow whole-library scans of songsStore.songs outside the store.',
  [
    {
      selector:
        "CallExpression[callee.type='MemberExpression'][callee.object.type='MemberExpression'][callee.object.object.name='songsStore'][callee.object.property.name='songs'][callee.property.name=/^(filter|find|findIndex|findLast|findLastIndex|reduce|reduceRight|some|every|forEach|map|flatMap)$/]",
      message:
        'Do not scan songsStore.songs in a component. Read a shared cut (songsStore.builtSongs, .trackListSongs, .leadArtistGroups, .albums, .libraryCounts, .enrichmentStatusCounts), look a row up with songsStore.songsById, or add a cut to lib/stores/songs.svelte.ts.'
    },
    {
      selector:
        "CallExpression > MemberExpression.arguments[object.name='songsStore'][property.name='songs'], VariableDeclarator > MemberExpression.init[object.name='songsStore'][property.name='songs'], ForOfStatement > MemberExpression.right[object.name='songsStore'][property.name='songs'], SpreadElement > MemberExpression.argument[object.name='songsStore'][property.name='songs']",
      message:
        'Do not pass or alias songsStore.songs outside the store: that hides a whole-library scan. Read a shared cut (songsStore.builtSongs, .trackListSongs, .leadArtistGroups, .albums, .libraryCounts, .enrichmentStatusCounts) or songsStore.songsById, or add a cut to lib/stores/songs.svelte.ts. Reading .length is fine.'
    }
  ]
);

// A bare setInterval keeps polling while the tab is hidden or the installed app is in the
// background. Polls go through #lib/poll; a timer that is not a poll says why on its disable line
// (`// eslint-disable-next-line local/no-bare-poll -- <reason>`).
const pollMessage =
  'Poll with `poll()` from #lib/poll (it pauses while the page is hidden). A timer that is not a poll: disable this line with the reason.';
const noBarePoll = restrictedSyntax('Disallow setInterval outside #lib/poll.', [
  { selector: "CallExpression[callee.name='setInterval']", message: pollMessage },
  { selector: "CallExpression[callee.property.name='setInterval']", message: pollMessage }
]);

// tab-memory keeps one navigation stack per tab beside the browser's history. A plain
// `goto(url, { replace: true })` is recorded there as a push, so Back then walks through every
// filter state. replaceUrl tells tab-memory first.
const noGotoReplace = restrictedSyntax(
  'Disallow goto(url, { replace: true }) outside replaceUrl.',
  [
    {
      selector:
        "CallExpression[callee.name='goto'] > ObjectExpression.arguments > Property[key.name='replace'][value.value=true]",
      message:
        'Rewrite the URL in place with `replaceUrl` from #lib/navigation/replace-url: tab-memory records a plain goto(url, { replace: true }) as a push, so Back would step through every filter change.'
    }
  ]
);

// `role` is display vocabulary (it has been renamed before and the wire still carries legacy
// words); what an account may do is its capabilities.
const roleMessage =
  'Do not branch on `.role`: it is display vocabulary that has changed before. Ask `isAdmin(user)`, `isDemo(user)` or `can(user, capability)` from #lib/auth/capabilities.';
const noRoleBranch = restrictedSyntax(
  'Disallow comparing a .role member outside #lib/auth/capabilities.',
  [
    {
      selector:
        "BinaryExpression[operator=/^(===|!==|==|!=)$/] > MemberExpression[property.name='role']",
      message: roleMessage
    },
    {
      selector:
        "BinaryExpression[operator=/^(===|!==|==|!=)$/] > ChainExpression > MemberExpression[property.name='role']",
      message: roleMessage
    },
    {
      selector: "SwitchStatement > MemberExpression.discriminant[property.name='role']",
      message: roleMessage
    },
    {
      selector:
        "SwitchStatement > ChainExpression.discriminant > MemberExpression[property.name='role']",
      message: roleMessage
    }
  ]
);

// A per-field `includes(query)` can express neither "best friend with fall out" nor "juice best
// friend": one search rule folds accents and matches every term in any field.
export const substringSearchMessage =
  'Do not search with `x.toLowerCase().includes(q)`: list search is one rule, #lib/search/match.ts (multi-term, accent-folded, any field). Use `matchesQuery(query, ...fields)` or `indexForSearch` / `filterBySearch`. Not a search? Disable this line and say why.';

const noSubstringSearch = restrictedSyntax(
  'Disallow lowercase-and-includes list search in UI code.',
  [
    {
      selector:
        "CallExpression[callee.type='MemberExpression'][callee.property.name='includes'][callee.object.type='CallExpression'][callee.object.callee.property.name=/^to(Locale)?LowerCase$/]",
      message: substringSearchMessage
    }
  ]
);

// matchesQuery folds every field on every call, so inside a list filter it re-normalises the
// whole list on each keystroke. A list filter indexes once and filters by terms.
export const matchInFilterMessage =
  'Do not call `matchesQuery` inside a list filter: it re-folds every field of every row on each keystroke. Build `indexForSearch(rows, fieldsOf)` once in a `$derived` and filter with `filterBySearch(index, searchTerms(query))` (#lib/search/match.ts).';

const noMatchInFilter = restrictedSyntax('Disallow matchesQuery inside a list filter callback.', [
  {
    selector:
      "CallExpression[callee.property.name=/^(filter|find|some|every)$/] > :matches(ArrowFunctionExpression, FunctionExpression) CallExpression[callee.name='matchesQuery']",
    message: matchInFilterMessage
  }
]);

// vitest reuses each worker across test files (isolate: false), so an assignment to a global or
// to process.env leaks into whichever file runs next. Only the vi.stub* helpers are undone.
const globalRoots = '/^(globalThis|window|global)$/';
const globalMessage =
  'Do not assign to a global or process.env in a test: vitest reuses workers (isolate: false), so it leaks into the next file. Use `vi.stubGlobal(name, value)` or `vi.stubEnv(name, value)`, which test-setup.ts undoes after each file.';
const noGlobalAssignmentInTests = restrictedSyntax(
  'Disallow assigning to globals and process.env in tests.',
  [
    {
      selector: `AssignmentExpression > MemberExpression.left[object.name=${globalRoots}]`,
      message: globalMessage
    },
    {
      selector:
        "AssignmentExpression > MemberExpression.left[object.type='MemberExpression'][object.object.name='process'][object.property.name='env']",
      message: globalMessage
    },
    {
      selector: `AssignmentExpression > MemberExpression.left > :matches(TSAsExpression, TSNonNullExpression, TSTypeAssertion, TSSatisfiesExpression).object Identifier[name=${globalRoots}]`,
      message: globalMessage
    }
  ]
);

// `overflow-x: auto` on its own turns `overflow-y` into `auto` as well (CSS has no scroller that
// scrolls one axis and lets the other show), so a sideways row also scrolls up and down by
// whatever pokes out below it: a chip's 44pt hit area, a pressed hardware key's 2px. On a phone
// that is enough for a finger to drag the whole row off its line and let it bounce back. Every
// sideways scroller says `overflow-y-hidden` too; it clips nothing the row did not clip already.
export const sidewaysMessage =
  'A sideways scroller also needs `overflow-y-hidden`: on its own, overflow-x-auto makes the row scroll vertically too, and a finger can drag it up and down.';

/** Whether a class string makes a sideways scroller without saying what happens vertically. */
export function isSidewaysWithoutY(text) {
  return /overflow-x-(auto|scroll)/.test(text) && !/overflow-y-/.test(text);
}

const sidewaysScroller = {
  meta: {
    type: 'problem',
    docs: { description: 'Require overflow-y-* beside overflow-x-auto / overflow-x-scroll.' },
    schema: []
  },
  create(context) {
    const check = (node, text) => {
      if (typeof text === 'string' && isSidewaysWithoutY(text))
        context.report({ node, message: sidewaysMessage });
    };
    return {
      Literal: (node) => check(node, node.value),
      TemplateElement: (node) => check(node, node.value.raw)
    };
  }
};

// Muted text dimmed with an opacity modifier multiplies an already-muted grey down to 2 to 3:1,
// and the fills are translucent like iOS's, so an alpha on top multiplies to nothing.
export const opacityMessage =
  'Do not put an opacity modifier on a text or fill token: muted text dimmed by opacity falls under 3:1 contrast (use text-muted-foreground-dim for the tier below muted), and the fills (secondary, muted, accent, input, separator, switch-off) are already translucent, so the alphas multiply to nothing.';

/** Now Playing's media appearance is the one sanctioned use of alpha text; LyricsPanel draws it. */
export const OPACITY_EXEMPT_FILE = 'src/lib/components/file-browser/LyricsPanel.svelte';

const OPACITY_CLASS =
  /(?<![\w-])(?:[\w-]+:)*(?:text-foreground|text-muted-foreground|(?:bg|border|ring)-(?:secondary|muted|accent|input|separator|switch-off))\/[\d[]/;

/** Whether a class string dims a text or fill token with an opacity modifier. */
export function hasTokenOpacity(text) {
  return OPACITY_CLASS.test(text);
}

const noClassOpacity = {
  meta: {
    type: 'problem',
    docs: { description: 'Disallow opacity modifiers on text and fill tokens.' },
    schema: []
  },
  create(context) {
    const check = (node, text) => {
      if (typeof text === 'string' && hasTokenOpacity(text))
        context.report({ node, message: opacityMessage });
    };
    return {
      Literal: (node) => check(node, node.value),
      TemplateElement: (node) => check(node, node.value.raw)
    };
  }
};

// The app shell's web view shares the app's audio session, and WebKit manages it for the page as
// soon as a page claims it: declaring `playback` took the session from the native player (Play
// played nothing), and leaving it on `auto` let WebKit set it to ambient, so music stopped when the
// app went to the Home Screen. Only the player store declares the category, and only the hardware
// skin's opt-in key sounds (off in the shell, see `soundsAvailable`) open a Web Audio context.
const audioMessage =
  "Only stores/player.svelte.ts may touch navigator.audioSession and only hardware/behaviors/sound.ts may open a Web Audio context: in the app shell the page shares the app's audio session, and claiming it stops the native player.";
const noAudioSession = restrictedSyntax(
  'Disallow audio-session and Web Audio use outside the player.',
  [
    { selector: "MemberExpression[property.name='audioSession']", message: audioMessage },
    { selector: 'Identifier[name=/^(webkit)?AudioContext$/]', message: audioMessage }
  ]
);

const local = {
  meta: { name: 'local' },
  rules: {
    'no-layout-read-before-resize-observer': noLayoutReadBeforeResizeObserver,
    'no-song-scan': noSongScan,
    'no-bare-poll': noBarePoll,
    'no-goto-replace': noGotoReplace,
    'no-role-branch': noRoleBranch,
    'no-substring-search': noSubstringSearch,
    'no-match-in-filter': noMatchInFilter,
    'no-global-assignment-in-tests': noGlobalAssignmentInTests,
    'no-class-opacity': noClassOpacity,
    'no-audio-session': noAudioSession,
    'sideways-scroller': sidewaysScroller
  }
};

export default local;
