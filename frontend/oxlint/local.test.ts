import { RuleTester } from 'oxlint/plugins-dev';
import { describe, expect, it } from 'vitest';
import local from './local.mjs';
import { checkSvelteMarkup } from './svelte-markup.mjs';

function reported(file: string, source: string) {
  return checkSvelteMarkup(file, source).map((p) => p.split(': ').slice(0, 2).join(': '));
}

RuleTester.describe = describe;
RuleTester.it = it;
RuleTester.itOnly = it.only;

const tester = new RuleTester({ languageOptions: { sourceType: 'module' } });
const { rules } = local;

tester.run(
  'no-layout-read-before-resize-observer',
  rules['no-layout-read-before-resize-observer'],
  {
    valid: [
      // Measured by the observer alone.
      `function setup(el) {
      const ro = new ResizeObserver(([entry]) => { el.dataset.w = entry.contentRect.width; });
      ro.observe(el);
    }`,
      // A measuring function handed to the observer (and an event) but not called here.
      `function setup(el) {
      const measure = () => el.getBoundingClientRect().width;
      const ro = new ResizeObserver(measure);
      el.addEventListener('scroll', measure);
      ro.observe(el);
    }`,
      // Deferred to a frame: not synchronous.
      `function setup(el) {
      const measure = () => el.offsetHeight;
      requestAnimationFrame(() => measure());
      new ResizeObserver(measure).observe(el);
    }`,
      // A write, not a read.
      `function setup(el) {
      el.scrollTop = 0;
      new ResizeObserver(() => {}).observe(el);
    }`,
      // A function declared beside the observer is defined there, not run.
      `function setup(el) {
      function apply() { return el.clientWidth; }
      const ro = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(apply);
      return { update() { apply(); } };
    }`,
      // No observer here: the read is someone else's business.
      `function setup(el) { return el.clientWidth; }`
    ],
    invalid: [
      {
        code: `function setup(el) {
        const measure = () => el.getBoundingClientRect().width;
        measure();
        new ResizeObserver(measure).observe(el);
      }`,
        errors: [{ messageId: 'call', data: { name: 'measure' } }]
      },
      {
        code: `function setup(el) {
        let last = el.clientWidth;
        new ResizeObserver(() => { last = 0; }).observe(el);
      }`,
        errors: [{ messageId: 'read' }]
      },
      {
        // At the top level of a module.
        code: `const el = document.body;
      const measure = () => el.offsetWidth;
      measure();
      new ResizeObserver(measure).observe(el);`,
        errors: [{ messageId: 'call', data: { name: 'measure' } }]
      },
      {
        // Through a helper defined elsewhere in the file, and after the observer is made.
        code: `function edges(el) { return el.scrollWidth; }
      function setup(el) {
        const centre = () => edges(el);
        const ro = new ResizeObserver(centre);
        centre();
      }`,
        errors: [{ messageId: 'call', data: { name: 'centre' } }]
      }
    ]
  }
);

tester.run('no-song-scan', rules['no-song-scan'], {
  valid: [
    'const n = songsStore.songs.length;',
    'const hits = songsStore.builtSongs.filter((s) => s.liked);',
    'const row = songsStore.songsById.get(id);'
  ],
  invalid: [
    { code: 'const liked = songsStore.songs.filter((s) => s.liked);', errors: 1 },
    { code: 'const all = songsStore.songs;', errors: 1 },
    { code: 'count(songsStore.songs);', errors: 1 },
    { code: 'for (const s of songsStore.songs) use(s);', errors: 1 },
    { code: 'const copy = [...songsStore.songs];', errors: 1 }
  ]
});

tester.run('no-bare-poll', rules['no-bare-poll'], {
  valid: ['poll(refresh, 5000);', 'setTimeout(refresh, 5000);'],
  invalid: [
    { code: 'setInterval(refresh, 5000);', errors: 1 },
    { code: 'window.setInterval(refresh, 5000);', errors: 1 }
  ]
});

tester.run('no-goto-replace', rules['no-goto-replace'], {
  valid: [
    'goto(url);',
    'goto(url, { replaceState: false });',
    'goto(url, { replace: false });',
    'replaceUrl(url);'
  ],
  invalid: [
    { code: 'goto(url, { replace: true });', errors: 1 },
    { code: 'await goto(`/x?${q}`, { replace: true, keepFocus: true });', errors: 1 }
  ]
});

tester.run('no-role-branch', rules['no-role-branch'], {
  valid: [
    'const label = user.role;',
    'if (isAdmin(user)) go();',
    "const ok = user.name === 'Admin';",
    'switch (user.kind) { case 1: break; }'
  ],
  invalid: [
    { code: "if (user.role === 'Admin') go();", errors: 1 },
    { code: "const demo = user?.role === 'Demo';", errors: 1 },
    { code: "const other = 'Member' != page.data.user.role;", errors: 1 },
    { code: "switch (user.role) { case 'Admin': break; }", errors: 1 }
  ]
});

tester.run('no-audio-session', rules['no-audio-session'], {
  valid: ['const audio = new Audio(src);', 'const session = player.session;'],
  invalid: [
    { code: "navigator.audioSession.type = 'playback';", errors: 1 },
    { code: 'const ctx = new AudioContext();', errors: 1 },
    { code: 'const Ctor = window.webkitAudioContext;', errors: 1 }
  ]
});

tester.run('no-dynamic-aria-label-with-pressed', rules['no-dynamic-aria-label-with-pressed'], {
  valid: [
    "const props = { 'aria-pressed': on, 'aria-label': 'Shuffle' };",
    'const props = { "aria-pressed": on, "aria-label": `Shuffle` };',
    "const props = { 'aria-label': playing ? 'Pause' : 'Play' };",
    "const props = { 'aria-pressed': on };"
  ],
  invalid: [
    {
      code: "const props = { 'aria-pressed': playing, 'aria-label': playing ? 'Pause' : 'Play' };",
      errors: 1
    },
    {
      code: "const props = { 'aria-pressed': repeatOn, 'aria-label': repeatLabel };",
      errors: 1
    },
    {
      code: "const props = { 'aria-pressed': playing, 'aria-label': `Preview ${title}` };",
      errors: 1
    }
  ]
});

tester.run('no-silent-fetch-catch', rules['no-silent-fetch-catch'], {
  valid: [
    'const people = await fetchChatPeople().catch((err) => { error = err.message; return null; });',
    'try { songs = await fetchQualitySongs(cat); } catch (err) { error = String(err); }',
    'void el.play().catch(() => {});',
    'void navigator.share(data).catch(() => {});',
    'void fetchAlbumStatuses().catch(() => { /* best-effort badge lookup */ });',
    'async function run() { try { await fetchSettings(); } catch { /* non-fatal */ } }'
  ],
  invalid: [
    { code: 'const items = await fetchChatPeople().catch(() => []);', errors: 1 },
    {
      code: 'fetchChatPeople().then((list) => (people = list)).catch(() => (people = []));',
      errors: 1
    },
    { code: 'fetchAlbums(q).catch(() => { return []; });', errors: 1 },
    { code: 'fetchAlbums(q).then((a) => (albums = a)).catch(() => {});', errors: 1 },
    { code: 'listFriends().catch(() => undefined);', errors: 1 },
    { code: 'async function run() { try { await fetchQualitySongs(cat); } catch {} }', errors: 1 },
    {
      code: 'async function run() { try { songs = await fetchQualitySongs(cat); } catch { if (seq === cur) songs = []; } }',
      errors: 1
    }
  ]
});

