# Run: /home/lab/.cache/invariants/z3venv/bin/python -I invariants/C/relative_time_monotone.py
# Model of frontend/src/lib/formatters.ts:168-189 (formatRelativeTime), the "ago" cascade.
# secs = Math.round(elapsed / 1000) is an integer (formatters.ts:171), so the domain is Int >= 0.
# Math.round(x) = floor(x + 1/2) for every finite x, so for integers a >= 0, b > 0:
#   Math.round(a / b) = (2a + b) div (2b).
from z3 import Int, If, Solver, And, sat, unsat

def rnd(a, b):
    return (2 * a + b) / (2 * b)  # Z3 Int '/' is floor division for non-negative operands

def magnitude(secs):
    mins = rnd(secs, 60)            # formatters.ts:173
    hours = rnd(mins, 60)           # formatters.ts:175
    days = rnd(hours, 24)           # formatters.ts:177
    INF = 10**12
    return If(secs < 60, 0,                       # :172 'just now'
           If(mins < 60, mins * 60,               # :174 '<m> min ago'
           If(hours < 24, hours * 3600,           # :176 '<h>h ago'
           If(days < 30, days * 86400, INF))))    # :178 '<d>d ago', else a date (older than any of these)

s1, s2 = Int('s1'), Int('s2')
s = Solver()
s.add(And(s1 >= 0, s2 >= s1, magnitude(s2) < magnitude(s1)))
r = s.check()
print('monotone (negation):', r)
if r == sat:
    print('counterexample:', s.model())
assert r == unsat

# The transcription is cross-checked against the real function by relative_time_crosscheck.ts.
