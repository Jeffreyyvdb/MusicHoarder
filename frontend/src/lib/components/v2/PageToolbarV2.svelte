<script module lang="ts">
  // The last height measured for each layout (compact / md+, which is what changes it — the
  // chip band on md+). A page is a fresh mount of this component, so without this the bar's
  // height is unknown until the ResizeObserver below says so, a frame after the new page has
  // already been styled and laid out once at the old (or unset) value. Seeding this guess is
  // what lets the first pass get it right instead of needing a second one.
  let lastNavbarH: { compact: number | null; desktop: number | null } = {
    compact: null,
    desktop: null
  };
</script>

<script lang="ts">
  import { tick, type Component, type Snippet } from 'svelte';
  import { page } from '$app/state';
  import { ChevronLeft, Ellipsis } from '@lucide/svelte';
  import { isNewBuildLive } from '#lib/app-update.ts';
  import { toastLoadFailure } from '#lib/load-failure-toast.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { SegmentedControl } from '#lib/components/ui/segmented-control/index.ts';
  import SectionTabsV2 from '#lib/components/v2/SectionTabsV2.svelte';
  import AccountButton from '#lib/components/v2/AccountButton.svelte';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { isTabRoot, surfaceFor, type NavBack } from '#lib/nav.ts';
  import { tabMemory } from '#lib/stores/tab-memory.svelte.ts';
  import { navBack } from '#lib/stores/nav-back.svelte.ts';
  import { cn } from '#lib/utils.ts';

  // The page's navigation bar — the one page-header idiom, now shaped like UIKit's.
  //
  // Compact (below md) it is an iOS navigation bar with a large title:
  //   1. a sticky 44pt bar (with 4px of air under the status bar): a glass Back circle, an
  //      inline title that fades in once the large title has scrolled under the bar, and the
  //      trailing items (actions + More in one glass capsule, then the account avatar on a tab
  //      root). The bar itself has no background — a scroll-edge band fades in behind it when
  //      collapsed, the iOS 26 look.
  //   2. the large title + subtitle (the `meta`, which phones never used to see), then
  //   3. search, the segmented tabs and the chip bands.
  // 2 and 3 scroll away with the content, on the compositor: no scroll listeners, no height
  // animation. That only works from INSIDE the scroller, so this component renders several
  // top-level nodes (no wrapper) and pages place it as the first child of their primary scroll
  // container — the sticky bar sticks to that scroller's top. Rendered outside a scroller (the
  // old placement) it still looks right: the title just never scrolls away, so it never
  // collapses.
  //
  // md+ it stays a macOS-style toolbar: one h-12 row (title + meta · tabs · search, actions,
  // More) over a hairline, the chip bands in a strip beneath it, all sticky together. No large
  // title and no avatar there (the desktop top bar carries the account button), and Back only
  // when a page passes it: a desktop window has the sidebar and the browser's own Back.
  //
  // Two rules from the old bar survive at every width: the bar row is a fixed height (a
  // padding-derived bar silently grows the first time a child is taller than expected), and chip
  // bands scroll sideways rather than wrap.
  type Tab = { id: string; label: string; count?: number | string | null };

  type BaseProps = {
    /** Ignored — decorative page glyphs are gone. Kept so existing call sites compile. */
    icon?: Component;
    /** The page name. Short — this is a label, not a sentence. */
    title: string;
    /**
     * Muted one-liner: counts, totals, status. Never prose. The subtitle on a phone. `null` means
     * the page has one that is still loading: the phone keeps its line, so the page under the
     * title does not drop when it arrives. Leave it `undefined` only on a page that never has one.
     */
    meta?: string | null;
    /**
     * Width the meta appears at on the desktop bar. Use 'lg' whenever the bar also carries a
     * search field, or the meta starves it on a laptop. A long meta never squeezes the title (it
     * truncates first), so that alone is not a reason. Phones always show it (as the subtitle).
     */
    metaFrom?: 'sm' | 'lg';
    /**
     * Second-level tabs (Spotify views, Settings sections) — not routes. Up to five render as
     * a segmented control; more fall back to the scrolling SectionTabsV2 strip; one renders
     * nothing.
     */
    tabs?: Tab[];
    activeTab?: string;
    onselectTab?: (id: string) => void;
    /**
     * Prefix for deterministic tab and tabpanel IDs. Forwarded to `SegmentedControl` and
     * `SectionTabsV2` so the page can pair its content container with `tabpanelProps`.
     */
    tabIdPrefix?: string;
    /** Toggles (FilterChips). A sideways-scrolling band under the title / under the bar. */
    filters?: Snippet;
    /**
     * The page's primary chip set, in its own sideways-scrolling band. Pass `undefined` on views
     * with no filters rather than an empty snippet.
     */
    filterRow?: Snippet;
    /**
     * Bar buttons. On a phone they sit in one glass capsule and are normalised to 44pt icon
     * items, so pass at most two, icon-only (`<Button variant="ghost" size="icon"
     * aria-label="…">`), with anything else in `more`. The desktop bar renders them as given.
     */
    actions?: Snippet;
    /**
     * Where Back goes. Omitted: on a phone, the tab stack's previous page (else the page's
     * hierarchical parent); none on desktop. `null` suppresses it. An object overrides it at
     * every width.
     */
    back?: NavBack | null;
    /** DropdownMenu items for a trailing More (…) pull-down. The bar renders the trigger. */
    more?: Snippet;
    /** Show the phone's large title (default). Off: the inline title shows at rest. */
    largeTitle?: boolean;
    /**
     * With `largeTitle={false}`: the page's own title element (a pushed detail's hero heading)
     * stands in for the large title. The inline title and the scroll edge stay hidden while it
     * is on screen and fade in once it has scrolled under the bar — Apple Music's album page, so
     * the name is not shown twice at rest. Pass the bound element; `null` until it mounts is fine.
     */
    collapseAfter?: HTMLElement | null;
    /**
     * Spoken before the title, never shown: what a terse title is a position in. A pushed Inbox
     * detail titled "5 of 10" passes "Tag review", so VoiceOver announces "Tag review, 5 of 10".
     * A subtitle that only repeats it is then hidden from VoiceOver.
     */
    titleLabel?: string;
    /**
     * The page sits on the grouped background (#F2F2F7 in light), which the scroll edge and the
     * desktop bar must match. Defaults to the page's own surface (`surfaceFor`).
     */
    grouped?: boolean;
    /** Heading element level for the toolbar title. Defaults to `'h1'`. */
    headingTag?: 'h1' | 'h2' | 'h3';
  };

  /**
   * How much of a list a search or filter leaves. While `shown` differs from `total` the subtitle
   * reads "<shown> of <total>", then `detail` (what `meta` says besides its count), in place of
   * `meta`; it shows from md even when `metaFrom` is lg.
   */
  type Matches = { shown: number; total: number; detail?: string };

  /**
   * A page with a search field says how much of its list the search leaves, so the state is never
   * lost when the field scrolls away: a `search` always comes with `matches`.
   */
  type SearchProps =
    | { search?: undefined; matches?: Matches }
    | {
        /** A search field (usually `SearchField`): under the large title on a phone, trailing on md+. */
        search: Snippet;
        matches: Matches;
      };

  type Props = BaseProps & SearchProps;

  const {
    title,
    meta,
    metaFrom = 'sm',
    tabs,
    activeTab,
    onselectTab,
    tabIdPrefix,
    filters,
    filterRow,
    actions,
    back,
    more,
    search,
    matches,
    largeTitle = true,
    collapseAfter,
    titleLabel,
    grouped,
    headingTag = 'h1'
  }: Props = $props();

  const matchCount = $derived(
    matches && matches.shown !== matches.total
      ? `${matches.shown.toLocaleString()} of ${matches.total.toLocaleString()}`
      : null
  );
  const shownMeta = $derived(
    matchCount ? [matchCount, matches?.detail].filter(Boolean).join(' · ') : meta
  );

  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);
  const user = $derived(page.data.user);

  const onGrouped = $derived(grouped ?? surfaceFor(page.url, compact) === 'grouped');
  const pageBg = $derived(onGrouped ? 'var(--background-grouped)' : 'var(--background)');

  // Back: an explicit target wins at every width and `null` switches it off. Otherwise a phone
  // goes where the tab's stack says (the page you actually came from, else the hierarchical
  // parent); a desktop bar shows none.
  const backTarget = $derived<NavBack | null>(
    back !== undefined ? back : compact ? tabMemory.backTarget(page.url, user) : null
  );

  // The installed app's edge swipe runs exactly what the button would. Published only while
  // there is somewhere to go, so a bar without Back never clears another bar's action.
  $effect(() => {
    const target = backTarget;
    if (!target) return;
    return navBack.set(() => tabMemory.goBack(target), target.href);
  });

  function goBack(event: MouseEvent, target: NavBack) {
    // Let modified clicks (new tab / window) through to the link.
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) {
      return;
    }
    event.preventDefault();
    void tabMemory.goBack(target);
  }

  // A tab root carries the account avatar; members reach Settings, account switching and Sign
  // out only through it, so it must be on every root.
  const showAccount = $derived(isTabRoot(page.url, user));

  const tabCount = $derived(tabs?.length ?? 0);
  // Desktop bar: tabs in a centred middle column (see the bar markup).
  const centredTabs = $derived(Boolean(tabs) && tabCount > 1);
  const segmentItems = $derived(
    (tabs ?? []).map((t) => ({ value: t.id, label: t.label, count: t.count ?? undefined }))
  );

  // ── collapse ────────────────────────────────────────────────────────────────
  // ONE IntersectionObserver on the large title, rooted at the scroller the bar sticks in, with
  // the bar's height taken off the top: the moment the title has slid entirely under the bar,
  // the bar is "collapsed" — inline title and scroll edge fade in. Without a large title a 1px
  // sentinel under the bar stands in for it, so the scroll edge still appears as soon as content
  // passes under the bar. Outside a scroller there is nothing to observe against, and the bar
  // simply stays expanded.
  let navbarEl = $state<HTMLElement | null>(null);
  let titleEl = $state<HTMLElement | null>(null);
  let collapsed = $state(false);

  // A bits-ui ScrollArea viewport only turns `overflow-y: scroll` on once its scrollbar has
  // mounted, which is after this bar's effects run, so it is recognised by its attribute too.
  //
  // This asks for computed style, and the first such question after a page mounts makes the
  // browser style the whole new page on the spot. Only call it inside an animation frame, where
  // that pass is about to happen anyway.
  function scrollParentOf(el: HTMLElement): HTMLElement | null {
    for (let p = el.parentElement; p && p !== document.body; p = p.parentElement) {
      if (p.hasAttribute('data-scroll-area-viewport') || p.hasAttribute('data-mh-scrollport')) {
        return p;
      }
      const { overflowY } = getComputedStyle(p);
      if (overflowY === 'auto' || overflowY === 'scroll' || overflowY === 'overlay') return p;
    }
    return null;
  }

  /** The ScrollArea viewport or opted-in scrollport around `el`, found by attribute alone: no style is asked for. */
  function viewportAround(el: HTMLElement): HTMLElement | null {
    return (
      el.parentElement?.closest<HTMLElement>('[data-scroll-area-viewport], [data-mh-scrollport]') ??
      null
    );
  }

  // Passed at all (even while still null) means the page's heading, not the sentinel, decides.
  const followsPageHeading = $derived(!largeTitle && collapseAfter !== undefined);

  $effect(() => {
    const bar = navbarEl;
    const heading = followsPageHeading ? collapseAfter : titleEl;
    if (!compact || !bar || !heading) {
      collapsed = false;
      return;
    }
    let io: IntersectionObserver | null = null;
    // A frame late: a page's own scroller can finish styling itself after this effect (see
    // above), and the bar's height is only final once it has laid out.
    const frame = requestAnimationFrame(() => {
      const root = scrollParentOf(bar);
      if (!root) return;
      io = new IntersectionObserver(
        (entries) => {
          const entry = entries[entries.length - 1];
          // Collapsed only when the title left through the TOP (under the bar), never because
          // a tall page pushed it below the fold.
          const top = entry.rootBounds?.top ?? 0;
          collapsed = !entry.isIntersecting && entry.boundingClientRect.top < top;
        },
        { root, rootMargin: `-${bar.offsetHeight}px 0px 0px 0px`, threshold: 0 }
      );
      io.observe(heading);
    });
    return () => {
      cancelAnimationFrame(frame);
      io?.disconnect();
      collapsed = false;
    };
  });

  // ── --mh-navbar-h ───────────────────────────────────────────────────────────
  // A sticky sub-header further down the same scroller (a list's column header, a filter strip)
  // has to stick below the bar, not slide behind it. Publish the bar's live height on the
  // scroller so it can use `top: var(--mh-navbar-h, 0px)` — 48px on a phone, the bar plus its
  // chip bands on desktop.
  //
  // A custom property inherits, so writing it invalidates the style of every descendant and then
  // their layout — and the ResizeObserver was the only thing that ever wrote it, first firing
  // after the new page had already been styled and laid out once: a second full pass over the
  // whole page, every navigation. Seeding the value measured last time for this layout before
  // that first pass avoids it on every page but the first (or a genuine change — Dynamic Type,
  // a resize, a different chip band — which the observer still corrects, same as before); the
  // observer skipping its own write when the measured height already matches avoids it even
  // then.
  //
  // The seed has to be written before anything asks the new page for style or layout, so it goes
  // on the ScrollArea viewport around the bar, which an attribute identifies without such a
  // question; a page with a hand-rolled scroller is not seeded and behaves as it always did. The
  // exact lookup follows inside the frame, and moves the value if the scroller turns out to be a
  // nearer element.
  $effect(() => {
    const bar = navbarEl;
    if (!bar) return;
    const layout = compact ? 'compact' : 'desktop';
    const seeded = viewportAround(bar);
    const seed = lastNavbarH[layout];
    if (seeded && seed != null) seeded.style.setProperty('--mh-navbar-h', `${seed}px`);
    let root: HTMLElement | null = null;
    let ro: ResizeObserver | null = null;
    const frame = requestAnimationFrame(() => {
      root = scrollParentOf(bar);
      if (seeded && seeded !== root) seeded.style.removeProperty('--mh-navbar-h');
      if (!root) return;
      const target = root;
      ro = new ResizeObserver(([entry]) => {
        // The entry's box, not offsetHeight: an earlier observer's callback in the same frame may
        // have changed the page, and reading layout here would lay it out again on the spot.
        const h = Math.round(entry.borderBoxSize[0].blockSize);
        lastNavbarH[layout] = h;
        if (target.style.getPropertyValue('--mh-navbar-h') === `${h}px`) return;
        target.style.setProperty('--mh-navbar-h', `${h}px`);
      });
      ro.observe(bar);
    });
    return () => {
      cancelAnimationFrame(frame);
      ro?.disconnect();
      root?.style.removeProperty('--mh-navbar-h');
      if (seeded !== root) seeded?.style.removeProperty('--mh-navbar-h');
    };
  });

  // ── trailing items (compact) ────────────────────────────────────────────────
  // Actions and More share one glass capsule. A page whose actions are all hidden at this width
  // (labels and inputs that only show from sm) would leave an empty glass sliver, so the capsule
  // only takes its material while something in it has a box. Measured by the observer alone: its
  // first callback comes after layout and before the first paint (the capsule is 44px tall, so
  // never the 0×0 an observer stays silent about), and a synchronous read here would make the
  // browser lay out the page being mounted twice — this bar is on every page.
  let itemsEl = $state<HTMLElement | null>(null);
  let itemsEmpty = $state(false);
  $effect(() => {
    const el = itemsEl;
    if (!el) return;
    const ro = new ResizeObserver(([entry]) => {
      itemsEmpty = entry.borderBoxSize[0].inlineSize < 1;
    });
    ro.observe(el);
    return () => ro.disconnect();
  });

  // ── overflow menu (lazy) ────────────────────────────────────────────────────
  // Keep DropdownMenu (bits-ui + @floating-ui/dom) out of the static PageToolbarV2 graph so
  // routes without a `more` snippet never download or parse it. When `more` is passed, preload
  // PageToolbarMoreMenu in the background on mount, render a matching Button placeholder during
  // SSR/loading, and mirror LazyOverlay's retry latch and toast on chunk load failure.
  type MoreMenuComponent = Component<{
    open?: boolean;
    triggerRef?: HTMLElement | null;
    triggerClass?: string;
    children: Snippet;
  }>;

  let MoreMenu = $state.raw<MoreMenuComponent | null>(null);
  let moreOpen = $state(false);
  let morePlaceholderEl = $state<HTMLElement | null>(null);
  let moreTriggerEl = $state<HTMLElement | null>(null);
  let moreLoading = false;
  let moreFailed = false;
  let moreDestroyed = false;

  $effect(() => () => {
    moreDestroyed = true;
  });

  async function fetchMoreMenu() {
    moreFailed = false;
    moreLoading = true;
    try {
      const mod = await import('./PageToolbarMoreMenu.svelte');
      if (moreDestroyed) return;
      const restoreFocus =
        !moreOpen && morePlaceholderEl !== null && document.activeElement === morePlaceholderEl;
      MoreMenu = mod.default;
      if (restoreFocus) {
        await tick();
        if (!moreDestroyed && !moreOpen) {
          moreTriggerEl?.focus({ preventScroll: true });
        }
      }
    } catch {
      if (moreDestroyed) return;
      moreFailed = true;
      if (moreOpen) {
        moreOpen = false;
        const updateReady = await isNewBuildLive();
        if (moreDestroyed) return;
        toastLoadFailure(
          "Couldn't load that view. Check your connection and try again.",
          updateReady
        );
      }
    } finally {
      moreLoading = false;
    }
  }

  function loadMoreMenu(openOnLoad: boolean) {
    if (openOnLoad) moreOpen = true;
    if (MoreMenu || moreLoading) return;
    if (moreFailed && !openOnLoad) return;
    void fetchMoreMenu();
  }

  $effect(() => {
    if (more) loadMoreMenu(false);
  });
