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

The design lock's 36 screenshots (40 MB) are not committed. `BASELINE.sha256` pins them: record them
from commit e29950457 with `--update-snapshots`, and `sha256sum -c BASELINE.sha256` shows nobody
has touched them since. Nothing is masked.
