import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import ts from 'typescript';
import { describe, expect, it } from 'vitest';
import { API_ACTIONS, apiAction } from './api-actions.ts';

/** Calls that change something but are not a person doing something, or are half of one that is. */
const NOT_REPORTED = [
  // Background syncing and bookkeeping
  'POST /api/settings/paths/preflight',
  'POST /api/playback/state',
  'POST /api/playback/command',
  'POST /api/listening/skips',
  'POST /api/scrobbling/now-playing',
  'POST /api/scrobbling/scrobble',
  'POST /api/chat/conversations/:id/read',
  'POST /api/push/devices',
  'POST /api/push/devices/remove',
  // Reads that are POSTs because of their size
  'POST /api/albums/canonical-status',
  'POST /api/playlists/import/preview',
  'POST /api/playlists/smart/preview',
  'POST /api/settings/library-path/example',
  'POST /api/settings/library-path/changes',
  // The first half of a passkey ceremony
  'POST /api/auth/webauthn/register/begin',
  'POST /api/auth/webauthn/authenticate/begin',
  // Background polling while waiting for Quick Connect approval
  'POST /api/auth/quick-connect/poll'
];

/** The api/core.ts helpers that send a request, with the method each uses when its call names none. */
const SENDERS: Record<string, string | undefined> = {
  apiFetch: undefined,
  requestJson: undefined,
  requestVoid: undefined,
  authRequest: 'POST',
  startJob: 'POST'
};

/** Calls whose path comes in as an argument: `METHOD` and the function that makes them. */
const PATH_FROM_CALLER: Record<string, string[]> = {
  triggerEnrichmentJob: ['POST /api/enrichment/scan'],
  startPurge: ['POST /api/enrichment/purge-post-fingerprint', 'POST /api/enrichment/purge-all']
};

const LIB = join(import.meta.dirname, '..');

function mutations(): string[] {
  const found: string[] = [];
  const files = readdirSync(LIB, { recursive: true, encoding: 'utf8' }).filter(
    (file) => file.endsWith('.ts') && !file.endsWith('.test.ts') && file !== 'api/core.ts'
  );
  for (const file of files) {
    const text = readFileSync(join(LIB, file), 'utf8');
    if (!Object.keys(SENDERS).some((name) => text.includes(name))) continue;
    const source = ts.createSourceFile(file, text, ts.ScriptTarget.Latest, true);
    const visit = (node: ts.Node): void => {
      if (ts.isCallExpression(node) && node.expression.getText() in SENDERS) {
        const [path, ...rest] = node.arguments;
        const method =
          rest
            .map((arg) => /^'(PUT|DELETE)'$|method: '(POST|PUT|PATCH|DELETE)'/.exec(arg.getText()))
            .map((match) => match?.[1] ?? match?.[2])
            .find(Boolean) ?? SENDERS[node.expression.getText()];
        if (method) found.push(...paths(path, node).map((p) => `${method} ${p}`));
      }
      ts.forEachChild(node, visit);
    };
    visit(source);
  }
  return found;
}

function paths(path: ts.Expression, call: ts.Node): string[] {
  if (ts.isConditionalExpression(path)) {
    return [...paths(path.whenTrue, call), ...paths(path.whenFalse, call)];
  }
  if (ts.isStringLiteralLike(path)) return [path.text.split('?')[0]];
  if (ts.isTemplateExpression(path)) {
    let text = path.head.text;
    for (const span of path.templateSpans) {
      // `/logout${all ? '?all=true' : ''}` adds a query, not a segment.
      if (text.includes('?') || !text.endsWith('/')) break;
      text += `:id${span.literal.text}`;
    }
    return [text.split('?')[0]];
  }
  if (ts.isCallExpression(path)) {
    // A helper that builds the path: what it returns.
    let returned: ts.Expression | undefined;
    const look = (node: ts.Node): void => {
      if (ts.isFunctionDeclaration(node) && node.name?.text === path.expression.getText()) {
        const last = node.body!.statements.at(-1);
        if (last && ts.isReturnStatement(last)) returned = last.expression;
      }
      ts.forEachChild(node, look);
    };
    look(call.getSourceFile());
    if (returned) return paths(returned, call);
  }
  let owner: ts.Node = call;
  while (!ts.isFunctionDeclaration(owner)) {
    if (!owner.parent) throw new Error(`No function around ${call.getText()}`);
    owner = owner.parent;
  }
  const name = owner.name!.text;
  if (PATH_FROM_CALLER[name]) return PATH_FROM_CALLER[name].map((p) => p.split(' ')[1]);
  let value: ts.Expression | undefined;
  const find = (node: ts.Node): void => {
    if (ts.isVariableDeclaration(node) && node.name.getText() === path.getText()) {
      value = node.initializer;
    }
    ts.forEachChild(node, find);
  };
  find(owner);
  // A constant beside the functions that use it.
  if (!value) find(call.getSourceFile());
  if (!value) throw new Error(`${name}: cannot tell which path it calls`);
  return paths(value, call);
}

describe('apiAction', () => {
  it('has a name for every call that changes something', () => {
    const known = new Set([...Object.keys(API_ACTIONS), ...NOT_REPORTED]);
    const called = new Set(mutations());
    expect(
      [...called].filter((call) => !known.has(call)),
      'Usage analytics does not know these calls. Name each in API_ACTIONS (api-actions.ts), or list it here as not reported.'
    ).toEqual([]);
    expect(
      [...known].filter((call) => !called.has(call)),
      'Nothing makes these calls any more: remove them.'
    ).toEqual([]);
  });

  it('matches a call by its shape and drops the query', () => {
    expect(apiAction('POST', '/songs/42/like')).toBe('song-like');
    expect(apiAction('POST', '/api/enrichment/pause?step=build')).toBe('pipeline-pause');
    expect(apiAction('POST', '/api/playback/state')).toBeNull();
    expect(apiAction('GET', '/api/playlists')).toBeNull();
  });

  it('keeps names short enough for Umami, with room for "-failed"', () => {
    for (const name of Object.values(API_ACTIONS)) expect(name.length).toBeLessThanOrEqual(43);
  });
});
