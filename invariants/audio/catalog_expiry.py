"""SMT proof that a resolved googlevideo URL is never cached past its expire= less the safety margin,
and never for more than an hour. Model of AudioUrlExpiry.CacheLifetime
(MusicHoarder.Api/Catalog/CatalogAudioResolver.cs) and the cache.Set guard in ResolveCoreAsync, over
integer ticks. Run: python3 -I invariants/audio/catalog_expiry.py
The bounded cross-check against the real function is CatalogInvariantTests.
"""

import sys

from z3 import And, If, Implies, Int, Not, Solver, unsat

TPS = 10_000_000
MAX = 3600 * TPS  # MaxLifetime
MARGIN = 120 * TPS  # SafetyMargin
UNKNOWN = 900 * TPS  # UnknownExpiryLifetime
MAX_UNIX = 253402300799  # DateTimeOffset.FromUnixTimeSeconds upper bound (TryReadExpiry)

now, exp_s, readable = Int("nowTicks"), Int("expireSeconds"), Int("readable")
expires_at = exp_s * TPS
left = expires_at - now - MARGIN
lifetime = If(readable == 0, UNKNOWN, If(left <= 0, 0, If(left < MAX, left, MAX)))
cached = lifetime > 0
pre = And(now >= 0, now <= MAX_UNIX * TPS, Implies(readable == 1, And(exp_s > 0, exp_s <= MAX_UNIX)))

ok = True
for name, claim in [
    ("E1 lifetime is within [0, 1h]", And(lifetime >= 0, lifetime <= MAX)),
    (
        "E2 a readable URL is never cached past expire - 2 min",
        Implies(And(readable == 1, cached), now + lifetime <= expires_at - MARGIN),
    ),
]:
    s = Solver()
    s.add(pre, Not(claim))
    r = s.check()
    print(("PROVED " if r == unsat else "FAILED ") + name + ("" if r == unsat else f"  {s.model()}"))
    ok &= r == unsat
sys.exit(0 if ok else 1)
