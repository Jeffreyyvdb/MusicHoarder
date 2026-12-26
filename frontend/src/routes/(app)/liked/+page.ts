import { redirect } from '@sveltejs/kit';

/**
 * Liked songs is now the mh-liked chip on /tracks.
 * This keeps old bookmarks and shared links working.
 */
export const load = () => {
  redirect(308, '/tracks?f=mh-liked');
};