tester.run('no-substring-search', rules['no-substring-search'], {
  valid: ['const has = row.name.includes(q);', 'const lower = row.name.toLowerCase();'],
  invalid: [
    { code: 'const hit = row.name.toLowerCase().includes(q);', errors: 1 },
    { code: 'const hit = row.name.toLocaleLowerCase().includes(q.toLowerCase());', errors: 1 },
    { code: 'const hit = (row.email ?? "").toLowerCase()?.includes(q);', errors: 1 }
  ]
});

tester.run('no-global-assignment-in-tests', rules['no-global-assignment-in-tests'], {
  valid: [
    "vi.stubGlobal('fetch', mock);",
    "vi.stubEnv('NODE_ENV', 'test');",
    'const env = process.env.HOME;',
    'const local = {}; local.fetch = mock;'
  ],
  invalid: [
    { code: 'globalThis.fetch = mock;', errors: 1 },
    { code: 'window.innerWidth = 400;', errors: 1 },
    { code: 'global.document = doc;', errors: 1 },
    { code: "process.env.TOKEN = 'x';", errors: 1 },
    {
      code: '(globalThis as unknown as Record<string, unknown>).fetch = mock;',
      filename: 'cast.test.ts',
      errors: 1
    }
  ]
});

tester.run('no-class-opacity', rules['no-class-opacity'], {
  valid: [
    "const c = 'text-muted-foreground-dim bg-secondary hover:bg-accent';",
    "const c = 'bg-primary/50 text-primary/80 bg-black/40';",
    "const c = 'focus-ring focus-ring-inset focus-ring-destructive focus-visible:ring-ring';",
    "const c = 'aria-invalid:border-border-destructive aria-invalid:ring-1 aria-invalid:ring-ring-destructive ring-destructive/30';",
    'const c = `text-foreground ${on}`;'
  ],
  invalid: [
    { code: "const c = 'text-foreground/55';", errors: 1 },
    { code: "const c = 'pointer-fine:hover:text-foreground/80';", errors: 1 },
    { code: "const c = 'dark:bg-input/30';", errors: 1 },
    { code: "const c = 'border-separator/50 text-muted-foreground/50';", errors: 1 },
    { code: 'const c = `ring-switch-off/20 ${x}`;', errors: 1 },
    { code: "const c = 'text-muted-foreground/[.35]';", errors: 1 },
    { code: "const c = 'focus-visible:ring-ring/50';", errors: 1 },
    { code: "const c = 'focus-visible:ring-destructive/20';", errors: 1 },
    { code: "const c = 'dark:focus-visible:ring-destructive/40';", errors: 1 },
    { code: "const c = 'has-[select:focus-visible]:ring-ring/50';", errors: 1 },
    { code: "const c = 'focus:ring-ring/[.5]';", errors: 1 },
    { code: "const c = 'aria-invalid:border-destructive/50';", errors: 1 },
    { code: "const c = 'dark:aria-invalid:border-destructive/50!';", errors: 1 },
    { code: "const c = 'aria-invalid:ring-destructive/20';", errors: 1 },
    { code: "const c = 'dark:aria-invalid:ring-destructive/40';", errors: 1 },
    { code: "const c = 'has-[[data-slot][aria-invalid=true]]:ring-destructive/40';", errors: 1 },
    { code: "const c = 'aria-invalid:border-border-destructive/[.5]';", errors: 1 }
  ]
});

tester.run('sideways-scroller', rules['sideways-scroller'], {
  valid: [
    "const row = 'flex overflow-x-auto overflow-y-hidden';",
    'const row = `overflow-x-scroll overflow-y-hidden`;',
    "const box = 'overflow-auto';"
  ],
  invalid: [
    { code: "const row = 'flex overflow-x-auto';", errors: 1 },
    { code: 'const row = `flex overflow-x-scroll`;', errors: 1 }
  ]
});

describe('sideways-scroller in .svelte markup', () => {
  const source = [
    '<script>',
    "  const ok = 'overflow-x-auto overflow-y-hidden';",
    '</script>',
    '',
    '<div class="flex overflow-x-auto {ok}">overflow-x-auto as text is fine</div>',
    '<div class="overflow-x-auto overflow-y-hidden"></div>',
    "<div class={cn('gap-2', 'overflow-x-scroll')}></div>",
    '<div class={`overflow-x-auto ${ok}`}></div>'
  ].join('\n');

  it('reports each sideways scroller in the markup at its own line and column', () => {
    expect(checkSvelteMarkup('Row.svelte', source).map((p) => p.split(': ')[0])).toEqual([
      'Row.svelte:5:13',
      'Row.svelte:7:25',
      'Row.svelte:8:14'
    ]);
  });

  it('leaves the script blocks to oxlint', () => {
    const script = "<script>const row = 'overflow-x-auto';</script>";
    expect(checkSvelteMarkup('Row.svelte', script)).toEqual([]);
  });
});

describe('search rules in .svelte markup', () => {
  const source = [
    '<script>',
    '  const rows = list.filter((r) => r.ok);',
    '</script>',
    '',
    '{#each rows.filter((r) => r.name.toLowerCase().includes(q)) as row}{row.name}{/each}',
    '{#each filterBySearch(index, searchTerms(query)) as row}{row.name}{/each}'
  ].join('\n');

  it('reports a lowercase-includes search in markup', () => {
    expect(reported('Row.svelte', source)).toEqual(['Row.svelte:5:27: local(no-substring-search)']);
  });
});

describe('no-class-opacity in .svelte markup', () => {
  const source = [
    '<div class="text-muted-foreground/50 flex">a</div>',
    '<div class="text-muted-foreground bg-secondary">b</div>',
    "<div class={cn('gap-2', 'dark:bg-input/30')}></div>",
    '<button aria-label="Compare text-muted-foreground/50">c</button>',
    '<p class="text-muted-foreground/[.35]">d</p>',
    '<button class="focus-visible:ring-ring/50 focus-ring">e</button>',
    '<button class="dark:focus-visible:ring-destructive/40">f</button>',
    '<button class="focus-ring aria-invalid:ring-destructive/20">g</button>',
    '<input class="dark:aria-invalid:border-destructive/50" />',
    '<input class="dark:aria-invalid:ring-destructive/40" />',
    '<input class="aria-invalid:border-border-destructive aria-invalid:ring-1 aria-invalid:ring-ring-destructive" />'
  ].join('\n');

  it('reports each dimmed token in a class at its own line and column', () => {
    expect(checkSvelteMarkup('Row.svelte', source).map((p) => p.split(': ')[0])).toEqual([
      'Row.svelte:1:13',
      'Row.svelte:3:25',
      'Row.svelte:5:11',
      'Row.svelte:6:16',
      'Row.svelte:7:16',
      'Row.svelte:8:16',
      'Row.svelte:9:15',
      'Row.svelte:10:15'
    ]);
  });
});

tester.run('no-tailwind-v3-utilities', rules['no-tailwind-v3-utilities'], {
  valid: [
    "const c = 'aspect-square h-auto! w-full! rounded-full! shadow-[0_12px_32px_rgb(0_0_0/0.28)]!';",
    "const c = 'md:size-10! bg-linear-to-br from-emerald-400 to-emerald-900';",
    'const c = `bg-linear-to-r ${extra}`;',
    "const css = 'color: red !important';",
    "const copy = 'Saved! Everything worked.';",
    "const html = '<!doctype html>';",
    'const ok = !hidden && !containerEl;'
  ],
  invalid: [
    { code: "const c = 'aspect-square !h-auto !w-full';", errors: 1 },
    { code: "const c = 'md:!w-full';", errors: 1 },
    { code: "const c = '!shadow-[0_12px_32px_rgb(0_0_0/0.28)]';", errors: 1 },
    { code: "const c = 'bg-gradient-to-br from-emerald-400 to-emerald-900';", errors: 1 },
    { code: "const c = 'hover:bg-gradient-to-t from-black/85 to-transparent';", errors: 1 },
    { code: 'const c = `shrink-0 !rounded-full ${extra}`;', errors: 1 }
  ]
});

