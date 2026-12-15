export type DisclosureProps = {
  'aria-expanded': boolean;
  'aria-controls': string | undefined;
};

/**
 * Accessibility attributes for a disclosure trigger button controlling a conditionally mounted
 * region. Emits `aria-controls` only while `open` is `true` so collapsed controls never point
 * to an unmounted DOM `id` (WCAG 2.2 SC 4.1.2).
 */
export function disclosureProps(open: boolean, targetId: string): DisclosureProps {
  return {
    'aria-expanded': open,
    'aria-controls': open ? targetId : undefined
  };
}
