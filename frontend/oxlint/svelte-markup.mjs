// local/sideways-scroller, local/no-class-opacity, local/no-px-font-size, local/no-px-line-height,
// local/no-text-destructive, local/no-dim-text-on-fill, local/no-tailwind-v3-utilities,
// local/no-substring-search,
// local/no-empty-state-load-error, local/no-color-only-inline-link, local/no-bare-svg-aria-label,
// local/no-unguarded-aria-controls, local/no-unlinked-aria-expanded, local/no-static-aria-expanded,
// local/no-coarse-only-target-expansion, local/no-undersized-target,
// local/no-underline-only-focus,
// local/no-generic-aria-label, local/no-static-button-aria-label, local/no-input-border-override,
// local/no-decorative-control-border, local/no-low-contrast-option-focus,
// local/no-dynamic-aria-label-with-pressed, and local/no-positive-tabindex for the markup of .svelte
// files, which oxlint's JS plugins never see (they get the <script> blocks only, and cannot report
// outside them). The class rules check the same strings the rule does there: class attribute text,
// and string and template literals in markup expressions. The search rules check the expressions in
// markup, such as an {#each}.
// Usage: bun oxlint/svelte-markup.mjs [dir | file.svelte...]   (default: src)
import { readFileSync, readdirSync } from 'node:fs';
import { join, relative } from 'node:path';
import { parse } from 'svelte/compiler';
import {
  analyzeDimAndFillExpr,
  dimTextOnFillMessage,
  dynamicAriaLabelWithPressedMessage,
  hasPxFontSize,
  hasPxLineHeight,
  hasTailwindV3Utility,
  hasTextDestructive,
  hasTokenOpacity,
  isSidewaysWithoutY,
  OPACITY_EXEMPT_FILE,
  opacityMessage,
  pxFontSizeMessage,
  pxLineHeightMessage,
  sidewaysMessage,
  substringSearchMessage,
  TAILWIND_V3_EXEMPT_PREFIX,
  tailwindV3Message,
  textDestructiveMessage
} from './local.mjs';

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

/** Calls `visit` on `node` and every node below it, parents first. */
function walk(node, visit) {
  if (Array.isArray(node)) {
    for (const child of node) walk(child, visit);
    return;
  }
  if (!node || typeof node !== 'object') return;
  visit(node);
  for (const [key, child] of Object.entries(node)) {
    if (key !== 'metadata' && key !== 'parent') walk(child, visit);
  }
}

function findAttribute(attributes, name) {
  return (attributes ?? []).find((attr) => attr.type === 'Attribute' && attr.name === name);
}

/**
 * The value of an attribute that is fixed in the markup: its text, a literal in braces, or `true`
 * for a bare attribute. `undefined` when it depends on anything else.
 */
function staticValue({ value }) {
  if (value === true) return true;
  const parts = Array.isArray(value) ? value : [value];
  if (parts.every((part) => part?.type === 'Text')) return parts.map((part) => part.data).join('');
  if (parts.length !== 1 || parts[0]?.type !== 'ExpressionTag') return undefined;
  const expr = parts[0].expression;
  if (expr?.type === 'Literal') return expr.value;
  if (expr?.type === 'TemplateLiteral' && expr.expressions.length === 0)
    return expr.quasis[0]?.value.cooked;
  return undefined;
}

function staticText(attr) {
  const value = staticValue(attr);
  return typeof value === 'string' ? value : null;
}

const LOWER_CASE = /^to(Locale)?LowerCase$/;
const ERROR_ICONS = new Set(['TriangleAlert', 'AlertCircle']);
export const emptyStateLoadErrorMessage =
  'Do not render <EmptyState> with an error icon (TriangleAlert or AlertCircle) for load failures: use <LoadErrorState> from #lib/components/ui/load-error-state/index.ts so load errors include role="alert", assertive live announcements, and guarded Retry.';

function iconExpressionName(expr) {
  if (!expr || typeof expr !== 'object') return null;
  if (expr.type === 'Identifier') return expr.name;
  if (expr.type === 'MemberExpression' && !expr.computed && expr.property?.type === 'Identifier')
    return expr.property.name;
  return null;
}

function emptyStateErrorIcon(componentNode) {
  for (const attr of componentNode.attributes ?? []) {
    if (attr.type !== 'Attribute' || attr.name !== 'icon') continue;
    const value = attr.value;
    const tag = Array.isArray(value)
      ? value.find((part) => part?.type === 'ExpressionTag')
      : value?.type === 'ExpressionTag'
        ? value
        : null;
    const name = iconExpressionName(tag?.expression);
    if (name && ERROR_ICONS.has(name)) return name;
  }
  return null;
}

/** Adds [start offset, message] for each <EmptyState icon={TriangleAlert|AlertCircle}> in `node`. */
function collectEmptyStateLoadErrors(fragment) {
  const found = [];
  walk(fragment, (node) => {
    if (node.type === 'Component' && node.name === 'EmptyState' && emptyStateErrorIcon(node)) {
      found.push([node.start, `local(no-empty-state-load-error): ${emptyStateLoadErrorMessage}`]);
    }
  });
  return found;
}

const PROSE_CONTAINERS = new Set(['p', 'li']);
const HOVER_UNDERLINE_TOKEN = /(?:^|:)hover:underline$/;
export const colorOnlyInlineLinkMessage =
  'Inline <a> links must not rely on color alone with `text-primary` and `hover:underline` (WCAG 2.2 SC 1.4.1 / Failure F73). Use `mh-inline-link` (plus `mh-inline-link-touch` for footnote links) or include a resting `underline`.';

function hasColorOnlyHoverUnderline(elementNode) {
  const classAttr = findAttribute(elementNode.attributes, 'class');
  if (!classAttr) return false;
  const strings = collectStrings(classAttr.value, true, false, []);
  const tokens = strings.flatMap(([, text]) => text.split(/\s+/).filter(Boolean));
  const hasPrimary = tokens.includes('text-primary');
  const hasHoverUnderline = tokens.some((token) => HOVER_UNDERLINE_TOKEN.test(token));
  const hasRestingUnderline = tokens.includes('underline') || tokens.includes('mh-inline-link');
  return hasPrimary && hasHoverUnderline && !hasRestingUnderline;
}

/**
 * Adds [start offset, message] for each inline prose <a> combining `text-primary` and
 * `hover:underline` without a resting `underline` or `mh-inline-link`.
 */
function collectColorOnlyInlineLinks(node, inProse, hasProseSibling, found) {
  if (Array.isArray(node)) {
    const arrayHasProseText = node.some(
      (child) => child?.type === 'Text' && /\S/.test(child.data ?? '')
    );
    for (const child of node) collectColorOnlyInlineLinks(child, inProse, arrayHasProseText, found);
    return found;
  }
  if (!node || typeof node !== 'object') return found;
  if (
    node.type === 'RegularElement' &&
    node.name === 'a' &&
    (inProse || hasProseSibling) &&
    hasColorOnlyHoverUnderline(node)
  ) {
    found.push([node.start, `local(no-color-only-inline-link): ${colorOnlyInlineLinkMessage}`]);
  }
  const childInProse =
    inProse || (node.type === 'RegularElement' && PROSE_CONTAINERS.has(node.name));
  for (const [key, child] of Object.entries(node)) {
    if (key === 'metadata' || key === 'parent') continue;
    collectColorOnlyInlineLinks(child, childInProse, false, found);
  }
  return found;
}

const INTERACTIVE_ELEMENTS = new Set(['a', 'button', 'label', 'summary']);
const COARSE_TARGET_EXPANSION =
  /^pointer-coarse:(?:min-h-|min-w-|h-|size-|after:-?(?:inset|top|bottom))/;
