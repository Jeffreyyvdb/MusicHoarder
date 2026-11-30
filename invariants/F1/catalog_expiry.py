"""SMT proof that a resolved googlevideo URL is never cached past its expire= less the safety margin,
and never for more than an hour. Model of AudioUrlExpiry.CacheLifetime
(MusicHoarder.Api/Catalog/CatalogAudioResolver.cs:144-153) and the cache.Set guard (:111-113), over
integer ticks. Run: /home/lab/.cache/invariants/z3venv/bin/python -I invariants/F1/catalog_expiry.py
The bounded cross-check against the real function is CatalogInvariantTests.
"""
import sys
from z3 import Int, If, And, Not, Implies, Solver, unsat

TPS = 10_000_000
MAX = 3600 * TPS          # :134
MARGIN = 120 * TPS        # :135
UNKNOWN = 900 * TPS       # :137
MAX_UNIX = 253402300799   # DateTimeOffset.FromUnixTimeSeconds upper bound (:165)

now, exp_s, readable = Int("nowTicks"), Int("expireSeconds"), Int("readable")
expires_at = exp_s * TPS
left = expires_at - now - MARGIN                        # :149
lifetime = If(readable == 0, UNKNOWN, If(left <= 0, 0, If(left < MAX, left, MAX)))  # :146-153
cached = lifetime > 0                                   # :112
pre = And(now >= 0, now <= MAX_UNIX * TPS, Implies(readable == 1, And(exp_s > 0, exp_s <= MAX_UNIX)))

ok = True
for name, claim in [
    ("E1 lifetime is within [0, 1h]", And(lifetime >= 0, lifetime <= MAX)),
    ("E2 a readable URL is never cached past expire - 2 min", Implies(And(readable == 1, cached), now + lifetime <= expires_at - MARGIN)),
    ("E3 a readable URL is cached for exactly min(1h, expire - 2min - now) when that is positive",
     Implies(And(readable == 1, left > 0), lifetime == If(left < MAX, left, MAX))),
    ("E4 an unreadable expiry is cached for 15 minutes", Implies(readable == 0, lifetime == UNKNOWN)),
]:
    s = Solver(); s.add(pre, Not(claim))
    r = s.check()
    print(("PROVED " if r == unsat else "FAILED ") + name + ("" if r == unsat else f"  {s.model()}"))
    ok &= r == unsat
sys.exit(0 if ok else 1)