describe('no-tailwind-v3-utilities in .svelte markup', () => {
  const source = [
    '<script>',
    "  const ok = 'aspect-square h-auto! w-full!';",
    '</script>',
    '',
    '<div class="aspect-square !h-auto !w-full">!hidden as text is fine</div>',
    '<div class="bg-gradient-to-br from-emerald-400 to-emerald-900"></div>',
    '<div class="aspect-square h-auto! w-full! bg-linear-to-br"></div>',
    "<div class={cn('flex', !hidden && 'w-full', !containerEl && 'h-auto!')}></div>",
    "<div class={cn('shrink-0', '!rounded-full', playing && 'bg-gradient-to-r')}></div>",
    '<button aria-label="Use !w-full and bg-gradient-to-r">a</button>',
    "<button aria-label={cond ? '!hidden' : 'shown'}>b</button>",
    '<div class={`md:!size-10 ${ok}`}></div>'
  ].join('\n');

  it('reports deprecated v3 utilities in class attributes and cn() calls without false positives', () => {
    expect(reported('Tile.svelte', source)).toEqual([
      'Tile.svelte:5:13: local(no-tailwind-v3-utilities)',
      'Tile.svelte:6:13: local(no-tailwind-v3-utilities)',
      'Tile.svelte:9:28: local(no-tailwind-v3-utilities)',
      'Tile.svelte:9:56: local(no-tailwind-v3-utilities)',
      'Tile.svelte:12:14: local(no-tailwind-v3-utilities)'
    ]);
  });
});

tester.run('no-px-font-size', rules['no-px-font-size'], {
  valid: [
    "const c = 'text-nav text-nav-sm text-nav-xs text-footnote text-subheadline text-body';",
    "const c = 'text-xs text-sm text-base md:text-[0.9375rem] text-[1.1875rem]';",
    "const c = 'text-[#111111] text-[var(--foreground)]';",
    'const c = `text-body ${extra}`;'
  ],
  invalid: [
    { code: "const c = 'text-[13px]';", errors: 1 },
    { code: "const c = 'md:text-[11px] font-medium';", errors: 1 },
    { code: "const c = 'text-[12.5px]';", errors: 1 },
    { code: "const c = 'text-[length:14px]';", errors: 1 },
    { code: "const c = 'text-[13px]/5';", errors: 1 },
    { code: 'const c = `flex text-[15px] ${extra}`;', errors: 1 }
  ]
});

describe('no-px-font-size in .svelte markup', () => {
  const source = [
    '<script>',
    "  const ok = 'text-nav';",
    '</script>',
    '',
    '<div class="text-[13px] font-medium">text-[13px] as prose is fine</div>',
    '<div class="text-nav md:text-[11px]"></div>',
    '<div class="text-body md:text-[0.9375rem]"></div>',
    "<div class={cn('flex', 'text-[12.5px]')}></div>",
    '<button aria-label="Use text-[13px]"><span aria-hidden="true">a</span></button>',
    '<div class={`sm:text-[15px] ${ok}`}></div>'
  ].join('\n');

  it('reports pixel font-size utilities in class attributes and cn() calls without false positives', () => {
    expect(reported('Chip.svelte', source)).toEqual([
      'Chip.svelte:5:13: local(no-px-font-size)',
      'Chip.svelte:6:13: local(no-px-font-size)',
      'Chip.svelte:8:24: local(no-px-font-size)',
      'Chip.svelte:10:14: local(no-px-font-size)'
    ]);
  });
});

tester.run('no-px-line-height', rules['no-px-line-height'], {
  valid: [
    "const c = 'leading-tight leading-snug leading-normal leading-relaxed leading-6';",
    "const c = 'leading-[1.4] sm:leading-[1.26] md:leading-[1.38]';",
    "const c = 'leading-[1.375rem] leading-[1.4em] leading-[var(--line-height)]';",
    "const c = 'text-body/[1.4] text-body/[1.375rem] text-body/5 text-body/snug';",
    "const c = 'text-primary/50 text-foreground/[0.8]';",
    'const c = `leading-[1.5] ${extra}`;'
  ],
  invalid: [
    { code: "const c = 'leading-[22px]';", errors: 1 },
    { code: "const c = 'sm:leading-[24px] font-semibold';", errors: 1 },
    { code: "const c = 'md:leading-[22px]!';", errors: 1 },
    { code: "const c = 'leading-[length:20px]';", errors: 1 },
    { code: "const c = 'text-body/[22px]';", errors: 1 },
    { code: "const c = 'sm:text-[1.1875rem]/[24px]';", errors: 1 },
    { code: 'const c = `flex leading-[18.5px] ${extra}`;', errors: 1 }
  ]
});

describe('no-px-line-height in .svelte markup', () => {
  const source = [
    '<script>',
    "  const ok = 'leading-[1.4]';",
    '</script>',
    '',
    '<div class="text-body leading-[22px] font-semibold">leading-[22px] as prose is fine</div>',
    '<div class="text-subheadline sm:leading-[24px] md:leading-[22px]!"></div>',
    '<div class="text-body leading-[1.4] sm:leading-[1.375rem] leading-snug"></div>',
    "<div class={cn('flex', 'text-body/[22px]')}></div>",
    '<button aria-label="Use leading-[22px]">a</button>',
    '<div class={`sm:text-[1.1875rem]/[24px] ${ok}`}></div>'
  ].join('\n');

  it('reports pixel line-height utilities in class attributes and cn() calls without false positives', () => {
    expect(reported('Card.svelte', source)).toEqual([
      'Card.svelte:5:13: local(no-px-line-height)',
      'Card.svelte:6:13: local(no-px-line-height)',
      'Card.svelte:8:24: local(no-px-line-height)',
      'Card.svelte:10:14: local(no-px-line-height)'
    ]);
  });
});

describe('no-empty-state-load-error in .svelte markup', () => {
  const source = [
    '<script>',
    "  import { AlertCircle, MessageCircle, TriangleAlert } from '@lucide/svelte';",
    '</script>',
    '',
    '<EmptyState icon={TriangleAlert} title="Could not load" />',
    '<EmptyState icon={AlertCircle} title="Failed to load" />',
    '<EmptyState icon={MessageCircle} title="No messages yet" />',
    '<LoadErrorState variant="empty" title="Could not load" onRetry={retry} />'
  ].join('\n');

  it('reports EmptyState usages passing TriangleAlert or AlertCircle icons', () => {
    expect(reported('View.svelte', source)).toEqual([
      'View.svelte:5:1: local(no-empty-state-load-error)',
      'View.svelte:6:1: local(no-empty-state-load-error)'
    ]);
  });
});

