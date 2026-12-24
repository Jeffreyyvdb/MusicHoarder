import { describe, expect, it } from 'vitest';
import { splitFieldClass } from './field.svelte.ts';

describe('splitFieldClass', () => {
  it('sends placement to the wrapper and everything else to the control', () => {
    expect(splitFieldClass('min-w-0 flex-1 font-mono')).toEqual({
      host: 'min-w-0 flex-1',
      control: 'font-mono'
    });
    expect(splitFieldClass('mt-1 h-8 rounded-xl')).toEqual({
      host: 'mt-1',
      control: 'h-8 rounded-xl'
    });
  });

  it('keeps a variant prefix with its class', () => {
    expect(splitFieldClass('md:w-64 md:rounded-lg max-w-sm')).toEqual({
      host: 'md:w-64 max-w-sm',
      control: 'md:rounded-lg'
    });
  });

  it('does not take display, height or text sizing for placement', () => {
    expect(splitFieldClass('flex h-auto min-h-[50px] text-body md:min-h-0').host).toBe('');
    expect(splitFieldClass(undefined)).toEqual({ host: '', control: '' });
  });
});
