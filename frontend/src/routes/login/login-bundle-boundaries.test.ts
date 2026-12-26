import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { collectStaticGraph } from '#lib/testing/static-graph.ts';

const FRONTEND_ROOT = resolve(import.meta.dirname, '../../..');
const SRC_ROOT = resolve(FRONTEND_ROOT, 'src');
const LOGIN_ENTRY = resolve(SRC_ROOT, 'routes/login/+page.svelte');

/**
 * Modules that must stay out of `/login`'s static import graph so signed-out visitors only
 * download the login UI and minimal auth helpers before hydration.
 */
const FORBIDDEN_STATIC_MODULES = ['src/lib/api-client.ts'];

describe('/login bundle boundaries', () => {
  it('excludes api-client.ts from the static route graph', () => {
    const graph = collectStaticGraph(LOGIN_ENTRY).files;
    // Sanity check: the traversal should reach the standalone auth helpers and WebAuthn client.
    expect(graph.has('src/lib/auth/login-client.ts')).toBe(true);
    expect(graph.has('src/lib/auth/demo-login.ts')).toBe(true);
    expect(graph.has('src/lib/webauthn-client.ts')).toBe(true);

    const violations = FORBIDDEN_STATIC_MODULES.flatMap((mod) => {
      const chain = graph.get(mod);
      return chain ? [`${mod} <- ${chain.join(' -> ')}`] : [];
    });

    expect(violations).toEqual([]);
  });
});
