import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { parse } from 'svelte/compiler';
import { render } from 'svelte/server';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { WishlistItem } from '#lib/api-client.ts';
import { Button } from '#lib/components/ui/button/index.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

vi.mock('#lib/components/ui/bottom-sheet/index.ts', () => ({
  Root: (renderer: unknown, props?: { children?: (r: unknown) => void }) => {
    props?.children?.(renderer);
  }
}));

const sheetModule = (await import('./WishlistSourcePickerSheet.svelte')) as unknown as {
  default: typeof import('./WishlistSourcePickerSheet.svelte').default;
  WISHLIST_PICKER_SEARCH_CHANNEL: string;
  formatCandidateCountAnnouncement: (count: number) => string;
  announceCandidateSearchResult: (
    count: number,
    options: { aborted: boolean; error: string | null }
  ) => boolean;
};

const WishlistSourcePickerSheet = sheetModule.default;
const {
  WISHLIST_PICKER_SEARCH_CHANNEL,
  formatCandidateCountAnnouncement,
  announceCandidateSearchResult
} = sheetModule;

const SOURCE_PATH = join(import.meta.dirname, 'WishlistSourcePickerSheet.svelte');
const SOURCE = readFileSync(SOURCE_PATH, 'utf8');
const WISHLIST_SRC = readFileSync(join(import.meta.dirname, 'WishlistV2.svelte'), 'utf8');
const AST = parse(SOURCE, { modern: true });

type AstNode = {
  type?: string;
  name?: string;
  attributes?: AstNode[];
  value?: unknown;
  fragment?: AstNode;
  nodes?: AstNode[];
  consequent?: AstNode;
  alternate?: AstNode;
  body?: AstNode;
  expression?: AstNode;
  data?: string;
  start?: number;
  end?: number;
};

function walk(
  node: unknown,
  visit: (n: AstNode, ancestors: AstNode[]) => void,
  ancestors: AstNode[] = []
) {
  if (!node || typeof node !== 'object') return;
  if (Array.isArray(node)) {
    for (const item of node) walk(item, visit, ancestors);
    return;
  }
  const astNode = node as AstNode;
  visit(astNode, ancestors);
  const nextAncestors = [...ancestors, astNode];
  for (const [key, value] of Object.entries(astNode)) {
    if (key === 'metadata' || key === 'parent') continue;
    if (value && typeof value === 'object') {
      walk(value, visit, nextAncestors);
    }
  }
}

function getAttribute(node: AstNode, attrName: string): AstNode | undefined {
  return (node.attributes ?? []).find((a) => a.type === 'Attribute' && a.name === attrName);
}

function getStaticAttrValue(node: AstNode, attrName: string): string | null {
  const attr = getAttribute(node, attrName);
  if (!attr || !Array.isArray(attr.value)) return null;
  if (attr.value.length === 0 || !attr.value.every((p: AstNode) => p?.type === 'Text')) return null;
  return attr.value.map((p: AstNode) => p.data ?? '').join('');
}

function getAttrSource(node: AstNode, attrName: string): string | null {
  const attr = getAttribute(node, attrName);
  if (!attr || attr.start == null || attr.end == null) return null;
  return SOURCE.slice(attr.start, attr.end);
}

function makeWishlistItem(overrides: Partial<WishlistItem> = {}): WishlistItem {
  return {
    id: 7,
    artist: 'Daft Punk',
    title: 'Instant Crush',
    album: 'Random Access Memories',
    status: 'Failed',
    addedAtUtc: '2026-12-20T00:00:00Z',
    lastError: null,
    ...overrides
  } as WishlistItem;
}

beforeEach(() => {
  liveAnnouncer.reset();
});

afterEach(() => {
  vi.restoreAllMocks();
  liveAnnouncer.reset();
});