describe('no-color-only-inline-link in .svelte markup', () => {
  const source = [
    '<p>Connect on <a href="/spotify" class="text-primary hover:underline">Spotify</a>.</p>',
    '<ul><li><a href="/docs" class="text-primary font-medium hover:underline">Docs</a></li></ul>',
    '<Card>Open <a href="/settings" class={cn("text-primary", "underline-offset-2 hover:underline")}>Settings</a>.</Card>',
    '<p>Read <a href="/guide" class="mh-inline-link">the guide</a>.</p>',
    '<p>Read <a href="/faq" class="text-primary underline hover:decoration-2">the FAQ</a>.</p>',
    '<div class="flex"><a href="/all" class="text-primary mh-target-min hover:underline">See all</a></div>'
  ].join('\n');

  it('reports inline prose <a> links combining text-primary and hover:underline without resting underline', () => {
    expect(reported('Copy.svelte', source)).toEqual([
      'Copy.svelte:1:15: local(no-color-only-inline-link)',
      'Copy.svelte:2:9: local(no-color-only-inline-link)',
      'Copy.svelte:3:12: local(no-color-only-inline-link)'
    ]);
  });
});

describe('no-unguarded-aria-controls in .svelte markup', () => {
  it('flags static and dynamic unguarded aria-controls pointing to {#if}-mounted targets', () => {
    const source = [
      '<button type="button" aria-expanded={serverOpen} aria-controls="sidebar-server-menu">Server</button>',
      '{#if serverOpen}<div id="sidebar-server-menu">Menu</div>{/if}',
      '{#snippet disclosure()}',
      '  <button type="button" aria-expanded={expanded} aria-controls={compareId}>Compare</button>',
      '{/snippet}',
      '{#if expanded}<div id={compareId}>Panel</div>{/if}'
    ].join('\n');

    expect(reported('Disclosure.svelte', source)).toEqual([
      'Disclosure.svelte:1:50: local(no-unguarded-aria-controls)',
      'Disclosure.svelte:4:50: local(no-unguarded-aria-controls)'
    ]);
  });

  it('allows disclosureProps spreads, guarded ternaries/logical expressions, always-mounted targets, and cross-component targets', () => {
    const source = [
      '<button type="button" {...disclosureProps(serverOpen, "sidebar-server-menu")}>Server</button>',
      '{#if serverOpen}<div id="sidebar-server-menu">Menu</div>{/if}',
      '<button type="button" aria-expanded={open} aria-controls={open ? menuId : undefined}>Theme</button>',
      '{#if open}<div id={menuId}>Options</div>{/if}',
      '<button type="button" aria-expanded={open} aria-controls={open && panelId}>Info</button>',
      '{#if open}<div id={panelId}>Details</div>{/if}',
      '<ul id="always-mounted"></ul>',
      '<button type="button" aria-expanded={more} aria-controls="always-mounted">More</button>',
      '{#if items.length > 0}',
      '  <CatalogTrackRows id="catalog-artist-popular-list" />',
      '  {#if items.length > 5}',
      '    <button type="button" aria-expanded={expanded} aria-controls="catalog-artist-popular-list">See more</button>',
      '  {/if}',
      '{/if}',
      '<button type="button" aria-controls={sidebar.contentId}>Toggle sidebar</button>'
    ].join('\n');

    expect(checkSvelteMarkup('Valid.svelte', source)).toEqual([]);
  });
});

describe('no-unlinked-aria-expanded and no-static-aria-expanded in .svelte markup', () => {
  it('flags unlinked manual aria-expanded and static aria-expanded literals', () => {
    const source = [
      '<button type="button" aria-expanded={open}>Toggle</button>',
      '<GroupedList.Row onclick={toggle} aria-expanded={isOpen} label="Details" />',
      '<Button aria-haspopup="menu" aria-expanded="false">More</Button>',
      '<button type="button" aria-expanded="true" aria-controls="panel">Always</button>',
      '<button type="button" aria-haspopup="menu" aria-expanded={false}>Speed</button>'
    ].join('\n');

    expect(reported('Disclosure.svelte', source)).toEqual([
      'Disclosure.svelte:1:23: local(no-unlinked-aria-expanded)',
      'Disclosure.svelte:2:35: local(no-unlinked-aria-expanded)',
      'Disclosure.svelte:3:30: local(no-static-aria-expanded)',
      'Disclosure.svelte:4:23: local(no-static-aria-expanded)',
      'Disclosure.svelte:5:44: local(no-static-aria-expanded)'
    ]);
  });

  it('exempts disclosureProps spreads, GroupedList.Row disclosure, sibling aria-controls, aria-haspopup triggers, and combobox inputs', () => {
    const source = [
      '<button type="button" {...disclosureProps(open, panelId)}>Toggle</button>',
      '{#if open}<div id={panelId}>Body</div>{/if}',
      '<GroupedList.Row onclick={toggle} disclosure={{ open, controls: panelId }} label="Details" />',
      '<button type="button" aria-expanded={open} aria-controls={open ? panelId : undefined}>Guarded</button>',
      '<button type="button" aria-haspopup="menu" aria-expanded={menuOpen} aria-busy={loading || undefined}>More</button>',
      '<button type="button" aria-haspopup="dialog" aria-expanded={sheetOpen}>Account</button>',
      '<Command.Input aria-expanded={open} />',
      '<input role="combobox" aria-expanded={open} />'
    ].join('\n');

    expect(checkSvelteMarkup('Valid.svelte', source)).toEqual([]);
  });
});

describe('no-coarse-only-target-expansion in .svelte markup', () => {
  const source = [
    '<button type="button" class="relative inline-flex items-center px-2.5 py-0.5 text-xs pointer-coarse:after:absolute pointer-coarse:after:-inset-y-2.5">Clear</button>',
    '<a href="/docs" class="inline-flex items-center text-nav pointer-coarse:min-h-11">Docs</a>',
    '<button type="button" class="mh-target-min relative pointer-coarse:after:absolute pointer-coarse:after:-inset-y-2.5">Clear</button>',
    '<a href="/docs" class="hidden md:mh-target-min pointer-coarse:min-h-11">Docs</a>',
    '<button type="button" class="min-h-6 pointer-coarse:after:absolute pointer-coarse:after:-inset-y-2">Sort</button>',
    '<button type="button" class="h-8 rounded-full px-3 pointer-coarse:h-11">Play</button>',
    '<p>Read <a href="/compose" class="inline-flex items-center pointer-coarse:min-h-11">compose</a>.</p>',
    '<button type="button" class="min-h-5 pointer-coarse:after:absolute pointer-coarse:after:-inset-y-2">Too short</button>'
  ].join('\n');

  it('reports interactive elements expanding only under pointer-coarse without >=24px desktop target', () => {
    expect(reported('Controls.svelte', source)).toEqual([
      'Controls.svelte:1:1: local(no-coarse-only-target-expansion)',
      'Controls.svelte:2:1: local(no-coarse-only-target-expansion)',
      'Controls.svelte:8:1: local(no-coarse-only-target-expansion)'
    ]);
  });

  it('resolves local <script> class constants such as INLINE_LINK and HEADER_LINK', () => {
    const withConstants = [
      '<script lang="ts">',
      "  const INLINE_LINK = 'relative hover:underline pointer-coarse:after:absolute pointer-coarse:after:-inset-y-3';",
      "  const HEADER_LINK = 'text-primary relative inline-flex items-center pointer-coarse:after:absolute pointer-coarse:after:-top-5';",
      "  const GOOD_LINK = 'mh-target-min focus-ring relative hover:underline pointer-coarse:after:absolute pointer-coarse:after:-inset-y-3';",
      '</script>',
      '',
      '<a href="/track/1" class={cn("text-foreground", INLINE_LINK)}>Track</a>',
      '<a href="/inbox" class="{HEADER_LINK} shrink-0">Open Inbox</a>',
      '<a href="/track/2" class={cn("text-foreground", GOOD_LINK)}>Compliant</a>',
      '<a href="/inbox" class="{HEADER_LINK} min-h-6">Overridden</a>'
    ].join('\n');

    expect(reported('History.svelte', withConstants)).toEqual([
      'History.svelte:7:1: local(no-coarse-only-target-expansion)',
      'History.svelte:8:1: local(no-coarse-only-target-expansion)'
    ]);
  });
});

