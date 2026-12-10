// local/sideways-scroller, local/no-class-opacity, local/no-tailwind-v3-utilities,
// local/no-substring-search and local/no-match-in-filter for the markup of .svelte files, which
// oxlint's JS plugins never see (they get the <script> blocks only, and cannot report outside
// them). The class rules check the same strings the rule does there: class attribute text, and
// string and template literals in markup expressions. The search rules check the expressions in
// markup, such as an {#each}.
// Usage: bun oxlint/svelte-markup.mjs [dir | file.svelte...]   (default: src)
import { readFileSync, readdirSync } from 'node:fs';
import { join, relative } from 'node:path';
import { parse } from 'svelte/compiler';
import {
  hasTailwindV3Utility,
  hasTokenOpacity,
  isSidewaysWithoutY,
  matchInFilterMessage,
  OPACITY_EXEMPT_FILE,
  opacityMessage,
  sidewaysMessage,
  substringSearchMessage,
  TAILWIND_V3_EXEMPT_PREFIX,
  tailwindV3Message
} from './local.mjs';

const IGNORED = /^src\/lib\/stores\//;

/**
 * Adds every string under `node` the rule applies to, as [start offset, text, inClassContext], to
 * `found`. `inClassContext` is true inside `*class` attribute values and `cn(...)` arguments.
 */
function collectStrings(node, inAttribute, inCn, found) {
  if (Array.isArray(node)) {
    for (const child of node) collectStrings(child, inAttribute, inCn, found);
    return found;
  }
  if (!node || typeof node !== 'object') return found;
  if (node.type === 'Text') {
    if (inAttribute) found.push([node.start, node.data, true]);
    return found;
  }
  const inClassContext = inAttribute || inCn;
  if (node.type === 'Literal' && typeof node.value === 'string')
    found.push([node.start, node.value, inClassContext]);
  if (node.type === 'TemplateElement') found.push([node.start, node.value.raw, inClassContext]);
  const isCnCall = node.type === 'CallExpression' && node.callee?.name === 'cn';
  for (const [key, child] of Object.entries(node)) {
    if (key === 'metadata' || key === 'parent') continue;
    const classValue = node.type === 'Attribute' && key === 'value' && /class$/i.test(node.name);
    collectStrings(
      child,
      inAttribute || classValue,
      inCn || (isCnCall && key === 'arguments'),
      found
    );
  }
  return found;
}

const LIST_FILTER = /^(filter|find|some|every)$/;
const LOWER_CASE = /^to(Locale)?LowerCase$/;

/** Whether `node` holds a call to matchesQuery anywhere below it. */
function callsMatchesQuery(node) {
  if (Array.isArray(node)) return node.some(callsMatchesQuery);
  if (!node || typeof node !== 'object') return false;
  if (node.type === 'CallExpression' && node.callee?.name === 'matchesQuery') return true;
  return Object.entries(node).some(
    ([key, child]) => key !== 'metadata' && key !== 'parent' && callsMatchesQuery(child)
  );
}

/** Adds [start offset, message] for each search the script rules would reject, to `found`. */
function collectSearches(node, found) {
  if (Array.isArray(node)) {
    for (const child of node) collectSearches(child, found);
    return found;
  }
  if (!node || typeof node !== 'object') return found;
  if (node.type === 'CallExpression' && node.callee?.type === 'MemberExpression') {
    const method = node.callee.property?.name;
    const callback = node.arguments?.find((a) => /FunctionExpression$/.test(a.type));
    if (LIST_FILTER.test(method ?? '') && callback && callsMatchesQuery(callback.body))
      found.push([node.start, `local(no-match-in-filter): ${matchInFilterMessage}`]);
    const object = node.callee.object;
    if (
      method === 'includes' &&
      object?.type === 'CallExpression' &&
      LOWER_CASE.test(object.callee?.property?.name ?? '')
    )
      found.push([node.start, `local(no-substring-search): ${substringSearchMessage}`]);
  }
  for (const [key, child] of Object.entries(node)) {
    if (key === 'metadata' || key === 'parent') continue;
    collectSearches(child, found);
  }
  return found;
}

function lineColumn(source, offset) {
  const before = source.slice(0, offset);
  const line = before.split('\n').length;
  return [line, offset - before.lastIndexOf('\n')];
}

/** Problems in one .svelte file, as `path:line:column: message` lines. */
export function checkSvelteMarkup(path, source) {
  const relPath = relative('.', path);
  const opacity = relPath !== OPACITY_EXEMPT_FILE && /\/[\d[]/.test(source);
  const tailwindV3 =
    !relPath.startsWith(TAILWIND_V3_EXEMPT_PREFIX) &&
    (/bg-gradient-to-/.test(source) || /![a-z-]/.test(source));
  const search = /matchesQuery|LowerCase/.test(source);
  if (!opacity && !tailwindV3 && !search && !/overflow-x-/.test(source)) return [];
  const { fragment } = parse(source, { modern: true });
  const problems = [];
  if (search)
    for (const [start, message] of collectSearches(fragment, [])) {
      const [line, column] = lineColumn(source, start);
      problems.push(`${path}:${line}:${column}: ${message}`);
    }
  for (const [start, text, inClassContext] of collectStrings(fragment, false, false, [])) {
    const [line, column] = lineColumn(source, start);
    if (isSidewaysWithoutY(text))
      problems.push(`${path}:${line}:${column}: local(sideways-scroller): ${sidewaysMessage}`);
    if (opacity && hasTokenOpacity(text))
      problems.push(`${path}:${line}:${column}: local(no-class-opacity): ${opacityMessage}`);
    if (tailwindV3 && inClassContext && hasTailwindV3Utility(text))
      problems.push(
        `${path}:${line}:${column}: local(no-tailwind-v3-utilities): ${tailwindV3Message}`
      );
  }
  return problems;
}

if (import.meta.main) {
  const args = process.argv.slice(2);
  const files = args.some((arg) => arg.endsWith('.svelte'))
    ? args
    : readdirSync(args[0] ?? 'src', { recursive: true }).map((file) =>
        join(args[0] ?? 'src', file)
      );
  const problems = files
    .filter((path) => path.endsWith('.svelte') && !IGNORED.test(relative('.', path)))
    .sort()
    .flatMap((path) => checkSvelteMarkup(path, readFileSync(path, 'utf8')));
  for (const problem of problems) console.error(problem);
  if (problems.length > 0) process.exitCode = 1;
}
