import { createSubscriber } from 'svelte/reactivity';
import { isIosDevice } from '#lib/ios-safari.ts';

/**
 * Dynamic Type for the installed iOS app.
 *
 * The iOS text-style utilities in app.css (`text-body`, `text-title-2`, …) are sized as
 * `calc(<px> * var(--mh-dt, 1))`. Pixel type ignores the iPhone's Settings → Display & Brightness
 * → Text Size, and a Home Screen web app has no page-zoom control to make up for it, so this
 * measures the one thing WebKit does scale with that setting — the system `-apple-system-body`
 * font — and publishes the ratio to the default 17pt body as `--mh-dt` on <html>. Spacing stays px,
 * so text grows without the layout zooming. Clamped to 0.82–2.0: the smallest Text Size step and
 * 200% scaling (WCAG 2.2 SC 1.4.4 Resize Text).
 *
 * The setting can change while the app is backgrounded, so it is measured again whenever the page
 * becomes visible. Anything that derives a fixed height from the scale (TrackList's row height)
 * reads {@link dynamicTypeScale} and listens for {@link DYNAMIC_TYPE_CHANGE}.
 *
 * iOS only: elsewhere `--mh-dt` stays at its CSS default of 1 (desktop and Android have their own
 * zoom). app.html runs the same measurement before first paint so the app does not open at the
 * default size and then jump; this keeps it current and gives consumers the change event.
 */

/** Fired on `window` (detail: the new scale) when the measured Text Size changes. */
export const DYNAMIC_TYPE_CHANGE = 'mh:dynamic-type-change';

const MIN_SCALE = 0.82;
const MAX_SCALE = 2;
const BODY_PX = 17;
const ROOT_PX = 16;

function rootRatio(rootPx: number): number {
  return Number.isFinite(rootPx) && rootPx > 0 ? rootPx / ROOT_PX : 1;
}

/**
 * The current effective text scale `(rootPx / 16) * mhDt` (1 on the server or at default 16px
 * root with `--mh-dt: 1`). Reflects both desktop/Android browser font-size scaling (`rem`) and
 * iOS Dynamic Type (`--mh-dt`).
 */
export function dynamicTypeScale(): number {
  if (typeof document === 'undefined') return 1;
  const style = getComputedStyle(document.documentElement);
  const rootPx = parseFloat(style.fontSize);
  const rootScale = rootRatio(rootPx);
  const raw = style.getPropertyValue('--mh-dt');
  const mhDt = parseFloat(raw);
  const dt = Number.isFinite(mhDt) && mhDt > 0 ? mhDt : 1;
  return Math.round(rootScale * dt * 1000) / 1000;
}

/**
 * Clamp a measured body size (px) to the target Dynamic Type scale, then normalize against the
 * root font ratio (`rootPx / 16`) so `rem * --mh-dt` never double-scales if WebKit also scales
 * root `rem`. Exported for tests.
 */
export function scaleForBodySize(px: number, rootPx = ROOT_PX): number {
  if (!Number.isFinite(px) || px <= 0) return 1;
  const rootScale = rootRatio(rootPx);
  const target = Math.min(MAX_SCALE, Math.max(MIN_SCALE, px / BODY_PX));
  const scale = target / rootScale;
  return Math.round(scale * 1000) / 1000;
}

/**
 * Start tracking the Text Size setting. Returns the cleanup (removes the probe, the listener and
 * the published property). A no-op, returning a no-op, on the server and off iOS.
 */
export function installDynamicType(): () => void {
  if (typeof window === 'undefined' || typeof document === 'undefined' || !isIosDevice()) {
    return () => {};
  }
  const root = document.documentElement;
  // A hidden probe in the system body style. Absolutely positioned and invisible, so it never
  // affects layout or reaches assistive tech.
  const probe = document.createElement('span');
  probe.setAttribute('aria-hidden', 'true');
  probe.textContent = 'M';
  probe.style.cssText =
    'position:absolute;top:0;left:-9999px;visibility:hidden;pointer-events:none;';
  probe.style.font = '-apple-system-body';
  // Every iOS browser is WebKit, which parses the system font keywords; an engine that drops the
  // declaration (a desktop emulator claiming an iOS user agent) would measure its own default size
  // and shrink the text, so leave the scale at 1 there.
  if (!probe.style.font) return () => {};
  document.body.appendChild(probe);

  let current = dynamicTypeScale();
  const measure = (): void => {
    const rootPx = parseFloat(getComputedStyle(root).fontSize);
    const rootScale = rootRatio(rootPx);
    const nextDt = scaleForBodySize(parseFloat(getComputedStyle(probe).fontSize), rootPx);
    root.style.setProperty('--mh-dt', String(nextDt));
    const effective = Math.round(rootScale * nextDt * 1000) / 1000;
    if (effective !== current) {
      current = effective;
      window.dispatchEvent(new CustomEvent(DYNAMIC_TYPE_CHANGE, { detail: effective }));
    }
  };
  const onVisibility = (): void => {
    if (document.visibilityState === 'visible') measure();
  };

  measure();
  document.addEventListener('visibilitychange', onVisibility);

  return () => {
    document.removeEventListener('visibilitychange', onVisibility);
    probe.remove();
    root.style.removeProperty('--mh-dt');
  };
}

const onTypeChange = createSubscriber((update) => {
  window.addEventListener(DYNAMIC_TYPE_CHANGE, update);
  return () => window.removeEventListener(DYNAMIC_TYPE_CHANGE, update);
});

/** {@link dynamicTypeScale}, kept current in whatever `$derived` or effect reads it. */
export function liveDynamicTypeScale(): number {
  onTypeChange();
  return dynamicTypeScale();
}
