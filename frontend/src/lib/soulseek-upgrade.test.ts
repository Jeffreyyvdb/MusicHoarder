import { afterEach, describe, expect, it, vi } from 'vitest';
import { soulseek, type SongUpgradeView, type SoulseekUpgradeStatus } from '#lib/api-client.ts';
import * as iosLimits from '#lib/native/ios-limits.ts';
import {
  formatUpgradeActiveLabel,
  formatUpgradeTerminalNote,
  probeSoulseekConfigured
} from './soulseek-upgrade.ts';

function makeUpgrade(
  status: SoulseekUpgradeStatus,
  overrides: Partial<SongUpgradeView> = {}
): SongUpgradeView {
  return {
    id: 1,
    status,
    active: false,
    updatedAtUtc: '2026-12-24T00:00:00Z',
    ...overrides
  };
}

afterEach(() => {
  vi.restoreAllMocks();
});

describe('formatUpgradeActiveLabel', () => {
  it('returns null when upgrade is missing or not active', () => {
    expect(formatUpgradeActiveLabel(null)).toBeNull();
    expect(formatUpgradeActiveLabel(undefined)).toBeNull();
    expect(formatUpgradeActiveLabel(makeUpgrade('Queued', { active: false }))).toBeNull();
    expect(formatUpgradeActiveLabel(makeUpgrade('Completed', { active: false }))).toBeNull();
  });

  it.each<[SoulseekUpgradeStatus, string]>([
    ['Queued', 'Queued…'],
    ['Searching', 'Searching…'],
    ['Downloading', 'Downloading…'],
    ['AwaitingIngest', 'Processing…'],
    ['Completed', 'Upgrading…'],
    ['NotFound', 'Upgrading…'],
    ['Failed', 'Upgrading…'],
    ['Cancelled', 'Upgrading…'],
    ['Deferred', 'Upgrading…']
  ])('formats active status %s as %s', (status, expected) => {
    expect(formatUpgradeActiveLabel(makeUpgrade(status, { active: true }))).toBe(expected);
  });
});

describe('formatUpgradeTerminalNote', () => {
  it('returns null when upgrade is missing or still active', () => {
    expect(formatUpgradeTerminalNote(null)).toBeNull();
    expect(formatUpgradeTerminalNote(undefined)).toBeNull();
    expect(formatUpgradeTerminalNote(makeUpgrade('Searching', { active: true }))).toBeNull();
    expect(
      formatUpgradeTerminalNote(makeUpgrade('Failed', { active: true, error: 'boom' }))
    ).toBeNull();
  });

  it('formats Completed without error suffix', () => {
    expect(formatUpgradeTerminalNote(makeUpgrade('Completed'))).toBe('Upgraded to a better copy.');
  });

  it('formats NotFound with and without error detail', () => {
    expect(formatUpgradeTerminalNote(makeUpgrade('NotFound'))).toBe(
      'No better copy found on Soulseek.'
    );
    expect(formatUpgradeTerminalNote(makeUpgrade('NotFound', { error: '' }))).toBe(
      'No better copy found on Soulseek.'
    );
    expect(
      formatUpgradeTerminalNote(makeUpgrade('NotFound', { error: 'Only 128 kbps MP3 available' }))
    ).toBe('No better copy found — Only 128 kbps MP3 available');
  });

  it('formats Failed with and without error detail', () => {
    expect(formatUpgradeTerminalNote(makeUpgrade('Failed'))).toBe('Upgrade failed.');
    expect(formatUpgradeTerminalNote(makeUpgrade('Failed', { error: '' }))).toBe('Upgrade failed.');
    expect(formatUpgradeTerminalNote(makeUpgrade('Failed', { error: 'Download timed out' }))).toBe(
      'Upgrade failed — Download timed out'
    );
  });

  it('formats Deferred with and without error detail', () => {
    expect(formatUpgradeTerminalNote(makeUpgrade('Deferred'))).toBe(
      'Provider was unavailable. Will retry automatically.'
    );
    expect(formatUpgradeTerminalNote(makeUpgrade('Deferred', { error: '' }))).toBe(
      'Provider was unavailable. Will retry automatically.'
    );
    expect(formatUpgradeTerminalNote(makeUpgrade('Deferred', { error: 'slskd offline' }))).toBe(
      'Provider was unavailable — slskd offline. Will retry automatically.'
    );
  });

  it.each<SoulseekUpgradeStatus>([
    'Queued',
    'Searching',
    'Downloading',
    'AwaitingIngest',
    'Cancelled'
  ])('returns null for non-terminal or cancelled status %s', (status) => {
    expect(formatUpgradeTerminalNote(makeUpgrade(status, { active: false }))).toBeNull();
  });
});

describe('probeSoulseekConfigured', () => {
  it('does not probe when user is not the owner', () => {
    const getStatusSpy = vi.spyOn(soulseek, 'getStatus');
    vi.spyOn(iosLimits, 'offersMusicSources').mockReturnValue(true);
    const onResult = vi.fn();

    const cancel = probeSoulseekConfigured(false, onResult);
    cancel();

    expect(getStatusSpy).not.toHaveBeenCalled();
    expect(onResult).not.toHaveBeenCalled();
  });

  it('does not probe when offersMusicSources returns false', () => {
    const getStatusSpy = vi.spyOn(soulseek, 'getStatus');
    vi.spyOn(iosLimits, 'offersMusicSources').mockReturnValue(false);
    const onResult = vi.fn();

    const cancel = probeSoulseekConfigured(true, onResult);
    cancel();

    expect(getStatusSpy).not.toHaveBeenCalled();
    expect(onResult).not.toHaveBeenCalled();
  });

  it('invokes onResult with status.configured when owner and music sources are offered', async () => {
    vi.spyOn(iosLimits, 'offersMusicSources').mockReturnValue(true);
    const getStatusSpy = vi
      .spyOn(soulseek, 'getStatus')
      .mockResolvedValueOnce({ configured: true, connected: true });
    const onResult = vi.fn();

    probeSoulseekConfigured(true, onResult);
    await vi.waitFor(() => {
      expect(onResult).toHaveBeenCalledExactlyOnceWith(true);
    });
    expect(getStatusSpy).toHaveBeenCalledOnce();
  });

  it('ignores late resolution after cleanup cancels the probe', async () => {
    vi.spyOn(iosLimits, 'offersMusicSources').mockReturnValue(true);
    const deferred = Promise.withResolvers<{ configured: boolean; connected: boolean }>();
    vi.spyOn(soulseek, 'getStatus').mockReturnValueOnce(deferred.promise);
    const onResult = vi.fn();

    const cancel = probeSoulseekConfigured(true, onResult);
    cancel();
    deferred.resolve({ configured: true, connected: true });
    await Promise.resolve();
    await Promise.resolve();

    expect(onResult).not.toHaveBeenCalled();
  });

  it('swallows status probe errors without calling onResult', async () => {
    vi.spyOn(iosLimits, 'offersMusicSources').mockReturnValue(true);
    vi.spyOn(soulseek, 'getStatus').mockRejectedValueOnce(new Error('403 Forbidden'));
    const onResult = vi.fn();

    probeSoulseekConfigured(true, onResult);
    await Promise.resolve();
    await Promise.resolve();

    expect(onResult).not.toHaveBeenCalled();
  });
});
