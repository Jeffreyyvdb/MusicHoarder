<script lang="ts">
  import { chevronRightIcon } from '#lib/components/public-icons.svelte';
  import PublicButton from '#lib/components/landing/PublicButton.svelte';
  import Screenshot from '#lib/components/landing/Screenshot.svelte';
  import { createPrimaryCta } from '#lib/components/landing/cta.svelte.ts';
  import { githubUrl } from '#lib/components/landing/landing-content.ts';

  const cta = createPrimaryCta({ signedOutLabel: 'Try the live demo' });
</script>

<section class="bg-background px-4 pt-14 pb-16 md:px-10 md:pt-24 md:pb-24">
  <div class="mx-auto max-w-[1200px] text-center">
    <p class="text-muted-foreground text-body font-semibold md:text-[1.1875rem] md:leading-[1.26]">
      Self-hosted · Open source · Free
    </p>
    <h1
      class="mx-auto mt-3 max-w-[960px] text-[2.75rem] leading-[1.02] font-bold tracking-[-0.035em] text-balance md:text-[4.25rem] lg:text-[5.75rem]"
    >
      Point it at the mess. Get back a library.
    </h1>
    <p
      class="text-muted-foreground mx-auto mt-6 max-w-[720px] text-[1.1875rem] leading-[1.45] text-pretty md:text-2xl"
    >
      MusicHoarder identifies every track by its sound, fixes the tags and builds a clean library on
      your own disk — then plays it in an app that feels at home on your iPhone, your Android phone
      and your desktop.
    </p>

    <div class="mt-9 flex flex-wrap items-center justify-center gap-x-6 gap-y-3">
      <PublicButton size="pill" onclick={cta.activate} busy={cta.busy}>{cta.label}</PublicButton>
      <a
        href={githubUrl}
        target="_blank"
        rel="noopener noreferrer"
        class="text-primary text-body inline-flex min-h-11 items-center font-medium hover:underline"
      >
        View on GitHub
        {@render chevronRightIcon('size-4')}
      </a>
    </div>

    <div class="mx-auto mt-12 max-w-[1200px] md:mt-16">
      <Screenshot
        name="hero"
        dark="hero-dark"
        priority
        width={2400}
        height={1543}
        sizes="(min-width: 1200px) 1200px, calc(100vw - 2rem)"
        alt="MusicHoarder on a desktop and an iPhone: the Home page of a real library, next to Now Playing with time-synced lyrics over the song's music video"
      />
    </div>

    <p class="text-muted-foreground text-nav mt-6 leading-[1.38]">
      Runs on your hardware · Your originals stay read-only · Plain files on disk
    </p>
  </div>
</section>
