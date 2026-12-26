import { EDITABLE_FIELDS, type EditableFieldKey } from '#lib/review-helpers.ts';

export type MetadataEdits = Partial<Record<EditableFieldKey, string>>;
export type DirtyFields = Partial<Record<EditableFieldKey, true>>;

/**
 * Merge newly seeded metadata into a track's edits without overwriting fields the reviewer
 * already modified manually.
 */
export function mergeSeededMetadata(
  existing: MetadataEdits | undefined,
  dirty: DirtyFields | undefined,
  seeded: MetadataEdits
): MetadataEdits {
  const merged: MetadataEdits = {};
  for (const field of EDITABLE_FIELDS) {
    const key = field.key;
    merged[key] = dirty?.[key] ? (existing?.[key] ?? '') : (seeded[key] ?? '');
  }
  return merged;
}