const NON_RESTING_VARIANT = /(?:^|:)(?:pointer-coarse|hover|focus|focus-visible|active):/;
const RESTING_AFTER_VERTICAL = /^after:(?:-?inset-y-|-?top-|-?bottom-|inset-0$)/;
const TAILWIND_HEIGHT_SCALE = /^(?:min-h|h|size)-(\d+(?:\.\d+)?)$/;
const ARBITRARY_HEIGHT_PX = /^(?:min-h|h|size)-\[(\d+(?:\.\d+)?)px\]$/;
const ARBITRARY_HEIGHT_REM = /^(?:min-h|h|size)-\[(\d+(?:\.\d+)?)rem\]$/;
const CSS_VAR_HEIGHT = /^(?:min-h|h|size)-\(--[^)]+\)$/;
const VERTICAL_PADDING = /^py?-(?:(\d+(?:\.\d+)?)|\[(\d+(?:\.\d+)?)px\])$/;
const LAYOUT_SIZED_BUTTON =
  /^(?:aspect-|inset-0$|inset-y-0$|h-full$|size-full$|min-h-full$|flex-col$|row-span-|col-start-|row-start-)/;
const FOCUS_OR_RING_ONLY =
  /^(?:focus-ring(?:-[a-z]+)?|(?:(?:dark|focus|focus-visible|aria-invalid):)*ring(?:-[^\s]+)?)$/;
export const coarseOnlyTargetExpansionMessage =
  'Interactive elements using `pointer-coarse:` target expansion must also guarantee at least a 24px desktop target via `mh-target-min` (or an explicit >=24px height/min-height) for WCAG 2.2 SC 2.5.8.';
export const undersizedSliderMessage =
  'Elements with `role="slider"` must guarantee at least a 24px pointer target via `h-6`/`min-h-6` (or >=24px height) or resting `after:` vertical hit-area expansion for WCAG 2.2 SC 2.5.8.';
export const undersizedButtonMessage =
  'Standalone `<button>` elements must guarantee at least a 24px pointer target via `mh-target-min`, an explicit >=24px height/padding class, or resting `after:` hit-area expansion for WCAG 2.2 SC 2.5.8.';
export const undersizedLinkMessage =
  'Standalone `<a>` elements must guarantee at least a 24px pointer target via `mh-target-min`, `mh-inline-link`, an explicit >=24px height/padding class, or resting `after:` hit-area expansion for WCAG 2.2 SC 2.5.8.';
export const underlineOnlyFocusMessage =
  'Do not combine `focus-visible:outline-hidden` with `focus-visible:underline` without a visible focus outline (WCAG 2.2 SC 2.4.7 / Technique G195 / C45). Use the shared `focus-ring` (or `focus-ring-inset` / `focus-ring-destructive`) utility instead.';

const EMPTY_CONSTANTS = new Map();
const FOCUS_OUTLINE_HIDDEN = /(?:^|:)focus-visible:outline-(?:hidden|none|0)$/;
const FOCUS_VISIBLE_UNDERLINE = /(?:^|:)focus-visible:underline$/;
const VISIBLE_FOCUS_OUTLINE =
  /^(?:(?:dark|light):)?(?:focus-ring(?:-(?:inset|destructive))?|mh-inline-link|focus-visible:outline(?:-(?:[1-9]\d*|\[[^\]]+\]))?)$/;
const INTERACTIVE_ROLES = new Set([
  'button',
  'link',
  'tab',
  'menuitem',
  'menuitemcheckbox',
  'menuitemradio',
  'option',
  'switch',
  'checkbox',
  'radio'
]);
const PROSE_TARGET_CONTAINERS = new Set(['p', 'blockquote', 'figcaption', 'dd', 'dt']);
const BLOCK_LINK_CHILDREN = new Set([
  'div',
  'article',
  'section',
  'header',
  'footer',
  'figure',
  'img',
  'picture',
  'p',
  'ul',
  'ol',
  'table',
  'h1',
  'h2',
  'h3',
  'h4',
  'h5',
  'h6'
]);

function resolveStaticClassExpr(expr, constants) {
  if (!expr || typeof expr !== 'object') return null;
  if (expr.type === 'Literal' && typeof expr.value === 'string') return expr.value;
  if (expr.type === 'Identifier') return constants.get(expr.name)?.text ?? null;
  if (expr.type === 'TemplateLiteral') {
    const parts = [];
    for (let i = 0; i < expr.quasis.length; i++) {
      parts.push(expr.quasis[i].value.cooked ?? expr.quasis[i].value.raw);
      if (i < expr.expressions.length) {
        const inner = resolveStaticClassExpr(expr.expressions[i], constants);
        if (inner === null) return null;
        parts.push(inner);
      }
    }
    return parts.join('');
  }
  if (expr.type === 'BinaryExpression' && expr.operator === '+') {
    const left = resolveStaticClassExpr(expr.left, constants);
    const right = resolveStaticClassExpr(expr.right, constants);
    if (left !== null && right !== null) return `${left} ${right}`;
    return null;
  }
  if (expr.type === 'CallExpression' && expr.callee?.name === 'cn') {
    const parts = [];
    for (const arg of expr.arguments ?? []) {
      const inner = resolveStaticClassExpr(arg, constants);
      if (inner === null) return null;
      parts.push(inner);
    }
    return parts.join(' ');
  }
  return null;
}

function collectScriptClassConstants(ast) {
  const constants = new Map();
  for (const script of [ast.module, ast.instance]) {
    for (const stmt of script?.content?.body ?? []) {
      const decl =
        stmt.type === 'VariableDeclaration'
          ? stmt
          : stmt.type === 'ExportNamedDeclaration' &&
              stmt.declaration?.type === 'VariableDeclaration'
            ? stmt.declaration
            : null;
      if (!decl || decl.kind !== 'const') continue;
      for (const declarator of decl.declarations ?? []) {
        if (declarator.id?.type !== 'Identifier' || !declarator.init) continue;
        const text = resolveStaticClassExpr(declarator.init, constants);
        if (text !== null) {
          constants.set(declarator.id.name, { text, start: declarator.start });
        }
      }
    }
  }
  return constants;
}

function collectResolvedClassStrings(node, scriptConstants, found, referencedConstants) {
  if (Array.isArray(node)) {
    for (const child of node) {
      collectResolvedClassStrings(child, scriptConstants, found, referencedConstants);
    }
    return found;
  }
  if (!node || typeof node !== 'object') return found;
  if (node.type === 'Text') {
    found.push(node.data);
    return found;
  }
  if (node.type === 'ExpressionTag') {
    collectResolvedClassStrings(node.expression, scriptConstants, found, referencedConstants);
    return found;
  }
  if (node.type === 'Literal' && typeof node.value === 'string') {
    found.push(node.value);
    return found;
  }
  if (node.type === 'TemplateLiteral') {
    for (const quasi of node.quasis ?? []) found.push(quasi.value.cooked ?? quasi.value.raw);
    for (const expr of node.expressions ?? []) {
      collectResolvedClassStrings(expr, scriptConstants, found, referencedConstants);
    }
    return found;
  }
  if (node.type === 'Identifier') {
    const entry = scriptConstants.get(node.name);
    if (entry) {
      found.push(entry.text);
      referencedConstants?.add(node.name);
    }
    return found;
  }
  if (node.type === 'ConditionalExpression') {
    collectResolvedClassStrings(node.consequent, scriptConstants, found, referencedConstants);
    collectResolvedClassStrings(node.alternate, scriptConstants, found, referencedConstants);
    return found;
  }
  if (node.type === 'LogicalExpression') {
    collectResolvedClassStrings(node.right, scriptConstants, found, referencedConstants);
    return found;
  }
  if (node.type === 'BinaryExpression' && node.operator === '+') {
    collectResolvedClassStrings(node.left, scriptConstants, found, referencedConstants);
    collectResolvedClassStrings(node.right, scriptConstants, found, referencedConstants);
    return found;
  }
  if (node.type === 'ArrayExpression') {
    for (const el of node.elements ?? []) {
      collectResolvedClassStrings(el, scriptConstants, found, referencedConstants);
    }
    return found;
  }
  if (node.type === 'CallExpression' && node.callee?.name === 'cn') {
    for (const arg of node.arguments ?? []) {
      collectResolvedClassStrings(arg, scriptConstants, found, referencedConstants);
    }
    return found;
  }
  return found;
}

function stripImportant(utility) {
  return utility.endsWith('!') ? utility.slice(0, -1) : utility;
}

