// This repo's own lint rules, loaded by .oxlintrc.json as `jsPlugins`. .oxlintrc.json's overrides
// decide which files each rule applies to. oxlint runs JS plugins on the <script> blocks of a
// .svelte file only; svelte-markup.mjs checks the markup half of the class and search rules, plus
// the markup-only rules.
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

/** Builds a rule that reports every string and template literal whose text `matches`. */
function classStringRule(description, matches, message) {
  return {
    meta: { type: 'problem', docs: { description }, schema: [] },
    create(context) {
      const check = (node, text) => {
        if (typeof text === 'string' && matches(text)) context.report({ node, message });
      };
      return {
        Literal: (node) => check(node, node.value),
        TemplateElement: (node) => check(node, node.value.raw)
      };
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

const sidewaysScroller = classStringRule(
  'Require overflow-y-* beside overflow-x-auto / overflow-x-scroll.',
  isSidewaysWithoutY,
  sidewaysMessage
);

// Muted text dimmed with an opacity modifier multiplies an already-muted grey down to 2 to 3:1,
// translucent focus rings (ring-ring/*, ring-destructive/*) and translucent aria-invalid
// borders/rings fail 3:1 non-text contrast (WCAG 2.2 SC 1.4.11), and the fills are translucent
// like iOS's, so an alpha on top multiplies to nothing.
export const opacityMessage =
  'Do not put an opacity modifier on a text, fill, focus-ring, or aria-invalid border/ring token: muted text dimmed by opacity falls under 3:1 contrast (use text-muted-foreground-dim for the tier below muted), translucent focus rings and aria-invalid borders/rings fail 3:1 non-text contrast (use focus-ring, focus-ring-inset, focus-ring-destructive, border-border-destructive, or ring-ring-destructive), and the fills (secondary, muted, accent, input, separator, switch-off) are already translucent, so the alphas multiply to nothing.';

/** Now Playing's media appearance is the one sanctioned use of alpha text; LyricsPanel draws it. */
export const OPACITY_EXEMPT_FILE = 'src/lib/components/file-browser/LyricsPanel.svelte';

const OPACITY_CLASS =
  /(?<![\w-])(?:(?:[\w-]+:)*(?:text-foreground|text-muted-foreground|(?:bg|border|ring)-(?:secondary|muted|accent|input|separator|switch-off))|[^\s]*focus(?:-(?:visible|within))?[^\s]*:ring-(?:ring|destructive)|[^\s]*aria-invalid[^\s]*:(?:border|ring)-(?:[\w-]+|\[[^\]]+\]))\/[\d[]/;

/** Whether a class string dims a text or fill token with an opacity modifier. */
export function hasTokenOpacity(text) {
  return OPACITY_CLASS.test(text);
}

const noClassOpacity = classStringRule(
  'Disallow opacity modifiers on text and fill tokens.',
  hasTokenOpacity,
  opacityMessage
);

// Tailwind CSS v4 replaces `bg-gradient-to-*` with `bg-linear-to-*` and moves the important
// modifier from a leading `!` (`!w-full`) to a trailing `!` (`w-full!`).
export const tailwindV3Message =
  'Use Tailwind v4 utility syntax: replace `bg-gradient-to-*` with `bg-linear-to-*` and move leading `!` important modifiers to the end (e.g. `w-full!`, `md:size-10!`).';

/** Hardware skin stylesheets are excluded from Tailwind formatting and v4 utility checks. */
export const TAILWIND_V3_EXEMPT_PREFIX = 'src/lib/hardware/skin/';

const BG_GRADIENT_V3 = /^bg-gradient-to-(?:t|tr|r|br|b|bl|l|tl)!?$/;
const LEADING_IMPORTANT_V3 = /^!-?[a-z][a-z0-9-]*(?:-\[[^\]]+\])?(?:\/[\w[\].%-]+)?$/;

function stripTailwindVariants(token) {
  let depth = 0;
  let lastColon = -1;
  for (let i = 0; i < token.length; i++) {
    const ch = token[i];
    if (ch === '[') depth++;
    else if (ch === ']' && depth > 0) depth--;
    else if (ch === ':' && depth === 0) lastColon = i;
  }
  return lastColon === -1 ? token : token.slice(lastColon + 1);
}

/** Whether any class in `text` passes `test`, its variants (`md:`, `hover:`) left out. */
function someUtility(text, test) {
  return text.split(/\s+/).some((token) => token !== '' && test(stripTailwindVariants(token)));
}

/** Whether a class string contains a deprecated Tailwind v3 utility (`bg-gradient-to-*` or leading `!`). */
export function hasTailwindV3Utility(text) {
  return someUtility(
    text,
    (base) =>
      BG_GRADIENT_V3.test(base) || (base !== '!important' && LEADING_IMPORTANT_V3.test(base))
  );
}

const noTailwindV3Utilities = classStringRule(
  'Disallow deprecated Tailwind v3 bg-gradient-to-* and leading ! modifiers.',
  hasTailwindV3Utility,
  tailwindV3Message
);

// Pixel-based font-size utilities (`text-[13px]`, `md:text-[11px]`, …) ignore the browser's
// root font size setting and fail WCAG 2.2 SC 1.4.4 (Resize Text) on desktop and Android.
export const pxFontSizeMessage =
  'Do not use pixel-based font-size utilities (`text-[...px]`): absolute pixels ignore browser text resizing (WCAG 2.2 SC 1.4.4). Use a rem-based semantic token from app.css (`text-nav`, `text-nav-sm`, `text-nav-xs`, `text-footnote`, `text-subheadline`, `text-body`, …) or a Tailwind rem utility (`text-xs`, `text-sm`, `text-base`, `text-[...rem]`).';

const PX_FONT_SIZE = /^text-\[(?:length:)?[^\]]*\b\d+(?:\.\d+)?px\b[^\]]*\](?:\/[\w[\].%-]+)?!?$/;

