# Invariant proofs

The rules the code relies on without a type or a test enforcing them, settled by machine checks
against the real code. Most checkers are tests:

- API: `MusicHoarder.Api.Tests/Invariants/`
  (`dotnet test MusicHoarder.Api.Tests/MusicHoarder.Api.Tests.csproj --filter "FullyQualifiedName~MusicHoarder.Api.Tests.Invariants"`)
- Frontend: `frontend/src/lib/**/*.invariants.test.ts` (`cd frontend && bun run test:invariants`)

Each checker enumerates every input in a stated finite domain, or every reachable state of the real
store or service to a stated depth, and its doc comment says why that bound covers the cases that
matter. A known violation is an expected-fail test (`it.fails`, or `[Fact(Skip = "counterexample: …")]`
next to a passing test that pins the observed output), so the suites stay green and the evidence reruns.

This folder holds what does not fit a test run:

- Z3 proofs for unbounded arithmetic. Each script transcribes the code it cites by `file:line`, and
  a test cross-checks that transcription against the real code. Run with
  `pip install -r invariants/requirements.txt` and then `python3 -I invariants/<area>/<script>.py`.
  - `audio/wav_range.py`: WAV byte ranges, header, seek and lead-in arithmetic.
    `--emit` regenerates `audio/wav_range_cases.json`, which `WavRangeInvariantTests` replays.
  - `audio/catalog_expiry.py`: how long a resolved catalog audio URL is cached.
  - `albums/anchor_key.py`: the disc-then-track sort key in the album identity election.
  - `formatters/relative_time_monotone.py`: `formatRelativeTime` never shows an older time as newer.
  - `player/floor_draw.py`: every shuffle draw stays in range.
- Exhaustive runs too slow for CI: `search/fold_all_codepoints.ts` (the search fold over every Unicode
  scalar value), `formatters/relative_time_crosscheck.ts`, and `player/run-deep.sh [depth]`.