function hasDesktopTargetMin(tokens) {
  for (const token of tokens) {
    if (NON_RESTING_VARIANT.test(token)) continue;
    const utility = stripImportant(token.slice(token.lastIndexOf(':') + 1));
    if (utility === 'mh-target-min') return true;
    const scale = TAILWIND_HEIGHT_SCALE.exec(utility);
    if (scale && Number(scale[1]) >= 6) return true;
    const px = ARBITRARY_HEIGHT_PX.exec(utility);
    if (px && Number(px[1]) >= 24) return true;
    const rem = ARBITRARY_HEIGHT_REM.exec(utility);
    if (rem && Number(rem[1]) >= 1.5) return true;
    if (CSS_VAR_HEIGHT.test(utility)) return true;
    const pad = VERTICAL_PADDING.exec(utility);
    if (pad && (pad[1] !== undefined ? Number(pad[1]) >= 1 : Number(pad[2]) >= 4)) return true;
  }
  return false;
}

function hasRestingAfterVerticalExpansion(tokens) {
  return tokens.some(
    (token) => !NON_RESTING_VARIANT.test(token) && RESTING_AFTER_VERTICAL.test(token)
  );
}

function hasLayoutSizedTokens(tokens) {
  let hasTop = false;
  let hasBottom = false;
  for (const token of tokens) {
    if (NON_RESTING_VARIANT.test(token)) continue;
    const utility = stripImportant(token.slice(token.lastIndexOf(':') + 1));
    if (LAYOUT_SIZED_BUTTON.test(utility)) return true;
    if (/^-?top-/.test(utility)) hasTop = true;
    if (/^-?bottom-/.test(utility)) hasBottom = true;
  }
  return hasTop && hasBottom;
}

function hasInlineStyleHeight(elementNode) {
  for (const attr of elementNode.attributes ?? []) {
    if (attr.type === 'StyleDirective' && attr.name === 'height') return true;
    if (attr.type === 'Attribute' && attr.name === 'style') {
      const text = collectStrings(attr.value, true, false, [])
        .map(([, str]) => str)
        .join(' ');
      if (/\b(?:min-)?height\s*:/.test(text)) return true;
    }
  }
  return false;
}

function staticAttributeValue(elementNode, attrName) {
  const attr = findAttribute(elementNode.attributes, attrName);
  return (attr && staticText(attr)?.trim()) || null;
}

function exprHasExternalClassSource(expr, scriptConstants = EMPTY_CONSTANTS) {
  if (!expr || typeof expr !== 'object') return false;
  if (expr.type === 'Literal') return false;
  if (expr.type === 'Identifier') return !scriptConstants.has(expr.name);
  if (expr.type === 'TemplateLiteral') {
    return expr.expressions.some((e) => exprHasExternalClassSource(e, scriptConstants));
  }
  if (expr.type === 'ConditionalExpression') {
    return (
      exprHasExternalClassSource(expr.consequent, scriptConstants) ||
      exprHasExternalClassSource(expr.alternate, scriptConstants)
    );
  }
  if (expr.type === 'LogicalExpression') {
    return exprHasExternalClassSource(expr.right, scriptConstants);
  }
  if (expr.type === 'BinaryExpression' && expr.operator === '+') {
    return (
      exprHasExternalClassSource(expr.left, scriptConstants) ||
      exprHasExternalClassSource(expr.right, scriptConstants)
    );
  }
  if (expr.type === 'CallExpression' && expr.callee?.name === 'cn') {
    return expr.arguments.some((a) => exprHasExternalClassSource(a, scriptConstants));
  }
  return true;
}

function classAttrHasDynamicSource(classAttr, scriptConstants = EMPTY_CONSTANTS) {
  const value = classAttr.value;
  if (!Array.isArray(value)) {
    return value?.type === 'ExpressionTag'
      ? exprHasExternalClassSource(value.expression, scriptConstants)
      : false;
  }
  return value.some(
    (part) =>
      part?.type === 'ExpressionTag' && exprHasExternalClassSource(part.expression, scriptConstants)
  );
}

function getElementClassInfo(elementNode, scriptConstants = EMPTY_CONSTANTS) {
  const classAttr = findAttribute(elementNode.attributes, 'class');
  if (!classAttr) return null;
  const referencedConstants = new Set();
  const strings = collectResolvedClassStrings(
    classAttr.value,
    scriptConstants,
    [],
    referencedConstants
  );
  const tokens = strings.flatMap((text) => text.split(/\s+/).filter(Boolean));
  return {
    tokens,
    hasDynamicSource: classAttrHasDynamicSource(classAttr, scriptConstants),
    referencedConstants
  };
}

function isGridContainer(elementNode) {
  const info = getElementClassInfo(elementNode);
  if (!info) return false;
  return info.tokens.some((token) => {
    const utility = stripImportant(token.slice(token.lastIndexOf(':') + 1));
    return utility === 'grid' || utility === 'inline-grid';
  });
}

function isFlexOrGridContainer(elementNode) {
  const info = getElementClassInfo(elementNode);
  if (!info) return false;
  return info.tokens.some((token) => {
    const utility = stripImportant(token.slice(token.lastIndexOf(':') + 1));
    return (
      utility === 'flex' ||
      utility === 'inline-flex' ||
      utility === 'grid' ||
      utility === 'inline-grid'
    );
  });
}

function hasInlineLinkUtility(tokens) {
  return tokens.some((token) => {
    if (NON_RESTING_VARIANT.test(token)) return false;
    const utility = stripImportant(token.slice(token.lastIndexOf(':') + 1));
    return (
      utility === 'mh-inline-link' || utility === 'mh-inline-link-touch' || utility === 'sr-only'
    );
  });
}

function hasBlockDisplayClass(elementNode) {
  const info = getElementClassInfo(elementNode);
  if (!info) return false;
  return info.tokens.some((token) => {
    if (NON_RESTING_VARIANT.test(token)) return false;
    const utility = stripImportant(token.slice(token.lastIndexOf(':') + 1));
    return utility === 'block' || utility === 'flex' || utility === 'grid';
  });
}

function hasBlockOrComponentChild(nodes, lucideNames, lucideNamespaces) {
  if (!Array.isArray(nodes)) return false;
  let blockDisplayChildren = 0;
  for (const child of nodes) {
    if (!child || typeof child !== 'object') continue;
    if (child.type === 'RegularElement') {
      if (BLOCK_LINK_CHILDREN.has(child.name)) return true;
      if (hasBlockDisplayClass(child)) {
        blockDisplayChildren++;
        if (blockDisplayChildren >= 2) return true;
      }
      if (hasBlockOrComponentChild(child.fragment?.nodes, lucideNames, lucideNamespaces)) {
        return true;
      }
    } else if (child.type === 'Component') {
      if (!isLucideOrSvg(child, lucideNames, lucideNamespaces)) return true;
    } else if (child.type === 'IfBlock') {
      if (
        hasBlockOrComponentChild(child.consequent?.nodes, lucideNames, lucideNamespaces) ||
        hasBlockOrComponentChild(child.alternate?.nodes, lucideNames, lucideNamespaces)
      ) {
        return true;
      }
    } else if (child.type === 'EachBlock') {
      if (
        hasBlockOrComponentChild(child.body?.nodes, lucideNames, lucideNamespaces) ||
        hasBlockOrComponentChild(child.fallback?.nodes, lucideNames, lucideNamespaces)
      ) {
        return true;
      }
    } else if (child.type === 'KeyBlock' || child.type === 'SnippetBlock') {
      if (hasBlockOrComponentChild(child.fragment?.nodes, lucideNames, lucideNamespaces)) {
        return true;
      }
    } else if (child.type === 'RenderTag') {
      return true;
    }
  }
  return false;
}

function hasRestingNonFocusStyle(tokens) {
  return tokens.some(
    (token) => !NON_RESTING_VARIANT.test(token) && !FOCUS_OR_RING_ONLY.test(token)
  );
}

