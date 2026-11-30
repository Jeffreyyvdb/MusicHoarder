// Run: bun invariants/C/relative_time_crosscheck.ts
// Closes the model gap of relative_time_monotone.py: its integer formulas against the real
// formatRelativeTime, on every boundary (k*30, k*60, k*1800, k*3600, k*43200, k*86400 seconds, ±1)
// up to 40 days and 300,000 random elapsed times (seeded), including fractional milliseconds.
import { formatRelativeTime } from '../../frontend/src/lib/formatters.ts';

const div = (a: number, b: number) => Math.floor(a / b);
const rnd = (a: number, b: number) => div(2 * a + b, 2 * b);
function model(secs: number): string {
  if (secs < 60) return 'just now';
  const mins = rnd(secs, 60);
  if (mins < 60) return `${mins} min ago`;
  const hours = rnd(mins, 60);
  if (hours < 24) return `${hours}h ago`;
  const days = rnd(hours, 24);
  if (days < 30) return `${days}d ago`;
  return 'date';
}
const THEN = '2026-11-01T00:00:00Z';
const THEN_MS = Date.parse(THEN);
function real(elapsedMs: number): string {
  const label = formatRelativeTime(THEN, THEN_MS + elapsedMs);
  return /ago$|^just now$/.test(label) ? label : 'date';
}
let seed = 0x5eed;
const rand = () => ((seed = (Math.imul(seed, 1103515245) + 12345) >>> 0) / 2 ** 32);
const cases: number[] = [];
const MAX = 40 * 86_400;
for (const step of [30, 60, 1800, 3600, 43_200, 86_400])
  for (let k = 0; k * step <= MAX; k++) for (const d of [-1, 0, 1]) cases.push((k * step + d) * 1000);
for (let i = 0; i < 300_000; i++) cases.push(rand() * MAX * 1000);
let mismatches = 0;
for (const ms of cases) {
  if (ms < 0) continue;
  const secs = Math.round(ms / 1000);
  if (model(secs) !== real(ms)) {
    if (mismatches++ < 10) console.log('mismatch', ms, model(secs), real(ms));
  }
}
console.log(`cross-checked ${cases.length} cases; mismatches: ${mismatches}`);
process.exit(mismatches === 0 ? 0 : 1);
