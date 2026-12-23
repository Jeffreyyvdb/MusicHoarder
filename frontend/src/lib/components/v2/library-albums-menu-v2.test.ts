import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { ALBUM_SORT_OPTIONS, type AlbumSortKey } from '#lib/api-client.ts';

type CapturedRadioGroup = {
  value?: string;
  onValueChange?: (value: string) => void;
};

type CapturedCheckboxItem = {
  checked?: boolean;
  closeOnSelect?: boolean;
  onCheckedChange?: (checked: boolean) => void;
};

type CapturedButton = {
  variant?: string;
  size?: string;
  'aria-label'?: string;
  title?: string;
};

type CapturedContent = {
  align?: string;
  class?: string;
};

const captured = {
  buttons: [] as CapturedButton[],
  contents: [] as CapturedContent[],
  radioGroups: [] as CapturedRadioGroup[],
  radioItems: [] as string[],
  checkboxItems: [] as CapturedCheckboxItem[],
  separatorCount: 0,
  order: [] as string[]
};

function resetCaptured() {
  captured.buttons.length = 0;
  captured.contents.length = 0;
  captured.radioGroups.length = 0;
  captured.radioItems.length = 0;
  captured.checkboxItems.length = 0;
  captured.separatorCount = 0;
  captured.order.length = 0;
}

type RenderChildren = (renderer: unknown) => void;
type RenderChild = (renderer: unknown, args: { props: Record<string, unknown> }) => void;

vi.mock('@lucide/svelte', () => ({
  ArrowUpDown: () => {}
}));

vi.mock('#lib/components/ui/button/index.ts', () => ({
  Button: (
    renderer: unknown,
    props?: CapturedButton & {
      children?: RenderChildren;
    }
  ) => {
    captured.buttons.push({
      variant: props?.variant,
      size: props?.size,
      'aria-label': props?.['aria-label'],
      title: props?.title
    });
    props?.children?.(renderer);
  }
}));

const PassThrough = (
  renderer: unknown,
  props?: { children?: RenderChildren; child?: RenderChild }
) => {
  if (props?.children) props.children(renderer);
  else if (props?.child) props.child(renderer, { props: {} });
};

const mockDropdownMenu = {
  Root: PassThrough,
  Trigger: PassThrough,
  Content: (renderer: unknown, props?: CapturedContent & { children?: RenderChildren }) => {
    captured.contents.push({ align: props?.align, class: props?.class });
    props?.children?.(renderer);
  },
  GroupHeading: PassThrough,
  RadioGroup: (renderer: unknown, props?: CapturedRadioGroup & { children?: RenderChildren }) => {
    captured.order.push('radio-group');
    captured.radioGroups.push({
      value: props?.value,
      onValueChange: props?.onValueChange
    });
    props?.children?.(renderer);
  },
  RadioItem: (renderer: unknown, props?: { value?: string; children?: RenderChildren }) => {
    if (props?.value) captured.radioItems.push(props.value);
    props?.children?.(renderer);
  },
  Separator: () => {
    captured.separatorCount += 1;
    captured.order.push('separator');
  },
  CheckboxItem: (
    renderer: unknown,
    props?: CapturedCheckboxItem & { children?: RenderChildren }
  ) => {
    captured.order.push('checkbox-item');
    captured.checkboxItems.push({
      checked: props?.checked,
      closeOnSelect: props?.closeOnSelect,
      onCheckedChange: props?.onCheckedChange
    });
    props?.children?.(renderer);
  }
};

vi.mock('#lib/components/ui/dropdown-menu/LazyDropdownMenu.svelte', () => ({
  default: (
    renderer: unknown,
    props?: {
      trigger?: RenderChild;
      content?: (r: unknown, mod: unknown, anchor: null) => void;
    }
  ) => {
    props?.trigger?.(renderer, { props: {} });
    props?.content?.(renderer, mockDropdownMenu, null);
  }
}));

const { default: UnreleasedFilterMenuItem } = await import('./UnreleasedFilterMenuItem.svelte');
const { default: LibraryAlbumsMenuV2 } = await import('./LibraryAlbumsMenuV2.svelte');

beforeEach(() => {
  resetCaptured();
});