/** Whether a class string contains a pixel-based font-size utility (`text-[...px]`). */
export function hasPxFontSize(text) {
  return someUtility(text, (base) => PX_FONT_SIZE.test(base));
}

const noPxFontSize = classStringRule(
  'Disallow pixel-based font-size utilities (text-[...px]).',
  hasPxFontSize,
  pxFontSizeMessage
);

// Pixel-based line-height utilities (`leading-[22px]`, `sm:leading-[24px]`, `text-body/[22px]`, …)
// do not scale with browser text resizing or iOS Dynamic Type (`--mh-dt`) and cause vertical text
// overlap at 200% zoom (WCAG 2.2 SC 1.4.4 / Common Failure F69).
export const pxLineHeightMessage =
  'Do not use pixel-based line-height utilities (`leading-[...px]` or `text-*/[...px]`): fixed pixels do not scale with browser text resizing or Dynamic Type (WCAG 2.2 SC 1.4.4). Omit redundant `leading-*` overrides to inherit the token default from app.css, or use a unitless ratio (`leading-[1.4]`), relative unit (`leading-[1.375rem]`), or named utility (`leading-snug`, `leading-normal`).';

const PX_LEADING = /^leading-\[(?:length:)?[^\]]*\b\d+(?:\.\d+)?px\b[^\]]*\]!?$/;
const PX_TEXT_LINE_HEIGHT =
  /^text-(?:[a-z0-9-]+|\[[^\]]+\])\/\[(?:length:)?[^\]]*\b\d+(?:\.\d+)?px\b[^\]]*\]!?$/;

/** Whether a class string contains a pixel-based line-height utility (`leading-[...px]` or `text-<size>/[...px]`). */
export function hasPxLineHeight(text) {
  return someUtility(text, (base) => PX_LEADING.test(base) || PX_TEXT_LINE_HEIGHT.test(base));
}

const noPxLineHeight = classStringRule(
  'Disallow pixel-based line-height utilities (leading-[...px] and text-*/[...px]).',
  hasPxLineHeight,
  pxLineHeightMessage
);

// `--destructive` (#cc272e) is a solid button fill for white labels and fails WCAG 2.2 SC 1.4.3
// (4.5:1) as foreground text on dark surfaces (1.98:1–3.90:1). Foreground red text must use
// `text-destructive-text` (`--destructive-text`, #ff7a73 dark / #b71824 light).
export const textDestructiveMessage =
  'Do not use `text-destructive` for foreground text (WCAG 2.2 SC 1.4.3): `--destructive` (#cc272e) is a button fill for white labels and fails 4.5:1 on dark surfaces. Use `text-destructive-text` (`--destructive-text`, #ff7a73 dark / #b71824 light) instead.';