describe('no-undersized-target in .svelte markup', () => {
  it('flags undersized role="slider" elements without >=24px height or resting after: expansion', () => {
    const source = [
      '<div role="slider" class="relative flex h-4 w-full items-center"></div>',
      '<div role="slider" class="relative flex h-4 w-full pointer-coarse:after:-inset-y-2"></div>',
      '<div role="slider" class="relative flex h-6 w-full items-center"></div>',
      '<div role="slider" class="relative flex min-h-6 w-full items-center"></div>',
      `<div role="slider" class="relative flex h-3 w-16 after:absolute after:inset-x-0 after:-inset-y-2 after:content-['']"></div>`,
      '<div role="slider" class="relative w-full" style="height: {height}px"></div>',
      '<div role="slider" class="fixed top-14 right-0 bottom-4 w-11"></div>'
    ].join('\n');

    expect(reported('Sliders.svelte', source)).toEqual([
      'Sliders.svelte:1:1: local(no-undersized-target)',
      'Sliders.svelte:2:1: local(no-undersized-target)'
    ]);
  });

  it('flags unpadded standalone <button> elements and exempts intentionally sized wrappers', () => {
    const source = [
      '<button type="button" class="text-muted-foreground hover:text-foreground self-start text-sm font-semibold">Show all</button>',
      '<button type="button" class="text-primary focus-ring shrink-0 font-medium underline">Open Downloads</button>',
      '<button type="button" class="inline-flex items-center px-2 py-0.5 text-xs">Tiny chip</button>',
      '<button type="button" class="mh-target-min focus-ring text-sm font-semibold">Show all</button>',
      '<button type="button" class="h-8 rounded-full px-3 text-sm">Play</button>',
      '<button type="button" class="rounded-md px-2 py-1 text-xs">Padded</button>',
      '<button type="button" class="bg-secondary aspect-square w-full rounded-md">Card</button>',
      '<button type="button" class="absolute inset-0 grid place-items-center">Overlay</button>',
      '<button type="button" class="flex h-full min-w-0 flex-1 items-center">Row</button>',
      '<button type="button" class="size-(--mh-tabbar-h) rounded-full">Nav</button>',
      `<button type="button" class="relative text-xs after:absolute after:-inset-x-2 after:-inset-y-3 after:content-['']">Hit area</button>`,
      '<div class="grid grid-rows-2"><button type="button" class="flex items-end text-sm">Grid item</button></div>',
      '<button type="button" class={cn("text-sm", extra)}>Dynamic</button>'
    ].join('\n');

    expect(reported('Buttons.svelte', source)).toEqual([
      'Buttons.svelte:1:1: local(no-undersized-target)',
      'Buttons.svelte:2:1: local(no-undersized-target)',
      'Buttons.svelte:3:1: local(no-undersized-target)'
    ]);
  });

  it('flags unpadded standalone <a> elements outside prose containers and exempts compliant links and wrappers', () => {
    const source = [
      '<script lang="ts">',
      "  import { ExternalLink } from '@lucide/svelte';",
      "  import CoverArt from './CoverArt.svelte';",
      "  const COMPACT_LINK = 'text-foreground focus-ring truncate text-sm font-semibold hover:underline';",
      '</script>',
      '',
      '<div class="min-w-0"><a href="/album/1" class="text-subheadline block truncate font-semibold hover:underline md:text-sm">Release</a></div>',
      '<div class="flex items-baseline gap-2"><a href="/track/1" class={COMPACT_LINK}>Track</a></div>',
      '<ul class="space-y-1.5"><li class="flex items-baseline gap-1.5"><a href="/track/2" class="text-foreground font-medium hover:underline">Row link</a></li></ul>',
      '<div class="min-w-0"><a href="/album/1" class="text-subheadline mh-target-min focus-ring max-w-full rounded-xs font-semibold md:text-sm"><span class="min-w-0 truncate">Release</span></a></div>',
      '<p>Open <a href="/settings" class="text-primary underline hover:decoration-2">settings</a> for more.</p>',
      '<div><a href="/spotify" class="mh-inline-link">Open Spotify</a></div>',
      '<a href="/track/3" class="text-primary relative text-xs after:absolute after:-inset-y-2 after:inset-x-0">Expanded</a>',
      '<a href="/track/4" class="inline-flex h-8 items-center px-2 text-sm">Tall link</a>',
      '<a href="/track/5" class="inline-flex items-center rounded-md px-2 py-1 text-xs">Padded link</a>',
      '<div class="grid grid-cols-2"><a href="/card" class="flex items-center text-sm">Grid item</a></div>',
      '<a href="/playlist/1" class="focus-ring block rounded-md"><div class="aspect-square">Card</div></a>',
      '<a href="/album/2" class="focus-ring block rounded-md"><CoverArt /></a>',
      '<a href="/track/6" class="min-w-0 hover:underline"><span class="block truncate text-sm">Title</span><span class="block truncate text-xs">Artist</span></a>',
      '<a href="#main" class="sr-only focus:not-sr-only">Skip to content</a>',
      '<a href="/ext" class="text-primary inline-flex items-center gap-1 text-xs hover:underline">Open <ExternalLink class="size-3" /></a>'
    ].join('\n');

    expect(reported('Links.svelte', source)).toEqual([
      'Links.svelte:7:22: local(no-undersized-target)',
      'Links.svelte:8:40: local(no-undersized-target)',
      'Links.svelte:9:65: local(no-undersized-target)',
      'Links.svelte:21:1: local(no-undersized-target)'
    ]);
  });
});

describe('no-underline-only-focus in .svelte markup', () => {
  it('flags interactive elements and <script> class constants combining focus-visible:outline-hidden with focus-visible:underline', () => {
    const source = [
      '<script lang="ts">',
      "  const BAD_LINK = 'mh-target-min relative focus-visible:outline-hidden hover:underline focus-visible:underline';",
      "  const HIDE_ONLY = 'mh-target-min relative focus-visible:outline-hidden';",
      "  const GOOD_LINK = 'mh-target-min focus-ring relative rounded-xs hover:underline';",
      '</script>',
      '',
      '<button type="button" class="text-primary h-8 px-2 focus-visible:underline focus-visible:outline-hidden">Clear</button>',
      '<a href="/track/1" class="mh-target-min focus-visible:outline-hidden focus-visible:underline">Track</a>',
      '<a href="/track/2" class={cn("text-primary", HIDE_ONLY, "focus-visible:underline")}>Split</a>',
      '<a href="/track/3" class={cn("text-primary", BAD_LINK)}>Uses bad constant</a>',
      '<button type="button" class="text-primary focus-ring h-8 rounded-xs px-2">Good</button>',
      '<button type="button" class="text-primary focus-ring-inset h-8 px-2 focus-visible:underline focus-visible:outline-hidden">Inset</button>',
      '<button type="button" class="text-destructive-text focus-ring-destructive h-8 px-2 focus-visible:underline focus-visible:outline-hidden">Delete</button>',
      '<a href="/docs" class="mh-target-min focus-visible:outline-2 focus-visible:outline-ring focus-visible:underline">Explicit outline</a>',
      '<a href="/docs" class="mh-target-min focus-visible:underline">Native outline kept</a>',
      '<a href="/track/4" class={cn("text-primary", GOOD_LINK)}>Uses good constant</a>'
    ].join('\n');

    expect(reported('FocusLinks.svelte', source)).toEqual([
      'FocusLinks.svelte:2:9: local(no-underline-only-focus)',
      'FocusLinks.svelte:7:1: local(no-underline-only-focus)',
      'FocusLinks.svelte:8:1: local(no-underline-only-focus)',
      'FocusLinks.svelte:9:1: local(no-underline-only-focus)'
    ]);
  });
});