function hasUnderlineOnlyFocus(tokens) {
  const normalized = tokens.map(stripImportant);
  const hidesOutline = normalized.some((token) => FOCUS_OUTLINE_HIDDEN.test(token));
  const hasFocusUnderline = normalized.some((token) => FOCUS_VISIBLE_UNDERLINE.test(token));
  if (!hidesOutline || !hasFocusUnderline) return false;
  return !normalized.some((token) => VISIBLE_FOCUS_OUTLINE.test(token));
}

/**
 * Adds [start offset, message] for `<script>` class constants and interactive markup elements
 * combining `focus-visible:outline-hidden` with `focus-visible:underline` without a visible focus
 * outline utility (`focus-ring`, `focus-ring-inset`, `focus-ring-destructive`, `mh-inline-link`,
 * or an explicit `focus-visible:outline-*`).
 */
function collectUnderlineOnlyFocus(fragment, scriptConstants) {
  const found = [];
  const reportedConstants = new Set();
  for (const [name, entry] of scriptConstants.entries()) {
    const tokens = entry.text.split(/\s+/).filter(Boolean);
    if (hasUnderlineOnlyFocus(tokens)) {
      reportedConstants.add(name);
      found.push([entry.start, `local(no-underline-only-focus): ${underlineOnlyFocusMessage}`]);
    }
  }

  walk(fragment, (node) => {
    if (node.type === 'RegularElement') {
      const role = staticAttributeValue(node, 'role');
      const isInteractive =
        INTERACTIVE_ELEMENTS.has(node.name) || (role != null && INTERACTIVE_ROLES.has(role));
      if (isInteractive) {
        const classInfo = getElementClassInfo(node, scriptConstants);
        if (classInfo && hasUnderlineOnlyFocus(classInfo.tokens)) {
          const fromReportedConstant = [...classInfo.referencedConstants].some((c) =>
            reportedConstants.has(c)
          );
          const inlineInfo = getElementClassInfo(node, EMPTY_CONSTANTS);
          if (!fromReportedConstant || (inlineInfo && hasUnderlineOnlyFocus(inlineInfo.tokens))) {
            found.push([
              node.start,
              `local(no-underline-only-focus): ${underlineOnlyFocusMessage}`
            ]);
          }
        }
      }
    }
  });
  return found;
}

/**
 * Adds [start offset, message] for target-size violations in `.svelte` markup:
 * 1. Interactive elements using `pointer-coarse:` target expansion without `mh-target-min` or an
 *    explicit >=24px desktop height (`local(no-coarse-only-target-expansion)`). Inline `<a>` links
 *    inside `<p>` are exempt under WCAG 2.2 SC 2.5.8's Inline exception.
 * 2. `role="slider"` elements without a resting >=24px height, resting `after:` vertical
 *    expansion, inline `style` height, or vertical stretch (`local(no-undersized-target)`).
 * 3. Standalone `<button>` and `<a>` elements with statically analyzable styling classes that omit
 *    `mh-target-min`, `mh-inline-link` (for `<a>`), explicit >=24px height/padding, resting
 *    `after:` expansion, and intentional layout-wrapper sizing (`local(no-undersized-target)`).
 */
function collectTargetSizeViolations(
  node,
  inProse,
  hasProseSibling,
  parentIsGrid,
  parentIsFlexOrGrid,
  scriptConstants,
  lucideNames,
  lucideNamespaces,
  found
) {
  if (Array.isArray(node)) {
    const arrayHasProseText =
      !parentIsFlexOrGrid &&
      node.some((child) => child?.type === 'Text' && /\S/.test(child.data ?? ''));
    for (const child of node) {
      collectTargetSizeViolations(
        child,
        inProse,
        arrayHasProseText,
        parentIsGrid,
        parentIsFlexOrGrid,
        scriptConstants,
        lucideNames,
        lucideNamespaces,
        found
      );
    }
    return found;
  }
  if (!node || typeof node !== 'object') return found;
  if (node.type === 'RegularElement') {
    const classInfo = getElementClassInfo(node, scriptConstants);
    const tokens = classInfo?.tokens ?? [];
    const role = staticAttributeValue(node, 'role');
    let reportedCoarseOnly = false;

    if (
      classInfo &&
      INTERACTIVE_ELEMENTS.has(node.name) &&
      !(node.name === 'a' && (inProse || hasProseSibling)) &&
      tokens.some((token) => COARSE_TARGET_EXPANSION.test(token)) &&
      !hasDesktopTargetMin(tokens)
    ) {
      reportedCoarseOnly = true;
      found.push([
        node.start,
        `local(no-coarse-only-target-expansion): ${coarseOnlyTargetExpansionMessage}`
      ]);
    }

    if (
      !reportedCoarseOnly &&
      role === 'slider' &&
      !hasDesktopTargetMin(tokens) &&
      !hasRestingAfterVerticalExpansion(tokens) &&
      !hasLayoutSizedTokens(tokens) &&
      !hasInlineStyleHeight(node)
    ) {
      found.push([node.start, `local(no-undersized-target): ${undersizedSliderMessage}`]);
    } else if (
      !reportedCoarseOnly &&
      node.name === 'button' &&
      classInfo &&
      !classInfo.hasDynamicSource &&
      !parentIsGrid &&
      hasRestingNonFocusStyle(tokens) &&
      !hasDesktopTargetMin(tokens) &&
      !hasRestingAfterVerticalExpansion(tokens) &&
      !hasLayoutSizedTokens(tokens) &&
      !hasInlineStyleHeight(node)
    ) {
      found.push([node.start, `local(no-undersized-target): ${undersizedButtonMessage}`]);
    } else if (
      !reportedCoarseOnly &&
      node.name === 'a' &&
      !inProse &&
      !hasProseSibling &&
      classInfo &&
      !classInfo.hasDynamicSource &&
      !parentIsGrid &&
      hasRestingNonFocusStyle(tokens) &&
      !hasInlineLinkUtility(tokens) &&
      !hasDesktopTargetMin(tokens) &&
      !hasRestingAfterVerticalExpansion(tokens) &&
      !hasLayoutSizedTokens(tokens) &&
      !hasInlineStyleHeight(node) &&
      !hasBlockOrComponentChild(node.fragment?.nodes, lucideNames, lucideNamespaces)
    ) {
      found.push([node.start, `local(no-undersized-target): ${undersizedLinkMessage}`]);
    }
  }
  const childInProse =
    inProse ||
    (node.type === 'RegularElement' &&
      (PROSE_TARGET_CONTAINERS.has(node.name) ||
        (node.name === 'li' && !isFlexOrGridContainer(node))));
  const transparentContainer =
    node.type === 'Fragment' ||
    node.type === 'IfBlock' ||
    node.type === 'EachBlock' ||
    node.type === 'SnippetBlock' ||
    node.type === 'KeyBlock';
  const childParentIsGrid =
    node.type === 'RegularElement'
      ? isGridContainer(node)
      : transparentContainer
        ? parentIsGrid
        : false;
  const childParentIsFlexOrGrid =
    node.type === 'RegularElement'
      ? isFlexOrGridContainer(node)
      : transparentContainer
        ? parentIsFlexOrGrid
        : false;
  for (const [key, child] of Object.entries(node)) {
    if (key === 'metadata' || key === 'parent') continue;
    collectTargetSizeViolations(
      child,
      childInProse,
      false,
      childParentIsGrid,
      childParentIsFlexOrGrid,
      scriptConstants,
      lucideNames,
      lucideNamespaces,
      found
    );
  }
  return found;
}

export const unguardedAriaControlsMessage =
  'Do not emit an unguarded `aria-controls` pointing to an `{#if}`-mounted element (WCAG 2.2 SC 4.1.2). Spread `disclosureProps(open, targetId)` from `#lib/disclosure.ts` or guard `aria-controls={open ? targetId : undefined}` so collapsed disclosures never reference an unmounted `id`.';

const ELEMENT_NODE_TYPES = new Set(['RegularElement', 'Component', 'SvelteElement']);

