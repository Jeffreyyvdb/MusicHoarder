import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import MobilePairingCard from '#lib/components/settings/MobilePairingCard.svelte';

const SRC = resolve(import.meta.dirname, '..', '..', '..');

function readSrc(relativePath: string): string {
  return readFileSync(resolve(SRC, relativePath), 'utf8');
}

describe('MobilePairingCard accessibility primitives', () => {
  it('renders Quick Connect input without aria-invalid or aria-describedby initially', () => {
    const { body } = render(MobilePairingCard);
    const inputMatch = body.match(/<input\b[^>]*\bid="quick-connect-code"[^>]*>/);
    expect(inputMatch).not.toBeNull();
    expect(inputMatch![0]).not.toContain('aria-invalid=');
    expect(inputMatch![0]).not.toContain('aria-describedby=');
    expect(body).toContain('Generate pairing QR code');
    expect(body).toContain('Approve code');
    expect(body).toContain('Deny');
  });

  it('uses busy instead of native disabled on pairing async controls and wires FieldRow error + liveAnnouncer + captureFocusHandoff', () => {
    const source = readSrc('lib/components/settings/MobilePairingCard.svelte');

    expect(source).toContain('captureFocusHandoff(generateQrRowRef)');
    expect(source).toContain('handoff.moveAfterTick([() => regenerateQrBtnRef])');
    expect(source).toContain('busy={generating}');
    expect(source).toContain('busy={quickConnectBusy}');
    expect(source).not.toContain('disabled={generating}');
    expect(source).not.toContain('disabled={quickConnectBusy}');

    expect(source).toContain(
      '<FieldRow label="Quick Connect code" for="quick-connect-code" error={quickConnectError}>'
    );
    expect(source).toContain('{#snippet control({ describedBy, invalid })}');
    expect(source).toContain('aria-invalid={invalid}');
    expect(source).toContain('aria-describedby={describedBy}');

    expect(source).toContain("liveAnnouncer.announce('Pairing link copied'");
    expect(source).toContain('liveAnnouncer.announce(errorMessage');
  });
});
