<script lang="ts">
  import SeoHead from '#lib/components/SeoHead.svelte';
  import PublicPageShell from '#lib/components/landing/PublicPageShell.svelte';
  import type { ProsePage } from '#lib/content/types.ts';
  import type { Snippet } from 'svelte';

  type Props = { page: ProsePage; eyebrow?: string; children?: Snippet };
  const { page, eyebrow, children }: Props = $props();

  /** Markdown sibling of this page, for readers who would rather have the plain-text version. */
  const markdownPath = $derived(`${page.path}.md`);
</script>

<SeoHead title={`${page.title} · MusicHoarder`} description={page.description} path={page.path} />

<!-- The same language as the landing page: a plain band for the article, a grouped band for the
     footer, the tint only on links. -->
<PublicPageShell>
  <article class="mx-auto max-w-[760px] px-4 pt-14 pb-20 md:px-10 md:pt-20 md:pb-28">
    {#if eyebrow}
      <p class="text-muted-foreground text-body font-semibold">{eyebrow}</p>
    {/if}
    <h1
      class={eyebrow
        ? 'mt-2 text-[2.125rem] leading-[1.08] font-bold tracking-[-0.03em] text-balance md:text-[3rem]'
        : 'text-[2.125rem] leading-[1.08] font-bold tracking-[-0.03em] text-balance md:text-[3rem]'}
    >
      {page.title}
    </h1>
    <p
      class="text-muted-foreground mt-5 text-[1.1875rem] leading-[1.5] text-pretty md:text-[1.3125rem]"
    >
      {page.description}
    </p>

    {#each page.sections as section (section.heading)}
      <section class="mt-12">
        <h2 class="text-2xl leading-[1.25] font-bold tracking-[-0.02em]">{section.heading}</h2>

        {#each section.blocks as block, i (i)}
          {#if block.kind === 'paragraph'}
            <p class="text-muted-foreground text-body mt-4 leading-[1.6] text-pretty">
              {block.text}
            </p>
          {:else if block.kind === 'list'}
            <ul class="mt-5 flex flex-col gap-3">
              {#each block.items as item (item)}
                <li class="text-muted-foreground text-body flex gap-3 leading-[1.55]">
                  <span
                    class="bg-muted-foreground-dim mt-[10px] size-1.5 shrink-0 rounded-full"
                    aria-hidden="true"
                  ></span>
                  <span class="min-w-0">{item}</span>
                </li>
              {/each}
            </ul>
          {:else}
            <ul
              class="bg-background-grouped dark:bg-card mt-5 flex flex-col rounded-[18px] px-5 py-2"
            >
              {#each block.items as link (link.href)}
                <li
                  class="border-separator text-muted-foreground text-body border-b py-3 leading-[1.5] last:border-b-0"
                >
                  <a
                    href={link.href}
                    target={link.href.startsWith('http') ? '_blank' : null}
                    rel={link.href.startsWith('http') ? 'noopener noreferrer' : null}
                    class="mh-inline-link font-medium"
                  >
                    {link.label}
                  </a>{#if link.note}<span>&nbsp;— {link.note}</span>{/if}
                </li>
              {/each}
            </ul>
          {/if}
        {/each}
      </section>
    {/each}

    {@render children?.()}

    <p class="text-muted-foreground text-nav mt-14 leading-[1.38]">
      Last updated {page.updated} ·
      <a
        href={markdownPath}
        data-sveltekit-reload
        class="hover:text-foreground inline-block underline underline-offset-2 pointer-coarse:py-3"
      >
        Read as Markdown
      </a>
    </p>
  </article>
</PublicPageShell>
