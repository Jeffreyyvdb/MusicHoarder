# Lighthouse 100 on the public pages, without changing how they look

Log of one task, newest at the bottom. Site: the landing page (`/`), measured; `/login`, `/about`,
`/contact`, `/privacy` and `/delete-account` are in the design lock as well.

## Baseline (2026-12-23)

Deployed site, one full report each (Lighthouse 13.9.1):

| | Performance | Accessibility | Best Practices | SEO | FCP | LCP | TBT | CLS |
|---|---|---|---|---|---|---|---|---|
| Mobile | 95 | 100 | 96 | 100 | 1.1 s | 2.3 s | 210 ms | 0 |
| Desktop | 100 | 100 | 96 | 100 | 0.3 s | 0.5 s | 0 ms | 0 |

Best Practices loses its 4 points to one console error: the CDN's analytics beacon, which the
network these runs were made from refuses to load.

Local production build through `edge.mjs`, `lh.sh`, median of 3: mobile 88 (TBT 306-550 ms),
desktop 100. The machine was shared, which TBT is sensitive to.

## How to run it

```bash
cd frontend && bun run build && cd ..
node perf/lighthouse/edge.mjs frontend/build 8443 [folder with the analytics script.js and recorder.js]
perf/lighthouse/lh.sh https://localhost:8443/
cd perf && URL=https://localhost:8443 npx playwright test -c lighthouse
```

The design lock's 48 screenshots (over 40 MB) are not committed. `BASELINE.sha256` pins them: record them
from commit e29950457 with `--update-snapshots`, and `sha256sum -c BASELINE.sha256` shows nobody
has touched them since. Nothing is masked.

## What the docs say, and what applied here

SvelteKit 3.5, Svelte 5.61, Vite 8.4 (Rolldown), adapter-node, Tailwind 4, behind a CDN.

- [Lighthouse scoring](https://developer.chrome.com/docs/lighthouse/performance/performance-scoring):
  TBT 30%, LCP 25%, CLS 25%, FCP and Speed Index 10% each. Each metric's score is rounded before it is
  weighted. With CLS and Speed Index at 1, 100 took TBT under about 66 ms with LCP under about
  1.8 s, or LCP under about 1.55 s with TBT under about 95 ms.
- [Optimize LCP](https://web.dev/articles/optimize-lcp): the hero must be in the HTML, not lazy, with
  `fetchpriority="high"`. It already was; its size was what was left.
- [SvelteKit performance](https://svelte.dev/docs/kit/performance): size images, keep third-party
  scripts few. The analytics scripts are the only third party.
- [`inlineStyleThreshold`](https://svelte.dev/docs/kit/configuration): inlines small stylesheets. Tried.
- [Tailwind `source(none)` and `@source`](https://tailwindcss.com/docs/detecting-classes-in-source-files):
  a stylesheet built from chosen files only. Tried.

## Fixes

Medians of interleaved mobile runs, unless another measure is named.

| Fix | Result | |
|---|---|---|
| Stop writing an unchanged inset, and turn theme transitions off only once idle | Three restyles of the whole page during hydration became two, both after it | kept |
| Icons as static markup instead of Lucide components | With the fix above and the hero, hydration went from 232 to about 101 ms in a 4x-throttled profile | kept |
| Hero as AVIF, with a 900 px size | LCP 2235 to 1847 ms for the three together | kept |
| 800 px sizes for every screenshot | The design lock failed: their rounded height moved the page 2 px | reverted |
| Explicit props instead of spreads on the public button and logo | Longest task 19.3 ms before and after | reverted |
| `inlineStyleThreshold: 2048` | TBT, FCP and LCP within noise | reverted |
| Feature lists as fully static markup (experiment) | TBT 80 and 84 ms, within noise | reverted |
| Merging the small JS files with Rolldown `codeSplitting` | SvelteKit's build fails: "Could not find the client runtime chunk" | reverted |
| A stylesheet built from the public pages only (experiment) | 28.4 to 11.5 KB, LCP 1851 to 1780 ms, score still 99 | needs a decision |

## Summary (2026-12-24)

| Local build | Mobile | FCP | LCP | TBT | Desktop |
|---|---|---|---|---|---|
| Before (e29950457) | 97 | 1184 ms | 2235 ms | 155 ms | 100 |
| After | 99 | 1169 ms | 1847 ms | 100 ms | 100 |

Mobile is the median of 7 interleaved runs on a quiet machine, desktop the median of 3 in `lh.sh`. The
baseline of 88 above was measured on a busy machine and is not comparable. Accessibility, Best Practices
and SEO are 100 before and after, on both forms (one run each). The design lock and the interaction
tests pass, 54 of 54, with nothing masked.

The deployed site still runs the old code. The PageSpeed Insights API refused both strategies (daily
quota exceeded), so there is no PageSpeed score.

### Why mobile is not 100

Decided 2026-12-24: the analytics scripts stay, as they are.

The last point is LCP and TBT together, and nothing tried closes it without one of these decisions:

1. **Analytics.** Without the two scripts, LCP drops by about 250-330 ms. That alone scored 97-99 and,
   with the public stylesheet, 99-100. Loading them after the `load` event instead is worse, 95-97: the
   session recorder then starts on the rendered page and TBT rises to about 180 ms.
2. **A separate stylesheet for the public pages.** About 70 ms of LCP. The signed-in app would load
   11.5 KB more CSS, and a class used on a public page from a file outside the listed sources would
   go unstyled.
3. **The landing page's own size.** The HTML is 18 KB on the wire. Under about 14.6 KB it arrives one
   round trip sooner, about 130 ms off both FCP and LCP (measured by compressing it harder and
   stripping comments in the proxy). At the proxy's normal compression, stripping comments saves
   1.6 KB of the 3.7 KB needed; the rest would have to come out of the content.

Hydration sets the floor for TBT: `/privacy`, the same shell with almost no content, measures 45-65 ms.