const TEXT_DESTRUCTIVE = /^text-destructive(?:\/[\w[\].%-]+)?!?$/;

/** Whether a class string uses `text-destructive` (including variant prefixes or `!`). */
export function hasTextDestructive(text) {
  return someUtility(text, (base) => TEXT_DESTRUCTIVE.test(base));
}

const noTextDestructive = classStringRule(
  'Disallow text-destructive foreground utility (use text-destructive-text instead).',
  hasTextDestructive,
  textDestructiveMessage
);

// `app.css` reserves `--muted-foreground-dim` for bare surfaces only; placing it over a
// translucent fill (`bg-muted`, `bg-secondary`, `bg-accent`, `bg-input`) drops dark-mode contrast
// below 4.5:1 (WCAG 2.2 SC 1.4.3). Use `text-muted-foreground` on filled elements instead.
export const dimTextOnFillMessage =
  'Do not combine `text-muted-foreground-dim` with a translucent fill (`bg-muted`, `bg-secondary`, `bg-accent`, or `bg-input`) on the same element (WCAG 2.2 SC 1.4.3): dim text drops below 4.5:1 on fills in dark mode. Use `text-muted-foreground` instead.';

const DIM_TEXT = /^text-muted-foreground-dim!?$/;
const FILL_BG = /^bg-(?:muted|secondary|accent|input)(?:\/[\w[\].%-]+)?!?$/;

/** Whether a class string contains `text-muted-foreground-dim` (with any variant prefix). */
export function hasDimTextToken(text) {
  return someUtility(text, (base) => DIM_TEXT.test(base));
}

/** Whether a class string contains a translucent fill background (`bg-muted`, `bg-secondary`, `bg-accent`, `bg-input`). */
export function hasFillBgToken(text) {
  return someUtility(text, (base) => FILL_BG.test(base));
}

/** Whether a single class string combines `text-muted-foreground-dim` with a fill token. */
export function hasDimTextOnFill(text) {
  return hasDimTextToken(text) && hasFillBgToken(text);
}

const EMPTY_DIM_FILL = {
  unconditionalDim: false,
  unconditionalFill: false,
  anyDim: false,
  anyFill: false,
  conflict: false
};

function combineDimAndFill(parts) {
  let unconditionalDim = false;
  let unconditionalFill = false;
  let anyDim = false;
  let anyFill = false;
  let conflict = false;
  for (const part of parts) {
    if (part.conflict) conflict = true;
    if (part.unconditionalDim) unconditionalDim = true;
    if (part.unconditionalFill) unconditionalFill = true;
    if (part.anyDim) anyDim = true;
    if (part.anyFill) anyFill = true;
  }
  if ((unconditionalDim && anyFill) || (unconditionalFill && anyDim)) conflict = true;
  return { unconditionalDim, unconditionalFill, anyDim, anyFill, conflict };
}

function analyzeDimAndFillString(text) {
  const dim = hasDimTextToken(text);
  const fill = hasFillBgToken(text);
  return {
    unconditionalDim: dim,
    unconditionalFill: fill,
    anyDim: dim,
    anyFill: fill,
    conflict: dim && fill
  };
}

/**
 * Branch-aware check for whether a class expression (Svelte attribute value, `cn(...)`,
 * template literal, or string expression) combines `text-muted-foreground-dim` with a fill
 * token (`bg-muted`, `bg-secondary`, `bg-accent`, `bg-input`) on the same element.
 * Mutually exclusive ternary branches are not combined against each other.
 */