describe('no-generic-aria-label in .svelte markup', () => {
  it('flags aria-label and aria-labelledby on role-less span, div, and non-link Badge elements', () => {
    const source = [
      '<span aria-label="Explicit">E</span>',
      '<div aria-busy="true" aria-label="Loading">...</div>',
      '<span aria-labelledby="heading-id">·</span>',
      '<div aria-labelledby="section-id">Content</div>',
      '<Badge variant="outline" aria-label="AI synced">AI</Badge>',
      '<Badge aria-labelledby="badge-heading">AI</Badge>',
      '<span role="presentation" aria-label="Hidden role">E</span>',
      '<div role="none" aria-label="None role">...</div>'
    ].join('\n');

    expect(reported('GenericLabel.svelte', source)).toEqual([
      'GenericLabel.svelte:1:7: local(no-generic-aria-label)',
      'GenericLabel.svelte:2:23: local(no-generic-aria-label)',
      'GenericLabel.svelte:3:7: local(no-generic-aria-label)',
      'GenericLabel.svelte:4:6: local(no-generic-aria-label)',
      'GenericLabel.svelte:5:26: local(no-generic-aria-label)',
      'GenericLabel.svelte:6:8: local(no-generic-aria-label)',
      'GenericLabel.svelte:7:27: local(no-generic-aria-label)',
      'GenericLabel.svelte:8:18: local(no-generic-aria-label)'
    ]);
  });

  it('allows explicit roles, Badge with href/role/srDescription, spreads, and semantic elements', () => {
    const source = [
      '<div role="status" aria-label="Loading">...</div>',
      '<div role="group" aria-labelledby="group-heading">...</div>',
      '<span role="img" aria-label="Downloaded"><Check aria-hidden="true" /></span>',
      '<div role={dynamicRole} aria-label="Dynamic">...</div>',
      '<Badge href="/tracks" aria-label="View tracks">Tracks</Badge>',
      '<Badge {href} aria-label="View tracks">Tracks</Badge>',
      '<Badge role="status" aria-label="Synced">AI</Badge>',
      '<Badge srDescription=". Details">AI</Badge>',
      '<span {...restProps} aria-label="Spread span">E</span>',
      '<div {...props} aria-labelledby="spread-heading">Content</div>',
      '<Badge {...restProps} aria-label="Spread badge">AI</Badge>',
      '<button type="button" aria-label="Close">×</button>',
      '<section aria-labelledby="sec-heading">Body</section>',
      '<span><span aria-hidden="true">E</span><span class="sr-only">Explicit</span></span>'
    ].join('\n');

    expect(checkSvelteMarkup('ValidLabels.svelte', source)).toEqual([]);
  });
});

describe('no-bare-svg-aria-label in .svelte markup', () => {
  it('flags bare aria-label and aria-labelledby on Lucide icons and raw <svg> elements', () => {
    const source = [
      '<script lang="ts">',
      "  import { Clock, TriangleAlert as Warn } from '@lucide/svelte';",
      "  import Search from '@lucide/svelte/icons/search';",
      "  import * as Icons from '@lucide/svelte';",
      '</script>',
      '',
      '<Clock aria-label="Duration" />',
      '<Warn aria-labelledby="warn-id" />',
      '<Search aria-label="Find track" />',
      '<Icons.Heart aria-label="In favourites" />',
      '<svg aria-label="Status" viewBox="0 0 16 16"></svg>',
      '<svg aria-labelledby="svg-title" viewBox="0 0 16 16"></svg>'
    ].join('\n');

    expect(reported('Icons.svelte', source)).toEqual([
      'Icons.svelte:7:1: local(no-bare-svg-aria-label)',
      'Icons.svelte:8:1: local(no-bare-svg-aria-label)',
      'Icons.svelte:9:1: local(no-bare-svg-aria-label)',
      'Icons.svelte:10:1: local(no-bare-svg-aria-label)',
      'Icons.svelte:11:1: local(no-bare-svg-aria-label)',
      'Icons.svelte:12:1: local(no-bare-svg-aria-label)'
    ]);
  });

  it('allows Lucide icons and raw <svg> with role="img", aria-hidden="true", spread props, and non-Lucide components', () => {
    const source = [
      '<script lang="ts">',
      "  import { Clock, Heart, TriangleAlert } from '@lucide/svelte';",
      "  import Spinner from './Spinner.svelte';",
      '  const props = { role: "img" };',
      '</script>',
      '',
      '<Heart role="img" aria-label="In favourites" />',
      '<Clock aria-hidden="true" /><span class="sr-only">Duration</span>',
      '<TriangleAlert aria-label="Sources disagree" {...props} />',
      '<svg role="img" aria-label="Waveform" viewBox="0 0 16 16"></svg>',
      '<svg aria-hidden="true" viewBox="0 0 16 16"></svg>',
      '<svg aria-label="Custom" {...props}></svg>',
      '<Spinner aria-label="Loading" />'
    ].join('\n');

    expect(checkSvelteMarkup('ValidIcons.svelte', source)).toEqual([]);
  });
});

describe('no-static-button-aria-label in .svelte markup', () => {
  it('flags buttons with a fixed literal aria-label that omits or cannot track visible text children', () => {
    const source = [
      '<button type="button" aria-label="Sort tracks">Custom order</button>',
      '<Button aria-label="Sort tracks"><span>{label}</span></Button>',
      '<button type="button" aria-label={"Toggle playback"}>{#if playing}Pause{:else}Play{/if}</button>',
      '<Button {...props} aria-label="Sort tracks"><ArrowUpDown aria-hidden="true" /><span>{sortLabel}</span></Button>'
    ].join('\n');

    expect(reported('ButtonLabels.svelte', source)).toEqual([
      'ButtonLabels.svelte:1:23: local(no-static-button-aria-label)',
      'ButtonLabels.svelte:2:9: local(no-static-button-aria-label)',
      'ButtonLabels.svelte:3:23: local(no-static-button-aria-label)',
      'ButtonLabels.svelte:4:20: local(no-static-button-aria-label)'
    ]);
  });

  it('allows icon-only buttons, symbol-only buttons, dynamic aria-labels, and matching static labels', () => {
    const source = [
      '<button type="button" aria-label="Close">×</button>',
      '<Button aria-label="Keyboard shortcuts">?</Button>',
      '<Button aria-label="New playlist"><Plus aria-hidden="true" /></Button>',
      '<Button aria-label="Import M3U"><FileUp aria-hidden="true" /><span class="hidden sm:inline">Import M3U</span></Button>',
      '<Button aria-label="Search everywhere"><Search /><span>Search</span><kbd>{shortcutHint}</kbd></Button>',
      '<button type="button" aria-label="Play"><span aria-hidden="true">1×</span><span class="sr-only">Play</span></button>',
      '<button type="button" aria-label={formatSpeedTriggerAriaLabel(rate)}>{rate}×</button>',
      '<Button {...props} aria-label={formatPlaylistSortAriaLabel(sortKey, sortDir)}><span>{sortLabel}</span></Button>'
    ].join('\n');

    expect(checkSvelteMarkup('ValidButtons.svelte', source)).toEqual([]);
  });
});

