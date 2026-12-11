<script lang="ts">
  import { Switch as SwitchPrimitive } from 'bits-ui';
  import { cn, type WithoutChildrenOrChild } from '#lib/utils.js';
  import { glassSwitch } from '#lib/glass/glass-controls.svelte.ts';

  let {
    ref = $bindable(null),
    class: className,
    checked = $bindable(false),
    size = 'default',
    ...restProps
  }: WithoutChildrenOrChild<SwitchPrimitive.RootProps> & {
    size?: 'sm' | 'default';
  } = $props();
</script>

<!--
	iOS switch. Touch gets the iOS geometry (51×31 track, 27px white thumb with its two-layer
	shadow); a mouse keeps the compact desktop size. The off track keeps the translucent
	--switch-off fill with a 1px --control-border stroke (≥ 3:1 in light, dark, and Increase
	Contrast); Increase Contrast also edges the thumb. Under the Glass theme it is drawn as
	liquid-glass-svelte's Switch, still this bits-ui switch underneath (glass-controls.svelte.ts).
-->
<SwitchPrimitive.Root
  bind:ref
  bind:checked
  data-slot="switch"
  data-size={size}
  class={cn(
    'data-[state=checked]:bg-primary data-[state=unchecked]:bg-switch-off data-[state=unchecked]:border-control-border focus-visible:border-ring! focus-visible:ring-ring/50 aria-invalid:ring-destructive/20 dark:aria-invalid:ring-destructive/40 aria-invalid:border-destructive! dark:aria-invalid:border-destructive/50! peer group/switch relative inline-flex shrink-0 items-center rounded-full border transition-[color,background-color,border-color,box-shadow] duration-200 ease-[cubic-bezier(0.23,1,0.32,1)] after:absolute after:-inset-x-3 after:-inset-y-2 focus-visible:ring-3 focus-visible:outline-hidden aria-disabled:cursor-not-allowed aria-disabled:opacity-50 aria-invalid:ring-3 data-disabled:cursor-not-allowed data-disabled:opacity-50 not-pointer-coarse:data-[size=default]:h-[18.4px] not-pointer-coarse:data-[size=default]:w-[32px] not-pointer-coarse:data-[size=sm]:h-[14px] not-pointer-coarse:data-[size=sm]:w-[24px] data-[state=checked]:border-transparent pointer-coarse:h-[31px] pointer-coarse:w-[51px] pointer-coarse:p-px',
    className
  )}
  {...restProps}
  {@attach glassSwitch(() => ({ checked, disabled: !!restProps.disabled }))}
>
  <SwitchPrimitive.Thumb
    data-slot="switch-thumb"
    class="contrast-more:border-border pointer-events-none block rounded-full bg-white shadow-[0_1px_3px_rgb(0_0_0/0.18),0_1px_1px_rgb(0_0_0/0.06)] ring-0 transition-transform duration-200 ease-[cubic-bezier(0.23,1,0.32,1)] not-pointer-coarse:group-data-[size=default]/switch:size-4 not-pointer-coarse:group-data-[size=sm]/switch:size-3 not-pointer-coarse:data-[state=checked]:translate-x-[calc(100%-2px)] data-[state=unchecked]:translate-x-0 contrast-more:border not-pointer-coarse:rtl:data-[state=checked]:translate-x-[calc(-100%)] pointer-coarse:size-[27px] pointer-coarse:shadow-[0_3px_8px_rgb(0_0_0/0.15),0_3px_1px_rgb(0_0_0/0.06)] pointer-coarse:data-[state=checked]:translate-x-5 pointer-coarse:rtl:data-[state=checked]:-translate-x-5"
  />
</SwitchPrimitive.Root>
