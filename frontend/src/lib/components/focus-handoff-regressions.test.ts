import { readdirSync, readFileSync } from 'node:fs';
import { relative, resolve } from 'node:path';
import { parse } from 'svelte/compiler';
import { describe, expect, it } from 'vitest';

const SRC = resolve(import.meta.dirname, '..', '..');

function readSrc(relativePath: string): string {
  return readFileSync(resolve(SRC, relativePath), 'utf8');
}

const ASYNC_DISABLED_EXPR_RE =
  /\b(?:busy|isBusy|saving|isSaving|loading|isLoading|submitting|isSubmitting|pending|isPending|running|isRunning|cancelling|isCancelling|removing|isRemoving|deleting|isDeleting|revoking|isRevoking|creating|isCreating|testing|isTesting|updating|isUpdating|probing|acquiring|uploading|reenriching|rescanning|capturing|connecting|isConnecting|adding|isAdding|retrying|regenerating|grading|computing)\b/i;

type AstAttr = {
  type?: string;
  name?: string;
  start?: number;
  end?: number;
  value?: unknown;
};

function astContainsSpinner(node: unknown): boolean {
  if (Array.isArray(node)) return node.some(astContainsSpinner);
  if (!node || typeof node !== 'object') return false;
  const record = node as Record<string, unknown>;
  if (record.type === 'Component' && (record.name === 'Loader2' || record.name === 'Spinner')) {
    return true;
  }
  return Object.entries(record).some(
    ([key, value]) => key !== 'metadata' && key !== 'parent' && astContainsSpinner(value)
  );
}

function getAttr(attrs: AstAttr[], name: string): AstAttr | undefined {
  return attrs.find((a) => a.type === 'Attribute' && a.name === name);
}

function attrSource(source: string, attr: AstAttr | undefined): string {
  if (!attr || typeof attr.start !== 'number' || typeof attr.end !== 'number') return '';
  return source.slice(attr.start, attr.end);
}

interface Hit {
  kind: string;
  start: number;
}

function findDisabledAsyncControls(node: unknown, source: string, hits: Hit[] = []): Hit[] {
  if (Array.isArray(node)) {
    for (const child of node) findDisabledAsyncControls(child, source, hits);
    return hits;
  }
  if (!node || typeof node !== 'object') return hits;
  const record = node as Record<string, unknown>;
  const attrs = (record.attributes ?? []) as AstAttr[];
  const disabledAttr = getAttr(attrs, 'disabled');
  const hasDisabled = Boolean(disabledAttr);
  const hasBusy = Boolean(getAttr(attrs, 'busy'));
  const hasOnclick = Boolean(getAttr(attrs, 'onclick'));
  const start = typeof record.start === 'number' ? record.start : 0;

  if (record.type === 'Component' && (record.name === 'Button' || record.name === 'PublicButton')) {
    if (hasDisabled && !hasBusy && astContainsSpinner(record.fragment)) {
      hits.push({ kind: String(record.name), start });
    }
  } else if (record.type === 'RegularElement' && record.name === 'button') {
    if (hasDisabled && astContainsSpinner(record.fragment)) {
      hits.push({ kind: '<button>', start });
    }
  } else if (record.type === 'Component' && record.name === 'AlertDialog.Action') {
    if (
      hasDisabled &&
      !hasBusy &&
      (astContainsSpinner(record.fragment) ||
        ASYNC_DISABLED_EXPR_RE.test(attrSource(source, disabledAttr)))
    ) {
      hits.push({ kind: 'AlertDialog.Action', start });
    }
  } else if (record.type === 'Component' && record.name === 'GroupedList.Row') {
    if (hasDisabled && !hasBusy && hasOnclick) {
      hits.push({ kind: 'GroupedList.Row', start });
    }
  } else if (
    record.type === 'Component' &&
    record.name === 'Input' &&
    hasDisabled &&
    !hasBusy &&
    ASYNC_DISABLED_EXPR_RE.test(attrSource(source, disabledAttr))
  ) {
    hits.push({ kind: 'Input', start });
  }

  for (const [key, value] of Object.entries(record)) {
    if (key === 'metadata' || key === 'parent') continue;
    findDisabledAsyncControls(value, source, hits);
  }
  return hits;
}

