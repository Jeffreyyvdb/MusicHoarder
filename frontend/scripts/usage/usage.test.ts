import { join } from 'node:path';
import { preprocess } from 'svelte/compiler';
import { describe, expect, it } from 'vitest';
import { controlNames, findControls, MAX_NAME } from './control-names.ts';
import { buildReport, knownNames } from './report.ts';

const file = join(process.cwd(), 'src/lib/components/DemoV2.svelte');
const names = (markup: string) => findControls(markup, file).map((control) => control.name);

describe('control names', () => {
  it.each([
    ['<button onclick={save}>Save  changes</button>', 'Demo: Save changes'],
    ['<button aria-label="Close" onclick={x}><Icon /></button>', 'Demo: Close'],
    ['<button aria-label={on ? "Mute" : "Unmute"}></button>', 'Demo: Mute / Unmute'],
    ['<button onclick={(e) => { blurAfterPointerClick(e); next(); }}></button>', 'Demo: next'],
    ['<Menu.Item onSelect={share}>Share…</Menu.Item>', 'Demo: Share…'],
    ['<a href="/x">{name}</a>', 'Demo: link']
  ])('names %s', (markup, name) => {
    expect(names(markup)).toEqual([name]);
  });

  it('never takes a run-time value into a name', () => {
    expect(names('<button aria-label={`Play ${song.title}`}>{song.title}</button>')).toEqual([
      'Demo: Play …'
    ]);
  });

  it('leaves plain elements alone', () => {
    expect(names('<div><p>Text</p><a>no href</a></div>')).toEqual([]);
  });

  it('writes the name before a spread, so a caller can still name the control', async () => {
    const { code } = await preprocess('<button {...rest}>Go</button>', controlNames(), {
      filename: file
    });
    expect(code).toBe('<button data-ui="Demo: Go" {...rest}>Go</button>');
  });

  it('fits every control of the app in an Umami event name', () => {
    const { controls } = knownNames();
    expect(controls.length).toBeGreaterThan(500);
    expect(controls.filter((name) => name.length > MAX_NAME)).toEqual([]);
  });
});

describe('usage report', () => {
  it('ranks what was used and lists what never was', () => {
    const report = buildReport(
      {
        pages: ['/settings', '/stats', '/chats', '/chats/:id'],
        controls: ['Demo: Go', 'Demo: Stop'],
        actions: ['song-like', 'share-create']
      },
      [
        { name: '/settings/people', count: 2 },
        { name: '/chats/:id', count: 1 }
      ],
      [
        { name: 'Demo: Go', count: 3 },
        { name: 'song-like', count: 9 },
        { name: 'song-like-failed', count: 1 }
      ]
    );
    expect(report.pages.unused).toEqual(['/chats', '/stats']);
    expect(report.controls).toEqual({
      used: [{ name: 'Demo: Go', count: 3 }],
      unused: ['Demo: Stop']
    });
    expect(report.actions.unused).toEqual(['share-create']);
    expect(report.failures).toEqual([{ name: 'song-like-failed', count: 1 }]);
  });
});
