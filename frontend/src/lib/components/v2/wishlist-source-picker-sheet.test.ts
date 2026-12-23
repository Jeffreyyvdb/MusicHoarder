import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';

const HERE = dirname(fileURLToPath(import.meta.url));
const PICKER_SRC = readFileSync(resolve(HERE, 'WishlistSourcePickerSheet.svelte'), 'utf8');
const WISHLIST_SRC = readFileSync(resolve(HERE, 'WishlistV2.svelte'), 'utf8');

describe('WishlistSourcePickerSheet', () => {
  it('shares describeDownloadError from #lib/download-errors.ts with WishlistV2', () => {
    expect(PICKER_SRC).toContain("import { describeDownloadError } from '#lib/download-errors.ts'");
    expect(WISHLIST_SRC).toContain(
      "import { describeDownloadError } from '#lib/download-errors.ts'"
    );
    expect(WISHLIST_SRC).not.toContain('const DOWNLOAD_ERROR_CLASSES');
  });

  it('renders plain-language error summaries and gates raw details behind an admin Details disclosure', () => {
    expect(PICKER_SRC).toContain('{errorSummary.summary}');
    expect(PICKER_SRC).toContain('{errorSummary.next}');
    expect(PICKER_SRC).toContain('{#if hasAdminDetails}');
    expect(PICKER_SRC).toMatch(/<details\b[\s\S]*?<summary\b[\s\S]*?>\s*Details\b/);
    expect(PICKER_SRC).toMatch(/<details\b[\s\S]*?item\.providerAttempts[\s\S]*?<\/details>/);
    expect(PICKER_SRC).toMatch(/<details\b[\s\S]*?\{item\.lastError\}[\s\S]*?<\/details>/);
  });

  it('wraps candidate titles up to two lines while preserving the full title tooltip', () => {
    const titleBlock = PICKER_SRC.match(
      /<div[\s\S]*?title=\{candidate\.title\}[\s\S]*?>\s*\{candidate\.title\}\s*<\/div>/
    );
    expect(titleBlock).not.toBeNull();
    expect(titleBlock![0]).toContain('line-clamp-2');
    expect(titleBlock![0]).not.toMatch(/\btruncate\b/);
  });

  it('renders a touch-friendly external YouTube link button that stops propagation', () => {
    const linkBlock = PICKER_SRC.match(/<Button[\s\S]*?href=\{candidate\.url\}[\s\S]*?<\/Button>/);
    expect(linkBlock).not.toBeNull();
    const button = linkBlock![0];
    expect(button).toContain('target="_blank"');
    expect(button).toContain('rel="noopener noreferrer"');
    expect(button).toContain('aria-label="Open {candidate.title} on YouTube"');
    expect(button).toContain('pointer-coarse:size-11');
    expect(button).toContain('onclick={(e) => e.stopPropagation()}');
    expect(button).toContain('onkeydown={(e) => e.stopPropagation()}');
    expect(button).toContain('<ExternalLink');
  });

  it('preserves keyboard interaction for nested controls inside role="option"', () => {
    expect(PICKER_SRC).toContain('if (e.target !== e.currentTarget) return;');
  });
});