describe('UnreleasedFilterMenuItem', () => {
  it('renders nothing when canFilter is false, even when separator is true', () => {
    const onCheckedChange = vi.fn();
    const { body } = render(UnreleasedFilterMenuItem, {
      props: {
        DropdownMenu: mockDropdownMenu as never,
        canFilter: false,
        checked: true,
        detail: '12 confirmed by a community tracker',
        count: 12,
        onCheckedChange,
        separator: true
      }
    });

    expect(captured.separatorCount).toBe(0);
    expect(captured.checkboxItems).toHaveLength(0);
    expect(body).not.toContain('Unreleased only');
  });

  it('renders the checkbox item without a separator by default and wires toggling', () => {
    const onCheckedChange = vi.fn();
    const { body } = render(UnreleasedFilterMenuItem, {
      props: {
        DropdownMenu: mockDropdownMenu as never,
        canFilter: true,
        checked: false,
        detail: '1,000 confirmed by a tracker, 234 with no catalog match',
        count: 1234,
        onCheckedChange
      }
    });

    expect(captured.separatorCount).toBe(0);
    expect(captured.checkboxItems).toHaveLength(1);
    expect(captured.checkboxItems[0]?.checked).toBe(false);
    expect(captured.checkboxItems[0]?.closeOnSelect).toBe(false);
    expect(body).toContain('Unreleased only');
    expect(body).toContain('1,000 confirmed by a tracker, 234 with no catalog match');
    expect(body).toContain((1234).toLocaleString());

    captured.checkboxItems[0]?.onCheckedChange?.(true);
    expect(onCheckedChange).toHaveBeenCalledTimes(1);
    expect(onCheckedChange).toHaveBeenCalledWith(true);
  });

  it('renders a leading separator before the checkbox item when separator is true', () => {
    const onCheckedChange = vi.fn();
    const { body } = render(UnreleasedFilterMenuItem, {
      props: {
        DropdownMenu: mockDropdownMenu as never,
        canFilter: true,
        checked: true,
        detail: '5 confirmed by a community tracker',
        count: 5,
        onCheckedChange,
        separator: true
      }
    });

    expect(body).toContain('Unreleased only');
    expect(captured.separatorCount).toBe(1);
    expect(captured.checkboxItems).toHaveLength(1);
    expect(captured.checkboxItems[0]?.checked).toBe(true);
    expect(captured.order).toEqual(['separator', 'checkbox-item']);
  });
});

describe('LibraryAlbumsMenuV2', () => {
  const baseProps = {
    albumSort: 'recent' as AlbumSortKey,
    onAlbumSortChange: vi.fn(),
    canFilterUnreleased: true,
    unreleasedOnly: false,
    onUnreleasedOnlyChange: vi.fn(),
    unreleasedDetail: '8 confirmed by a community tracker',
    unreleasedCount: 8
  };

  it('renders the trigger, all album sort options, and unreleased filter with separator', () => {
    const onAlbumSortChange = vi.fn();
    const onUnreleasedOnlyChange = vi.fn();
    const { body } = render(LibraryAlbumsMenuV2, {
      props: {
        ...baseProps,
        albumSort: 'artist',
        onAlbumSortChange,
        onUnreleasedOnlyChange
      }
    });

    expect(captured.buttons).toEqual([
      {
        variant: 'ghost',
        size: 'icon',
        'aria-label': 'Sort and filter',
        title: 'Sort and filter'
      }
    ]);
    expect(captured.contents).toEqual([{ align: 'end', class: 'w-64 pointer-coarse:w-72' }]);
    expect(body).toContain('Sort by');
    expect(captured.radioGroups).toHaveLength(1);
    expect(captured.radioGroups[0]?.value).toBe('artist');
    expect(captured.radioItems).toEqual(ALBUM_SORT_OPTIONS.map((o) => o.key));
    for (const option of ALBUM_SORT_OPTIONS) {
      expect(body).toContain(option.label);
    }

    expect(captured.order).toEqual(['radio-group', 'separator', 'checkbox-item']);
    expect(body).toContain('Unreleased only');
    expect(body).toContain('8 confirmed by a community tracker');
    expect(body).toContain('8');

    captured.radioGroups[0]?.onValueChange?.('year');
    expect(onAlbumSortChange).toHaveBeenCalledTimes(1);
    expect(onAlbumSortChange).toHaveBeenCalledWith('year');

    captured.radioGroups[0]?.onValueChange?.('not-a-sort-key');
    expect(onAlbumSortChange).toHaveBeenCalledTimes(1);

    captured.checkboxItems[0]?.onCheckedChange?.(true);
    expect(onUnreleasedOnlyChange).toHaveBeenCalledTimes(1);
    expect(onUnreleasedOnlyChange).toHaveBeenCalledWith(true);
  });

  it('omits both separator and Unreleased only item when canFilterUnreleased is false', () => {
    const { body } = render(LibraryAlbumsMenuV2, {
      props: {
        ...baseProps,
        canFilterUnreleased: false
      }
    });

    expect(captured.order).toEqual(['radio-group']);
    expect(captured.separatorCount).toBe(0);
    expect(captured.checkboxItems).toHaveLength(0);
    expect(body).not.toContain('Unreleased only');
  });
});
