/**
 * Gives every control in the app a fixed name, for usage analytics (`src/lib/analytics`).
 *
 * As a Svelte preprocessor (`vite.config.ts`) it writes `data-ui="<Component>: <label>"` on each
 * button, link and menu item in the markup; `clicks.ts` reads that attribute off whatever was
 * clicked. The usage report (`report.ts`) runs the same code over the sources, so it knows every
 * control that exists and can list the ones nobody used.
 *
 * Names come from the source text only, so what a control shows at run time (a song title, a
 * person's name) can never become part of one: `Play ${title}` is named "Play …". A control whose
 * wording changes gets a new name, and its history starts again.
 */
import { existsSync, readFileSync } from 'node:fs';
import { basename, dirname, join, relative, sep } from 'node:path';
import { MagicString } from 'magic-string';
import { parse, type AST, type PreprocessorGroup } from 'svelte/compiler';

/** Umami refuses a longer event name. */
export const MAX_NAME = 50;
export const CONTROL_ATTRIBUTE = 'data-ui';

const ACTION_PROPS = new Set([
  'onclick',
  'onSelect',
  'onselect',
  'onCheckedChange',
  'onValueChange',
  'onPressedChange'
]);
const LABEL_PROPS = ['aria-label', 'ariaLabel', 'label', 'title'];
/** Calls a handler makes before the one that says what it does. */
const PLUMBING = new Set([
  'blurAfterPointerClick',
  'preventDefault',
  'stopPropagation',
  'undefined'
]);
/** Unstyled building blocks: their caller names them, or nobody can. */
const PRIMITIVES = /[\\/]lib[\\/]components[\\/]ui[\\/]/;

type Node = { type: string; start: number; end: number } & Record<string, unknown>;

export type Control = {
  name: string;
  tag: string;
  line: number;
  /** Where to write the attribute, or null when the markup already names the control itself. */
  at: number | null;
};

/** The literal words in an expression: strings, both arms of a ternary, a template's fixed parts. */
function words(node: Node | null | undefined): string[] {
  if (!node) return [];
  switch (node.type) {
    case 'Literal':
      return typeof node.value === 'string' ? [node.value] : [];
    case 'ConditionalExpression':
      return [...words(node.consequent as Node), ...words(node.alternate as Node)];
    case 'LogicalExpression':
      return [...words(node.left as Node), ...words(node.right as Node)];
    case 'TemplateLiteral': {
      const quasis = node.quasis as { value: { cooked: string } }[];
      const text = quasis.map((q) => q.value.cooked).join('…');
      return /\p{L}/u.test(text) ? [text] : [];
    }
    default:
      return [];
  }
}

function attributes(element: Node): AST.Attribute[] {
  return (element.attributes as Node[]).filter(
    (a) => a.type === 'Attribute'
  ) as unknown as AST.Attribute[];
}

function valueParts(attribute: AST.Attribute): Node[] {
  const { value } = attribute;
  if (value === true) return [];
  return (Array.isArray(value) ? value : [value]) as unknown as Node[];
}

function attributeWords(attribute: AST.Attribute | undefined): string {
  if (!attribute) return '';
  const parts = valueParts(attribute);
  return parts
    .map((part) => {
      if (part.type === 'Text') return part.data as string;
      const found = words(part.expression as Node).join(' / ');
      // In `label="Play {title}"` the unknown part shows as an ellipsis; on its own it is no name.
      return found || (parts.length > 1 ? '…' : '');
    })
    .join('');
}

/** The fixed text inside an element, in reading order. */
function textWords(fragment: Node | undefined): string {
  const out: string[] = [];
  const visit = (node: unknown): void => {
    if (Array.isArray(node)) return node.forEach(visit);
    if (!node || typeof node !== 'object') return;
    const n = node as Node;
    if (n.type === 'Text') out.push(n.data as string);
    else if (n.type === 'ExpressionTag') out.push(words(n.expression as Node).join(' / '));
    else if (n.type === 'IfBlock') {
      const arms = [n.consequent, n.alternate].map((arm) => textWords(arm as Node)).filter(Boolean);
      out.push(arms.join(' / '));
    } else {
      for (const key of ['nodes', 'fragment', 'body', 'pending', 'then', 'fallback']) visit(n[key]);
    }
  };
  visit(fragment);
  return out.join(' ');
}

/** The function a handler calls: `togglePlay`, or the first call inside an arrow function. */
function handlerName(attribute: AST.Attribute | undefined): string {
  if (!attribute) return '';
  const first = (node: unknown): string => {
    if (!node || typeof node !== 'object') return '';
    if (Array.isArray(node)) {
      for (const item of node) {
        const found = first(item);
        if (found) return found;
      }
      return '';
    }
    const n = node as Node;
    if (n.type === 'Identifier') return PLUMBING.has(n.name as string) ? '' : (n.name as string);
    if (n.type === 'MemberExpression') return first(n.property);
    if (n.type === 'CallExpression') return first(n.callee);
    if (n.type === 'AssignmentExpression') return `set ${first(n.left)}`;
    if (n.type === 'ConditionalExpression') return first(n.consequent) || first(n.alternate);
    for (const key of ['expression', 'argument', 'body', 'consequent', 'right']) {
      const found = first(n[key]);
      if (found) return found;
    }
    return '';
  };
  const name = valueParts(attribute)
    .map((part) => first(part.expression))
    .find(Boolean);
  // A bare `onclick={onclick}` only repeats that this is a control.
  return !name || ACTION_PROPS.has(name) ? '' : name;
}