describe('focus handoff regressions across async controls', () => {
  it('prevents Button, PublicButton, raw <button>, AlertDialog.Action, GroupedList.Row, and async Input controls from using native disabled without busy', () => {
    const unexpected: string[] = [];
    for (const entry of readdirSync(SRC, { recursive: true })) {
      const rel = String(entry).replaceAll('\\', '/');
      if (!rel.endsWith('.svelte')) continue;
      const source = readSrc(rel);
      if (!source.includes('disabled')) continue;
      const ast = parse(source, { modern: true });
      const hits = findDisabledAsyncControls(ast.fragment, source);
      if (hits.length > 0) {
        const kinds = [...new Set(hits.map((h) => h.kind))].join(', ');
        unexpected.push(`${relative(SRC, resolve(SRC, rel))} (${hits.length}: ${kinds})`);
      }
    }
    expect(
      unexpected,
      'Use `busy={...}` instead of native `disabled` while an async action runs so keyboard focus is preserved'
    ).toEqual([]);
  });
});

describe('filter-removal focus handoff across library views', () => {
  it('wires captureFilterRemovalHandoff for browse chips and Clear in ActiveBrowseFiltersV2 and LibraryAlbumsViewV2', () => {
    const activeBrowseFilters = readSrc('lib/components/v2/ActiveBrowseFiltersV2.svelte');
    const albumsView = readSrc('lib/components/v2/LibraryAlbumsViewV2.svelte');
    const albumsMenu = readSrc('lib/components/v2/LibraryAlbumsMenuV2.svelte');

    expect(albumsMenu).toContain('triggerRef = $bindable<HTMLElement | null>(null)');
    expect(albumsMenu).toContain('<LazyDropdownMenu bind:triggerRef>');

    expect(activeBrowseFilters).toContain(
      "import { captureFilterRemovalHandoff, type FocusTargetCandidate } from '#lib/focus-handoff.ts';"
    );
    expect(activeBrowseFilters).toContain('bind:this={groupEl}');
    expect(activeBrowseFilters).toContain('data-browse-chip={chip.key}');
    expect(activeBrowseFilters).toContain('bind:ref={clearBtn}');
    expect(activeBrowseFilters).toContain('fallbacks: [() => clearBtn, ...focusFallbacks]');
    expect(activeBrowseFilters).toContain('onclick={handleClear}');
    expect(activeBrowseFilters).toContain('void handoff.complete(pending ?? undefined)');

    expect(albumsView).toContain('bind:triggerRef={sortFilterTriggerEl}');
    expect(albumsView).toContain('<ActiveBrowseFiltersV2');
    expect(albumsView).toContain('focusFallbacks={[() => sortFilterTriggerEl]}');
  });

  it('wires captureFilterRemovalHandoff for desktop Clear, browse Clear, and compact chips/Clear in LibraryTracksViewV2', () => {
    const tracksView = readSrc('lib/components/v2/LibraryTracksViewV2.svelte');

    expect(tracksView).toContain(
      "import { captureFilterRemovalHandoff } from '#lib/focus-handoff.ts';"
    );
    expect(tracksView).toContain('<LazyDropdownMenu bind:triggerRef={sortFilterTriggerEl}>');
    expect(tracksView).toContain('bind:ref={desktopClearBtn}');
    expect(tracksView).toContain('onclick={handleDesktopClearFilters}');
    expect(tracksView).toContain('<ActiveBrowseFiltersV2');
    expect(tracksView).toContain(
      'focusFallbacks={[firstVisibleDesktopChip, () => sortFilterTriggerEl]}'
    );
    expect(tracksView).toContain('bind:this={compactFilterGroupEl}');
    expect(tracksView).toContain('data-compact-filter-chip={key}');
    expect(tracksView).toContain('onclick={() => handleCompactRemoveChip(key)}');
    expect(tracksView).toContain('bind:this={compactClearBtn}');
    expect(tracksView).toContain('onclick={handleCompactClearFilters}');
    expect(tracksView).toContain('fallbacks: [firstVisibleDesktopChip, () => sortFilterTriggerEl]');
    expect(tracksView).toContain('fallbacks: [() => compactClearBtn, () => sortFilterTriggerEl]');
    expect(tracksView).toContain('void handoff.complete(pendingChipsReplace)');
  });

  it('wires captureFilterRemovalHandoff for the Clear filter button in YourLibraryV2', () => {
    const yourLibrary = readSrc('lib/components/v2/YourLibraryV2.svelte');

    expect(yourLibrary).toContain(
      "import { captureFilterRemovalHandoff } from '#lib/focus-handoff.ts';"
    );
    expect(yourLibrary).toContain('bind:this={clearFilterBtn}');
    expect(yourLibrary).toContain('onclick={handleClearFilter}');
    expect(yourLibrary).toContain('data-library-filter-pill={pill}');
    expect(yourLibrary).toContain('[data-library-filter-pill="${previousFilter}"]');
    expect(yourLibrary).toContain("querySelector<HTMLElement>('[data-library-filter-pill]')");
    expect(yourLibrary).toContain('void handoff.complete(setFilter(null))');
  });
});