describe('no-input-border-override in .svelte markup', () => {
  it('flags Input and Textarea call sites that pass border-transparent or border-border', () => {
    const source = [
      '<Input class="bg-secondary h-9 rounded-lg border-transparent" />',
      '<Input class="h-9 rounded-lg border-border" />',
      '<Textarea class={cn("min-h-20", invalid ? "border-destructive" : "border-transparent")} />',
      '<Textarea class="dark:border-border rounded-lg" />'
    ].join('\n');

    expect(reported('SheetInputs.svelte', source)).toEqual([
      'SheetInputs.svelte:1:1: local(no-input-border-override)',
      'SheetInputs.svelte:2:1: local(no-input-border-override)',
      'SheetInputs.svelte:3:1: local(no-input-border-override)',
      'SheetInputs.svelte:4:1: local(no-input-border-override)'
    ]);
  });

  it('allows Input and Textarea keeping default borders, border-0 inside composite wrappers, or focus-visible:border-transparent', () => {
    const source = [
      '<Input class="bg-secondary focus-visible:bg-background h-9 rounded-lg" />',
      '<Input class="h-full flex-1 rounded-none border-0 bg-transparent" />',
      '<Textarea class="resize-none border-0 focus-visible:border-transparent" />',
      '<Textarea class="border-control-border" />'
    ].join('\n');

    expect(checkSvelteMarkup('ValidInputs.svelte', source)).toEqual([]);
  });
});

describe('no-decorative-control-border in .svelte markup', () => {
  it('flags interactive controls that pair full border with border-border or border-separator', () => {
    const source = [
      '<button type="button" class="rounded-lg border border-border px-3 py-2">Reload</button>',
      '<button type="button" class={cn("rounded-lg border p-3", picked ? "border-primary" : "border-border")}>Card</button>',
      '<div role="radio" aria-checked="false" class="rounded-lg border border-separator p-3">Option</div>',
      '<div role="button" tabindex="0" class="rounded-lg border dark:border-border p-3">Action</div>',
      '<div role="region" ondragover={onDragOver} ondrop={onDrop} class="rounded-lg border border-dashed border-separator p-4">Drop</div>',
      '<div ondrop={onDrop} class={cn("rounded-xl border-2 border-dashed", active ? "border-primary" : "border-separator")}>Upload</div>'
    ].join('\n');

    expect(reported('InteractiveBorders.svelte', source)).toEqual([
      'InteractiveBorders.svelte:1:1: local(no-decorative-control-border)',
      'InteractiveBorders.svelte:2:1: local(no-decorative-control-border)',
      'InteractiveBorders.svelte:3:1: local(no-decorative-control-border)',
      'InteractiveBorders.svelte:4:1: local(no-decorative-control-border)',
      'InteractiveBorders.svelte:5:1: local(no-decorative-control-border)',
      'InteractiveBorders.svelte:6:1: local(no-decorative-control-border)'
    ]);
  });

  it('allows border-control-border, directional dividers, and non-interactive decorative containers', () => {
    const source = [
      '<button type="button" class="rounded-lg border border-control-border px-3 py-2">Reload</button>',
      '<div role="radio" aria-checked="false" class="rounded-lg border border-control-border p-3">Option</div>',
      '<div role="region" ondragover={onDragOver} ondrop={onDrop} class="rounded-lg border border-dashed border-control-border p-4">Drop</div>',
      '<button type="button" class="border-t border-border px-3 py-2">Top divider</button>',
      '<button type="button" class="border-b border-separator px-3 py-2">Bottom divider</button>',
      '<button type="button" class="border-l border-border px-3 py-2">Left divider</button>',
      '<button type="button" class="border-r border-separator px-3 py-2">Right divider</button>',
      '<button type="button" class="rounded-lg border border-transparent hover:border-border px-3 py-2">Hover only</button>',
      '<div class="rounded-lg border border-border p-4">Static card</div>'
    ].join('\n');

    expect(checkSvelteMarkup('ValidControlBorders.svelte', source)).toEqual([]);
  });
});

describe('no-low-contrast-option-focus in .svelte markup', () => {
  it('flags role="option" elements with translucent ring-primary/... or focus-visible:ring-2 without focus-visible:ring-ring or focus-ring', () => {
    const source = [
      '<div role="option" tabindex="0" class={cn("rounded-xl border", selected && "ring-primary/30")}>Item</div>',
      '<div role="option" tabindex="0" class="rounded-xl border focus-visible:ring-2 focus-visible:outline-hidden">Item</div>',
      '<div role="option" tabindex="0" class="rounded-xl border focus-visible:ring-primary/40">Item</div>'
    ].join('\n');

    expect(reported('OptionList.svelte', source)).toEqual([
      'OptionList.svelte:1:1: local(no-low-contrast-option-focus)',
      'OptionList.svelte:2:1: local(no-low-contrast-option-focus)',
      'OptionList.svelte:3:1: local(no-low-contrast-option-focus)'
    ]);
  });

  it('allows role="option" elements using focus-ring or focus-visible:ring-2 with focus-visible:ring-ring', () => {
    const source = [
      '<div role="option" tabindex="0" class={cn("focus-ring rounded-xl border", selected ? "border-primary" : "border-control-border")}>Item</div>',
      '<div role="option" tabindex="0" class="rounded-xl border focus-visible:ring-2 focus-visible:ring-ring">Item</div>',
      '<div role="option" tabindex="0" class="focus-ring-inset rounded-xl border">Item</div>'
    ].join('\n');

    expect(checkSvelteMarkup('ValidOptions.svelte', source)).toEqual([]);
  });
});

describe('no-dynamic-aria-label-with-pressed in .svelte markup', () => {
  it('flags buttons combining aria-pressed with a dynamic aria-label expression', () => {
    const source = [
      '<Button aria-label={repeatLabel} aria-pressed={repeatOn}>Repeat</Button>',
      '<Button aria-label={playing ? `Pause ${title}` : `Play ${title}`} aria-pressed={playing}>Play</Button>',
      '<button type="button" aria-pressed={active} aria-label="Preview {title}">Preview</button>',
      '<div role="button" aria-pressed={on} aria-label={modeLabel}>Mode</div>'
    ].join('\n');

    expect(reported('ToggleLabels.svelte', source)).toEqual([
      'ToggleLabels.svelte:1:9: local(no-dynamic-aria-label-with-pressed)',
      'ToggleLabels.svelte:2:9: local(no-dynamic-aria-label-with-pressed)',
      'ToggleLabels.svelte:3:45: local(no-dynamic-aria-label-with-pressed)',
      'ToggleLabels.svelte:4:38: local(no-dynamic-aria-label-with-pressed)'
    ]);
  });

  it('allows static aria-label with aria-pressed, dynamic aria-label without aria-pressed, and documented escape-hatch comments', () => {
    const source = [
      '<Button aria-label="Shuffle" aria-pressed={shuffleOn}>Shuffle</Button>',
      "<Button aria-label={'Favourite'} aria-pressed={liked}>Favourite</Button>",
      '<Button aria-label={repeatLabel}>Repeat</Button>',
      '<Button aria-label={accessibleLabel}>Preview</Button>',
      '<button type="button" aria-pressed={muted}>Mute</button>',
      '<!-- oxlint-disable-next-line local/no-dynamic-aria-label-with-pressed -- column sort header keeps static prefix -->',
      '<button type="button" aria-pressed={sorted} aria-label={sortLabel}>Duration</button>',
      '<!-- eslint-disable-next-line local/no-dynamic-aria-label-with-pressed -- unavailability suffix only -->',
      '<Button aria-pressed={visible} aria-label={lyricsLabel}>Lyrics</Button>'
    ].join('\n');

    expect(checkSvelteMarkup('ValidToggles.svelte', source)).toEqual([]);
  });
});

