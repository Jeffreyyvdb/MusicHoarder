/**
 * Shared module-level `Intl.Collator` instances for hot `.sort()` comparators.
 *
 * Passing an options bag to `String.prototype.localeCompare` inside a sort callback re-parses
 * locale options on every comparison (`O(N log N)` times). Hoisting the collators once per module
 * preserves runtime default locale ordering while avoiding per-comparison option parsing.
 */
export const baseCollator = new Intl.Collator(undefined, { sensitivity: 'base' });
export const defaultCollator = new Intl.Collator();
