import { afterEach, describe, expect, it, vi } from 'vitest';
import type { SessionUser } from '#lib/auth/session-types.ts';
import type { ModelContextTool } from './model-context.ts';

vi.mock('$app/env', () => ({
  browser: false
}));
vi.mock('$app/navigation', () => ({
  goto: vi.fn(async () => {})
}));

// Loaded once at collection: the module pulls in the stores and the API client, and a cold load of
// that graph on a busy CI runner can take longer than one test's timeout. With shuffled test order,
// importing it inside a test made whichever test ran first time out.
const { installWebMcp, toolsFor } = await import('./install.ts');

const adminUser: SessionUser = {
  id: 'u-admin',
  email: 'admin@example.com',
  role: 'Admin',
  displayName: 'Admin',
  isAdmin: true,
  capabilities: ['DownloadMusic', 'TrackListening', 'ManageOwnShares', 'Administer']
};

const demoUser: SessionUser = {
  id: 'u-demo',
  email: 'demo@example.com',
  role: 'Demo',
  displayName: 'Demo',
  isAdmin: false,
  capabilities: []
};

const memberUser: SessionUser = {
  id: 'u-member',
  email: 'member@example.com',
  role: 'Member',
  displayName: 'Member',
  isAdmin: false,
  capabilities: ['TrackListening']
};

function fakeContext() {
  const tools = new Map<string, ModelContextTool>();
  return {
    tools,
    registerTool: vi.fn(async (tool: ModelContextTool, options?: { signal?: AbortSignal }) => {
      tools.set(tool.name, tool);
      options?.signal?.addEventListener('abort', () => tools.delete(tool.name));
    })
  };
}

describe('webmcp install', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('gives members listen tools only without loading inbox tools', async () => {
    const tools = await toolsFor(memberUser);
    const names = tools.map((t) => t.name);
    expect(names).toContain('search_library');
    expect(names.some((name) => name.includes('inbox') || name.includes('review'))).toBe(false);
  });

  it('loads inbox tools for an admin only', async () => {
    const adminNames = (await toolsFor(adminUser)).map((t) => t.name);
    expect(adminNames).toContain('get_inbox_summary');
    expect(adminNames).toContain('decide_tag_review');
    for (const user of [demoUser, memberUser]) {
      expect((await toolsFor(user)).map((t) => t.name)).not.toContain('get_inbox_summary');
    }
  });

  it('does nothing when the browser has no WebMCP context or there is no user', async () => {
    vi.stubGlobal('document', {});
    vi.stubGlobal('navigator', {});
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
    const noContext = installWebMcp(memberUser);

    const context = fakeContext();
    vi.stubGlobal('document', { modelContext: context });
    const noUser = installWebMcp(null);
    await new Promise((resolve) => setTimeout(resolve, 20));

    expect(context.registerTool).not.toHaveBeenCalled();
    expect(warn).not.toHaveBeenCalled();
    noContext();
    noUser();
    warn.mockRestore();
  });

  it('cancels registration cleanly if cleanup runs while dynamic tool loading is in flight', async () => {
    const context = fakeContext();
    vi.stubGlobal('document', { modelContext: context });

    const cleanup = installWebMcp(adminUser);
    // Abort immediately before toolsFor() / dynamic import('./admin-tools.ts') resolves.
    cleanup();
    await new Promise((resolve) => setTimeout(resolve, 20));

    expect(context.registerTool).not.toHaveBeenCalled();
    expect(context.tools.size).toBe(0);
  });

  it('registers tools and unregisters them when cleanup runs after loading', async () => {
    const context = fakeContext();
    vi.stubGlobal('document', { modelContext: context });

    const cleanup = installWebMcp(memberUser);
    await vi.waitFor(() => {
      expect(context.tools.size).toBeGreaterThan(0);
    });
    expect(context.tools.has('search_library')).toBe(true);

    cleanup();
    expect(context.tools.size).toBe(0);
  });
});
