<script lang="ts" module>
  import { type VariantProps, tv } from 'tailwind-variants/lite';
  import { twMerge } from '#lib/utils.js';

  export const badgeVariants = tv(
    {
      base: 'min-h-5 gap-1 rounded-full border border-transparent px-2 py-0.5 text-caption-1 transition-[color,background-color,border-color,box-shadow] has-data-[icon=inline-end]:pr-1.5 has-data-[icon=inline-start]:pl-1.5 [&>svg]:size-3! focus-ring aria-invalid:ring-1 aria-invalid:ring-ring-destructive aria-invalid:border-border-destructive group/badge inline-flex w-fit shrink-0 items-center justify-center overflow-hidden whitespace-nowrap transition-colors [&>svg]:pointer-events-none',
      variants: {
        variant: {
          default: 'bg-primary text-primary-foreground [a]:hover:bg-primary/80',
          secondary: 'bg-secondary text-secondary-foreground [a]:hover:bg-secondary-hover',
          // Semantic tints, light enough that the label clears 4.5:1 on white, grouped and
          // elevated surfaces alike (destructive ≥ 4.64, warning ≥ 4.53).
          destructive:
            'bg-destructive/10 [a]:hover:bg-destructive/15 focus-ring-destructive text-destructive-text dark:bg-destructive/12',
          warning:
            'bg-warning/6 text-warning-text dark:bg-warning/15 [a]:hover:bg-warning/10 dark:[a]:hover:bg-warning/20',
          // Only for a badge that is itself a link or a button: green text means "tappable".
          // A positive state you cannot tap is `secondary` with a text-primary glyph
          // (<Badge variant="secondary"><CircleCheck class="text-primary" />Confirmed</Badge>).
          tinted: 'bg-primary/12 text-primary [a]:hover:bg-primary/18',
          outline:
            'border-border text-foreground [a]:hover:bg-muted [a]:hover:text-muted-foreground',
          ghost: 'hover:bg-muted hover:text-muted-foreground',
          link: 'text-primary underline underline-offset-4 decoration-1 hover:decoration-2 focus-visible:decoration-2'
        }
      },
      defaultVariants: {
        variant: 'default'
      }
    },
    { twMerge }
  );

  export type BadgeVariant = VariantProps<typeof badgeVariants>['variant'];
</script>

<script lang="ts">
  import type { HTMLAnchorAttributes } from 'svelte/elements';
  import type { GlassMaterial } from 'liquid-glass-svelte';
  import { cn, type WithElementRef } from '#lib/utils.js';
  import { glassSurface } from '#lib/glass/glass.svelte.ts';

  let {
    ref = $bindable(null),
    href,
    class: className,
    variant = 'default',
    glass = true,
    srDescription,
    children,
    ...restProps
  }: WithElementRef<HTMLAnchorAttributes> & {
    variant?: BadgeVariant;
    /**
     * False for a badge in a list row: each glass badge in a scrolling list pictures the page again
     * on every scroll, and a long list of them is what made /quality stutter on real GPUs.
     */
    glass?: boolean;
    srDescription?: string;
  } = $props();

  // Under the Glass theme a solid badge is tinted glass (its colour is its own background) and a
  // washed or outlined one is clear glass. Ghost and link badges have no surface to make glass.
  const GLASS: Partial<Record<NonNullable<BadgeVariant>, GlassMaterial>> = {
    default: 'tinted',
    secondary: 'clear',
    destructive: 'clear',
    warning: 'clear',
    tinted: 'clear',
    outline: 'clear'
  };
  const material = $derived(glass ? GLASS[variant ?? 'default'] : undefined);
  const surface = $derived(
    material ? glassSurface({ material, swell: false, pull: false, tint: 0.5, blur: 6 }) : undefined
  );
</script>

<svelte:element
  this={href ? 'a' : 'span'}
  bind:this={ref}
  data-slot="badge"
  {href}
  class={cn(badgeVariants({ variant }), className)}
  {...restProps}
  {@attach surface}
>
  {@render children?.()}
  {#if srDescription}
    <span class="sr-only">{srDescription}</span>
  {/if}
</svelte:element>
