import { getContext, setContext } from 'svelte';

const TABLE_CONTEXT_KEY = Symbol('ui-table-context');

export interface TableContext {
  readonly captionId: string;
}

export function setTableContext(context: TableContext): TableContext {
  return setContext(TABLE_CONTEXT_KEY, context);
}

export function getTableContext(): TableContext | undefined {
  return getContext<TableContext | undefined>(TABLE_CONTEXT_KEY);
}