function serializeSimpleExpr(expr) {
  if (!expr || typeof expr !== 'object') return null;
  if (expr.type === 'Identifier') return expr.name;
  if (expr.type === 'Literal' && typeof expr.value === 'string') return JSON.stringify(expr.value);
  if (expr.type === 'MemberExpression' && !expr.computed) {
    const obj = serializeSimpleExpr(expr.object);
    const prop = expr.property?.type === 'Identifier' ? expr.property.name : null;
    if (obj && prop) return `${obj}.${prop}`;
  }
  if (expr.type === 'TemplateLiteral') {
    const parts = [];
    for (let i = 0; i < expr.quasis.length; i++) {
      parts.push(JSON.stringify(expr.quasis[i].value.cooked ?? expr.quasis[i].value.raw));
      if (i < expr.expressions.length) {
        const inner = serializeSimpleExpr(expr.expressions[i]);
        if (!inner) return null;
        parts.push(`\${${inner}}`);
      }
    }
    return parts.join('+');
  }
  return null;
}

/**
 * Extracts normalized reference key(s) from an `id` or `aria-controls` attribute value.
 * Returns `null` when the attribute is guarded (conditional/logical expression) or too dynamic.
 */
function extractIdKeys(attr, allowSplitStatic) {
  const text = staticText(attr)?.trim();
  if (text === '') return null;
  if (text !== undefined)
    return (allowSplitStatic ? text.split(/\s+/) : [text]).map((token) => `static:${token}`);
  const value = Array.isArray(attr.value) ? attr.value : [attr.value];
  const parts = [];
  for (const part of value) {
    if (part?.type === 'Text') {
      parts.push(JSON.stringify(part.data));
    } else if (part?.type === 'ExpressionTag') {
      const expr = part.expression;
      if (expr?.type === 'ConditionalExpression' || expr?.type === 'LogicalExpression') return null;
      const key = serializeSimpleExpr(expr);
      if (!key) return null;
      parts.push(value.length === 1 ? key : `\${${key}}`);
    } else {
      return null;
    }
  }
  return [`expr:${parts.join('+')}`];
}

function isBranchPrefix(targetStack, controllerStack) {
  if (targetStack.length > controllerStack.length) return false;
  for (let i = 0; i < targetStack.length; i++) {
    if (
      targetStack[i].block !== controllerStack[i].block ||
      targetStack[i].branch !== controllerStack[i].branch
    ) {
      return false;
    }
  }
  return true;
}

/**
 * Flags any element with an unguarded `aria-controls` whose target `id` appears in the same
 * template only inside `{#if}` branch(es) that do not also enclose the controlling element.
 */
function collectUnguardedAriaControls(fragment) {
  const targetsByKey = new Map();
  const controls = [];

  function walkBranches(node, branchStack) {
    if (Array.isArray(node)) {
      for (const child of node) walkBranches(child, branchStack);
      return;
    }
    if (!node || typeof node !== 'object') return;

    if (node.type === 'IfBlock') {
      if (node.consequent)
        walkBranches(node.consequent, [...branchStack, { block: node, branch: 'c' }]);
      if (node.alternate)
        walkBranches(node.alternate, [...branchStack, { block: node, branch: 'a' }]);
      return;
    }

    if (ELEMENT_NODE_TYPES.has(node.type)) {
      for (const attr of node.attributes ?? []) {
        if (attr.type !== 'Attribute') continue;
        if (attr.name === 'id') {
          const keys = extractIdKeys(attr, false);
          if (keys) {
            for (const key of keys) {
              const list = targetsByKey.get(key);
              if (list) list.push(branchStack);
              else targetsByKey.set(key, [branchStack]);
            }
          }
        } else if (attr.name === 'aria-controls') {
          const keys = extractIdKeys(attr, true);
          if (keys) controls.push({ start: attr.start, keys, branchStack });
        }
      }
    }

    for (const [key, child] of Object.entries(node)) {
      if (key === 'metadata' || key === 'parent') continue;
      walkBranches(child, branchStack);
    }
  }

  walkBranches(fragment, []);

  const found = [];
  for (const control of controls) {
    const hasUnguardedConditionalTarget = control.keys.some((key) => {
      const targetStacks = targetsByKey.get(key);
      if (!targetStacks || targetStacks.length === 0) return false;
      return targetStacks.every((targetStack) => !isBranchPrefix(targetStack, control.branchStack));
    });
    if (hasUnguardedConditionalTarget) {
      found.push([
        control.start,
        `local(no-unguarded-aria-controls): ${unguardedAriaControlsMessage}`
      ]);
    }
  }
  return found;
}

export const unlinkedAriaExpandedMessage =
  'Elements setting `aria-expanded` must link to their controlled region via `aria-controls` (or spread `disclosureProps(open, targetId)` from `#lib/disclosure.ts`, or use `<GroupedList.Row disclosure={{ open, controls }}>`) unless they declare `aria-haspopup` or are a combobox input (WCAG 2.2 SC 4.1.2 & SC 1.3.1).';

export const staticAriaExpandedMessage =
  'Do not hardcode a static `aria-expanded="false"` or `aria-expanded="true"` on a trigger (WCAG 2.2 SC 4.1.2). Bind a reactive open state (and `aria-busy` while lazy-loading) or spread `disclosureProps(open, targetId)`.';

function isStaticAriaExpandedValue(attr) {
  if (attr.value === true) return false;
  return ['true', 'false'].includes(String(staticValue(attr)).trim());
}

function isComboboxInput(node) {
  if (
    node.type === 'Component' &&
    (node.name === 'Command.Input' || node.name.endsWith('.Input'))
  ) {
    return true;
  }
  for (const attr of node.attributes ?? []) {
    if (attr.type !== 'Attribute' || attr.name !== 'role') continue;
    const keys = extractIdKeys(attr, false);
    if (keys?.includes('static:combobox')) return true;
  }
  return false;
}

/**
 * Flags elements that:
 * 1. Hardcode a static `aria-expanded="false"` or `aria-expanded="true"` attribute.
 * 2. Set `aria-expanded` manually without a sibling `aria-controls` attribute, unless the
 *    element declares `aria-haspopup` or is a combobox input (e.g. `Command.Input`).
 */
function collectAriaExpandedProblems(fragment) {
  const found = [];
  walk(fragment, (node) => {
    if (ELEMENT_NODE_TYPES.has(node.type)) {
      const attrs = node.attributes ?? [];
      const expandedAttr = findAttribute(attrs, 'aria-expanded');
      if (expandedAttr) {
        if (isStaticAriaExpandedValue(expandedAttr)) {
          found.push([
            expandedAttr.start,
            `local(no-static-aria-expanded): ${staticAriaExpandedMessage}`
          ]);
        } else {
          const hasControls = attrs.some(
            (attr) => attr.type === 'Attribute' && attr.name === 'aria-controls'
          );
          const hasPopup = attrs.some(
            (attr) => attr.type === 'Attribute' && attr.name === 'aria-haspopup'
          );
          if (!hasControls && !hasPopup && !isComboboxInput(node)) {
            found.push([
              expandedAttr.start,
              `local(no-unlinked-aria-expanded): ${unlinkedAriaExpandedMessage}`
            ]);
          }
        }
      }
    }
  });
  return found;
}

export const genericAriaLabelMessage =
  'Do not place `aria-label` or `aria-labelledby` on role-less `<span>`, `<div>`, or non-link `<Badge>` elements (WAI-ARIA 1.2 naming prohibited / WCAG 2.2 SC 4.1.2). Use `<span aria-hidden="true">` with `<span class="sr-only">`, pass `srDescription` to `<Badge>`, or provide an explicit ARIA `role` (or `href` on `<Badge>`).';

const GENERIC_ELEMENTS = new Set(['span', 'div']);
const PROHIBITED_NAMING_ROLES = new Set(['', 'generic', 'none', 'presentation']);
const GENERIC_ARIA_NAME_ATTRS = new Set(['aria-label', 'aria-labelledby']);

function hasValidExplicitRole(attributes) {
  const roleAttr = findAttribute(attributes, 'role');
  if (!roleAttr) return false;
  const staticRole = staticText(roleAttr);
  if (staticRole === null) return true;
  return !PROHIBITED_NAMING_ROLES.has(staticRole.trim().toLowerCase());
}

