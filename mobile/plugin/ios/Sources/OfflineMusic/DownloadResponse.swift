import Foundation

/// How a completed HTTP song download response should be handled.
public enum SongDownloadDisposition: Equatable, Sendable {
    /// Valid audio payload ready to move into the store.
    case accept
    /// The server failed on this song and it is eligible for another attempt.
    case retry
    /// The server, or the proxy in front of it, cannot take requests now (see `DownloadBackoff`).
    case busy
    /// Failure with the plain-language reason recorded in the manifest.
    case fail(DownloadSong.Failure)

    /// Classifies an HTTP status and MIME type for a song transfer.
    ///
    /// Reverse proxies and SSO gates commonly answer unauthenticated stream requests with an
    /// HTTP 200 HTML login page; treating `text/html` and `application/xhtml+xml` on 200/206 as
    /// `.auth` ensures re-authentication automatically resumes those songs.
    public static func classify(
        status: Int,
        mimeType: String?,
        attempt: Int,
        maxServerRetries: Int
    ) -> SongDownloadDisposition {
        let type = mimeType?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() ?? ""
        if status == 200 || status == 206 {
            if type.hasPrefix("audio/") || type == "application/octet-stream" {
                return .accept
            }
            if type == "text/html" || type == "application/xhtml+xml" {
                return .fail(.auth)
            }
        }
        if [429, 502, 503, 504].contains(status) {
            return .busy
        }
        if status >= 500, attempt < maxServerRetries {
            return .retry
        }
        if status == 401 {
            return .fail(.auth)
        }
        return .fail(status == 403 || status == 404 ? .gone : .server)
    }
}
