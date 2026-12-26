import { type VariantProps, tv } from 'tailwind-variants/lite';
import { twMerge } from '#lib/utils.js';

export const nativeSelectVariants = tv(
  {
    base: 'bg-input border-control-border focus-visible:border-ring focus-ring rounded-lg border transition-colors disabled:pointer-events-none disabled:cursor-not-allowed disabled:opacity-50',
    variants: {
      size: {
        default: 'h-11 px-3 text-base md:h-8 md:px-2.5 md:text-sm',
        sm: 'h-9 rounded-md px-2 text-xs'
      }
    },
    defaultVariants: {
      size: 'default'
    }
  },
  { twMerge }
);

export type NativeSelectSize = VariantProps<typeof nativeSelectVariants>['size'];
