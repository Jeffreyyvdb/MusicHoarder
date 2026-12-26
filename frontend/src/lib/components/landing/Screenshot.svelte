<script lang="ts">
  /**
   * A screenshot from `static/screenshots/` (the same files the README embeds). Every image there
   * has a `-1200` sibling, so the browser picks the smaller one on a phone or a 1x screen. Images are
   * lazy, except the one with `dark`, a variant shown instead in dark mode.
   *
   * That is the hero, the page's largest paint: it loads at once, at high priority. Lazy loading cannot pick the theme's file there, so a `<picture>` picks
   * it from the system scheme, which is what the page follows unless an app theme was set against
   * it. Only then is the other file shown — lazily, so the common case fetches one image. The
   * first view waits for that one image, so it also comes as AVIF (a third smaller) and in a `-900`
   * size. A size's rounded height is what lays the page out: 900x579 has exactly the shape of
   * 1200x772, where 800x514 would move everything below it by a pixel or two.
   */
  type Props = {
    name: string;
    alt: string;
    /** Intrinsic size of the full-size file, which also fixes the aspect ratio before it loads. */
    width: number;
    height: number;
    dark?: string;
    sizes?: string;
  };
  const {
    name,
    alt,
    width,
    height,
    dark,
    sizes = '(min-width: 1200px) 1200px, 100vw'
  }: Props = $props();

  const src = (file: string) => `/screenshots/${file}.webp`;
  const srcset = (file: string) =>
    `/screenshots/${file}-1200.webp 1200w, /screenshots/${file}.webp ${width}w`;
  const prioritySrcset = (file: string, format: 'webp' | 'avif') =>
    `/screenshots/${file}-900.${format} 900w, /screenshots/${file}-1200.${format} 1200w, /screenshots/${file}.${format} ${width}w`;
</script>

{#if dark}
  <picture class="mh-shot-system block">
    <source
      media="(prefers-color-scheme: dark)"
      type="image/avif"
      srcset={prioritySrcset(dark, 'avif')}
      {sizes}
    />
    <source media="(prefers-color-scheme: dark)" srcset={prioritySrcset(dark, 'webp')} {sizes} />
    <source type="image/avif" srcset={prioritySrcset(name, 'avif')} {sizes} />
    <img
      src={src(name)}
      srcset={prioritySrcset(name, 'webp')}
      {sizes}
      {alt}
      {width}
      {height}
      fetchpriority="high"
      class="h-auto w-full"
    />
  </picture>
  <!-- An app theme set against the system scheme: the other file, fetched only when shown. -->
  <img
    src={src(name)}
    srcset={srcset(name)}
    {sizes}
    {alt}
    {width}
    {height}
    loading="lazy"
    decoding="async"
    class="mh-shot-override-light hidden h-auto w-full"
  />
  <img
    src={src(dark)}
    srcset={srcset(dark)}
    {sizes}
    {alt}
    {width}
    {height}
    loading="lazy"
    decoding="async"
    class="mh-shot-override-dark hidden h-auto w-full"
  />
{:else}
  <img
    src={src(name)}
    srcset={srcset(name)}
    {sizes}
    {alt}
    {width}
    {height}
    loading="lazy"
    decoding="async"
    class="h-auto w-full"
  />
{/if}

<style>
  /* mode-watcher puts `.dark` on <html> for a dark app theme, whether from the system or chosen. */
  @media (prefers-color-scheme: light) {
    :global(.dark) .mh-shot-system {
      display: none;
    }
    :global(.dark) .mh-shot-override-dark {
      display: block;
    }
  }
  @media (prefers-color-scheme: dark) {
    :global(html:not(.dark)) .mh-shot-system {
      display: none;
    }
    :global(html:not(.dark)) .mh-shot-override-light {
      display: block;
    }
  }
</style>