describe('WishlistSourcePickerSheet semantic candidate list and sibling buttons', () => {
  it('renders a semantic ul/li candidate list without listbox/option roles or row onkeydown', () => {
    const uls: AstNode[] = [];
    const listboxNodes: AstNode[] = [];
    const optionNodes: AstNode[] = [];
    const ariaSelectedNodes: AstNode[] = [];
    const onkeydownNodes: AstNode[] = [];

    walk(AST.fragment, (node) => {
      if (node.type === 'RegularElement' && node.name === 'ul') uls.push(node);
      if (getStaticAttrValue(node, 'role') === 'listbox') listboxNodes.push(node);
      if (getStaticAttrValue(node, 'role') === 'option') optionNodes.push(node);
      if (getAttribute(node, 'aria-selected')) ariaSelectedNodes.push(node);
      if (getAttribute(node, 'onkeydown')) onkeydownNodes.push(node);
    });

    expect(uls).toHaveLength(1);
    expect(getStaticAttrValue(uls[0], 'aria-label')).toBe('Download candidates');
    expect(getAttribute(uls[0], 'role')).toBeUndefined();
    expect(listboxNodes).toHaveLength(0);
    expect(optionNodes).toHaveLength(0);
    expect(ariaSelectedNodes).toHaveLength(0);
    expect(onkeydownNodes).toHaveLength(0);
  });

  it('places the candidate selection button, external link button, and Download Button as non-nested siblings inside li', () => {
    let candidateLi: AstNode | null = null;
    walk(AST.fragment, (node) => {
      if (node.type === 'RegularElement' && node.name === 'li') {
        candidateLi = node;
      }
    });

    expect(candidateLi).not.toBeNull();

    let selectButton: AstNode | null = null;
    let selectButtonAncestors: AstNode[] = [];
    let externalLinkButton: AstNode | null = null;
    let externalLinkAncestors: AstNode[] = [];
    let downloadButton: AstNode | null = null;
    let downloadButtonAncestors: AstNode[] = [];

    walk(candidateLi, (node, ancestors) => {
      if (node.type === 'RegularElement' && node.name === 'button') {
        selectButton = node;
        selectButtonAncestors = ancestors;
      }
      if (node.type === 'Component' && node.name === 'Button') {
        if (getAttribute(node, 'href')) {
          externalLinkButton = node;
          externalLinkAncestors = ancestors;
        } else {
          downloadButton = node;
          downloadButtonAncestors = ancestors;
        }
      }
    });

    expect(selectButton).not.toBeNull();
    expect(externalLinkButton).not.toBeNull();
    expect(downloadButton).not.toBeNull();

    // No interactive control may be nested inside another.
    expect(downloadButtonAncestors).not.toContain(selectButton);
    expect(externalLinkAncestors).not.toContain(selectButton);
    expect(selectButtonAncestors).not.toContain(downloadButton);
    expect(selectButtonAncestors).not.toContain(externalLinkButton);

    // Neither trailing control has any ancestor with an onkeydown handler that could cancel Enter/Space.
    for (const ancestor of [...downloadButtonAncestors, ...externalLinkAncestors]) {
      expect(getAttribute(ancestor, 'onkeydown')).toBeUndefined();
    }

    expect(getStaticAttrValue(selectButton!, 'type')).toBe('button');
    expect(getAttrSource(selectButton!, 'aria-pressed')).toBe('aria-pressed={selected}');
    expect(getAttrSource(downloadButton!, 'busy')).toBe('busy={downloading}');
    expect(getAttrSource(downloadButton!, 'aria-label')).toContain('Download ${candidate.title}');
  });

  it('keeps the Download Button natively activatable via Enter/Space and focusable when busy', () => {
    const idleHtml = render(Button, {
      props: {
        variant: 'default',
        size: 'sm',
        busy: false,
        'aria-label': 'Download Instant Crush'
      }
    }).body;
    expect(idleHtml).toContain('<button');
    expect(idleHtml).toContain('type="button"');
    expect(idleHtml).toContain('aria-label="Download Instant Crush"');
    expect(idleHtml).not.toMatch(/\sdisabled(?:=|\s|>)/);

    const busyHtml = render(Button, {
      props: {
        variant: 'default',
        size: 'sm',
        busy: true,
        disabled: true,
        'aria-label': 'Download Instant Crush'
      }
    }).body;
    expect(busyHtml).toContain('aria-busy="true"');
    expect(busyHtml).toContain('aria-disabled="true"');
    expect(busyHtml).not.toMatch(/\sdisabled(?:=|\s|>)/);
  });
});

describe('WishlistSourcePickerSheet error copy, title wrapping, and external links', () => {
  it('shares describeDownloadError from #lib/download-errors.ts with WishlistV2', () => {
    expect(SOURCE).toContain("import { describeDownloadError } from '#lib/download-errors.ts'");
    expect(WISHLIST_SRC).toContain(
      "import { describeDownloadError } from '#lib/download-errors.ts'"
    );
    expect(WISHLIST_SRC).not.toContain('const DOWNLOAD_ERROR_CLASSES');
  });

  it('renders plain-language error summaries and gates raw details behind an admin Details disclosure', () => {
    expect(SOURCE).toContain('{errorSummary.summary}');
    expect(SOURCE).toContain('{errorSummary.next}');
    expect(SOURCE).toContain('{#if hasAdminDetails}');
    expect(SOURCE).toMatch(/<details\b[\s\S]*?<summary\b[\s\S]*?>\s*Details\b/);
    expect(SOURCE).toMatch(/<details\b[\s\S]*?item\.providerAttempts[\s\S]*?<\/details>/);
    expect(SOURCE).toMatch(/<details\b[\s\S]*?\{item\.lastError\}[\s\S]*?<\/details>/);
  });

  it('wraps candidate titles up to two lines while preserving the full title tooltip', () => {
    const titleBlock = SOURCE.match(
      /<span[\s\S]*?title=\{candidate\.title\}[\s\S]*?>\s*\{candidate\.title\}\s*<\/span>/
    );
    expect(titleBlock).not.toBeNull();
    expect(titleBlock![0]).toContain('line-clamp-2');
    expect(titleBlock![0]).not.toMatch(/\btruncate\b/);
  });

  it('renders a touch-friendly external YouTube link button', () => {
    const linkBlock = SOURCE.match(/<Button[\s\S]*?href=\{candidate\.url\}[\s\S]*?<\/Button>/);
    expect(linkBlock).not.toBeNull();
    const button = linkBlock![0];
    expect(button).toContain('target="_blank"');
    expect(button).toContain('rel="noopener noreferrer"');
    expect(button).toContain('aria-label="Open {candidate.title} on YouTube"');
    expect(button).toContain('pointer-coarse:size-11');
    expect(button).toContain('<ExternalLink');
  });
});

