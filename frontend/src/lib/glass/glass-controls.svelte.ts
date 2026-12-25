/**
 * The app's controls drawn as liquid-glass-svelte's controls under the Glass theme: a bits-ui switch
 * gets the kit Switch's knob, track and lens; a role="slider" the RangeSlider's track and glass
 * thumb; a progress bar a glass track; a segmented control or a single-choice toggle group the
 * travelling lens of GlassTabs. The library's adapters draw them on the app's own elements; each
 * here does nothing while the theme is off, so the element, its ARIA, its handlers and its form
 * value stay the app's.
 */
import type { Attachment } from 'svelte/attachments';
import type { GlassLensProps, GlassSwitchState } from 'liquid-glass-svelte';
import { glassActive } from './glass-mode.svelte.ts';
import { glassLibrary, glassSurface } from './glass.svelte.ts';

export type { GlassSwitchState };

type Library = NonNullable<ReturnType<typeof glassLibrary>>;

function whileOn<T>(make: (library: Library, arg: T) => Attachment<HTMLElement>) {
  return (arg: T): Attachment<HTMLElement> =>
    (el) => {
      const library = glassActive() ? glassLibrary() : undefined;
      return library && make(library, arg)(el);
    };
}

/** On a bits-ui Switch.Root: the kit Switch, at the size the app gives the switch. */
export const glassSwitch = whileOn<() => GlassSwitchState>((library, state) =>
  library.glassSwitch(state)
);

/** On a role="slider" the app draws itself (the seek bar, the volume); `fraction` is where it stands. */
export const glassSlider = whileOn<() => number>((library, fraction) =>
  library.glassSlider(fraction)
);

export const glassSeek = whileOn<() => number>((library, fraction) => (element) => {
  let width = $state(0);
  const position = $derived(width > 0 ? Math.round(fraction() * width) / width : fraction());
  const observer = new ResizeObserver(([entry]) => {
    if (entry) width = Math.round(entry.contentRect.width);
  });
  observer.observe(element);
  const detach = library.glassSlider(() => position, { playback: true })(element);
  return () => {
    observer.disconnect();
    detach?.();
  };
});

/** On a read-only progress bar's track, filled in the host's `--glass-fill` (else `--primary`). */
export const glassTrack = whileOn<() => number>((library, fraction) =>
  library.glassTrack(fraction)
);

/**
 * Whether glass draws the controls: the theme is on and WebGL2 runs. For the two controls whose
 * markup must change for it: a segmented control's highlight, and a box round a `<progress>`.
 */
export function glassControlsOn(): boolean {
  return glassActive() && (glassLibrary()?.glassControlsReady() ?? false);
}

/** On a segmented control's or a toggle group's container: GlassTabs' lens, over its own thumb. */
export const glassSegments = whileOn<() => GlassLensProps>((library, read) =>
  library.glassSegments(read, { thumb: '[data-slot=segmented-control-thumb]' })
);

/** On a lone toggle: a clear glass button while it is pressed, its own look while it is not. */
export function glassPressed(pressed: () => boolean): Attachment<HTMLElement> {
  return (el) => (pressed() ? glassSurface({ material: 'clear' })(el) : undefined);
}