describe('no-positive-tabindex in .svelte markup', () => {
  it('flags positive tabindex literals in markup (WCAG 2.2 Failure F44)', () => {
    const source = [
      '<button type="button" tabindex="1">First</button>',
      '<div tabindex={2}>Second</div>',
      '<Button tabindex="10">Third</Button>',
      '<div tabindex="0">Natural order</div>',
      '<h2 tabindex="-1">Programmatic focus anchor</h2>',
      '<input tabindex={-1} />'
    ].join('\n');

    expect(reported('FocusOrder.svelte', source)).toEqual([
      'FocusOrder.svelte:1:23: local(no-positive-tabindex)',
      'FocusOrder.svelte:2:6: local(no-positive-tabindex)',
      'FocusOrder.svelte:3:9: local(no-positive-tabindex)'
    ]);
  });
});

tester.run('no-text-destructive', rules['no-text-destructive'], {
  valid: [
    "const c = 'text-destructive-text hover:text-destructive-text';",
    "const c = 'bg-destructive text-destructive-foreground';",
    "const c = 'bg-destructive/10 dark:bg-destructive/12 text-destructive-text';",
    "const c = 'border-border-destructive focus-ring-destructive';",
    'const c = `text-destructive-text ${extra}`;'
  ],
  invalid: [
    { code: "const c = 'text-destructive';", errors: 1 },
    { code: "const c = 'text-muted-foreground hover:text-destructive';", errors: 1 },
    { code: "const c = 'dark:focus-visible:text-destructive';", errors: 1 },
    { code: "const c = 'text-destructive!';", errors: 1 },
    { code: "const c = 'text-destructive/90';", errors: 1 },
    { code: 'const c = `rounded-lg text-destructive ${extra}`;', errors: 1 }
  ]
});

describe('no-text-destructive in .svelte markup', () => {
  const source = [
    '<script>',
    "  const ok = 'text-destructive-text';",
    '</script>',
    '',
    '<p role="alert" class="text-destructive text-xs">text-destructive as prose is fine</p>',
    '<Button class="text-muted-foreground hover:text-destructive h-9">Remove</Button>',
    '<Button class="text-destructive-text hover:text-destructive-text h-9">Remove</Button>',
    '<Button class="bg-destructive text-destructive-foreground h-9">Delete</Button>',
    "<p class={cn('text-xs', err && 'dark:text-destructive')}>Error</p>",
    '<button aria-label="Avoid text-destructive"><span aria-hidden="true">?</span></button>',
    '<p class={`text-xs hover:text-destructive! ${ok}`}>Error</p>'
  ].join('\n');

  it('reports text-destructive and its state variants in class attributes and cn() calls without false positives', () => {
    expect(reported('Errors.svelte', source)).toEqual([
      'Errors.svelte:5:24: local(no-text-destructive)',
      'Errors.svelte:6:16: local(no-text-destructive)',
      'Errors.svelte:9:32: local(no-text-destructive)',
      'Errors.svelte:11:12: local(no-text-destructive)'
    ]);
  });
});

tester.run('no-dim-text-on-fill', rules['no-dim-text-on-fill'], {
  valid: [
    "const c = 'text-muted-foreground-dim';",
    "const c = 'bg-muted text-muted-foreground';",
    "const c = 'bg-secondary text-foreground';",
    "const c = 'bg-card text-muted-foreground-dim';",
    "const c = cn('flex', disabled ? 'text-muted-foreground-dim' : 'text-foreground hover:bg-accent');"
  ],
  invalid: [
    { code: "const c = 'bg-muted text-muted-foreground-dim';", errors: 1 },
    { code: "const c = 'bg-secondary dark:text-muted-foreground-dim';", errors: 1 },
    { code: "const c = 'text-muted-foreground-dim hover:bg-accent';", errors: 1 },
    { code: "const c = 'bg-input text-muted-foreground-dim!';", errors: 1 },
    {
      code: "const c = cn('bg-muted text-foreground', disabled && 'text-muted-foreground-dim line-through');",
      errors: 1
    },
    {
      code: "const c = cn('text-muted-foreground-dim', active && 'bg-secondary');",
      errors: 1
    },
    {
      code: 'const c = `bg-muted ${disabled ? "text-muted-foreground-dim" : "text-foreground"}`;',
      errors: 1
    }
  ]
});

describe('no-dim-text-on-fill in .svelte markup', () => {
  it('flags elements combining text-muted-foreground-dim with bg-muted, bg-secondary, bg-accent, or bg-input', () => {
    const source = [
      '<script lang="ts">',
      "  const DIM = 'text-muted-foreground-dim';",
      '</script>',
      '',
      '<kbd class="bg-muted text-muted-foreground-dim">K</kbd>',
      '<kbd class={cn("bg-muted text-foreground", disabled && "text-muted-foreground-dim line-through")}>K</kbd>',
      '<div class="bg-secondary text-muted-foreground-dim">Chip</div>',
      '<div class="bg-accent text-muted-foreground-dim">Hover</div>',
      '<input class="bg-input text-muted-foreground-dim" />',
      '<div class={cn(DIM, "bg-muted")}>Const</div>',
      "<div class=\"bg-muted {disabled ? 'text-muted-foreground-dim' : 'text-foreground'}\">Interp</div>"
    ].join('\n');

    expect(reported('Badges.svelte', source)).toEqual([
      'Badges.svelte:5:1: local(no-dim-text-on-fill)',
      'Badges.svelte:6:1: local(no-dim-text-on-fill)',
      'Badges.svelte:7:1: local(no-dim-text-on-fill)',
      'Badges.svelte:8:1: local(no-dim-text-on-fill)',
      'Badges.svelte:9:1: local(no-dim-text-on-fill)',
      'Badges.svelte:10:1: local(no-dim-text-on-fill)',
      'Badges.svelte:11:1: local(no-dim-text-on-fill)'
    ]);
  });

  it('allows text-muted-foreground on fills, dim text on non-fill surfaces, and mutually exclusive ternary branches', () => {
    const source = [
      '<kbd class={cn("bg-muted text-foreground", disabled && "text-muted-foreground line-through")}>K</kbd>',
      '<div class="bg-card text-muted-foreground-dim">Card</div>',
      '<div class="text-muted-foreground-dim line-through">Row</div>',
      '<button type="button" class={cn("h-8 px-2", isFirst ? "text-muted-foreground-dim cursor-not-allowed" : "text-foreground hover:bg-accent")}>Move</button>',
      '<button type="button" class={cn("h-8 px-2", selected && "bg-muted", present ? "text-foreground hover:bg-muted" : "text-muted-foreground-dim")}>A</button>'
    ].join('\n');

    expect(checkSvelteMarkup('ValidBadges.svelte', source)).toEqual([]);
  });
});
