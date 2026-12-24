import { describe, expect, test } from 'bun:test';
import { availableBytes, memoryShortfall, requiredBytes } from './memory.ts';

const GB = 1024 ** 3;

describe('memory check', () => {
  test('reads MemAvailable from /proc/meminfo', () => {
    const meminfo =
      'MemTotal:       16000000 kB\nMemFree:          500000 kB\nMemAvailable:    3145728 kB\n';
    expect(availableBytes(meminfo)).toBe(3 * GB);
  });

  test('refuses below the threshold and says how to go on', () => {
    const needed = requiredBytes('medium', { build: false });
    expect(memoryShortfall('medium', needed, { build: false })).toBeNull();
    const message = memoryShortfall('medium', needed - 1, { build: false });
    expect(message).toContain('medium stack needs about');
    expect(message).toContain('--force');
  });
});