const tidy = (text: string) => text.replace(/\s+/g, ' ').replace(/^[\s·:/]+|[\s·:/]+$/g, '');

export function componentName(filename: string): string {
  const file = basename(filename, '.svelte');
  if (!file.startsWith('+')) return file.replace(/V2$/, '');
  const route = dirname(filename)
    .split(/[\\/]routes(?=[\\/]|$)/)
    .pop()!;
  const path = route.split(/[\\/]/).filter((part) => part && !part.startsWith('('));
  return `/${path.join('/')}`;
}

function isControl(element: Node): boolean {
  const names = attributes(element).map((a) => a.name);
  if (names.some((name) => ACTION_PROPS.has(name))) return true;
  if (element.type === 'RegularElement') {
    return (
      element.name === 'button' ||
      element.name === 'summary' ||
      (element.name === 'a' && names.includes('href'))
    );
  }
  return names.includes('href');
}

function nameOf(component: string, element: Node): string {
  const byName = new Map(attributes(element).map((a) => [a.name, a]));
  const action = [...ACTION_PROPS].map((prop) => byName.get(prop)).find(Boolean);
  const label =
    LABEL_PROPS.map((prop) => tidy(attributeWords(byName.get(prop)))).find((text) =>
      /\p{L}/u.test(text)
    ) ||
    [tidy(textWords(element.fragment as Node))].find((text) => /\p{L}/u.test(text)) ||
    handlerName(action) ||
    (byName.has('href') ? 'link' : 'unnamed');
  const name = `${component}: ${label}`;
  return name.length <= MAX_NAME ? name : `${name.slice(0, MAX_NAME - 1).trimEnd()}…`;
}

/**
 * True unless `tag` is a component of ours that drops attributes it does not know. A name put on
 * one of those would never reach the page; the controls inside it carry names of their own. A
 * wrapper that should be named by its caller (a settings row) takes `data-ui` as a prop.
 */
function takesName(tag: string, source: string, filename: string): boolean {
  const from = new RegExp(`import ${tag} from '([^']+\\.svelte)'`).exec(source)?.[1];
  if (!from) return true;
  const src = filename.split(`${sep}src${sep}`)[0] + `${sep}src`;
  const path = from.startsWith('#lib/')
    ? join(src, 'lib', from.slice('#lib/'.length))
    : join(dirname(filename), from);
  if (!from.startsWith('#lib/') && !from.startsWith('.')) return true;
  if (!existsSync(path)) return true;
  const target = readFileSync(path, 'utf8');
  return /\{\.\.\.rest(Props)?\}/.test(target) || target.includes(`'${CONTROL_ATTRIBUTE}'`);
}

/** Every control in one component's source. */
export function findControls(source: string, filename: string): Control[] {
  if (PRIMITIVES.test(filename)) return [];
  const component = componentName(filename);
  const controls: Control[] = [];
  const visit = (node: unknown): void => {
    if (Array.isArray(node)) return node.forEach(visit);
    if (!node || typeof node !== 'object') return;
    const n = node as Node;
    if (['RegularElement', 'Component', 'SvelteElement'].includes(n.type)) {
      const tag = n.name as string;
      const line = source.slice(0, n.start).split('\n').length;
      const own = attributes(n).find((a) => a.name === CONTROL_ATTRIBUTE);
      if (own) {
        // Named by hand, or a wrapper handing on the name its caller got (not a literal: skipped).
        const name = attributeWords(own);
        if (name) controls.push({ name, tag, line, at: null });
      } else if (isControl(n) && (n.type !== 'Component' || takesName(tag, source, filename))) {
        controls.push({
          name: nameOf(component, n),
          tag,
          line,
          at: n.start + 1 + tag.length
        });
      }
    }
    for (const [key, value] of Object.entries(n)) {
      // Snippets passed as attributes hold no markup; expressions never do.
      if (key !== 'attributes' && key !== 'expression' && key !== 'metadata') visit(value);
    }
  };
  visit(parse(source, { modern: true, filename }).fragment);
  return controls;
}

/** A plain attribute, not an expression: it then ships inside the component's HTML template. */
const escaped = (text: string) => text.replace(/[&"{}]/g, (char) => `&#${char.codePointAt(0)};`);

/** The preprocessor: stamps {@link CONTROL_ATTRIBUTE} on every control of the app's own markup. */
export function controlNames(): PreprocessorGroup {
  return {
    name: 'control-names',
    markup({ content, filename }) {
      if (!filename || filename.includes('node_modules')) return;
      const source = relative(process.cwd(), filename);
      if (!source.startsWith(`src${sep}`)) return;
      const controls = findControls(content, filename);
      const out = new MagicString(content);
      // Right after the tag name, so an attribute the caller passes through a spread still wins.
      for (const { at, name } of controls) {
        if (at !== null) out.appendLeft(at, ` ${CONTROL_ATTRIBUTE}="${escaped(name)}"`);
      }
      return { code: out.toString(), map: out.generateMap({ hires: true, source: filename }) };
    }
  };
}
