export type DropdownMenuModule = typeof import('./index.ts');

let cachedModule: DropdownMenuModule | null = null;

/** Returns the already-loaded `dropdown-menu` module if a menu has been opened before. */
export function getCachedDropdownMenuModule(): DropdownMenuModule | null {
  return cachedModule;
}

/** Dynamically imports the `dropdown-menu` barrel so `bits-ui` Floating UI stays out of initial route bundles. */
export async function loadDropdownMenuModule(): Promise<DropdownMenuModule> {
  if (cachedModule) return cachedModule;
  const mod = await import('./index.ts');
  cachedModule = mod;
  return mod;
}

/** Resets the cached `dropdown-menu` module (intended for unit tests). */
export function resetDropdownMenuModuleCache(): void {
  cachedModule = null;
}
