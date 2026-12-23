import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';

const SRC = join(import.meta.dirname, '..', '..');

function readSrc(relativePath: string): string {
  return readFileSync(join(SRC, relativePath), 'utf8');
}

describe('scroll-padding tokens (WCAG 2.4.11 / Technique C43)', () => {
  it('app.css scopes vertical ScrollArea and data-mh-scrollport scroll-padding to content viewports', () => {
    const css = readSrc('app.css');

    // All vertical ScrollAreas and opted-in [data-mh-scrollport] containers inside [data-mh-content]
    // or [data-mh-back-preview] (including data-mh-no-clearance) clear PageToolbarV2 + optional
    // sticky sub-header + 8px focus buffer at top, and --mh-sticky-bar-pad at bottom.
    expect(css).toMatch(
      /:is\(\[data-mh-content\],\s*\[data-mh-back-preview\]\)\s+:is\(\s*\[data-slot='scroll-area'\]:not\(\[data-orientation='horizontal'\]\)\s+>\s+\.cn-scroll-area-viewport,\s*\[data-mh-scrollport\]\s*\)\s*\{[^}]*scroll-padding-top:\s*calc\(var\(--mh-navbar-h,\s*0px\)\s*\+\s*var\(--mh-subheader-h,\s*0px\)\s*\+\s*8px\);[^}]*scroll-padding-bottom:\s*var\(--mh-sticky-bar-pad,\s*0px\);/
    );

    // Vertical ScrollAreas and [data-mh-scrollport] containers without data-mh-no-clearance also
    // apply --mh-content-pad to padding-bottom and combine it with --mh-sticky-bar-pad for
    // scroll-padding-bottom.
    expect(css).toMatch(
      /:is\(\[data-mh-content\],\s*\[data-mh-back-preview\]\)\s+:is\(\s*\[data-slot='scroll-area'\]:not\(\[data-orientation='horizontal'\],\s*\[data-mh-no-clearance\]\)\s+>\s+\.cn-scroll-area-viewport,\s*\[data-mh-scrollport\]:not\(\[data-mh-no-clearance\]\)\s*\)\s*\{[^}]*padding-bottom:\s*var\(--mh-content-pad,\s*0px\);[^}]*scroll-padding-bottom:\s*calc\(var\(--mh-content-pad,\s*0px\)\s*\+\s*var\(--mh-sticky-bar-pad,\s*0px\)\);/
    );
  });

  it('app.css and PublicPageShell coordinate html scroll-padding-top for sticky LandingNav', () => {
    const shell = readSrc('lib/components/landing/PublicPageShell.svelte');
    expect(shell).toContain('data-mh-public-shell');

    const css = readSrc('app.css');
    expect(css).toMatch(
      /:root:has\(\[data-mh-public-shell\]\)\s*\{\s*scroll-padding-top:\s*calc\(env\(safe-area-inset-top\)\s*\+\s*65px\);/
    );
    expect(css).toMatch(
      /@media\s*\(width\s*>=\s*48rem\)\s*\{\s*:root:has\(\[data-mh-public-shell\]\)\s*\{\s*scroll-padding-top:\s*calc\(env\(safe-area-inset-top\)\s*\+\s*57px\);/
    );
  });

  it('scroll containers with secondary sticky sub-headers define --mh-subheader-h', () => {
    const files = [
      'routes/(app)/directories/+page.svelte',
      'lib/components/v2/HistoryV2.svelte',
      'lib/components/file-browser/TrackList.svelte',
      'lib/components/v2/LibraryArtistsViewV2.svelte',
      'lib/components/v2/inbox/InboxTagReviewV2.svelte',
      'lib/components/v2/SettingsV2.svelte',
      'lib/components/v2/AddTracksSheet.svelte'
    ];
    for (const file of files) {
      expect(readSrc(file), `${file} should set --mh-subheader-h`).toContain('--mh-subheader-h');
    }
  });

  it('InstanceSettingsCard and SettingsV2 publish active sticky save bar height into --mh-sticky-bar-pad', () => {
    const card = readSrc('lib/components/settings/InstanceSettingsCard.svelte');
    expect(card).toContain('data-slot="instance-sticky-save-bar"');
    expect(card).toContain('stickyBarHeight = $bindable(0)');
    expect(card).toContain('bind:this={stickySaveBarEl}');

    const settings = readSrc('lib/components/v2/SettingsV2.svelte');
    expect(settings).toContain('bind:stickyBarHeight={instanceStickyBarHeight}');
    expect(settings).toContain('--mh-sticky-bar-pad');
    expect(settings).toContain('0.75rem + 8px');
    expect(settings).toContain("viewport.style.setProperty('--mh-sticky-bar-pad', '0px')");
  });

  it('ChatsV2, ChatShareTargetV2, and ChatThread participate in the shared scroll-padding contract', () => {
    const chats = readSrc('lib/components/chat/ChatsV2.svelte');
    expect(chats).toContain("import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts'");
    expect(chats).toContain('<ScrollArea class="min-h-0 flex-1"');
    expect(chats).not.toContain('overflow-y-auto pb-(--mh-content-pad)');

    const shareTarget = readSrc('lib/components/chat/ChatShareTargetV2.svelte');
    expect(shareTarget).toContain(
      "import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts'"
    );
    expect(shareTarget).toContain('<ScrollArea class="min-h-0 flex-1"');
    expect(shareTarget).not.toContain('overflow-y-auto pb-(--mh-content-pad)');

    const thread = readSrc('lib/components/chat/ChatThread.svelte');
    expect(thread).toContain('data-mh-scrollport=""');
    expect(thread).toContain('data-mh-no-clearance=""');
    expect(thread).toContain('style:--mh-sticky-bar-pad=');

    const toolbar = readSrc('lib/components/v2/PageToolbarV2.svelte');
    expect(toolbar).toContain('[data-mh-scrollport]');
  });

  it('BottomSheet wires --mh-subheader-h into its ScrollArea viewport and AddTracksSheet measures its sticky header', () => {
    const bottomSheet = readSrc('lib/components/ui/bottom-sheet/bottom-sheet.svelte');
    expect(bottomSheet).toContain('scroll-pt-(--mh-subheader-h,0px)');

    const addTracks = readSrc('lib/components/v2/AddTracksSheet.svelte');
    expect(addTracks).toContain('bind:this={stickyHeaderEl}');
    expect(addTracks).toContain('new ResizeObserver');
    expect(addTracks).toContain('borderBoxSize');
    expect(addTracks).toContain('STICKY_HEADER_FOCUS_BUFFER = 8');
    expect(addTracks).toContain('DEFAULT_STICKY_HEADER_PAD = 72');
    expect(addTracks).toContain('style="--mh-subheader-h: {stickyHeaderPad}px"');
    expect(addTracks).toContain('ro.disconnect()');
  });
});
