/**
 * Whether the app is served from musichoarder.app, the hosted service, rather than from someone's
 * own server. Decided by address, not by the API's `StorageMode.Hosted`: a self-hosted instance can
 * run that storage mode too. The native app loads its server's pages, so it is covered as well.
 */
export function isHostedService(url: Pick<URL, 'hostname'>): boolean {
  return url.hostname === 'musichoarder.app' || url.hostname === 'www.musichoarder.app';
}
