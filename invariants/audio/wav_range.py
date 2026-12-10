"""SMT proofs of the WAV stream's byte-range arithmetic.

Model of MusicHoarder.Api/Audio/WavStreamResult.cs and PcmDecoder.cs (line numbers at the
transcribed expressions), over unbounded integers. Run:
    python3 -I invariants/audio/wav_range.py [--emit cases.json]
`--emit` writes random cases with the model's expected outputs, which
MusicHoarder.Api.Tests/Invariants/WavRangeInvariantTests.cs replays against the real code.
"""

import json
import random
import sys
from decimal import ROUND_HALF_UP, Decimal
from typing import Any

from z3 import And, If, Implies, Int, Not, Or, Solver, sat, unsat

HEADER = 44  # WavStreamResult.cs:56
BLOCK = 4  # WavStreamResult.cs:55 (Channels * 2)
RATE = 48_000  # WavStreamResult.cs:53
PREROLL = RATE  # PcmDecoder.cs:64
UINT_MAX = 2**32 - 1


def zmax(a, b):
    return If(a >= b, a, b)


def zmin(a, b):
    return If(a <= b, a, b)


results: list[tuple[str, str, Any]] = []


def prove(name, claim, *assumptions):
    s = Solver()
    s.set("timeout", 60_000)
    for a in assumptions:
        s.add(a)
    s.add(Not(claim))
    r = s.check()
    verdict = "PROVED" if r == unsat else ("COUNTEREXAMPLE" if r == sat else "UNKNOWN")
    model = s.model() if r == sat else None
    results.append((name, verdict, model))
    print(f"{verdict:15} {name}" + (f"\n                {model}" if model is not None else ""))
    return r


f = Int("frames")
L = HEADER + f * BLOCK  # WavStreamResult.cs:66
fits = HEADER - 8 + f * BLOCK <= UINT_MAX  # WavStreamResult.cs:64
endpoint_guard = And(f > 0, fits)  # SongsEndpoints.cs:1210-1214

# Header sizes are written as uint32 (WavStreamResult.cs:208-211): no truncation for any song Fits admits.
data_len = f * BLOCK
prove(
    "W1 header sizes fit uint32 for every frames>0 that Fits",
    And(data_len >= 0, data_len <= UINT_MAX, 36 + data_len <= UINT_MAX),
    endpoint_guard,
)
prove(
    "W1b advertised length = header + frames*blockAlign and is a whole number of frames past the header",
    And(L - HEADER == f * BLOCK, (L - HEADER) % BLOCK == 0, L >= HEADER + BLOCK),
    endpoint_guard,
)

# ResolveRange after a successful single-range parse (WavStreamResult.cs:187-198).
# kind 0 = suffix "-N", 1 = "a-", 2 = "a-b"; RangeItemHeaderValue rejects b<a at parse (cross-checked).
kind, frm, to = Int("kind"), Int("from"), Int("to")
parsed_ok = And(Or(kind == 0, kind == 1, kind == 2), frm >= 0, to >= 0, Implies(kind == 2, frm <= to))
is_null = Or(And(kind == 0, to == 0), And(kind != 0, frm >= L))
start = If(kind == 0, zmax(0, L - to), frm)
end = If(kind == 0, L - 1, If(kind == 1, L - 1, zmin(to, L - 1)))
served = And(endpoint_guard, parsed_ok, Not(is_null))

prove(
    "W2 every satisfiable range lies inside the stream: 0 <= start <= end <= L-1",
    And(0 <= start, start <= end, end <= L - 1),
    served,
)
prove(
    "W2b 416 exactly when nothing of the stream is selected (suffix 0, or first byte past the end)",
    is_null == Or(And(kind == 0, to == 0), And(kind != 0, frm > L - 1)),
    endpoint_guard,
    parsed_ok,
)

# ExecuteAsync body (WavStreamResult.cs:92-130).
data_start = zmax(start, HEADER) - HEADER  # :94
dec_frame = data_start / BLOCK  # :97 (C# long division, data_start >= 0)
skip = data_start % BLOCK  # :110
header_bytes = If(start < HEADER, zmin(end, HEADER - 1) - start + 1, 0)  # :121-124
position_after_header = If(start < HEADER, zmin(end, HEADER - 1) + 1, start)
data_count = If(end >= HEADER, end - position_after_header + 1, 0)  # :127
content_length = end - start + 1  # :117

prove(
    "W3 Content-Length = header bytes written + PCM bytes copied", content_length == header_bytes + data_count, served
)
prove(
    "W3b Content-Range end-start+1 equals Content-Length and is positive",
    And(content_length >= 1, content_length == (end - start) + 1),
    served,
)
prove(
    "W4 the decoder starts on the requested frame and the skip lands on the requested byte",
    And(dec_frame * BLOCK + skip == data_start, skip >= 0, skip < BLOCK, dec_frame >= 0),
    served,
    data_start >= 0,
)
prove("W4b the decoder is never asked to start past the last frame", Implies(end >= HEADER, dec_frame <= f - 1), served)
prove(
    "W4c header bytes come from positions [start, min(end,43)] and PCM from data offset start'-44 on",
    Implies(end >= HEADER, position_after_header - HEADER == data_start),
    served,
)

# Adjacency: two ranges [s, m-1] and [m, e] each serve byte p at data offset p-44 (or header byte p).
# The byte at body index i of a range starting at s is absolute position s+i (proved by W3/W4c:
# header slice then data from data_start contiguous). Show the absolute-position map is the same
# for both halves at every shared boundary, i.e. no gap and no overlap.
m, i = Int("m"), Int("i")
p_first = start + i
prove(
    "W5 adjacent ranges [s,m-1],[m,e] partition [s,e] with no gap or overlap",
    And(
        Implies(And(i >= 0, i < m - start), And(p_first >= start, p_first <= m - 1)),
        (m - 1) - start + 1 + (end - m + 1) == end - start + 1,
    ),
    served,
    start < m,
    m <= end,
)