</script>

<!-- The subtitle's line, kept while its text loads: same type style, so the same line height. -->
{#snippet metaPlaceholder(textClass: string)}
  <p aria-hidden="true" class={cn('max-w-full', textClass)}>
    <span
      class="bg-muted inline-block h-[0.75em] w-full animate-pulse rounded-full align-middle motion-reduce:animate-none"
    ></span>
  </p>
{/snippet}

{#snippet moreMenu(triggerClass: string)}
  {#if MoreMenu}
    <MoreMenu bind:open={moreOpen} bind:triggerRef={moreTriggerEl} {triggerClass}>
      {@render more?.()}
    </MoreMenu>
  {:else}
    <Button
      bind:ref={morePlaceholderEl}
      variant="ghost"
      size="icon"
      class={triggerClass}
      aria-label="More"
      aria-haspopup="menu"
      aria-expanded={moreOpen}
      onclick={() => loadMoreMenu(true)}
    >
      <Ellipsis />
    </Button>
  {/if}
{/snippet}

{#snippet tabControl(segmentClass: string, stripClass: string)}
  {#if tabs && tabCount > 1}
    {#if tabCount <= 5}
      <SegmentedControl
        items={segmentItems}
        value={activeTab}
        label="{title} sections"
        role="tablist"
        idPrefix={tabIdPrefix}
        onValueChange={(id) => onselectTab?.(id)}
        class={segmentClass}
      />
    {:else}
      <SectionTabsV2
        class={stripClass}
        {tabs}
        active={activeTab ?? ''}
        label="{title} sections"
        idPrefix={tabIdPrefix}
        onselect={onselectTab}
      />
    {/if}
  {/if}
{/snippet}

{#if compact}
  <!-- 1. The bar. Sticky against the page's scroller; `--page-bg` feeds the scroll edge. -->
  <div
    bind:this={navbarEl}
    data-mh-navbar=""
    data-collapsed={collapsed || undefined}
    class="group/navbar sticky top-0 z-20 shrink-0 pt-1"
    style:--page-bg={pageBg}
  >
    <div aria-hidden="true" class="scroll-edge"></div>
    <div class="relative flex h-11 items-center gap-2 px-4">
      <!-- Equal-growth sides (never narrower than their items) keep the inline title centred
           until one side is too wide, then it gives way — UINavigationBar's rule. -->
      <div class="flex min-w-max flex-1 basis-0 items-center justify-start">
        {#if backTarget}
          <a
            href={backTarget.href}
            aria-label="Back to {backTarget.label}"
            onclick={(e) => goBack(e, backTarget)}
            class="mh-glass mh-chrome text-foreground focus-visible:ring-ring grid size-11 place-items-center rounded-full transition-transform duration-150 ease-[cubic-bezier(0.23,1,0.32,1)] focus-visible:ring-2 focus-visible:outline-hidden active:scale-[0.94]"
          >
            <!-- Nudged left a hair: a chevron's visual centre is right of its box's. -->
            <ChevronLeft
              class="size-[22px] -translate-x-px"
              strokeWidth={2.25}
              aria-hidden="true"
            />
          </a>
        {/if}
      </div>

      {#if largeTitle}
        <!-- A visual echo of the heading below; the <h1> is the large title. -->
        <div
          aria-hidden="true"
          class="text-headline min-w-0 truncate text-center opacity-0 transition-opacity duration-150 ease-[cubic-bezier(0.23,1,0.32,1)] group-data-[collapsed]/navbar:opacity-100"
        >
          {title}
        </div>
      {:else}
        <!-- Following a page heading it stays a real <h1> (it names the page for VoiceOver) and is
             only hidden from sight until that heading has gone under the bar. -->
        <div
          class={cn(
            'flex min-w-0 flex-col items-center text-center',
            followsPageHeading &&
              'opacity-0 transition-opacity duration-150 ease-[cubic-bezier(0.23,1,0.32,1)] group-data-[collapsed]/navbar:opacity-100'
          )}
        >
          <svelte:element this={headingTag} class="text-headline max-w-full truncate">
            {#if titleLabel}<span class="sr-only">{`${titleLabel}, `}</span>{/if}{title}
          </svelte:element>
          {#if shownMeta}
            <p
              aria-hidden={titleLabel && shownMeta === titleLabel ? 'true' : undefined}
              class="text-caption-1 text-muted-foreground max-w-full truncate font-normal tabular-nums"
            >
              {shownMeta}
            </p>
          {:else if shownMeta === null}
            {@render metaPlaceholder('text-caption-1 w-24')}
          {/if}
        </div>
      {/if}

      <div class="flex min-w-max flex-1 basis-0 items-center justify-end gap-2">
        {#if actions || more}
          <div
            bind:this={itemsEl}
            class={cn(
              'nav-items flex h-11 items-center rounded-full',
              !itemsEmpty && 'mh-glass mh-chrome'
            )}
          >
            {@render actions?.()}
            {#if more}
              {@render moreMenu('')}
            {/if}
          </div>
        {/if}
        {#if showAccount}
          <AccountButton />
        {/if}
      </div>
    </div>
  </div>

  <!-- 2. The large title, which scrolls away with the content. -->
  <!-- Tight on purpose (a phone header at rest stays short): the title's 41pt line and the subtitle's 20pt line already carry
       their own leading, so the block adds only a hair under them. -->
  {#if largeTitle}
    <div class="shrink-0 px-4 pb-0.5">
      <svelte:element
        this={headingTag}
        bind:this={titleEl}
        class="text-large-title line-clamp-2 break-words"
      >
        {title}
      </svelte:element>
      {#if shownMeta}
        <p class="text-subheadline text-muted-foreground tabular-nums">{shownMeta}</p>
      {:else if shownMeta === null}
        {@render metaPlaceholder('text-subheadline w-40')}
      {/if}
    </div>
  {:else}
    <div bind:this={titleEl} aria-hidden="true" class="-mb-px h-px shrink-0"></div>
  {/if}

  <!-- 3. The controls. They scroll away too (UISearchController's hide-on-scroll); a page that
       filters says "N of M" in its subtitle (`matches`), so the state is never lost with the field. -->
  {#if search}
    <!-- UISearchBar's 36pt field; its 44pt hit area overhangs the band's padding (see <style>). -->
    <div class={cn('nav-search shrink-0 px-4 pb-2', largeTitle ? 'pt-0' : 'pt-2')}>
      {@render search()}
    </div>
  {/if}
  {#if tabs && tabCount > 1}
    <div class="shrink-0 px-4 pt-1 pb-2">
      {@render tabControl('', '-mx-4 px-4')}
    </div>
  {/if}
  {#if filters}
    <!-- py-1.5: a chip's 44pt hit area reaches 6px past its 32px pill, and a sideways scroller
         clips anything that pokes out of it. -->
    <div
      data-scroll-x=""
      class="no-scrollbar flex shrink-0 scroll-px-4 items-center gap-2 overflow-x-auto overflow-y-hidden px-4 py-1.5"
    >
      {@render filters()}
    </div>
  {/if}
  {#if filterRow}
    <div
      data-scroll-x=""
      class="no-scrollbar flex shrink-0 scroll-px-4 items-center gap-2 overflow-x-auto overflow-y-hidden px-4 py-1.5"
    >
      {@render filterRow()}
    </div>
  {/if}
{:else}
  <header
    bind:this={navbarEl}
    data-mh-navbar=""
    class="border-separator sticky top-0 z-20 shrink-0 border-b bg-(--page-bg)"
    style:--page-bg={pageBg}
  >
    <!-- With tabs, three columns: the tabs sit in the middle of the bar whatever the title beside
         them says, so a count that arrives after the page (the title's meta) cannot push them
         sideways under the pointer. -->
    <div
      class={cn(
        'h-12 items-center gap-3 px-7',
        centredTabs ? 'grid grid-cols-[minmax(0,1fr)_auto_minmax(0,1fr)]' : 'flex'
      )}
    >
      <!-- shrink-0 + a max width: the tabs and the search give way first, and a long title still
           truncates at 45% rather than pushing the never-shrinking actions off the edge. -->
      <div
        class={cn(
          'flex min-w-0 items-center gap-1',
          centredTabs ? 'max-w-full' : 'max-w-[45%] shrink-0'
        )}
      >
        {#if backTarget}
          <Button
            variant="ghost"
            size="icon"
            href={backTarget.href}
            aria-label="Back to {backTarget.label}"
            title="Back to {backTarget.label}"
            class="-ml-2"
            onclick={(e: MouseEvent) => goBack(e, backTarget)}
          >
            <ChevronLeft class="size-5" />
          </Button>
        {/if}
        <!-- The title never shrinks for the meta: the meta truncates (to nothing if it must)
             first, and only a title wider than the whole cap truncates itself. -->
        <div class="flex min-w-0 items-baseline gap-2">
          <svelte:element
            this={headingTag}
            class="text-body max-w-full shrink-0 truncate font-semibold"
          >
            {#if titleLabel}<span class="sr-only">{`${titleLabel}, `}</span>{/if}{title}
          </svelte:element>
          {#if shownMeta}
            <span
              class={cn(
                'text-muted-foreground text-nav-xs hidden min-w-0 truncate whitespace-nowrap tabular-nums',
                metaFrom === 'lg' && !matchCount ? 'lg:inline' : 'md:inline'
              )}
            >
              {shownMeta}
            </span>
          {/if}
        </div>
      </div>

      <div class={cn('flex min-w-0 justify-center', !centredTabs && 'flex-1')}>
        {@render tabControl('w-auto', 'min-w-0')}
      </div>

      {#if search || actions || more}
        <div
          class={cn(
            'flex min-w-0 shrink-0 items-center gap-1.5',
            centredTabs && 'justify-self-end'
          )}
        >
          {#if search}
            <div class="w-56 min-w-32 shrink lg:w-64">{@render search()}</div>
          {/if}
          {@render actions?.()}
          {#if more}
            {@render moreMenu('')}
          {/if}
        </div>
      {/if}
    </div>
    <!-- md+ wraps the chip band rather than scrolling it: with a mouse a sideways scroller has to
         show its bar (it is the only way to reach the last chip), and a bar under a row of chips
         is noise. Wrapping keeps every chip in reach with nothing to scroll. -->
    {#if filters}
      <div class="flex flex-wrap items-center gap-2 px-7 pb-2">
        {@render filters()}
      </div>
    {/if}
    {#if filterRow}
      <div class="flex flex-wrap items-center gap-2 px-7 pb-2">
        {@render filterRow()}
      </div>
    {/if}
  </header>
{/if}

<style>
  /* The scroll edge: no bar background — a band behind the bar that is solid page colour at
     the top, fades out over the 16px below the bar, and softly blurs what passes under it. It
     fades in only once the large title has gone (data-collapsed on the bar). */
  .scroll-edge {
    position: absolute;
    inset-inline: 0;
    top: 0;
    height: calc(100% + 16px);
    pointer-events: none;
    opacity: 0;
    transition: opacity 150ms cubic-bezier(0.23, 1, 0.32, 1);
    background: linear-gradient(
      to bottom,
      var(--page-bg) 0,
      var(--page-bg) 20px,
      color-mix(in oklab, var(--page-bg) 70%, transparent) 75%,
      transparent
    );
    -webkit-backdrop-filter: blur(10px);
    backdrop-filter: blur(10px);
    -webkit-mask-image: linear-gradient(#000 60%, transparent);
    mask-image: linear-gradient(#000 60%, transparent);
  }
  [data-collapsed] > .scroll-edge {
    opacity: 1;
  }
  /* Reduce Transparency / Increase Contrast: a solid bar the height of the bar with a hairline,
     instead of a blurred fade. */
  @media (prefers-reduced-transparency: reduce), (prefers-contrast: more) {
    .scroll-edge {
      height: 100%;
      background: var(--page-bg);
      -webkit-backdrop-filter: none;
      backdrop-filter: none;
      -webkit-mask-image: none;
      mask-image: none;
      box-shadow: inset 0 calc(-1 * var(--hairline, 1px)) 0 var(--separator);
    }
  }

  /* Bar items on a phone. Whatever buttons a page passes become 44pt glass-capsule items: no
     fill of their own (the capsule is the material), foreground glyphs at 20px, a soft press
     fill. The one prominent action (a default, tint-filled Button) keeps its fill. A Button used
     as a menu trigger carries the trigger's data-slot instead of "button", so both are matched,
     and so is a hand-rolled <button>/<a> passed straight in (its own pill border and card fill
     would otherwise draw a capsule inside the capsule). Unlayered, so it beats the Button's
     utility classes without !important. */
  .nav-items :global(:is([data-slot='button'], [data-slot='dropdown-menu-trigger'])),
  .nav-items > :global(:is(button, a)) {
    height: 44px;
    min-width: 44px;
    padding-inline: 10px;
    border-color: transparent;
    border-radius: 9999px;
    box-shadow: none;
  }
  .nav-items
    :global(:is([data-slot='button'], [data-slot='dropdown-menu-trigger']):not(.bg-primary)),
  .nav-items > :global(:is(button, a):not(.bg-primary)) {
    background-color: transparent;
    color: var(--foreground);
  }
  .nav-items
    :global(:is([data-slot='button'], [data-slot='dropdown-menu-trigger']):not(.bg-primary):active),
  .nav-items > :global(:is(button, a):not(.bg-primary):active),
  .nav-items
    :global(
      :is([data-slot='button'], [data-slot='dropdown-menu-trigger']):not(
          .bg-primary
        )[aria-expanded='true']
    ) {
    background-color: var(--accent);
  }
  /* The hover fill only where a pointer can hover: a tap leaves :hover on the item until the next
     tap elsewhere, so the press fill stuck on after Back or More had done their job. */
  @media (hover: hover) and (pointer: fine) {
    .nav-items
      :global(
        :is([data-slot='button'], [data-slot='dropdown-menu-trigger']):not(.bg-primary):hover
      ),
    .nav-items > :global(:is(button, a):not(.bg-primary):hover) {
      background-color: var(--accent);
    }
  }
  .nav-items :global(:is([data-slot='button'], [data-slot='dropdown-menu-trigger']) svg),
  .nav-items > :global(:is(button, a) svg) {
    width: 20px;
    height: 20px;
  }
  /* The search band's field (compact only): drawn 36pt tall, as UISearchBar is, so the header
     at rest stays short, while the input keeps a 44pt hit area — the box stays 44pt and
     overhangs the band's padding by 4px each way, and the capsule and its focus ring are painted
     4px in from its edges. */
  .nav-search :global([data-slot='search-field']) {
    margin-block: -4px;
    border-color: transparent;
    background-color: transparent;
    box-shadow: none;
    isolation: isolate;
  }
  .nav-search :global([data-slot='search-field'])::before {
    content: '';
    position: absolute;
    /* -1px: past the field's own transparent border, so the outline sits on the capsule's edge. */
    inset: 3px -1px;
    z-index: -1;
    border: 1px solid var(--control-border);
    border-radius: 9999px;
    background-color: var(--input);
    transition: box-shadow 150ms;
  }
  .nav-search :global([data-slot='search-field']:has(input:focus-visible))::before {
    box-shadow: 0 0 0 3px color-mix(in oklab, var(--ring) 50%, transparent);
  }

  /* A status dot or a word (the pipeline's live dot) keeps clear of the capsule's round ends. */
  .nav-items > :global(:not([data-slot='button'], [data-slot='dropdown-menu-trigger'], button, a)) {
    margin-inline: 12px;
  }
</style>