export function analyzeDimAndFillExpr(node, constants) {
  if (Array.isArray(node)) {
    return combineDimAndFill(node.map((child) => analyzeDimAndFillExpr(child, constants)));
  }
  if (!node || typeof node !== 'object') return EMPTY_DIM_FILL;
  if (node.type === 'Text') return analyzeDimAndFillString(node.data ?? '');
  if (node.type === 'ExpressionTag') return analyzeDimAndFillExpr(node.expression, constants);
  if (node.type === 'Literal' && typeof node.value === 'string') {
    return analyzeDimAndFillString(node.value);
  }
  if (node.type === 'TemplateLiteral') {
    const parts = [
      ...(node.quasis ?? []).map((q) => analyzeDimAndFillString(q.value.cooked ?? q.value.raw)),
      ...(node.expressions ?? []).map((expr) => analyzeDimAndFillExpr(expr, constants))
    ];
    return combineDimAndFill(parts);
  }
  if (node.type === 'Identifier' && constants) {
    const entry = constants.get(node.name);
    return entry ? analyzeDimAndFillString(entry.text) : EMPTY_DIM_FILL;
  }
  if (node.type === 'ConditionalExpression') {
    const consequent = analyzeDimAndFillExpr(node.consequent, constants);
    const alternate = analyzeDimAndFillExpr(node.alternate, constants);
    return {
      unconditionalDim: consequent.unconditionalDim && alternate.unconditionalDim,
      unconditionalFill: consequent.unconditionalFill && alternate.unconditionalFill,
      anyDim: consequent.anyDim || alternate.anyDim,
      anyFill: consequent.anyFill || alternate.anyFill,
      conflict: consequent.conflict || alternate.conflict
    };
  }
  if (node.type === 'LogicalExpression') {
    const right = analyzeDimAndFillExpr(node.right, constants);
    return {
      unconditionalDim: false,
      unconditionalFill: false,
      anyDim: right.anyDim,
      anyFill: right.anyFill,
      conflict: right.conflict
    };
  }
  if (node.type === 'BinaryExpression' && node.operator === '+') {
    return combineDimAndFill([
      analyzeDimAndFillExpr(node.left, constants),
      analyzeDimAndFillExpr(node.right, constants)
    ]);
  }
  if (node.type === 'ArrayExpression') {
    return combineDimAndFill(
      (node.elements ?? []).map((el) => analyzeDimAndFillExpr(el, constants))
    );
  }
  if (node.type === 'CallExpression' && node.callee?.name === 'cn') {
    return combineDimAndFill(
      (node.arguments ?? []).map((arg) => analyzeDimAndFillExpr(arg, constants))
    );
  }
  return EMPTY_DIM_FILL;
}

function isInsideCnOrTemplate(node) {
  let cur = node.parent;
  while (cur) {
    if (cur.type === 'TemplateLiteral') return true;
    if (cur.type === 'CallExpression' && cur.callee?.name === 'cn') return true;
    cur = cur.parent;
  }
  return false;
}

const noDimTextOnFill = {
  meta: {
    type: 'problem',
    docs: {
      description: 'Disallow combining text-muted-foreground-dim with fill background tokens.'
    },
    schema: []
  },
  create(context) {
    const check = (node) => {
      if (isInsideCnOrTemplate(node)) return;
      if (analyzeDimAndFillExpr(node).conflict) {
        context.report({ node, message: dimTextOnFillMessage });
      }
    };
    return {
      Literal(node) {
        if (typeof node.value === 'string') check(node);
      },
      TemplateLiteral: check,
      CallExpression(node) {
        if (node.callee?.name === 'cn') check(node);
      }
    };
  }
};

// The app shell's web view shares the app's audio session, and WebKit manages it for the page as
// soon as a page claims it: declaring `playback` took the session from the native player (Play
// played nothing), and leaving it on `auto` let WebKit set it to ambient, so music stopped when the
// app went to the Home Screen. player.svelte.ts (browser only, never with the native player) and
// hardware/behaviors/sound.ts may open a Web Audio context; only the player touches audioSession.
const audioMessage =
  "Only stores/player.svelte.ts may touch navigator.audioSession; player.svelte.ts (browser only, never with the native player) and hardware/behaviors/sound.ts may open a Web Audio context: in the app shell the page shares the app's audio session, and claiming it stops the native player.";
const noAudioSession = restrictedSyntax(
  'Disallow audio-session and Web Audio use outside the player.',
  [
    { selector: "MemberExpression[property.name='audioSession']", message: audioMessage },
    { selector: 'Identifier[name=/^(webkit)?AudioContext$/]', message: audioMessage }
  ]
);

// Turning a failed API fetch into an empty array or swallowing it in an empty catch disguises
// transient backend errors as empty libraries, unowned artists, or missing contacts. Use
// `createAsyncResource` + `LoadErrorState` so failures show a retryable error; genuinely
// best-effort lookups disable the line with the reason (`// eslint-disable-next-line
// local/no-silent-fetch-catch -- <reason>`).
export const silentFetchCatchMessage =
  'Do not silently catch an API fetch into an empty array or empty block: that disguises load failures as empty state. Use `createAsyncResource` (#lib/async-resource.svelte.ts) with `LoadErrorState`, or disable this line with the reason if best-effort.';

