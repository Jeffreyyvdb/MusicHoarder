/**
 * What liquid-glass-svelte's Switch and RangeSlider draw with, copied from its
 * `vendor/controls/glass/draw.ts` and `physics.ts` (upstream's, at the pinned commit de05162)
 * because the package exports neither file. Delete this file once it does: glass-controls.svelte.ts
 * then imports the same names from 'liquid-glass-svelte'.
 */

export type GlassOptics = {
  refraction: number;
  restRefraction: number;
  bevelWidth: number;
  cornerRadius: number;
  magnification: number;
  dispersion: number;
  blurCenter: number;
  blurEdge: number;
  frostBlur: number;
  rimIntensity: number;
  topReflection: number;
  innerShading: number;
  causticStrength: number;
  shadowOpacity: number;
  shadowSoftness: number;
  shadowOffset: number;
};

/** The press spring of the kit's slider and switch. */
export const PRESS = { omega: 16, zeta: 0.6 };

/** The hero slider's optics, designed for a 120-unit lens. */
export const sliderOptics: GlassOptics = {
  refraction: 37,
  restRefraction: 6,
  bevelWidth: 62,
  cornerRadius: 126,
  magnification: 0,
  dispersion: 0.12,
  blurCenter: 0.35,
  blurEdge: 2.2,
  frostBlur: 4,
  rimIntensity: 0.55,
  topReflection: 0.3,
  innerShading: 0.1,
  causticStrength: 0.08,
  shadowOpacity: 0.12,
  shadowSoftness: 34,
  shadowOffset: 22
};

const lerp = (a: number, b: number, t: number) => a + (b - a) * t;
export const saturate = (v: number) => Math.max(0, Math.min(1, v));

/** Scales the slider's spatial optics (designed for a 120-unit lens) to another lens height. */
export function scaleOptics(o: GlassOptics, k: number): GlassOptics {
  return {
    ...o,
    refraction: o.refraction * k,
    restRefraction: o.restRefraction * k,
    bevelWidth: o.bevelWidth * k,
    shadowSoftness: o.shadowSoftness * k,
    shadowOffset: o.shadowOffset * k
  };
}

/** Morph between a small frosted resting pill and the big clear pressed lens, in design units. */
export function pressedLens(
  press: number,
  rest: { w: number; h: number },
  lens: { w: number; h: number },
  frostAtRest: number,
  o: GlassOptics = sliderOptics
) {
  const p = Math.max(-0.12, Math.min(1.15, press));
  const pc = saturate(press);
  const hx = lerp(rest.w / 2, lens.w / 2, p);
  const hy = lerp(rest.h / 2, lens.h / 2, p);
  const frost = frostAtRest * (1 - pc);
  const clear = 1 - frost;
  return {
    hx,
    hy,
    radius: Math.min(lerp(rest.h / 2, o.cornerRadius, pc), Math.min(hx, hy) - 1),
    bevel: Math.max(lerp(rest.h * 0.42, o.bevelWidth, pc), 2),
    refract: lerp(o.restRefraction, o.refraction, pc) * lerp(0.06, 1, clear),
    mag: o.magnification * pc,
    disp: o.dispersion * clear,
    blurCenter: lerp(o.blurCenter, o.frostBlur, frost),
    blurEdge: lerp(o.blurEdge, o.frostBlur, frost),
    frost,
    rim: o.rimIntensity * lerp(0.04, 1, clear),
    caustic: o.causticStrength * clear,
    inner: o.innerShading * clear,
    topRefl: o.topReflection * clear,
    shadowOpacity: o.shadowOpacity * lerp(0.55, 1, pc) * clear,
    shadowSoftness: o.shadowSoftness * lerp(0.6, 1, pc),
    shadowOffset: o.shadowOffset * lerp(0.5, 1, pc)
  };
}

/** A slider's track: a flat pill, and the accent fill from its start to `fillEnd` (CSS px). */
export function drawTrack(
  ctx: CanvasRenderingContext2D,
  o: {
    x: number;
    y: number;
    length: number;
    height: number;
    fillEnd: number;
    track: string;
    accent: string;
    fillOpacity?: number;
  }
): void {
  const { x, y, length, height, fillEnd } = o;
  const pill = (w: number) => {
    ctx.beginPath();
    ctx.roundRect(
      x,
      y - height / 2,
      Math.max(w, 0),
      height,
      Math.max(0, Math.min(height / 2, w / 2))
    );
  };
  pill(length);
  ctx.fillStyle = o.track;
  ctx.fill();
  if (fillEnd <= x || (o.fillOpacity ?? 1) <= 0) return;
  ctx.save();
  ctx.globalAlpha = o.fillOpacity ?? 1;
  pill(Math.max(x + height, fillEnd) - x);
  ctx.fillStyle = o.accent;
  ctx.fill();
  ctx.restore();
}
