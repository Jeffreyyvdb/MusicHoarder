/**
 * Whether this instance runs analytics. The one switch is `PUBLIC_ANALYTICS_ENABLED`: `false`
 * (or `0`, `no`, `off`) turns everything off however the rest is set. Left out it is on, but only
 * where an Umami address and website id are given, which a self-hosted instance starts without.
 */
export function analyticsConfigured(env: {
  enabled?: string;
  src?: string;
  websiteId?: string;
}): boolean {
  if (/^(false|0|no|off)$/i.test(env.enabled?.trim() ?? '')) return false;
  return Boolean(env.src && env.websiteId);
}