describe('WishlistSourcePickerSheet Search button busy state', () => {
  it('passes busy={searching} and keeps an sr-only Searching label beside the aria-hidden spinner', () => {
    let searchButton: AstNode | null = null;
    walk(AST.fragment, (node) => {
      if (
        node.type === 'Component' &&
        node.name === 'Button' &&
        getStaticAttrValue(node, 'type') === 'submit'
      ) {
        searchButton = node;
      }
    });

    expect(searchButton).not.toBeNull();
    expect(getAttrSource(searchButton!, 'busy')).toBe('busy={searching}');
    expect(getAttrSource(searchButton!, 'disabled')).toBe('disabled={!query.trim()}');

    const snippet = SOURCE.slice(searchButton!.start!, searchButton!.end!);
    expect(snippet).toContain('<Loader2 class="size-4 animate-spin" aria-hidden="true" />');
    expect(snippet).toContain('<span class="sr-only">Searching</span>');
  });

  it('renders the Search submit button and empty status region on initial SSR render', () => {
    const { body } = render(WishlistSourcePickerSheet, {
      props: {
        item: makeWishlistItem(),
        open: true
      }
    });

    expect(body).toContain('type="submit"');
    expect(body).toContain('Search');
    expect(body).toContain('role="status"');
    expect(body).toContain('No matching sources found. Try adjusting the search query above.');
    expect(body).not.toContain('role="listbox"');
    expect(body).not.toContain('role="option"');
  });
});

describe('WishlistSourcePickerSheet live status, alert, and liveAnnouncer announcements', () => {
  it('exposes role="status" with sr-only text on loading, role="alert" on error, and role="status" on empty state', () => {
    const statusNodes: AstNode[] = [];
    const alertNodes: AstNode[] = [];

    walk(AST.fragment, (node) => {
      if (getStaticAttrValue(node, 'role') === 'status') statusNodes.push(node);
      if (getStaticAttrValue(node, 'role') === 'alert') alertNodes.push(node);
    });

    expect(statusNodes).toHaveLength(2);
    const loadingBlock = statusNodes.find((n) => getStaticAttrValue(n, 'aria-busy') === 'true');
    expect(loadingBlock).toBeDefined();
    const loadingSnippet = SOURCE.slice(loadingBlock!.start!, loadingBlock!.end!);
    expect(loadingSnippet).toContain('<span class="sr-only">Searching candidates</span>');
    expect(loadingSnippet).toContain('aria-hidden="true"');

    const emptyBlock = statusNodes.find((n) => n !== loadingBlock);
    expect(emptyBlock).toBeDefined();
    expect(SOURCE.slice(emptyBlock!.start!, emptyBlock!.end!)).toContain(
      'No matching sources found. Try adjusting the search query above.'
    );

    expect(alertNodes).toHaveLength(1);
    expect(SOURCE.slice(alertNodes[0].start!, alertNodes[0].end!)).toContain('{searchError}');
  });

  it('formats candidate count announcements for 0, 1, and multiple results', () => {
    expect(formatCandidateCountAnnouncement(0)).toBe('No matching sources found.');
    expect(formatCandidateCountAnnouncement(1)).toBe('1 download candidate found.');
    expect(formatCandidateCountAnnouncement(5)).toBe('5 download candidates found.');
  });

  it('announces settled candidate counts through liveAnnouncer and suppresses aborted or error results', () => {
    const spy = vi.spyOn(liveAnnouncer, 'announce');

    expect(announceCandidateSearchResult(3, { aborted: false, error: null })).toBe(true);
    expect(spy).toHaveBeenCalledWith('3 download candidates found.', {
      politeness: 'polite',
      channel: WISHLIST_PICKER_SEARCH_CHANNEL
    });
    expect(liveAnnouncer.politeMessage).toBe('3 download candidates found.');

    // Aborted searches (sheet closed or superseded by a new query) must not announce stale counts.
    expect(announceCandidateSearchResult(1, { aborted: true, error: null })).toBe(false);
    expect(spy).toHaveBeenCalledTimes(1);
    expect(liveAnnouncer.politeMessage).toBe('3 download candidates found.');

    // Error responses are announced by the role="alert" banner, not a candidate count.
    expect(announceCandidateSearchResult(0, { aborted: false, error: 'Search failed' })).toBe(
      false
    );
    expect(spy).toHaveBeenCalledTimes(1);
  });
});