function hasNonEmptyHref(attributes) {
  const hrefAttr = findAttribute(attributes, 'href');
  if (!hrefAttr) return false;
  const staticHref = staticText(hrefAttr);
  if (staticHref === null) return true;
  return staticHref.trim().length > 0;
}

/**
 * Adds [start offset, message] for each `aria-label` or `aria-labelledby` attribute on a role-less
 * `span` or `div`, or on a `<Badge>` without `href` or `role`. Elements with spread attributes are
 * skipped because `role` or `href` cannot be statically resolved.
 */
function collectGenericAriaLabels(fragment) {
  const found = [];
  walk(fragment, (node) => {
    const isGenericElement = node.type === 'RegularElement' && GENERIC_ELEMENTS.has(node.name);
    const isBadgeComponent = node.type === 'Component' && node.name === 'Badge';
    if (isGenericElement || isBadgeComponent) {
      const attributes = node.attributes ?? [];
      const hasSpread = attributes.some((attr) => attr.type === 'SpreadAttribute');
      if (
        !hasSpread &&
        !hasValidExplicitRole(attributes) &&
        !(isBadgeComponent && hasNonEmptyHref(attributes))
      ) {
        for (const attr of attributes) {
          if (attr.type === 'Attribute' && GENERIC_ARIA_NAME_ATTRS.has(attr.name)) {
            found.push([attr.start, `local(no-generic-aria-label): ${genericAriaLabelMessage}`]);
          }
        }
      }
    }
  });
  return found;
}

/** Adds [start offset, message] for each search the script rules would reject, to `found`. */
function collectSearches(fragment) {
  const found = [];
  walk(fragment, (node) => {
    if (node.type === 'CallExpression' && node.callee?.type === 'MemberExpression') {
      const method = node.callee.property?.name;
      const object = node.callee.object;
      if (
        method === 'includes' &&
        object?.type === 'CallExpression' &&
        LOWER_CASE.test(object.callee?.property?.name ?? '')
      )
        found.push([node.start, `local(no-substring-search): ${substringSearchMessage}`]);
    }
  });
  return found;
}

export const bareSvgAriaLabelMessage =
  'Do not pass `aria-label` or `aria-labelledby` to a Lucide icon or raw `<svg>` without an explicit `role` attribute (WCAG 2.2 SC 1.1.1 / SC 4.1.2). Prefer `aria-hidden="true"` paired with `<span class="sr-only">`, or add an explicit `role="img"` (WCAG 2.2 Technique ARIA6).';

function isLucideImportSource(value) {
  return (
    typeof value === 'string' && (value === '@lucide/svelte' || value.startsWith('@lucide/svelte/'))
  );
}

function collectLucideImports(ast) {
  const names = new Set();
  const namespaces = new Set();
  for (const script of [ast.module, ast.instance]) {
    for (const stmt of script?.content?.body ?? []) {
      if (stmt.type !== 'ImportDeclaration' || stmt.importKind === 'type') continue;
      if (!isLucideImportSource(stmt.source?.value)) continue;
      for (const spec of stmt.specifiers ?? []) {
        if (spec.importKind === 'type') continue;
        if (spec.type === 'ImportSpecifier' || spec.type === 'ImportDefaultSpecifier') {
          if (spec.local?.name) names.add(spec.local.name);
        } else if (spec.type === 'ImportNamespaceSpecifier') {
          if (spec.local?.name) namespaces.add(spec.local.name);
        }
      }
    }
  }
  return { names, namespaces };
}

function isLucideOrSvg(node, lucideNames, lucideNamespaces) {
  if (node.type === 'RegularElement' && node.name === 'svg') return true;
  if (node.type !== 'Component' || typeof node.name !== 'string') return false;
  if (lucideNames.has(node.name)) return true;
  const dot = node.name.indexOf('.');
  return dot !== -1 && lucideNamespaces.has(node.name.slice(0, dot));
}

/**
 * Adds [start offset, message] for each imported Lucide icon or raw `<svg>` element that sets
 * `aria-label` or `aria-labelledby` without an explicit `role` attribute (or spread attributes).
 */
function collectBareSvgAriaLabels(fragment, lucideNames, lucideNamespaces) {
  const found = [];
  walk(fragment, (node) => {
    if (isLucideOrSvg(node, lucideNames, lucideNamespaces)) {
      const attrs = node.attributes ?? [];
      const hasSpread = attrs.some((attr) => attr.type === 'SpreadAttribute');
      const hasRole = attrs.some((attr) => attr.type === 'Attribute' && attr.name === 'role');
      const ariaLabelAttr = attrs.find(
        (attr) =>
          attr.type === 'Attribute' &&
          (attr.name === 'aria-label' || attr.name === 'aria-labelledby')
      );
      if (ariaLabelAttr && !hasRole && !hasSpread) {
        found.push([node.start, `local(no-bare-svg-aria-label): ${bareSvgAriaLabelMessage}`]);
      }
    }
  });
  return found;
}

export const positiveTabindexMessage =
  'Do not use positive `tabindex` values (`tabindex="1"`, `tabindex={2}`, …) (WCAG 2.2 SC 2.4.3 / Failure F44): they break sequential keyboard navigation order. Use `tabindex="0"` for tab-order inclusion, `tabindex="-1"` for programmatic focus anchors, or reorder the DOM.';

function isPositiveTabindex(attr) {
  return attr.value !== true && Number(staticValue(attr)) > 0;
}

/** Adds [start offset, message] for each element declaring a positive `tabindex` (WCAG 2.2 F44). */
function collectPositiveTabindices(fragment) {
  const found = [];
  walk(fragment, (node) => {
    if (ELEMENT_NODE_TYPES.has(node.type)) {
      for (const attr of node.attributes ?? []) {
        if (attr.type === 'Attribute' && attr.name.toLowerCase() === 'tabindex') {
          if (isPositiveTabindex(attr)) {
            found.push([attr.start, `local(no-positive-tabindex): ${positiveTabindexMessage}`]);
          }
        }
      }
    }
  });
  return found;
}

export const staticButtonAriaLabelMessage =
  'Do not set a fixed literal `aria-label` on a button that renders visible text children unless the `aria-label` includes the visible text (WCAG 2.2 SC 2.5.3 Label in Name, Failure F96). Compute `aria-label` with a shared helper that starts with the visible label text (Technique G208), or omit `aria-label` when the visible text already names the button.';

function isAriaHiddenNode(node) {
  const attr = findAttribute(node.attributes, 'aria-hidden');
  return attr !== undefined && String(staticValue(attr)).trim() === 'true';
}

function hasSrOnlyClass(node) {
  for (const attr of node.attributes ?? []) {
    if (attr.type !== 'Attribute' || attr.name !== 'class') continue;
    for (const [, text] of collectStrings(attr.value, true, false, [])) {
      if (/\bsr-only\b/.test(text)) return true;
    }
  }
  return false;
}

function normalizeLabelText(value) {
  return value.replace(/\s+/g, ' ').trim().toLowerCase();
}

function collectVisibleButtonContent(nodes, result) {
  if (!Array.isArray(nodes)) return result;
  for (const child of nodes) {
    if (!child || typeof child !== 'object') continue;
    if (child.type === 'Text') {
      const normalized = normalizeLabelText(child.data);
      if (normalized && /[\p{L}\p{N}]/u.test(normalized)) {
        result.staticWords.push(normalized);
      }
    } else if (child.type === 'ExpressionTag') {
      result.hasDynamic = true;
    } else if (child.type === 'RegularElement') {
      if (isAriaHiddenNode(child) || hasSrOnlyClass(child)) continue;
      if (child.name === 'svg' || child.name === 'kbd') continue;
      collectVisibleButtonContent(child.fragment?.nodes, result);
    } else if (child.type === 'Component') {
      if (isAriaHiddenNode(child) || hasSrOnlyClass(child)) continue;
      collectVisibleButtonContent(child.fragment?.nodes, result);
    } else if (child.type === 'IfBlock') {
      collectVisibleButtonContent(child.consequent?.nodes, result);
      collectVisibleButtonContent(child.alternate?.nodes, result);
    } else if (child.type === 'EachBlock') {
      collectVisibleButtonContent(child.body?.nodes, result);
      collectVisibleButtonContent(child.fallback?.nodes, result);
    } else if (child.type === 'AwaitBlock') {
      collectVisibleButtonContent(child.pending?.nodes, result);
      collectVisibleButtonContent(child.then?.nodes, result);
      collectVisibleButtonContent(child.catch?.nodes, result);
    } else if (child.type === 'KeyBlock') {
      collectVisibleButtonContent(child.fragment?.nodes, result);
    }
  }
  return result;
}

