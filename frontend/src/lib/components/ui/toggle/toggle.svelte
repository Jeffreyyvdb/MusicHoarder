<script lang="ts" module>
  import { type VariantProps, tv } from 'tailwind-variants/lite';

  export const toggleVariants = tv({
    base: "hover:text-foreground aria-pressed:bg-muted focus-ring aria-invalid:ring-1 aria-invalid:ring-ring-destructive aria-invalid:border-border-destructive data-[state=on]:bg-muted gap-1 rounded-lg text-sm font-medium transition-[color,background-color,border-color,box-shadow] [&_svg:not([class*='size-'])]:size-4 group/toggle hover:bg-muted inline-flex items-center justify-center whitespace-nowrap disabled:pointer-events-none disabled:opacity-50 [&_svg]:pointer-events-none [&_svg]:shrink-0",
    variants: {
      variant: {
        default: 'bg-transparent',
        outline: 'border-control-border hover:bg-muted border bg-transparent',
        // Apple-Music-style segmented control: pill segments riding inside the
        // translucent track drawn by ToggleGroup.Root (see toggle-group.svelte).
        // The selected segment lifts off the track rather than boxing itself in.
        // Dark keeps a white wash rather than SegmentedControl's solid thumb: this
        // variant lives over artwork (lyrics views, the share page), where a
        // translucent segment picks up the cover colour and a grey slab would not.
        segmented:
          'rounded-full border border-transparent bg-transparent font-medium text-muted-foreground hover:bg-transparent hover:text-foreground data-[state=on]:bg-segmented-thumb data-[state=on]:border-segmented-thumb-border data-[state=on]:text-foreground data-[state=on]:shadow-[0_1px_2px_rgb(0_0_0/0.12)] data-[state=on]:forced-colors:border-2 data-[state=on]:forced-colors:border-[CanvasText] aria-pressed:bg-segmented-thumb aria-pressed:border-segmented-thumb-border aria-pressed:text-foreground aria-pressed:forced-colors:border-2 aria-pressed:forced-colors:border-[CanvasText] dark:data-[state=on]:bg-white/[0.14] dark:aria-pressed:bg-white/[0.14] dark:data-[state=on]:shadow-none'
      },
      size: {
        default:
          'h-8 min-w-8 px-2.5 has-data-[icon=inline-end]:pr-2 has-data-[icon=inline-start]:pl-2',
        sm: "h-7 min-w-7 rounded-[min(var(--radius-md),12px)] px-2.5 text-[0.8rem] has-data-[icon=inline-end]:pr-1.5 has-data-[icon=inline-start]:pl-1.5 [&_svg:not([class*='size-'])]:size-3.5",
        lg: 'h-9 min-w-9 px-2.5 has-data-[icon=inline-end]:pr-2 has-data-[icon=inline-start]:pl-2'
      }
    },
    compoundVariants: [
      // Segments read as pills, so they need a little more side air than a bare toggle.
      // (`rounded-full` lives here, not on the variant, because the size variants set
      // their own radius and would otherwise win the merge.)
      { variant: 'segmented', class: 'rounded-full' },
      { variant: 'segmented', size: 'sm', class: 'px-3' },
      { variant: 'segmented', size: 'default', class: 'px-3.5' },
      { variant: 'segmented', size: 'lg', class: 'px-4' }
    ],
    defaultVariants: {
      variant: 'default',
      size: 'default'
    }
  });

  export type ToggleVariant = VariantProps<typeof toggleVariants>['variant'];
  export type ToggleSize = VariantProps<typeof toggleVariants>['size'];
  export type ToggleVariants = VariantProps<typeof toggleVariants>;
</script>

<script lang="ts">
  import { Toggle as TogglePrimitive } from 'bits-ui';
  import { cn } from '#lib/utils.js';
  import { glassPressed } from '#lib/glass/glass-controls.svelte.ts';

  let {
    ref = $bindable(null),
    pressed = $bindable(false),
    class: className,
    size = 'default',
    variant = 'default',
    ...restProps
  }: TogglePrimitive.RootProps & {
    variant?: ToggleVariant;
    size?: ToggleSize;
  } = $props();
</script>

<TogglePrimitive.Root
  bind:ref
  bind:pressed
  data-slot="toggle"
  class={cn(toggleVariants({ variant, size }), className)}
  {...restProps}
  {@attach glassPressed(() => pressed)}
/>
