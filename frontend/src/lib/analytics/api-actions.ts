/**
 * What people get done, told from the API calls that do it: each call that changes something is one
 * named event, `<name>` when the server accepted it and `<name>-failed` when it did not. Buttons say
 * what was tried (`clicks.ts`); these say what worked.
 *
 * Only calls in this table are reported, and only by name: no ids, no paths, no bodies. A new
 * feature's endpoint goes here so the usage report (`scripts/usage/report.ts`) knows it exists.
 */

type Method = 'POST' | 'PUT' | 'PATCH' | 'DELETE';

/** `METHOD /path` with `:id` for any one segment → the event's name. */
export const API_ACTIONS = {
  // Listening
  'POST /songs/:id/played': 'song-play',
  'POST /songs/:id/like': 'song-like',
  'DELETE /songs/:id/like': 'song-unlike',
  'PUT /api/songs/:id/rating': 'song-rate',

  // Playlists
  'POST /api/playlists': 'playlist-create',
  'POST /api/playlists/smart': 'playlist-smart-create',
  'POST /api/playlists/import': 'playlist-import',
  'PATCH /api/playlists/:id': 'playlist-edit',
  'PUT /api/playlists/:id/rules': 'playlist-smart-edit',
  'DELETE /api/playlists/:id': 'playlist-delete',
  'PUT /api/playlists/:id/cover': 'playlist-edit-cover',
  'DELETE /api/playlists/:id/cover': 'playlist-remove-cover',
  'POST /api/playlists/:id/songs': 'playlist-add-songs',
  'PUT /api/playlists/:id/songs': 'playlist-reorder',
  'POST /api/playlists/:id/songs/remove': 'playlist-remove-songs',
  'DELETE /api/playlists/:id/songs/:id': 'playlist-remove-song',
  'POST /api/playlists/:id/collaborators': 'playlist-collaborator-add',
  'PATCH /api/playlists/:id/collaborators/:id': 'playlist-collaborator-role-edit',
  'DELETE /api/playlists/:id/collaborators/me': 'playlist-leave',
  'DELETE /api/playlists/:id/collaborators/:id': 'playlist-collaborator-remove',
  'POST /api/playlist-sync/subscribe': 'playlist-sync-subscribe',
  'DELETE /api/playlist-sync/:id': 'playlist-sync-unsubscribe',
  'POST /api/playlist-sync/regenerate': 'playlist-sync-regenerate',

  // Adding music
  'POST /api/import/resolve': 'link-import-lookup',
  'POST /api/import': 'link-import',
  'DELETE /api/import/:id/like': 'catalog-unlike',
  'POST /api/discover/resolve': 'discover-lookup',
  'POST /api/wishlist/sources': 'wishlist-source-add',
  'PATCH /api/wishlist/sources/:id': 'wishlist-source-edit',
  'DELETE /api/wishlist/sources/:id': 'wishlist-source-remove',
  'POST /api/wishlist/items/:id/retry': 'wishlist-item-retry',
  'POST /api/wishlist/items/retry-failed': 'wishlist-retry-all',
  'DELETE /api/wishlist/items/:id': 'wishlist-item-remove',
  'POST /api/wishlist/download': 'wishlist-download',
  'POST /api/wishlist/complete-albums': 'album-completion-run',
  'POST /api/albums/tracks/:id/acquire': 'missing-track-get',
  'POST /api/artists/acquire': 'artist-releases-get',
  'POST /api/artists/following': 'artist-follow',
  'PATCH /api/artists/following/:id': 'artist-follow-edit',
  'DELETE /api/artists/following/:id': 'artist-unfollow',
  'POST /api/artists/following/:id/check': 'artist-follow-check',
  'POST /api/artists/catalog-link': 'artist-catalog-link',
  'POST /api/soulseek/upgrades': 'quality-upgrade-request',

  // One song
  'POST /songs/:id/lyrics/recheck': 'lyrics-recheck',
  'POST /songs/:id/lyrics/verify-timing': 'lyrics-verify',
  'POST /songs/:id/lyrics/transcribe': 'lyrics-transcribe',
  'POST /songs/:id/lyrics/translate': 'lyrics-translate',
  'POST /songs/:id/lyrics/preferred': 'lyrics-source-choose',
  'POST /songs/:id/video/fetch': 'video-fetch',
  'PATCH /songs/:id/video/offset': 'video-offset-edit',
  'DELETE /songs/:id/video': 'video-delete',
  'DELETE /songs/:id': 'song-remove',
  'PATCH /songs/:id/metadata': 'song-edit-tags',
  'PUT /songs/:id/cover': 'song-edit-cover',
  'PUT /api/songs/:id/lyrics': 'song-edit-lyrics',
  'PATCH /api/albums/metadata': 'album-edit-tags',
  'PUT /api/albums/cover': 'album-edit-cover',
  'POST /api/songs/:id/report': 'song-report',
  'POST /api/unused-files/delete': 'unused-files-delete',

  // Sharing and people
  'POST /api/shares': 'share-create',
  'DELETE /api/shares/:id': 'share-revoke',
  'POST /api/chat/conversations': 'chat-start',
  'POST /api/chat/conversations/:id/messages': 'chat-message-send',
  'POST /api/chat/send': 'chat-send-to-people',
  'POST /api/people/invites': 'person-invite',
  'DELETE /api/people/invites/:id': 'person-invite-revoke',
  'DELETE /api/people/:id': 'person-remove',
  'POST /api/people/:id/erase': 'person-delete',
  'PATCH /api/people/:id/capabilities': 'person-access-edit',
  'POST /api/people/:id/grants': 'person-library-share',
  'DELETE /api/people/:id/grants/:id': 'person-library-unshare',

  // Review queues
  'PATCH /songs/:id/manual-review': 'review-decide',
  'POST /songs/bulk-approve': 'review-bulk-approve',
  'POST /api/library/duplicates/resolve': 'duplicates-resolve',
  'POST /api/library/duplicates/unresolve': 'duplicates-undo',
  'POST /api/library/duplicates/dismiss': 'duplicates-dismiss',
  'POST /api/library/duplicates/undismiss': 'duplicates-undismiss',
  'POST /api/library/artists/merge': 'artists-merge',
  'POST /api/library/artists/split-credit': 'artists-split-credit',
  'POST /api/library/artists/dismiss': 'artists-dismiss',
  'POST /api/library/albums/merge': 'albums-merge',
  'POST /api/library/albums/dismiss': 'albums-dismiss',
  'POST /api/library/dedup/actions/revert': 'dedup-revert',
  'POST /api/quality/songs/:id/grade': 'quality-grade-song',
  'POST /api/quality/songs/:id/dismiss': 'quality-flag-dismiss',
  'POST /api/quality/songs/:id/undismiss': 'quality-flag-undismiss',
  'POST /api/quality/grade-outdated': 'quality-grade-outdated',
  'POST /api/quality/grade-all': 'quality-grade-all',
  'POST /api/albums/quality/grade': 'album-quality-grade',
  'POST /api/albums/quality/grade-outdated': 'album-quality-grade-outdated',
  'POST /api/albums/quality/grade-all': 'album-quality-grade-all',
  'POST /api/clean-edits/check': 'clean-edits-check',
  'POST /api/clean-edits/stop': 'clean-edits-stop',
  'PUT /api/clean-edits/:id/keep': 'clean-edits-keep',
  'POST /api/clean-edits/:id/retry': 'clean-edits-retry',

  // Pipeline
  'POST /api/enrichment/scan': 'pipeline-scan',
  'POST /api/enrichment/purge-post-fingerprint': 'enrichment-purge',
  'POST /api/enrichment/purge-all': 'library-purge',
  'POST /api/enrichment/staged-sources/release': 'staged-sources-release',
  'POST /songs/:id/reset-enrichment': 'song-reset-enrichment',
  'POST /enrichment/reset': 'enrichment-reset-batch',
  'POST /library/directory-preferences': 'directory-expected-low',
  'POST /storage/refresh': 'storage-measure',
  'POST /api/enrichment/cancel': 'pipeline-cancel',
  'POST /api/enrichment/pause': 'pipeline-pause',
  'POST /api/enrichment/resume': 'pipeline-resume',
  'POST /api/enrichment/enrich/song/:id': 'enrich-song',
  'POST /api/enrichment/enrich/folder': 'enrich-folder',
  'POST /api/enrichment/rebuild/album': 'album-rebuild',
  'POST /api/enrichment/rebuild/quarantined': 'quarantined-rebuild',
  'POST /api/enrichment/split-albums/heal': 'split-albums-heal',
  'POST /api/snapshots': 'performance-snapshot',

  // Settings and account
  'PUT /api/settings': 'settings-save',
  'PUT /api/settings/instance': 'instance-settings-save',
  'PUT /api/settings/providers/:id': 'provider-edit',
  'PUT /api/settings/providers/categories/:id/order': 'provider-reorder',
  'POST /api/settings/providers/categories/:id/reset': 'provider-order-reset',
  'POST /api/settings/youtube-cookies/check': 'youtube-cookies-check',
  'DELETE /api/settings/youtube-cookies': 'youtube-cookies-remove',
  'PUT /api/settings/youtube-cookies': 'youtube-cookies-save',
  'PUT /api/spotify/credentials': 'spotify-credentials-save',
  'DELETE /api/spotify/disconnect': 'spotify-disconnect',
  'PATCH /api/scrobbling/preferences': 'scrobbling-edit',
  'PUT /api/scrobbling/listenbrainz': 'listenbrainz-save',
  'POST /api/scrobbling/listenbrainz/test': 'listenbrainz-test',
  'DELETE /api/scrobbling/listenbrainz': 'listenbrainz-disconnect',
  'POST /api/scrobbling/lastfm/test': 'lastfm-test',
  'POST /api/scrobbling/queue/retry': 'scrobbles-retry',
  'DELETE /api/scrobbling/queue/failed': 'scrobbles-clear-failed',
  'DELETE /api/scrobbling/lastfm': 'lastfm-disconnect',
  'POST /api/push/subscriptions': 'push-subscribe',
  'POST /api/push/unsubscribe': 'push-unsubscribe',
  'POST /api/push/test': 'push-test',
  'PATCH /api/auth/me': 'account-rename',
  'PUT /api/auth/password': 'password-set',
  'DELETE /api/auth/password': 'password-remove',
  'POST /api/auth/webauthn/register/complete': 'passkey-add',
  'DELETE /api/auth/webauthn/credentials/:id': 'passkey-remove',
  'POST /api/auth/deletion-request': 'account-deletion-request',
  'DELETE /api/auth/deletion-request': 'account-deletion-withdraw',
  'POST /api/auth/pairing/create': 'device-pair-create',
  'POST /api/auth/quick-connect/approve': 'quick-connect-approve',
  'POST /api/auth/switch': 'account-switch',
  'POST /api/auth/logout': 'sign-out',

  // Signing in
  'POST /api/auth/demo-login': 'demo-start',
  'POST /api/auth/request-link': 'sign-in-link-request',
  'POST /api/auth/login-password': 'sign-in-password',
  'POST /api/auth/webauthn/authenticate/complete': 'sign-in-passkey',
  'POST /api/auth/pairing/exchange': 'sign-in-pairing',
  'POST /api/auth/quick-connect/initiate': 'quick-connect-request',
  'POST /api/auth/setup': 'instance-setup'
} as const satisfies Record<`${Method} /${string}`, string>;

export type ApiAction = (typeof API_ACTIONS)[keyof typeof API_ACTIONS];

const ACTIONS = Object.entries(API_ACTIONS).map(([route, event]) => {
  const [method, path] = route.split(' ');
  return { method, segments: path.split('/'), event };
});

/** The event for a call, or null for one that is not reported (reads, background syncing). */
export function apiAction(method: string, path: string): ApiAction | null {
  const segments = path.split('?')[0].split('/');
  const matches = ACTIONS.filter(
    (action) =>
      action.method === method &&
      action.segments.length === segments.length &&
      action.segments.every((segment, i) => segment === ':id' || segment === segments[i])
  );
  // `/wishlist/items/retry-failed` is itself, not an item called "retry-failed".
  return (matches.find((m) => !m.segments.includes(':id')) ?? matches[0])?.event ?? null;
}
