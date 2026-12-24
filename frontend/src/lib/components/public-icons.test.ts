import type { Component, Snippet } from 'svelte';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import FeatureGrid from './landing/FeatureGrid.svelte';
import * as publicIcons from './public-icons.svelte';

/** The one `<svg>` in some server-rendered markup, without Svelte's hydration comments. */
function svg(html: string): string {
  const markup = html
    .split(/<!--.*?-->/s)
    .join('')
    .replace(/><\/(?:path|circle|rect|line|polyline)>/g, '/>');
  return /<svg.*<\/svg>/s.exec(markup)?.[0].replace(/\s*\/>/g, '/>') ?? '';
}

const icons = Object.entries<unknown>(publicIcons).filter(([name]) =>
  name.endsWith('Icon')
) as Array<[string, Snippet<[string]>]>;

describe('public icons', () => {
  it.each(icons)('%s is drawn as Lucide draws it', async (_name, icon) => {
    const ours = svg(
      render(FeatureGrid, { props: { items: [{ icon, title: '', body: '' }] } }).body
    );

    // The first class after `lucide` names the icon's file. Importing the package itself would
    // compile all of its icons.
    const file = /class="lucide lucide-([\w-]+)/.exec(ours)?.[1];
    const { default: original } = (await import(`@lucide/svelte/icons/${file}`)) as {
      default: Component<{ class: string }>;
    };

    expect(ours).toBe(svg(render(original, { props: { class: 'size-6' } }).body));
  });
});