const API_FETCH_NAME = /^(fetch|list)[A-Z]/;

function isEmptyArray(node) {
  return node?.type === 'ArrayExpression' && node.elements.length === 0;
}

function isEmptyArrayAssignment(node) {
  if (!node) return false;
  if (node.type === 'AssignmentExpression') return isEmptyArray(node.right);
  if (node.type === 'ExpressionStatement') return isEmptyArrayAssignment(node.expression);
  if (node.type === 'BlockStatement') {
    return node.body.length === 1 && isEmptyArrayAssignment(node.body[0]);
  }
  if (node.type === 'IfStatement' && !node.alternate) {
    return isEmptyArrayAssignment(node.consequent);
  }
  return false;
}

function isSilentEmptyArrayHandler(fn) {
  if (!fn || (fn.type !== 'ArrowFunctionExpression' && fn.type !== 'FunctionExpression')) {
    return false;
  }
  if (fn.body.type !== 'BlockStatement') {
    return isEmptyArray(fn.body) || isEmptyArrayAssignment(fn.body);
  }
  if (fn.body.body.length !== 1) return false;
  const [stmt] = fn.body.body;
  if (stmt.type === 'ReturnStatement') return isEmptyArray(stmt.argument);
  return isEmptyArrayAssignment(stmt);
}

function isEmptyHandler(fn) {
  if (!fn || (fn.type !== 'ArrowFunctionExpression' && fn.type !== 'FunctionExpression')) {
    return false;
  }
  if (fn.body.type === 'BlockStatement') return fn.body.body.length === 0;
  return fn.body.type === 'Identifier' && fn.body.name === 'undefined';
}

function calleeName(callee) {
  if (!callee) return null;
  if (callee.type === 'Identifier') return callee.name;
  if (
    callee.type === 'MemberExpression' &&
    !callee.computed &&
    callee.property.type === 'Identifier'
  ) {
    return callee.property.name;
  }
  return null;
}

function rootCalleeName(expr) {
  let cur = expr;
  while (cur) {
    if (cur.type === 'ChainExpression') {
      cur = cur.expression;
      continue;
    }
    if (cur.type === 'CallExpression') {
      if (
        cur.callee.type === 'MemberExpression' &&
        !cur.callee.computed &&
        cur.callee.property.type === 'Identifier' &&
        (cur.callee.property.name === 'then' ||
          cur.callee.property.name === 'catch' ||
          cur.callee.property.name === 'finally')
      ) {
        cur = cur.callee.object;
        continue;
      }
      return calleeName(cur.callee);
    }
    return null;
  }
  return null;
}

function containsApiFetchCall(node) {
  if (!node || typeof node !== 'object') return false;
  if (
    node.type === 'FunctionDeclaration' ||
    node.type === 'FunctionExpression' ||
    node.type === 'ArrowFunctionExpression'
  ) {
    return false;
  }
  if (node.type === 'CallExpression') {
    const name = calleeName(node.callee);
    if (name && API_FETCH_NAME.test(name)) return true;
  }
  for (const key of Object.keys(node)) {
    if (key === 'parent') continue;
    const child = node[key];
    if (Array.isArray(child)) {
      if (child.some((item) => containsApiFetchCall(item))) return true;
    } else if (child && typeof child === 'object' && typeof child.type === 'string') {
      if (containsApiFetchCall(child)) return true;
    }
  }
  return false;
}

function hasInsideComment(context, block) {
  if (!block || block.type !== 'BlockStatement') return false;
  return context.sourceCode.getCommentsInside(block).length > 0;
}