/**
 * Adds [start offset, message] for each `<button>` or `<Button>` that sets a fixed literal
 * `aria-label` while also rendering dynamic visible text or static visible text not included in
 * that `aria-label` (WCAG 2.2 SC 2.5.3 Label in Name).
 */
function collectStaticButtonAriaLabels(fragment) {
  const found = [];
  walk(fragment, (node) => {
    const isButton =
      (node.type === 'RegularElement' && node.name === 'button') ||
      (node.type === 'Component' && node.name === 'Button');
    if (isButton) {
      const labelAttr = findAttribute(node.attributes, 'aria-label');
      const label = labelAttr ? staticText(labelAttr) : null;
      if (label !== null) {
        const visible = collectVisibleButtonContent(node.fragment?.nodes, {
          hasDynamic: false,
          staticWords: []
        });
        const normalizedLabel = normalizeLabelText(label);
        if (
          visible.hasDynamic ||
          visible.staticWords.some((word) => !normalizedLabel.includes(word))
        ) {
          found.push([
            labelAttr.start,
            `local(no-static-button-aria-label): ${staticButtonAriaLabelMessage}`
          ]);
        }
      }
    }
  });
  return found;
}

const INPUT_BORDER_OVERRIDE_COMPONENTS = new Set(['Input', 'Textarea']);
const LOW_CONTRAST_INPUT_BORDER_TOKEN = /^(?:(?:dark|light):)?border-(?:transparent|border)$/;
const DECORATIVE_CONTROL_BORDER_TOKEN = /^(?:(?:dark|light):)?border-(?:border|separator)$/;
const FULL_BORDER_TOKEN = /^(?:(?:dark|light):)?border(?:-(?:[1-9]\d*|\[[^\]]+\]))?$/;
const INTERACTIVE_CONTROL_ROLES = new Set(['radio', 'button']);
const TRANSLUCENT_OPTION_RING_TOKEN = /(?:^|:)ring-primary\/[\d[]/;

export const inputBorderOverrideMessage =
  'Do not override `<Input>` or `<Textarea>` borders with `border-transparent` or `border-border` (WCAG 2.2 SC 1.4.11). Keep the primitive default `border-control-border` (>= 3:1 contrast against light and dark surfaces).';

export const decorativeControlBorderMessage =
  'Interactive controls (`<button>`, `role="radio"`, `role="button"`, or drag-and-drop targets) must not use decorative `border-border` or `border-separator` with a full `border` stroke (WCAG 2.2 SC 1.4.11). Use `border-control-border` (>= 3:1 contrast against light and dark surfaces).';

export const lowContrastOptionFocusMessage =
  'Interactive `role="option"` elements must not use translucent focus rings (`ring-primary/...`) or `focus-visible:ring-2` without `focus-visible:ring-ring` or `focus-ring` (WCAG 2.2 SC 1.4.11 / SC 2.4.7). Use the shared `focus-ring` utility.';

/**
 * Adds [start offset, message] for each `<Input>` or `<Textarea>` call site that passes resting
 * `border-transparent` or `border-border` in its `class` attribute.
 */
function collectInputBorderOverrides(fragment) {
  const found = [];
  walk(fragment, (node) => {
    if (node.type === 'Component' && INPUT_BORDER_OVERRIDE_COMPONENTS.has(node.name)) {
      const info = getElementClassInfo(node);
      if (
        info &&
        info.tokens.some((token) => LOW_CONTRAST_INPUT_BORDER_TOKEN.test(stripImportant(token)))
      ) {
        found.push([node.start, `local(no-input-border-override): ${inputBorderOverrideMessage}`]);
      }
    }
  });
  return found;
}

function isDecorativeBorderControlNode(node) {
  if (!ELEMENT_NODE_TYPES.has(node.type)) return false;
  if (node.type === 'RegularElement' && node.name === 'button') return true;
  const role = staticAttributeValue(node, 'role');
  if (role && INTERACTIVE_CONTROL_ROLES.has(role)) return true;
  return (node.attributes ?? []).some(
    (attr) =>
      (attr.type === 'Attribute' && (attr.name === 'ondrop' || attr.name === 'ondragover')) ||
      (attr.type === 'OnDirective' && (attr.name === 'drop' || attr.name === 'dragover'))
  );
}

/**
 * Adds [start offset, message] for each interactive control (`<button>`, `role="radio"`,
 * `role="button"`, or drag-and-drop container with `ondrop`/`ondragover`) that pairs a full
 * `border` utility with decorative `border-border` or `border-separator`.
 */
function collectDecorativeControlBorders(fragment) {
  const found = [];
  walk(fragment, (node) => {
    if (isDecorativeBorderControlNode(node)) {
      const info = getElementClassInfo(node);
      if (info) {
        const normalized = info.tokens.map(stripImportant);
        const hasFullBorder = normalized.some((token) => FULL_BORDER_TOKEN.test(token));
        const hasDecorativeBorder = normalized.some((token) =>
          DECORATIVE_CONTROL_BORDER_TOKEN.test(token)
        );
        if (hasFullBorder && hasDecorativeBorder) {
          found.push([
            node.start,
            `local(no-decorative-control-border): ${decorativeControlBorderMessage}`
          ]);
        }
      }
    }
  });
  return found;
}

/**
 * Adds [start offset, message] for each interactive `role="option"` element that uses translucent
 * `ring-primary/...` classes or `focus-visible:ring-2` without `focus-visible:ring-ring` or
 * `focus-ring`.
 */
function collectLowContrastOptionFocus(fragment) {
  const found = [];
  walk(fragment, (node) => {
    if (
      (node.type === 'RegularElement' || node.type === 'Component') &&
      staticAttributeValue(node, 'role') === 'option'
    ) {
      const info = getElementClassInfo(node);
      if (info) {
        const normalized = info.tokens.map(stripImportant);
        const hasTranslucentRing = normalized.some((token) =>
          TRANSLUCENT_OPTION_RING_TOKEN.test(token)
        );
        const hasBareFocusVisibleRing2 =
          normalized.includes('focus-visible:ring-2') &&
          !normalized.includes('focus-visible:ring-ring') &&
          !normalized.includes('focus-ring') &&
          !normalized.includes('focus-ring-inset');
        if (hasTranslucentRing || hasBareFocusVisibleRing2) {
          found.push([
            node.start,
            `local(no-low-contrast-option-focus): ${lowContrastOptionFocusMessage}`
          ]);
        }
      }
    }
  });
  return found;
}

const DYNAMIC_ARIA_LABEL_PRESSED_DISABLE =
  /\b(?:oxlint|eslint)-disable-next-line\s+local\/no-dynamic-aria-label-with-pressed\b/;

function isButtonLikeNode(node) {
  if (node.type === 'RegularElement') {
    if (node.name === 'button') return true;
    return staticAttributeValue(node, 'role') === 'button';
  }
  if (node.type === 'Component' && typeof node.name === 'string') {
    return node.name === 'Button' || node.name.endsWith('Button') || node.name.endsWith('.Button');
  }
  return false;
}

/**
 * Adds [start offset, message] for each button-like element or component that pairs `aria-pressed`
 * with a dynamic `aria-label` expression, unless preceded by a disable comment.
 */
function collectDynamicAriaLabelWithPressed(node, found, suppressed = false) {
  if (Array.isArray(node)) {
    let disableNext = false;
    for (const child of node) {
      if (child?.type === 'Text' && !/\S/.test(child.data ?? '')) continue;
      if (child?.type === 'Comment') {
        disableNext = DYNAMIC_ARIA_LABEL_PRESSED_DISABLE.test(child.data ?? '');
        continue;
      }
      collectDynamicAriaLabelWithPressed(child, found, disableNext);
      disableNext = false;
    }
    return found;
  }
  if (!node || typeof node !== 'object') return found;
  if (!suppressed && ELEMENT_NODE_TYPES.has(node.type) && isButtonLikeNode(node)) {
    const attrs = node.attributes ?? [];
    const pressedAttr = findAttribute(attrs, 'aria-pressed');
    const labelAttr = findAttribute(attrs, 'aria-label');
    if (pressedAttr && labelAttr && staticValue(labelAttr) === undefined) {
      found.push([
        labelAttr.start,
        `local(no-dynamic-aria-label-with-pressed): ${dynamicAriaLabelWithPressedMessage}`
      ]);
    }
  }
  for (const [key, child] of Object.entries(node)) {
    if (key === 'metadata' || key === 'parent') continue;
    collectDynamicAriaLabelWithPressed(child, found, false);
  }
  return found;
}

function collectDimTextOnFill(fragment, scriptConstants) {
  const found = [];
  walk(fragment, (node) => {
    if (ELEMENT_NODE_TYPES.has(node.type)) {
      for (const attr of node.attributes ?? []) {
        if (attr.type === 'Attribute' && /class$/i.test(attr.name)) {
          if (analyzeDimAndFillExpr(attr.value, scriptConstants).conflict) {
            found.push([node.start, `local(no-dim-text-on-fill): ${dimTextOnFillMessage}`]);
          }
        }
      }
    }
  });
  return found;
}

function lineColumn(source, offset) {
  const before = source.slice(0, offset);
  const line = before.split('\n').length;
  return [line, offset - before.lastIndexOf('\n')];
}

/**
 * Each markup rule as [gate, collect]. The gate is a cheap test on the source, so a file is parsed
 * and walked only for the rules that can apply to it.
 */
const MARKUP_RULES = [
  [
    (source) => /EmptyState/.test(source) && /TriangleAlert|AlertCircle/.test(source),
    ({ fragment }) => collectEmptyStateLoadErrors(fragment)
  ],
  [
    (source) =>
      /<a\b/.test(source) && /text-primary/.test(source) && /hover:underline/.test(source),
    ({ fragment }) => collectColorOnlyInlineLinks(fragment, false, false, [])
  ],
  [
    (source) =>
      /pointer-coarse:/.test(source) ||
      /role\s*=\s*["']slider["']/.test(source) ||
      /<(?:button|a)\b/.test(source),
    (ast) => {
      const { names, namespaces } = collectLucideImports(ast);
      return collectTargetSizeViolations(
        ast.fragment,
        false,
        false,
        false,
        false,
        collectScriptClassConstants(ast),
        names,
        namespaces,
        []
      );
    }
  ],
  [
    (source) => /focus-visible:underline/.test(source),
    (ast) => collectUnderlineOnlyFocus(ast.fragment, collectScriptClassConstants(ast))
  ],
  [
    (source) => /\baria-controls\s*=/.test(source),
    ({ fragment }) => collectUnguardedAriaControls(fragment)
  ],
  [
    (source) => /\baria-expanded\s*=/.test(source),
    ({ fragment }) => collectAriaExpandedProblems(fragment)
  ],
  [
    (source) => /\baria-label(?:ledby)?\s*=/.test(source),
    ({ fragment }) => collectGenericAriaLabels(fragment)
  ],
  [
    (source) => /\baria-label\s*=/.test(source) && /<(?:button|Button)\b/.test(source),
    ({ fragment }) => collectStaticButtonAriaLabels(fragment)
  ],
  [
    (source) =>
      /\baria-label(?:ledby)?\s*=/.test(source) &&
      (/<svg\b/.test(source) || /@lucide\/svelte/.test(source)),
    (ast) => {
      const { names, namespaces } = collectLucideImports(ast);
      return collectBareSvgAriaLabels(ast.fragment, names, namespaces);
    }
  ],
  [
    (source) => /<(?:Input|Textarea)\b/.test(source),
    ({ fragment }) => collectInputBorderOverrides(fragment)
  ],
  [
    (source) => /\bborder-(?:border|separator)\b/.test(source),
    ({ fragment }) => collectDecorativeControlBorders(fragment)
  ],
  [
    (source) => /role\s*=\s*["']option["']/.test(source),
    ({ fragment }) => collectLowContrastOptionFocus(fragment)
  ],
  [
    (source) => /\baria-pressed\s*=/.test(source) && /\baria-label\s*=/.test(source),
    ({ fragment }) => collectDynamicAriaLabelWithPressed(fragment, [])
  ],
  [
    (source) => /\btabindex\s*=/i.test(source),
    ({ fragment }) => collectPositiveTabindices(fragment)
  ],
  [
    (source) =>
      /text-muted-foreground-dim/.test(source) &&
      /bg-(?:muted|secondary|accent|input)/.test(source),
    (ast) => collectDimTextOnFill(ast.fragment, collectScriptClassConstants(ast))
  ],
  [(source) => /LowerCase/.test(source), ({ fragment }) => collectSearches(fragment)]
];

/** Each class-string rule as [gate, test, message, only in class attributes and `cn(...)`]. */
const CLASS_STRING_RULES = [
  [
    (source) => /overflow-x-/.test(source),
    isSidewaysWithoutY,
    `local(sideways-scroller): ${sidewaysMessage}`,
    false
  ],
  [
    (source, path) => path !== OPACITY_EXEMPT_FILE && /\/[\d[]/.test(source),
    hasTokenOpacity,
    `local(no-class-opacity): ${opacityMessage}`,
    false
  ],
  [
    (source) => /text-\[[^\]]*px/.test(source),
    hasPxFontSize,
    `local(no-px-font-size): ${pxFontSizeMessage}`,
    true
  ],
  [
    (source) => /(?:leading-|\/)\[[^\]]*px/.test(source),
    hasPxLineHeight,
    `local(no-px-line-height): ${pxLineHeightMessage}`,
    true
  ],
  [
    (source) => /text-destructive(?![\w-])/.test(source),
    hasTextDestructive,
    `local(no-text-destructive): ${textDestructiveMessage}`,
    true
  ],
  [
    (source, path) =>
      !path.startsWith(TAILWIND_V3_EXEMPT_PREFIX) &&
      (/bg-gradient-to-/.test(source) || /![a-z-]/.test(source)),
    hasTailwindV3Utility,
    `local(no-tailwind-v3-utilities): ${tailwindV3Message}`,
    true
  ]
];

/** Problems in one .svelte file, as `path:line:column: message` lines. */
export function checkSvelteMarkup(path, source) {
  const relPath = relative('.', path);
  const markupRules = MARKUP_RULES.filter(([gate]) => gate(source));
  const classRules = CLASS_STRING_RULES.filter(([gate]) => gate(source, relPath));
  if (markupRules.length === 0 && classRules.length === 0) return [];
  const ast = parse(source, { modern: true });
  const found = markupRules.flatMap(([, collect]) => collect(ast));
  if (classRules.length > 0) {
    for (const [start, text, inClassContext] of collectStrings(ast.fragment, false, false, [])) {
      for (const [, matches, message, classOnly] of classRules) {
        if ((inClassContext || !classOnly) && matches(text)) found.push([start, message]);
      }
    }
  }
  return found.map(([start, message]) => {
    const [line, column] = lineColumn(source, start);
    return `${path}:${line}:${column}: ${message}`;
  });
}

if (import.meta.main) {
  const args = process.argv.slice(2);
  const files = args.some((arg) => arg.endsWith('.svelte'))
    ? args
    : readdirSync(args[0] ?? 'src', { recursive: true }).map((file) =>
        join(args[0] ?? 'src', file)
      );
  const problems = files
    .filter((path) => path.endsWith('.svelte'))
    .sort()
    .flatMap((path) => checkSvelteMarkup(path, readFileSync(path, 'utf8')));
  for (const problem of problems) console.error(problem);
  if (problems.length > 0) process.exitCode = 1;
}
