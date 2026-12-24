import * as fc from 'fast-check';
import { describe, expect, it, vi } from 'vitest';
import { installInputModality } from './input-modality.ts';

const NAVIGATION = [
  'Tab',
  'ArrowUp',
  'ArrowDown',
  'ArrowLeft',
  'ArrowRight',
  'Home',
  'End',
  'PageUp',
  'PageDown'
];

const action = fc.oneof(
  fc.constant({ kind: 'skin-on' as const }),
  fc.constant({ kind: 'skin-off' as const }),
  fc.constant({ kind: 'press' as const }),
  fc.record({
    kind: fc.constant('key' as const),
    key: fc.constantFrom(...NAVIGATION, 'a', 'Enter', ' ', 'Escape', 'Shift'),
    inField: fc.boolean()
  })
);

describe('input modality (ee6f546b)', () => {
  it('only the skin, while it is on, marks how focus last moved', async () => {
    await fc.assert(
      fc.property(fc.array(action, { maxLength: 30 }), (actions) => {
        const documentElement = { dataset: {} as Record<string, string> };
        const page = Object.assign(new EventTarget(), { documentElement });
        vi.stubGlobal('document', page);
        installInputModality();

        let expected: string | undefined;
        for (const a of actions) {
          if (a.kind === 'skin-on') documentElement.dataset.mhSkin = 'hardware';
          else if (a.kind === 'skin-off') delete documentElement.dataset.mhSkin;
          else {
            const on = documentElement.dataset.mhSkin === 'hardware';
            const e = new Event(a.kind === 'press' ? 'pointerdown' : 'keydown');
            if (a.kind === 'key') {
              Object.assign(e, { key: a.key });
              const target = { matches: () => a.inField };
              Object.defineProperty(e, 'target', { value: target });
              if (on && (a.key === 'Tab' || (NAVIGATION.includes(a.key) && !a.inField)))
                expected = 'keyboard';
            } else if (on) expected = 'pointer';
            page.dispatchEvent(e);
          }
          expect(documentElement.dataset.modality).toBe(expected);
        }
      })
    );
  });
});
