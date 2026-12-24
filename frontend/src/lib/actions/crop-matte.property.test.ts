import * as fc from 'fast-check';
import { describe, expect, it } from 'vitest';

import { matteScale } from './crop-matte.ts';

const size = fc.integer({ min: 100, max: 4000 });
const bar = fc.option(fc.double({ min: 0.01, max: 0.45, noNaN: true }), { nil: null });

describe('crop matte (f9a0c1e6)', () => {
  it('the picture inside the bars always covers the box once scaled, and the video never shrinks', async () => {
    await fc.assert(
      fc.property(
        size,
        size,
        size,
        size,
        bar,
        bar,
        (boxW, boxH, frameW, frameH, letterbox, pillarbox) => {
          const scale = matteScale(boxW, boxH, frameW, frameH, { letterbox, pillarbox });
          const cover = Math.max(boxW / frameW, boxH / frameH) * scale;

          expect(scale).toBeGreaterThanOrEqual(1);
          expect(frameW * (1 - 2 * (pillarbox ?? 0)) * cover).toBeGreaterThanOrEqual(boxW - 1e-6);
          expect(frameH * (1 - 2 * (letterbox ?? 0)) * cover).toBeGreaterThanOrEqual(boxH - 1e-6);
        }
      )
    );
  });
});
