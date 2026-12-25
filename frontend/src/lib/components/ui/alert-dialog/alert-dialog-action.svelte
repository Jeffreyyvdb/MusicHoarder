<script lang="ts">
  import { AlertDialog as AlertDialogPrimitive } from 'bits-ui';
  import {
    buttonVariants,
    type ButtonVariant,
    type ButtonSize
  } from '#lib/components/ui/button/index.js';
  import { cn } from '#lib/utils.js';
  import { getAlertDialogClose } from './alert-dialog.svelte';

  let {
    ref = $bindable(null),
    class: className,
    variant = 'default',
    size = 'default',
    disabled,
    busy = false,
    onclick,
    ...restProps
  }: AlertDialogPrimitive.ActionProps & {
    variant?: ButtonVariant;
    size?: ButtonSize;
    /**
     * In-flight async action state: keeps the button focusable with `aria-disabled="true"` and
     * `aria-busy="true"` instead of native `disabled`, so the browser does not drop focus to
     * `document.body` while the request runs.
     */
    busy?: boolean;
  } = $props();

  // The action closes its dialog once its own onclick has run, as an alert's buttons do on
  // iOS; an onclick that must keep the dialog up (say, a validation failure) calls
  // preventDefault(). See alert-dialog.svelte for why bits does not do this itself.
  const close = getAlertDialogClose();
  function handleClick(event: MouseEvent & { currentTarget: EventTarget & HTMLButtonElement }) {
    if (busy) {
      event.preventDefault();
      event.stopPropagation();
      return;
    }
    onclick?.(event);
    if (!event.defaultPrevented) close?.();
  }
</script>

<AlertDialogPrimitive.Action
  bind:ref
  data-slot="alert-dialog-action"
  class={cn(
    buttonVariants({ variant, size }),
    'max-md:text-body max-md:h-11 max-md:rounded-full',
    'cn-alert-dialog-action',
    className
  )}
  disabled={busy ? undefined : disabled}
  aria-disabled={busy ? 'true' : undefined}
  aria-busy={busy ? 'true' : undefined}
  onclick={handleClick}
  {...restProps}
/>
