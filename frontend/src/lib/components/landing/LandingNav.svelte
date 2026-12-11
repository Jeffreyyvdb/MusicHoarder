<script lang="ts">
  import { page } from '$app/state';
  import PublicButton from '#lib/components/landing/PublicButton.svelte';
  import ThemeToggle from '#lib/components/ThemeToggle.svelte';
  import BrandMark from '#lib/components/BrandMark.svelte';
  import { createPrimaryCta } from '#lib/components/landing/cta.svelte.ts';

  const signedIn = $derived(Boolean(page.data.sessionRole));
  // The section links only exist on the landing page itself; About, Contact and Privacy share this
  // bar, so their links point back at the landing page's sections.
  const onLanding = $derived(page.url.pathname === '/');
  const sectionHref = (id: string) => (onLanding ? `#${id}` : `/#${id}`);

  const cta = createPrimaryCta({
    signedOutLabel: 'Try the live demo',
    shortSignedOutLabel: 'Live demo',
    shortSignedInLabel: 'Open app'
  });

  const sections: ReadonlyArray<{ id: string; label: string }> = [
    { id: 'listen', label: 'Listen' },
    { id: 'organize', label: 'Organize' },
    { id: 'review', label: 'Review' },
    { id: 'grow', label: 'Grow' },
    { id: 'quickstart', label: 'Self-host' }
  ];

  // A phone has room for the brand and two controls, not three: with Sign in, the theme menu and
  // the demo button the row was wider than a 390pt screen (and wider still in the hardware skin's
  // monospace capitals), so the button was cut off at the edge. Below md the theme menu moves to
  // the footer, the signed-in button takes a short label, and the wordmark is the one thing that
  // gives way on a screen narrower still.
  //
  // Every tap target in the bar is 44pt on a touch screen (the section links only show from md,
  // where a tablet still has a finger): the controls grow to 44px, the text links grow their hit
  // area with padding rather than their type.
  const link =
    'text-muted-foreground hover:text-foreground hidden text-nav transition-colors md:inline-flex md:items-center md:justify-center pointer-coarse:min-h-11 pointer-coarse:min-w-11 pointer-coarse:px-1';
</script>

<!-- The page's own navigation bar, floating over the content as it scrolls: the one piece of glass
     on the page. `.mh-glass` is the app's accessibility hook — it goes solid under Reduce
     Transparency and Increase Contrast. -->
<header
  class="mh-glass bg-background/80 border-separator sticky top-0 z-40 border-b pt-[env(safe-area-inset-top)] backdrop-blur-xl backdrop-saturate-150"
>
  <nav
    aria-label="Main"
    class="mx-auto flex min-h-14 max-w-[1200px] flex-wrap items-center justify-between gap-x-3 gap-y-1 px-4 py-1 md:min-h-12 md:px-10"
  >
    <a
      href="/"
      class="text-body flex min-h-11 shrink-0 items-center gap-2 font-semibold tracking-tight md:text-[0.9375rem]"
    >
      <BrandMark class="size-7 shrink-0 md:size-6" />
      <span class="truncate">MusicHoarder</span>
    </a>

    <div class="flex flex-wrap items-center gap-x-1 gap-y-1 md:gap-x-6">
      {#each sections as section (section.id)}
        <a href={sectionHref(section.id)} class={link}>{section.label}</a>
      {/each}
      <a
        href="https://github.com/Jeffreyyvdb/MusicHoarder"
        target="_blank"
        rel="noopener noreferrer"
        class={link}
      >
        GitHub
      </a>
      <ThemeToggle class="hidden md:inline-flex pointer-coarse:size-11" />
      {#if !signedIn}
        <PublicButton
          variant="ghost"
          size="sm"
          href="/login"
          class="min-h-11 rounded-full px-3 md:h-auto md:min-h-7 md:py-1"
        >
          Sign in
        </PublicButton>
      {/if}
      <PublicButton
        size="sm"
        onclick={cta.activate}
        busy={cta.busy}
        class="min-h-11 rounded-full px-4 md:h-auto md:min-h-7 md:px-3 md:py-1"
      >
        <span class="sm:hidden">{cta.shortLabel}</span>
        <span class="hidden sm:inline">{cta.label}</span>
      </PublicButton>
    </div>
  </nav>
</header>
