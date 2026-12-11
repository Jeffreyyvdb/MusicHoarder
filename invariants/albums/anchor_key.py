"""AlbumIdentityReconciler.AnchorKey orders tracks by disc, then track, missing numbers last.

Model of MusicHoarder.Api/Library/AlbumIdentityReconciler.cs:83-88:
    disc  = m.DiscNumber  is > 0 ? m.DiscNumber.Value  : int.MaxValue   (:85)
    track = m.TrackNumber is > 0 ? m.TrackNumber.Value : int.MaxValue   (:86)
    return ((long)disc << 32) | (uint)track;                            (:87)
Every int32 input is allowed (negative, zero and int.MaxValue included). The claim: the signed 64-bit
key compares exactly like the pair (effective disc, effective track) compared lexicographically.
The bounded cross-check against the real method is
AlbumIdentityInvariantTests.The_anchor_key_orders_tracks_by_disc_then_track_with_missing_numbers_last.
"""

from z3 import And, BitVec, BitVecVal, If, Not, Or, SignExt, Solver, ZeroExt, unsat

INT_MAX = BitVecVal(2**31 - 1, 32)


def effective(v):
    return If(v > 0, v, INT_MAX)  # signed comparison on 32-bit vectors


def key(d, t):
    return (SignExt(32, effective(d)) << 32) | ZeroExt(32, effective(t))


d1, t1, d2, t2 = (BitVec(n, 32) for n in ("d1", "t1", "d2", "t2"))
e = [effective(x) for x in (d1, t1, d2, t2)]
lex_less = Or(e[0] < e[2], And(e[0] == e[2], e[1] < e[3]))
lex_equal = And(e[0] == e[2], e[1] == e[3])
k1, k2 = key(d1, t1), key(d2, t2)

for name, claim in [
    ("key < key  <=>  lexicographic <", (k1 < k2) == lex_less),
    ("key == key <=>  lexicographic ==", (k1 == k2) == lex_equal),
    (
        "a numbered anchor sorts before a missing one",
        Not(And(d1 > 0, t1 > 0, d1 == d2, t2 <= 0, t1 != INT_MAX, k1 >= k2)),
    ),
]:
    s = Solver()
    s.add(Not(claim))
    r = s.check()
    print(f"{name}: {'PROVED (negation unsat)' if r == unsat else 'COUNTEREXAMPLE ' + str(s.model())}")
    assert r == unsat
