import { requestJson } from '#lib/api/core.ts';

export interface SettingsPathsView {
  sourceDirectory: string;
  destinationDirectory: string;
  fpcalcPath: string;
  downloadDirectory?: string;
}

export interface SettingsProvidersView {
  acoustId: boolean;
  musicBrainzWeb: boolean;
  spotifyApi: boolean;
  tracker: boolean;
  deezer: boolean;
  appleMusic: boolean;
}

export interface SettingsSpotifyView {
  oAuthRedirectBaseUrl: string;
  scopes: string[];
  /** The redirect URI the server sends to Spotify. Missing from an older server. */
  redirectUri?: string;
}

export interface SettingsQualityGradingView {
  enabled: boolean;
  configured: boolean;
}

export interface SettingsLyricsTranscriptionView {
  /** True when a transcription provider is configured on the server (the experimental feature is live). */
  enabled: boolean;
  /** Runtime toggle: the background sweep gives songs with no LRC AI-timed lyrics. */
  autoSync?: boolean;
  /** False until someone decides about {@link autoSync}; the app asks the admin once while it is. */
  autoSyncChosen?: boolean;
}

export interface SettingsLyricsTranslationView {
  /** True when the OpenRouter creds (QualityGrading) + a translation model are configured on the server. */
  enabled: boolean;
}

export interface SettingsDownloadsView {
  /** Deploy-time feature switch: wishlist downloads available at all (yt-dlp + a writable download dir). */
  enabled: boolean;
  /** Runtime toggle: auto-sweep Pending wishlist items in the background. Flippable from the UI. */
  autoDownload: boolean;
  /**
   * Runtime toggle: queue the missing tracks of albums you already own part of. Rides the same
   * downloader, so it only means anything when {@link enabled} is true.
   */
  albumCompletion: boolean;
  /**
   * Runtime toggle: once a download's library copy is verified, delete the staged copy so downloads
   * stop being stored twice. Only means anything when {@link enabled} is true.
   */
  releaseStagedSources: boolean;
  /**
   * Runtime toggle: download a song's music video by itself when it is confident it is the song's own
   * moving clip (right artist, title and length). Absent from a server that predates the setting.
   */
  autoDownloadMusicVideos?: boolean;
  /**
   * Runtime toggle: automatically replace managed clean edits with their explicit original.
   * Absent from a server that predates the setting.
   */
  automaticExplicitUpgrades?: boolean;
}

/** How paths in the destination folder are written, such as `{albumartist}/{album}/{title}`. */
export interface SettingsLibraryOutputView {
  pathTemplate: string;
  defaultPathTemplate: string;
}

export interface SettingsResponse {
  paths: SettingsPathsView;
  providers: SettingsProvidersView;
  spotify: SettingsSpotifyView;
  qualityGrading: SettingsQualityGradingView;
  lyricsTranscription: SettingsLyricsTranscriptionView;
  lyricsTranslation?: SettingsLyricsTranslationView;
  downloads: SettingsDownloadsView;
  /** Null for non-admins, and with hosted storage, which has no library folder. Absent from a server that predates the setting. */
  libraryOutput?: SettingsLibraryOutputView | null;
  updatedAtUtc: string | null;
  setupWizardCompleted?: boolean;
}

export async function fetchSettings(): Promise<SettingsResponse> {
  return requestJson<SettingsResponse>('/api/settings');
}
