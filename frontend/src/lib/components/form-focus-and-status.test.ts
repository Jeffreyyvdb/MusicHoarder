import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';

const COMPONENTS = join(import.meta.dirname);

function readComponent(relativePath: string): string {
  return readFileSync(join(COMPONENTS, relativePath), 'utf8');
}

describe('modal sheet forms and chat composer accessibility contracts', () => {
  it('AddFromUrlDialog links error status alerts to urlInput and import-title via aria-invalid and aria-describedby', () => {
    const source = readComponent('v2/AddFromUrlDialog.svelte');

    expect(source).toContain("field: 'url' | 'title' | null");
    expect(source).toContain('id={errorId} role="alert"');
    expect(source).toContain("aria-invalid={error?.field === 'url' || undefined}");
    expect(source).toContain("aria-describedby={error?.field === 'url' ? errorId : undefined}");
    expect(source).toContain("aria-invalid={error?.field === 'title' || undefined}");
    expect(source).toContain("aria-describedby={error?.field === 'title' ? errorId : undefined}");
  });

  it('PlaylistNameSheet wires footerId, alert footerRole, aria-invalid, and aria-describedby', () => {
    const source = readComponent('v2/PlaylistNameSheet.svelte');

    expect(source).toContain('footerId={error ? errorId : undefined}');
    expect(source).toContain("footerRole={error ? 'alert' : undefined}");
    expect(source).toContain('aria-invalid={Boolean(error)}');
    expect(source).toContain('aria-describedby={error ? errorId : undefined}');
  });

  it('AddToPlaylistSheet exposes live region roles for loading and error states and keeps input inside GroupedList.Row', () => {
    const source = readComponent('v2/AddToPlaylistSheet.svelte');

    expect(source).toContain('<GroupedList.Row>');
    expect(source).toContain('role="status"');
    expect(source).toContain('<LoadErrorState');
  });

  it('ReportDownloadSheet links the note textarea to its section footer via footerId and aria-describedby', () => {
    const source = readComponent('v2/ReportDownloadSheet.svelte');

    expect(source).toContain('footerId={noteHintId}');
    expect(source).toContain('aria-describedby={noteHintId}');
  });

  it('ReportDownloadSheet wires radioGroup keyboard handling, roving tabindex, and busy disabling without display:contents', () => {
    const source = readComponent('v2/ReportDownloadSheet.svelte');

    expect(source).toContain("from '#lib/components/review/radio-group.ts'");
    expect(source).toContain('role="radiogroup"');
    expect(source).toContain('use:radioGroup');
    expect(source).toContain('tabindex={radioTabIndex(index, selectedIndex)}');
    expect(source).toContain('disabled={busy}');
    expect(source).not.toMatch(/role="radiogroup"[^>]*class="contents"/);
  });

  it('ChatThread uses ChatComposerField and gives the compact glass form a focus-visible ring', () => {
    const source = readComponent('chat/ChatThread.svelte');

    expect(source).toContain('<ChatComposerField');
    expect(source).toContain("surface={compact ? 'glass' : 'pill'}");
    expect(source).toContain('has-[textarea:focus-visible]:ring-ring');
    expect(source).toContain('has-[textarea:focus-visible]:ring-2');
    expect(source).not.toContain('<textarea');
  });

  it('ChatShareTargetV2 and SendToSheet place ChatComposerField with surface="grouped" inside GroupedList.Row', () => {
    for (const file of ['chat/ChatShareTargetV2.svelte', 'chat/SendToSheet.svelte']) {
      const source = readComponent(file);
      expect(source).toContain('<ChatComposerField');
      expect(source).toContain('surface="grouped"');
      expect(source).toContain('<GroupedList.Row>');
      expect(source).not.toContain('<textarea');
    }
  });
});
