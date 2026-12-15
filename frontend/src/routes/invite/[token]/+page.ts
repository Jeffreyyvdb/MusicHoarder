import type { PageLoad } from './$types';
import { classifyInviteLoadError, type InviteLoadErrorKind } from './invite-error.ts';

export const prerender = false;

export type { InviteLoadErrorKind };

export interface InvitePeek {
  inviterName: string;
  email: string;
}

// Universal load, same posture as /share/[token]: peek the invite (the GET never consumes it,
// so an email scanner's prefetch can't burn the single-use token), render a friendly "link gone"
// state when the token is invalid, and render a retry screen on transient server/network outages.
export const load: PageLoad = async ({ params, fetch }) => {
  try {
    const response = await fetch(`/api/mh/api/invite/${encodeURIComponent(params.token)}`, {
      cache: 'no-store'
    });
    if (!response.ok) {
      return {
        token: params.token,
        invite: null,
        errorKind: classifyInviteLoadError(response.status)
      };
    }
    const invite = (await response.json()) as InvitePeek;
    return { token: params.token, invite, errorKind: null as InviteLoadErrorKind | null };
  } catch (error) {
    return {
      token: params.token,
      invite: null,
      errorKind: classifyInviteLoadError(error)
    };
  }
};
