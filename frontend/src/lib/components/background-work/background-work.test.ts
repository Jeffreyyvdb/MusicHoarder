import { describe, expect, it } from 'vitest';
import { createRawSnippet, type Component } from 'svelte';
import { render } from 'svelte/server';
import { FIXTURE_DETAILS, FIXTURE_NOW, FIXTURE_SUMMARY } from '#lib/background-work/fixtures.ts';
import BackgroundJobDetailBody from './BackgroundJobDetailBody.svelte';
import BackgroundWorkSection from './BackgroundWorkSection.svelte';
import PanelView from './panels/PanelView.svelte';

const NOW = Date.parse(FIXTURE_NOW);
const header = createRawSnippet(() => ({ render: () => '<span>Background work</span>' }));

const html = <P extends Record<string, unknown>>(component: Component<P>, props: P) =>
  render(component, { props }).body;

describe('PanelView', () => {
  it('gives every panel a table of the same numbers for assistive technology', () => {
    for (const detail of Object.values(FIXTURE_DETAILS)) {
      for (const panel of detail.panels) {
        const body = html(PanelView, { panel, now: NOW });
        if (panel.kind === 'figures') continue;
        expect(body, panel.title).toContain('<table');
        expect(body, `${panel.title} column headers`).toContain('<th scope="col">');
        expect(body, `${panel.title} row headers`).toContain('<th scope="row">');
        expect(body, `${panel.title} bare th`).not.toContain('<th>');
      }
    }
  });
});

describe('BackgroundJobDetailBody', () => {
  it('shows the 14-day trend only for a job whose panels chart no days of their own', () => {
    const daily = Object.values(FIXTURE_DETAILS).find((d) =>
      d.panels.some((p) => p.kind === 'series' && p.bucket === 'day')
    )!;
    const hourly = structuredClone(daily);
    hourly.panels = hourly.panels.filter((p) => !(p.kind === 'series' && p.bucket === 'day'));
    const trend = `aria-label="${daily.summary.trendLabel}, last 14 days`;
    expect(html(BackgroundJobDetailBody, { summary: null, detail: daily, now: NOW })).not.toContain(
      trend
    );
    expect(html(BackgroundJobDetailBody, { summary: null, detail: hourly, now: NOW })).toContain(
      trend
    );
  });

  it('holds the row in place while the detail loads, and says so when it cannot', () => {
    const summary = FIXTURE_SUMMARY.jobs[0];
    const loading = html(BackgroundJobDetailBody, { summary, detail: null, now: NOW });
    expect(loading).toContain(summary.description);
    expect(loading).toContain('aria-busy="true"');
    const failed = html(BackgroundJobDetailBody, {
      summary,
      detail: null,
      error: 'Nope',
      now: NOW
    });
    expect(failed).toContain('role="alert"');
    expect(failed).toContain('Nope');
  });
});

describe('BackgroundWorkSection', () => {
  const props = (over: Record<string, unknown> = {}) => ({
    summary: FIXTURE_SUMMARY,
    onopen: () => {},
    header,
    now: NOW,
    ...over
  });

  it('leaves out the figure and chart of a job whose figures could not be read', () => {
    const unreadable = {
      ...FIXTURE_SUMMARY.jobs[0],
      state: 'unknown' as const,
      stateLabel: "This job's figures could not be read.",
      headline: {
        value: 0,
        of: null,
        format: 'count' as const,
        caption: '',
        etaUtc: null,
        etaLabel: null
      },
      trend: Array.from({ length: 14 }, () => 0),
      trendLabel: '',
      lastWorkedAtUtc: null,
      nextRunAtUtc: null
    };
    const body = html(
      BackgroundWorkSection,
      props({ summary: { ...FIXTURE_SUMMARY, jobs: [unreadable] } })
    );
    expect(body).toContain("This job's figures could not be read.");
    expect(body).not.toContain('role="img"');
    expect(body).not.toContain(', last 14 days');
    expect(body).not.toContain('text-title-1');
  });

  it('shows a placeholder before the first answer and a message after a failed one', () => {
    expect(html(BackgroundWorkSection, props({ summary: null }))).toContain('aria-busy="true"');
    const failed = html(BackgroundWorkSection, props({ summary: null, error: "Couldn't load." }));
    expect(failed).toMatch(/Couldn(&#39;|')t load\./);
    expect(failed).not.toContain('data-job=');
  });
});
