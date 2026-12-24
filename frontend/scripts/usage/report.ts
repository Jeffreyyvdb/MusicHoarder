/**
 * What gets used, and what does not: the pages, controls and actions in this code beside what Umami
 * counted for them. Umami alone can only show what happened.
 *
 *   UMAMI_URL=… UMAMI_WEBSITE_ID=… UMAMI_USERNAME=… UMAMI_PASSWORD=… bun run usage [--days 90] [--json]
 *
 * `UMAMI_TOKEN` (a bearer token) can stand in for the username and password. Read-only.
 */
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { parseArgs } from 'node:util';
import { API_ACTIONS } from '#lib/analytics/api-actions.ts';
import { APP_EVENTS } from '#lib/analytics/events.ts';
import { PAGE_ROUTES } from '#lib/analytics/page-path.ts';
import { findControls } from './control-names.ts';

export type Count = { name: string; count: number };
export type Usage = { used: Count[]; unused: string[] };
export type Report = { pages: Usage; controls: Usage; actions: Usage; failures: Count[] };

type Known = { pages: readonly string[]; controls: readonly string[]; actions: readonly string[] };

const byCount = (a: Count, b: Count) => b.count - a.count || a.name.localeCompare(b.name);

/** Sorts Umami's counts into pages, controls and actions, and finds what is missing from each. */
export function buildReport(known: Known, pages: Count[], events: Count[]): Report {
  const actions = new Set(known.actions);
  const usage = (names: readonly string[], counts: Count[]): Usage => {
    const seen = new Set(counts.map((c) => c.name));
    return {
      used: counts.toSorted(byCount),
      unused: [...new Set(names)].filter((name) => !seen.has(name)).toSorted()
    };
  };
  // A page counts as used when any view of it was: `/settings/people` is `/settings`.
  const pageUsage = usage(known.pages, pages);
  pageUsage.unused = pageUsage.unused.filter((route) => {
    const views = pages.filter((p) => p.name.startsWith(`${route}/`));
    return !views.some((view) => !known.pages.includes(view.name));
  });
  return {
    pages: pageUsage,
    // Control names carry a colon ("MiniPlayer: Next track"); no other event does.
    controls: usage(
      known.controls,
      events.filter((e) => e.name.includes(': '))
    ),
    actions: usage(
      known.actions,
      events.filter((e) => actions.has(e.name))
    ),
    failures: events.filter((e) => e.name.endsWith('-failed')).toSorted(byCount)
  };
}

/** Everything this checkout can report. */
export function knownNames(): Known {
  const src = join(import.meta.dirname, '../../src');
  const controls = readdirSync(src, { recursive: true, encoding: 'utf8' })
    .filter((file) => file.endsWith('.svelte') && !file.includes('/dev/'))
    .flatMap((file) => findControls(readFileSync(join(src, file), 'utf8'), join(src, file)));
  return {
    pages: PAGE_ROUTES,
    controls: controls.map((control) => control.name),
    actions: [...Object.values(API_ACTIONS), ...Object.keys(APP_EVENTS)]
  };
}

function required(name: string): string {
  const value = process.env[name];
  if (!value) throw new Error(`Set ${name}. See "Analytics" in frontend/README.md.`);
  return value;
}

async function umami(days: number) {
  const base = required('UMAMI_URL').replace(/\/+$/, '');
  const website = required('UMAMI_WEBSITE_ID');
  const call = async <T>(path: string, init?: RequestInit): Promise<T> => {
    const response = await fetch(`${base}${path}`, init);
    if (!response.ok) {
      throw new Error(`Umami answered ${response.status} to ${path.split('?')[0]}`);
    }
    return (await response.json()) as T;
  };
  const token =
    process.env.UMAMI_TOKEN ??
    (
      await call<{ token: string }>('/api/auth/login', {
        method: 'POST',
        headers: { 'content-type': 'application/json' },
        body: JSON.stringify({
          username: required('UMAMI_USERNAME'),
          password: required('UMAMI_PASSWORD')
        })
      })
    ).token;

  const endAt = Date.now();
  const startAt = endAt - days * 24 * 60 * 60 * 1000;
  return async (type: 'path' | 'event'): Promise<Count[]> => {
    const page = 500;
    const counts: Count[] = [];
    for (let offset = 0; ; offset += page) {
      const query = new URLSearchParams({
        type,
        startAt: String(startAt),
        endAt: String(endAt),
        limit: String(page),
        offset: String(offset)
      });
      const rows = await call<{ x: string; y: number }[]>(
        `/api/websites/${website}/metrics?${query}`,
        { headers: { authorization: `Bearer ${token}` } }
      );
      counts.push(...rows.map((row) => ({ name: row.x, count: Number(row.y) })));
      if (rows.length < page) return counts;
    }
  };
}

function print(report: Report, days: number): void {
  const list = (title: string, unit: string, { used, unused }: Usage) => {
    console.log(`\n${title}: ${used.length} used, ${unused.length} never used (${unit})`);
    for (const { name, count } of used) console.log(`${String(count).padStart(8)}  ${name}`);
    for (const name of unused) console.log(`${'-'.padStart(8)}  ${name}`);
  };
  console.log(`Usage over the last ${days} days`);
  list('Pages', 'visitors', report.pages);
  list('Actions', 'times', report.actions);
  list('Controls', 'presses', report.controls);
  if (report.failures.length > 0) {
    console.log('\nRefused by the server (times)');
    for (const { name, count } of report.failures) {
      console.log(`${String(count).padStart(8)}  ${name}`);
    }
  }
}

async function main(): Promise<void> {
  const { values } = parseArgs({
    options: { days: { type: 'string', default: '90' }, json: { type: 'boolean', default: false } }
  });
  const days = Number(values.days);
  if (!(days > 0)) throw new Error('--days takes a number above 0.');
  const read = await umami(days);
  const report = buildReport(knownNames(), await read('path'), await read('event'));
  if (values.json) console.log(JSON.stringify(report, null, 2));
  else print(report, days);
}

// oxlint-disable-next-line node/no-top-level-await -- run by bun, never loaded with require()
if (import.meta.main) await main();
