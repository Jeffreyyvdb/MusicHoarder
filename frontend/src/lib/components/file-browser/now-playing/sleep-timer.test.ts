import { describe, expect, it } from 'vitest';
import { formatSleepTimerRemaining, formatSleepTimerStatus } from './sleep-timer.ts';

describe('sleep-timer helpers', () => {
  it('formats remaining seconds as M:SS or H:MM:SS', () => {
    expect(formatSleepTimerRemaining(0)).toBe('0:00');
    expect(formatSleepTimerRemaining(-10)).toBe('0:00');
    expect(formatSleepTimerRemaining(45)).toBe('0:45');
    expect(formatSleepTimerRemaining(900)).toBe('15:00');
    expect(formatSleepTimerRemaining(3600)).toBe('1:00:00');
    expect(formatSleepTimerRemaining(3665)).toBe('1:01:05');
  });

  it('formats active status label for each mode', () => {
    expect(formatSleepTimerStatus('off', 300)).toBeNull();
    expect(formatSleepTimerStatus('end_of_track', 0)).toBe('End of track');
    expect(formatSleepTimerStatus('duration', 899)).toBe('14:59');
  });
});
