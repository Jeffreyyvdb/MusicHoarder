"""
Proof that every random draw in the player's shuffles lands inside its range.

Transcribed lines (each is Math.floor(r * k) for r = rng() in [0, 1), a JS double):
  frontend/src/lib/player-shuffle.ts:14     const j = Math.floor(rng() * (i + 1));          k = i + 1 >= 2
  frontend/src/lib/player-shuffle.ts:36     const drawn = index ?? Math.floor(rng() * list.length);   k >= 1
  frontend/src/lib/stores/player.svelte.ts:1189  index = Math.floor(Math.random() * contextQueue.length); k >= 1

Claim: for every IEEE-754 double r with 0 <= r < 1 and every integer 1 <= k <= 2^32,
  0 <= floor(fl(r * k)) <= k - 1,
where fl is the double product with round-to-nearest-even (JS `*`). Proved by `unsat` of the
negation in Z3's floating-point theory. Cross-checked: the FP model's product and floor agree with
CPython's (IEEE double, RNE, identical to JS) on random and boundary samples.
"""

import math
import random
import struct
import sys

from z3 import (
    FP,
    RNE,
    RTN,
    UGE,
    ULE,
    BitVec,
    BitVecVal,
    Float64,
    Or,
    Solver,
    fpBVToFP,
    fpGEQ,
    fpLT,
    fpMul,
    fpRoundToIntegral,
    fpToReal,
    fpUnsignedToFP,
    sat,
    simplify,
    unsat,
)

F64 = Float64()
K_BITS = 33
K_MAX = 2**32

r = FP("r", F64)
k = BitVec("k", K_BITS)
kf = fpUnsignedToFP(RNE(), k, F64)  # exact: k <= 2^32 < 2^53
product = fpMul(RNE(), r, kf)
floor = fpRoundToIntegral(RTN(), product)
one = fpBVToFP(BitVecVal(0x3FF0000000000000, 64), F64)
zero = fpBVToFP(BitVecVal(0, 64), F64)

s = Solver()
s.add(fpGEQ(r, zero), fpLT(r, one))
s.add(UGE(k, 1), ULE(k, K_MAX))
s.add(Or(fpLT(floor, zero), fpGEQ(floor, kf)))
result = s.check()
print("negation:", result)
if result == sat:
    m = s.model()
    print("counterexample r =", m[r], "k =", m[k])
    sys.exit(1)
assert result == unsat


def model_floor(rv: float, kv: int) -> float:
    bits = struct.unpack("<Q", struct.pack("<d", rv))[0]
    rr = fpBVToFP(BitVecVal(bits, 64), F64)
    p = fpRoundToIntegral(RTN(), fpMul(RNE(), rr, fpUnsignedToFP(RNE(), BitVecVal(kv, K_BITS), F64)))
    val = simplify(fpToReal(p))
    return float(val.as_fraction())


largest_below_one = struct.unpack("<d", struct.pack("<Q", 0x3FEFFFFFFFFFFFFF))[0]
rng = random.Random(20261130)
cases = [(largest_below_one, kk) for kk in (1, 2, 3, 5, 6, 7, 1000, 10_000, 2**31 - 1, 2**32)]
cases += [(0.0, 1), (0.5, 3), (1 / 3, 3), (2 / 3, 3)]
cases += [(rng.random(), rng.randint(1, 20_000)) for _ in range(400)]
for rv, kv in cases:
    assert model_floor(rv, kv) == math.floor(rv * kv), (rv, kv)
print(f"cross-checked {len(cases)} cases against IEEE double arithmetic")
print("PROVED: 0 <= floor(r*k) <= k-1 for all doubles r in [0,1), integers 1 <= k <= 2^32")
