import { describe, expect, it } from 'vitest';
import {
  pairingCountdownAnnouncement,
  playlistImportPreviewAnnouncement
} from '#lib/announcements.ts';

describe('announcements helpers', () => {
  it('formats playlist import preview announcements for zero, singular, and plural matches', () => {
    expect(playlistImportPreviewAnnouncement(0, 0)).toBe('No tracks matched your library');
    expect(playlistImportPreviewAnnouncement(0, 15)).toBe('No tracks matched your library');
    expect(playlistImportPreviewAnnouncement(-1, 5)).toBe('No tracks matched your library');
    expect(playlistImportPreviewAnnouncement(1, 1)).toBe('1 of 1 track matched your library');
    expect(playlistImportPreviewAnnouncement(1, 15)).toBe('1 of 15 tracks matched your library');
    expect(playlistImportPreviewAnnouncement(12, 15)).toBe('12 of 15 tracks matched your library');
    expect(playlistImportPreviewAnnouncement(1200, 1500)).toBe(
      '1,200 of 1,500 tracks matched your library'
    );
    expect(playlistImportPreviewAnnouncement(5, 3)).toBe('5 of 5 tracks matched your library');
  });

  it('formats pairing QR and Quick Connect countdown milestone announcements', () => {
    expect(pairingCountdownAnnouncement('pairing-qr', 'ready', 300)).toBe(
      'Pairing QR code ready. Valid for 5 minutes.'
    );
    expect(pairingCountdownAnnouncement('pairing-qr', 'ready', 60)).toBe(
      'Pairing QR code ready. Valid for 1 minute.'
    );
    expect(pairingCountdownAnnouncement('pairing-qr', 'ready', 45)).toBe(
      'Pairing QR code ready. Valid for 45 seconds.'
    );
    expect(pairingCountdownAnnouncement('pairing-qr', 'one-minute')).toBe(
      'Pairing QR code expires in 1 minute.'
    );
    expect(pairingCountdownAnnouncement('pairing-qr', 'thirty-seconds')).toBe(
      'Pairing QR code expires in 30 seconds.'
    );
    expect(pairingCountdownAnnouncement('pairing-qr', 'expired')).toBe(
      'This pairing QR code has expired. Generate a new one.'
    );

    expect(pairingCountdownAnnouncement('quick-connect', 'ready', 300)).toBe(
      '6-digit Quick Connect code ready. Valid for 5 minutes.'
    );
    expect(pairingCountdownAnnouncement('quick-connect', 'one-minute')).toBe(
      'Quick Connect code expires in 1 minute.'
    );
    expect(pairingCountdownAnnouncement('quick-connect', 'thirty-seconds')).toBe(
      'Quick Connect code expires in 30 seconds.'
    );
    expect(pairingCountdownAnnouncement('quick-connect', 'expired')).toBe(
      'This 6-digit code has expired. Request a fresh code to try again.'
    );
  });
});