const noSilentFetchCatch = {
  meta: {
    type: 'problem',
    docs: {
      description: 'Disallow silently catching API fetches into empty arrays or empty catch blocks.'
    },
    schema: []
  },
  create(context) {
    return {
      CallExpression(node) {
        if (
          node.callee.type !== 'MemberExpression' ||
          node.callee.computed ||
          node.callee.property.type !== 'Identifier' ||
          node.callee.property.name !== 'catch' ||
          node.arguments.length === 0
        ) {
          return;
        }
        const handler = node.arguments[0];
        if (isSilentEmptyArrayHandler(handler)) {
          context.report({ node, message: silentFetchCatchMessage });
          return;
        }
        if (isEmptyHandler(handler) && !hasInsideComment(context, handler.body)) {
          const root = rootCalleeName(node.callee.object);
          if (root && API_FETCH_NAME.test(root)) {
            context.report({ node, message: silentFetchCatchMessage });
          }
        }
      },
      CatchClause(node) {
        const stmts = node.body.body;
        const isEmptyArrayFallback = stmts.length === 1 && isEmptyArrayAssignment(stmts[0]);
        const isUndocumentedEmpty = stmts.length === 0 && !hasInsideComment(context, node.body);
        if (!isEmptyArrayFallback && !isUndocumentedEmpty) return;
        const tryNode = node.parent;
        if (tryNode?.type === 'TryStatement' && containsApiFetchCall(tryNode.block)) {
          context.report({ node, message: silentFetchCatchMessage });
        }
      }
    };
  }
};

// Pairing `aria-pressed` with a dynamic `aria-label` causes contradictory screen-reader
// announcements (WCAG 2.2 SC 4.1.2): e.g. "Pause preview, toggle button, pressed" or
// "Repeat off, toggle button, not pressed". A toggle button keeps a static accessible name and
// conveys state through `aria-pressed`; an action or multi-state button omits `aria-pressed` and
// describes the action/mode in its label.
export const dynamicAriaLabelWithPressedMessage =
  'Do not pair `aria-pressed` with a dynamic `aria-label` on a button (WCAG 2.2 SC 4.1.2): keep a static `aria-label` for binary toggle buttons, or omit `aria-pressed` when the label itself describes the action or multi-state mode. If the dynamic label never conflicts with `aria-pressed` (e.g. appending unavailability or sort metadata), disable this line with the reason.';

function propertyKeyName(prop) {
  if (!prop || prop.type !== 'Property' || prop.computed) return null;
  if (prop.key.type === 'Literal' && typeof prop.key.value === 'string') return prop.key.value;
  if (prop.key.type === 'Identifier') return prop.key.name;
  return null;
}

function isStaticStringExpr(expr) {
  if (!expr) return false;
  if (expr.type === 'Literal') return typeof expr.value === 'string';
  if (expr.type === 'TemplateLiteral') return expr.expressions.length === 0;
  return false;
}

const noDynamicAriaLabelWithPressed = {
  meta: {
    type: 'problem',
    docs: {
      description: 'Disallow pairing aria-pressed with a dynamic aria-label expression.'
    },
    schema: []
  },
  create(context) {
    return {
      ObjectExpression(node) {
        let hasPressed = false;
        let dynamicLabelProp = null;
        for (const prop of node.properties) {
          const key = propertyKeyName(prop);
          if (key === 'aria-pressed') hasPressed = true;
          else if (key === 'aria-label' && !isStaticStringExpr(prop.value)) {
            dynamicLabelProp = prop;
          }
        }
        if (hasPressed && dynamicLabelProp) {
          context.report({ node: dynamicLabelProp, message: dynamicAriaLabelWithPressedMessage });
        }
      }
    };
  }
};

const local = {
  meta: { name: 'local' },
  rules: {
    'no-layout-read-before-resize-observer': noLayoutReadBeforeResizeObserver,
    'no-song-scan': noSongScan,
    'no-bare-poll': noBarePoll,
    'no-goto-replace': noGotoReplace,
    'no-role-branch': noRoleBranch,
    'no-substring-search': noSubstringSearch,
    'no-global-assignment-in-tests': noGlobalAssignmentInTests,
    'no-class-opacity': noClassOpacity,
    'no-px-font-size': noPxFontSize,
    'no-px-line-height': noPxLineHeight,
    'no-text-destructive': noTextDestructive,
    'no-dim-text-on-fill': noDimTextOnFill,
    'no-tailwind-v3-utilities': noTailwindV3Utilities,
    'no-audio-session': noAudioSession,
    'no-silent-fetch-catch': noSilentFetchCatch,
    'no-dynamic-aria-label-with-pressed': noDynamicAriaLabelWithPressed,
    'sideways-scroller': sidewaysScroller
  }
};

export default local;
