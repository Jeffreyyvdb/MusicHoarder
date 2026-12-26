import { resolve } from 'node:path';
import { render } from 'svelte/server';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

vi.mock('$app/env', () => ({
  browser: false
}));

vi.mock('$app/navigation', () => ({
  goto: vi.fn()
}));

import type { AccountView } from '#lib/api-client.ts';
import { deviceAccounts } from '#lib/auth/device-accounts.svelte.ts';
import { collectStaticGraph } from '#lib/testing/static-graph.ts';
import AccountSwitcherSection from './AccountSwitcherSection.svelte';

const ACCOUNTS: AccountView[] = [
  {
    userId: 'admin-1',
    email: 'admin@example.com',
    role: 'Admin',
    displayName: 'Alex Admin',
    isActive: true
  },
  {
    userId: 'member-1',
    email: 'member@example.com',
    role: 'Member',
    displayName: 'Morgan Member',
    isActive: false
  }
];

async function seedAccounts(accounts: AccountView[]): Promise<void> {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => new Response(JSON.stringify({ accounts }), { status: 200 }))
  );
  await deviceAccounts.ensureLoaded();
}

async function seedError(): Promise<void> {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => new Response('', { status: 500 }))
  );
  await deviceAccounts.ensureLoaded();
}

describe('AccountSwitcherSection', () => {
  beforeEach(() => {
    deviceAccounts.reset();
  });

  afterEach(() => {
    deviceAccounts.reset();
    vi.unstubAllGlobals();
  });

  it('renders rr-block rows and consistent admin/member subtitles in sheet mode', async () => {
    await seedAccounts(ACCOUNTS);

    const { body } = render(AccountSwitcherSection, {
      props: { announceStatus: true }
    });

    expect(body).toContain('Accounts on this device');
    expect(body).toContain('Alex Admin');
    expect(body).toContain('admin@example.com');
    expect(body).not.toContain('admin@example.com · Admin');
    expect(body).toContain('Morgan Member');
    expect(body).toContain('member@example.com · Member');
    expect(body).toContain('Signed in');
    expect(body).not.toContain('>Active<');
    expect(body).not.toContain('>Switch<');
    expect(body.match(/\brr-block\b/g)).toHaveLength(2);
    expect(body).toContain('Add account');
  });

  it('renders Active/Switch labels, headingLevel, footer, and rr-block in Settings mode', async () => {
    await seedAccounts(ACCOUNTS);

    const { body } = render(AccountSwitcherSection, {
      props: {
        headingLevel: 2,
        footer: 'Sign in to each account once, then switch between them without signing out.',
        errorVariant: 'load-error-state',
        indicatorStyle: 'text'
      }
    });

    expect(body).toContain('<h2');
    expect(body).toContain('Accounts on this device');
    expect(body).toContain(
      'Sign in to each account once, then switch between them without signing out.'
    );
    expect(body).toContain('admin@example.com');
    expect(body).not.toContain('admin@example.com · Admin');
    expect(body).toContain('member@example.com · Member');
    expect(body).toContain('>Active<');
    expect(body).toContain('>Switch<');
    expect(body.match(/\brr-block\b/g)).toHaveLength(2);
  });

  it('renders inline retry row in sheet mode and LoadErrorState in Settings mode on error', async () => {
    await seedError();

    const sheet = render(AccountSwitcherSection, {
      props: { announceStatus: true }
    }).body;
    expect(sheet).toContain('Couldn’t load accounts');
    expect(sheet).toContain('Try again');
    expect(sheet).toContain('role="alert"');

    const settings = render(AccountSwitcherSection, {
      props: {
        headingLevel: 2,
        errorVariant: 'load-error-state',
        indicatorStyle: 'text'
      }
    }).body;
    expect(settings).toContain('Couldn’t load the account list');
    expect(settings).toContain('Try again');
  });

  it('keeps DropdownMenu primitives out of its static import graph', () => {
    const entry = resolve(import.meta.dirname, 'AccountSwitcherSection.svelte');
    const graph = collectStaticGraph(entry).files;
    const dropdownImports = [...graph.keys()].filter((file) => file.includes('dropdown-menu'));
    expect(dropdownImports).toEqual([]);
  });
});
