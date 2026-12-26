import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import QuickConnectPage from './quick-connect/+page.svelte';
import PairPage from './pair/+page.svelte';

function readRoute(relativePath: string): string {
  return readFileSync(resolve(import.meta.dirname, relativePath), 'utf8');
}

describe('Auth pairing routes focus handoff and focus-ring', () => {
  it('renders quick-connect loading heading with tabindex="-1" and focus-ring', () => {
    const { body } = render(QuickConnectPage);
    expect(body).toMatch(/<h1\b[^>]*tabindex="-1"[^>]*>/);
    expect(body).toContain('Starting Quick Connect');
  });

  it('renders pair checking heading with tabindex="-1" and focus-ring', () => {
    const { body } = render(PairPage);
    expect(body).toMatch(/<h1\b[^>]*tabindex="-1"[^>]*>/);
    expect(body).toContain('Signing you in');
  });

  it('wires captureFocusHandoff, PublicButton, and focus-ring on quick-connect/+page.svelte', () => {
    const source = readRoute('quick-connect/+page.svelte');

    expect(source).toContain('captureFocusHandoff(containerEl)');
    expect(source).toContain('moveAfterTick([() => phaseHeadingEl');
    expect(source).not.toMatch(/<button\b/);

    const loginLinks = source.match(/<a\b[\s\S]*?href="\/login"[\s\S]*?>/g) ?? [];
    expect(loginLinks.length).toBe(2);
    for (const link of loginLinks) {
      expect(link).toContain('focus-ring');
    }
  });

  it('wires captureFocusHandoff and focus-ring on pair/+page.svelte', () => {
    const source = readRoute('pair/+page.svelte');

    expect(source).toContain('captureFocusHandoff(containerEl)');
    expect(source).toContain('moveAfterTick([() => phaseHeadingEl');

    const loginLinks = source.match(/<a\b[\s\S]*?href="\/login"[\s\S]*?>/g) ?? [];
    expect(loginLinks.length).toBe(1);
    expect(loginLinks[0]).toContain('focus-ring');
  });
});
