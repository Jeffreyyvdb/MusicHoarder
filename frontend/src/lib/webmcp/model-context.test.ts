import { describe, expect, it, vi } from 'vitest';
import { findModelContext, registerTools, type ModelContextTool } from './model-context.ts';

function fakeContext() {
  const tools = new Map<string, ModelContextTool>();
  return {
    tools,
    registerTool: vi.fn(async (tool: ModelContextTool, options?: { signal?: AbortSignal }) => {
      if (tools.has(tool.name)) throw new DOMException('taken', 'InvalidStateError');
      tools.set(tool.name, tool);
      options?.signal?.addEventListener('abort', () => tools.delete(tool.name));
    })
  };
}

const tool = (name: string): ModelContextTool => ({
  name,
  description: name,
  execute: async () => ({})
});

describe('findModelContext', () => {
  it('falls back to navigator.modelContext, where earlier Chrome builds put it', () => {
    const onNavigator = fakeContext();
    expect(findModelContext({}, { modelContext: onNavigator })).toBe(onNavigator);
  });

  it('is null in a browser without WebMCP, or with something else under the name', () => {
    expect(findModelContext({}, {})).toBeNull();
    expect(findModelContext({ modelContext: {} }, { modelContext: 1 })).toBeNull();
    expect(findModelContext(undefined, undefined)).toBeNull();
  });
});

describe('registerTools', () => {
  it('skips a tool the browser refuses without dropping the others', async () => {
    const context = fakeContext();
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
    await registerTools(
      context,
      [tool('a'), tool('a'), tool('bad name!'), tool('c')],
      new AbortController().signal
    );
    expect([...context.tools.keys()]).toEqual(['a', 'c']);
    expect(warn).toHaveBeenCalledTimes(2);
    warn.mockRestore();
  });
});
