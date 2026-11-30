// Run: bun invariants/C/fold_all_codepoints.ts
import { normalizeForSearch, matchesQuery } from '../../frontend/src/lib/search/match.ts';

const FOLDED_SHAPE = /^(?:[\p{L}\p{N}]+(?: [\p{L}\p{N}]+)*)?$/u;
const bad: string[] = [];
const selfMiss: string[] = [];
const substringMiss: string[] = [];
let n = 0;
for (let cp = 0; cp <= 0x10ffff; cp++) {
  if (cp >= 0xd800 && cp <= 0xdfff) continue;
  n++;
  const s = String.fromCodePoint(cp);
  const once = normalizeForSearch(s);
  if (normalizeForSearch(once) !== once || !FOLDED_SHAPE.test(once)) bad.push(cp.toString(16));
  if (!matchesQuery(s, s)) selfMiss.push(cp.toString(16));
  const field = `a${s}b`;
  for (const query of [s, `a${s}`, `${s}b`])
    if (!matchesQuery(query, field)) substringMiss.push(`${cp.toString(16)}:${JSON.stringify(query)}`);
}
console.log(`scalar values checked: ${n}`);
console.log(`idempotence/shape violations: ${bad.length} ${bad.slice(0, 20).join(' ')}`);
console.log(`self-match violations: ${selfMiss.length} ${selfMiss.slice(0, 20).join(' ')}`);
console.log(`substring-of-"a<c>b" violations: ${substringMiss.length} ${substringMiss.slice(0, 40).join(' ')}`);
process.exit(bad.length + selfMiss.length + substringMiss.length === 0 ? 0 : 1);
