import type { PageLoad } from './$types';
import {
  classifyShareLoadError,
  fetchSharePayload,
  type ShareLoadErrorKind
} from '#lib/share-client.ts';

export const prerender = false;

// Universal load: runs on the server for the first paint (so <head> og-tags are in the
// HTML link-preview crawlers see) and in the browser on client-side navigation. Unknown or
// revoked tokens don't throw — the page renders a friendly "link gone" state instead of the
// framework error page, while transient outages render a retry screen.
export const load: PageLoad = async ({ params, fetch }) => {
  try {
    const payload = await fetchSharePayload(fetch, params.token);
    return { token: params.token, payload, errorKind: null as ShareLoadErrorKind | null };
  } catch (error) {
    return {
      token: params.token,
      payload: null,
      errorKind: classifyShareLoadError(error)
    };
  }
};