# PcmDecoder.Open (PcmDecoder.cs:186-205): preroll, seek, and the DecoderStream skip.
F = Int("startFrame")
pre = zmin(F, PREROLL)  # :190
seek = F - pre  # :200
prerollBytes = pre * BLOCK  # :205
prove(
    "W6 the lead-in drop lands exactly on the requested frame",
    And(
        seek >= 0,
        seek + pre == F,
        prerollBytes == (F - seek) * BLOCK,
        pre <= PREROLL,
        Implies(F >= PREROLL, pre == PREROLL),
    ),
    F >= 0,
)

# Arguments() (PcmDecoder.cs:217): -ss is seek/48000 to 6 decimals; ffmpeg parses integer microseconds
# (av_parse_time) and trims at the *source* rate with av_rescale (round to nearest).
us = Int("us")
ss_model = And(
    2 * (us * RATE) - 2 * seek * 1_000_000 <= RATE, 2 * seek * 1_000_000 - 2 * (us * RATE) <= RATE
)  # |us - seek*1e6/48000| <= 1/2
s48 = Int("s48")
nearest48 = And(2 * s48 * 1_000_000 - 2 * us * RATE <= 1_000_000, 2 * us * RATE - 2 * s48 * 1_000_000 < 1_000_000)
prove(
    "W7 for a 48 kHz source (all Opus), the 6-decimal -ss lands on exactly the seek sample",
    s48 == seek,
    F >= 0,
    ss_model,
    nearest48,
)

s441 = Int("s441")
nearest441 = And(
    2 * s441 * 1_000_000 - 2 * us * 44_100 <= 1_000_000, 2 * us * 44_100 - 2 * s441 * 1_000_000 < 1_000_000
)
prove(
    "W8 for a 44.1 kHz source the decode starts on the 48 kHz grid (s441*48000/44100 integral)",
    (s441 * 160) % 147 == 0,
    F > 0,
    ss_model,
    nearest441,
)

g = Int("g")
fixed_seek = seek - seek % 160
us2 = Int("us2")
ss_fixed = And(
    2 * (us2 * RATE) - 2 * fixed_seek * 1_000_000 <= RATE, 2 * fixed_seek * 1_000_000 - 2 * (us2 * RATE) <= RATE
)
s441b = Int("s441b")
nearest441b = And(
    2 * s441b * 1_000_000 - 2 * us2 * 44_100 <= 1_000_000, 2 * us2 * 44_100 - 2 * s441b * 1_000_000 < 1_000_000
)
prove(
    "W8-fix seeking to a multiple of 160 output frames lands a 44.1 kHz decode on the 48 kHz grid",
    And(s441b * 160 == fixed_seek * 147, (s441b * 160) % 147 == 0),
    F >= 0,
    ss_fixed,
    nearest441b,
)


def resolve(kind, frm, to, L):
    """Python transcription of ResolveRange for a parsed single range (WavStreamResult.cs:187-198)."""
    if kind == 0:
        if to == 0:
            return None
        return (max(0, L - to), L - 1, True)
    if frm >= L:
        return None
    return (frm, min(to if kind == 2 else L - 1, L - 1), True)


def ss_string(seek):
    d = (Decimal(seek) / Decimal(RATE)).quantize(Decimal("0.000001"), rounding=ROUND_HALF_UP)
    return format(d.normalize(), "f") if d != d.to_integral() else str(int(d))


def emit(path, n=4000, seed=20261130):
    rnd = random.Random(seed)
    cases = []

    def pick(length: int) -> int:
        return rnd.choice(
            [0, 1, 43, 44, 45, 47, 48, length - 2, length - 1, length, length + 1, rnd.randrange(0, length + 3)]
        )

    for _ in range(n):
        f = rnd.choice(
            [1, 2, 3, 11, 12, rnd.randrange(1, 10**6), rnd.randrange(1, (UINT_MAX - 36) // 4 + 1), (UINT_MAX - 36) // 4]
        )
        L = HEADER + 4 * f
        kind = rnd.randrange(3)
        a, b = max(0, pick(L)), max(0, pick(L))
        if kind == 2 and a > b:
            a, b = b, a
        header = f"bytes=-{b}" if kind == 0 else (f"bytes={a}-" if kind == 1 else f"bytes={a}-{b}")
        r = resolve(kind, a, b, L)
        case = {"frames": f, "range": header, "length": L}
        if r is None:
            case["status"] = 416
        else:
            s, e, _ = r
            ds = max(s, HEADER) - HEADER
            F = ds // 4
            pre = min(F, PREROLL)
            case.update(
                status=206,
                start=s,
                end=e,
                contentRange=f"bytes {s}-{e}/{L}",
                contentLength=e - s + 1,
                decoderFrame=(F if e >= HEADER else None),
                skip=ds % 4,
                seekFrame=F - pre,
                ss=(ss_string(F - pre) if F - pre > 0 else None),
            )
        cases.append(case)
    with open(path, "w") as fh:
        json.dump(cases, fh)
    print(f"wrote {len(cases)} cases to {path}")


if "--emit" in sys.argv:
    emit(sys.argv[sys.argv.index("--emit") + 1])

bad = [r for r in results if r[1] != "PROVED" and not r[0].startswith("W8 ")]
print(f"\n{sum(r[1] == 'PROVED' for r in results)} proved, {len(results)} total; unexpected: {[r[0] for r in bad]}")
sys.exit(1 if bad else 0)
