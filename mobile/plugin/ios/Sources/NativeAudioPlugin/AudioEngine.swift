import AVFoundation
import Foundation
import MediaPlayer
import UIKit
import WebKit
import WidgetBridge

/// One song as the web player describes it.
struct Track {
    let url: URL
    let title: String
    let artist: String
    let album: String
    let artworkUrl: URL?
    /// The library song, when the page wants a Next on it recorded as a skip.
    let songId: Int?
    /// The account the skip belongs to, so another account signing in never sends it.
    let accountId: String?
    /// Per-track ReplayGain linear amplitude multiplier (1.0 = unity / disabled).
    var gain: Float = 1
}

/// What the engine tells the web player. Every call arrives on the main thread.
protocol AudioEngineDelegate: AnyObject {
    func audioEngine(_ engine: AudioEngine, didEmit event: String, data: [String: Any])
    /// The web view's cookies: the session cookie is what authorises a stream.
    func audioEngineCookies(_ engine: AudioEngine, completion: @escaping ([HTTPCookie]) -> Void)
}

/// The player behind the web app's transport.
///
/// The web player stays the one that decides what plays: it loads a track, and hands over the
/// tracks that follow it. What this adds is that a song's end no longer needs the page. The queue
/// player moves to the next item by itself, with the page asleep or not, and reports where it got
/// to (`trail`), so the page catches up whenever it next runs. Main thread only.
final class AudioEngine: NSObject {
    /// Shared engine used by both the Capacitor plugin and CarPlay so car-initiated playback works
    /// on a cold start without waiting for the WebView and survives phone UI dismissal.
    static let shared = AudioEngine()

    private final class Entry {
        var track: Track
        let item: AVPlayerItem
        /// The item plays the downloaded file rather than the stream.
        let isLocal: Bool
        let gainBox: ReplayGainBox
        var audioMixAttached = false
        var failed = false
        var statusObservation: NSKeyValueObservation?

        init(track: Track, item: AVPlayerItem, isLocal: Bool) {
            self.track = track
            self.item = item
            self.isLocal = isLocal
            self.gainBox = ReplayGainBox(gain: track.gain)
        }
    }

    /// How many tracks past the current one are kept in the queue player.
    /// The web app sends 20; the offline page sends as many as this takes, since nothing has to be
    /// fetched for them and a locked phone must play on for a whole flight.
    static let maxUpcoming = 100
    /// How long the page has to pick up a lock-screen command before it is carried out here.
    private static let remoteAckTimeout: TimeInterval = 0.5
    /// How long a widget's Play may take to become audible before it is reported as failed.
    private static let widgetPlayTimeout: TimeInterval = 5
    /// How long a widget's other commands are given to show their effect.
    private static let widgetCommandTimeout: TimeInterval = 2
    private static let cookieLifetime: TimeInterval = 30

    weak var delegate: AudioEngineDelegate?

    private struct ActiveFade {
        let outgoingPlayer: AVQueuePlayer
        let outgoingEntry: Entry
        let startedAt: Date
        let duration: Double
    }

    /// The next track, buffering on the standby player for the fade into it.
    private struct PreparedFade {
        /// The queued entry it stands in for.
        let source: Entry
        let entry: Entry
        let cookies: [HTTPCookie]
    }

    /// How long before a fade its incoming track starts to buffer.
    private static let fadePreparationLead: Double = 15

    private var player = AVQueuePlayer()
    private var standbyPlayer = AVQueuePlayer()
    private let equalizerBox = EqualizerStateBox()
    private var current: Entry? {
        didSet {
            DownloadCenter.shared.setCurrentlyPlaying(url: current?.track.url)
        }
    }
    private var upcoming: [Entry] = []
    /// Playback was started natively (e.g. CarPlay) and owns its queue without the WebView.
    private(set) var nativeQueueOwned = false
    /// Tracks preceding `current` when `nativeQueueOwned` is true, enabling native Previous.
    private var nativeHistory: [Track] = []
    /// The URLs that started playing since the last load, in order; the last one is current.
    private var trail: [String] = []
    private var loadId = 0
    private var seq = 0
    private var wantsPlay = false
    enum SleepTimerMode: Equatable {
        case off
        case endOfTrack
        case duration
    }

    private var rate: Float = 1
    private var userVolume: Float = 1
    private var repeatMode: String = "off"
    private(set) var sleepTimerMode: SleepTimerMode = .off
    private var sleepTimerWorkItem: DispatchWorkItem?

    private var crossfadeSeconds: Double = 0
    private var preserveAlbumGapless: Bool = true
    private var activeFade: ActiveFade?
    private var preparedFade: PreparedFade?
    /// The queued entry a fade is being prepared for, while its cookies are fetched.
    private var fadePreparationSource: Entry?
    private var fadeTimer: Timer?
    private var tickCount = 0
    /// The item the page asked for, so its arrival is not taken for the queue moving by itself.
    private var expectedItem: AVPlayerItem?
    /// The last item played to its end with nothing after it.
    private var endedAtTail = false
    private var interrupted = false
    /// A load is waiting for the web view's cookies: the queue player still holds the track
    /// before it, which must not be reported, or steered, as the one that was asked for.
    private var loadPending = false
    private var pendingPosition: Double = 0

    private var cookies: [HTTPCookie] = []
    private var cookiesFetchedAt = Date.distantPast
    private var cookieWaiters: [([HTTPCookie]) -> Void] = []

    private var observations: [NSKeyValueObservation] = []
    private var timeObserver: Any?
    private var backgroundTask: UIBackgroundTaskIdentifier = .invalid

    private var nextEnabledByPage = false
    private var previousEnabledByPage = false
    private var remoteId = 0
    /// Commands the page has not picked up yet, each with what to do once it is dealt with.
    private var pendingRemotes: [Int: () -> Void] = [:]

    private(set) var artwork: (url: URL, image: MPMediaItemArtwork, picture: UIImage)?
    private let widgets: WidgetPublisher
    private let skips: SkipOutboxCoordinator
    private let localArtLookup: (URL) -> URL?
    private let decodeImage: (URL) -> UIImage?
    private let artworkQueue = DispatchQueue(
        label: "com.musichoarder.artwork.decode",
        qos: .utility,
        attributes: .concurrent
    )
    private var artworkGeneration = 0
    private var artworkTask: URLSessionDataTask?
    /// The lock-screen handlers added here, so `shutdown()` can take them off again.
    private var remoteTargets: [(MPRemoteCommand, Any)] = []

    override convenience init() {
        self.init(
            widgets: .shared,
            skips: .shared,
            localArtLookup: { DownloadCenter.shared.localArt(for: $0) },
            decodeImage: { UIImage(contentsOfFile: $0.path) }
        )
    }

    init(
        widgets: WidgetPublisher,
        skips: SkipOutboxCoordinator = .shared,
        localArtLookup: @escaping (URL) -> URL? = { DownloadCenter.shared.localArt(for: $0) },
        decodeImage: @escaping (URL) -> UIImage? = { UIImage(contentsOfFile: $0.path) }
    ) {
        self.widgets = widgets
        self.skips = skips
        self.localArtLookup = localArtLookup
        self.decodeImage = decodeImage
        super.init()
        player.automaticallyWaitsToMinimizeStalling = true
        standbyPlayer.automaticallyWaitsToMinimizeStalling = true
        attachActivePlayerObservers()

        let center = NotificationCenter.default
        center.addObserver(self, selector: #selector(itemDidPlayToEnd(_:)),
                           name: .AVPlayerItemDidPlayToEndTime, object: nil)
        center.addObserver(self, selector: #selector(itemFailedToPlayToEnd(_:)),
                           name: .AVPlayerItemFailedToPlayToEndTime, object: nil)
        center.addObserver(self, selector: #selector(sessionInterrupted(_:)),
                           name: AVAudioSession.interruptionNotification, object: nil)
        center.addObserver(self, selector: #selector(routeChanged(_:)),
                           name: AVAudioSession.routeChangeNotification, object: nil)
        center.addObserver(self, selector: #selector(downloadsChanged),
                           name: DownloadCenter.filesChanged, object: nil)

        configureSession()
        registerRemoteCommands()
    }

    deinit {
        fadeTimer?.invalidate()
        detachActivePlayerObservers()
        NotificationCenter.default.removeObserver(self)
    }

    /// Stop for good: the app is about to build its web view again (another server was chosen),
    /// and that web view's plugin brings an engine of its own. The lock-screen handlers live on
    /// the shared command center, so they are taken off here; left on, every press would reach
    /// two engines.
    func shutdown() {
        stop()
        for (command, target) in remoteTargets { command.removeTarget(target) }
        remoteTargets = []
        detachActivePlayerObservers()
        NotificationCenter.default.removeObserver(self)
        delegate = nil
    }

    // MARK: - Native queue ownership (CarPlay)

    /// Loads a full track list natively (e.g. from CarPlay) so playback starts on a cold start
    /// without requiring the Capacitor WebView and handles transport commands natively.
    func loadNativeQueue(_ tracks: [Track], startIndex: Int = 0, autoplay: Bool = true) {
        guard !tracks.isEmpty else { return }
        let safeIndex = max(0, min(startIndex, tracks.count - 1))
        let nextLoadId = loadId + 1
        let selected = tracks[safeIndex]
        let remaining = safeIndex + 1 < tracks.count ? Array(tracks[(safeIndex + 1)...]) : []
        let history = safeIndex > 0 ? Array(tracks[..<safeIndex]) : []
        load(selected, position: 0, autoplay: autoplay, loadId: nextLoadId, seq: seq + 1)
        nativeQueueOwned = true
        nativeHistory = history
        if !remaining.isEmpty {
            setUpcoming(remaining, loadId: nextLoadId, after: nil)
        }
        refreshRemoteCommands()
    }

    // MARK: - What the page asks for

    /// Replace whatever is loaded with `track`, at `position`, playing or not.
    func load(_ track: Track, position: Double, autoplay: Bool, loadId: Int, seq: Int) {
        cancelCrossfade()
        dropPreparedFade()
        nativeQueueOwned = false
        nativeHistory = []
        self.loadId = loadId
        self.seq = seq
        trail = [track.url.absoluteString]
        wantsPlay = autoplay
        endedAtTail = false

        // The track asked for is the one already waiting behind the current one (Next, or a song's
        // end the page saw first): step onto it, buffered as it is, instead of loading it again.
        if position < 0.01, let next = upcoming.first, !next.failed, next.track.url == track.url,
           !hasMoved(next) {
            let items = player.items()
            // Already there when the song before it ended a moment ago, one behind otherwise.
            let arrived = items.first === next.item
            if arrived || items.dropFirst().first === next.item {
                loadPending = false // an earlier load still waiting for cookies is superseded
                upcoming.removeFirst()
                if let old = current { forget(old) }
                next.track = track
                next.gainBox.gain = track.gain
                current = next
                expectedItem = next.item
                if !arrived { player.advanceToNextItem() }
                if autoplay { startPlayback() } else { player.pause() }
                trackChanged()
                return
            }
        }

        loadPending = true
        pendingPosition = position
        player.pause() // a new source silences the old one at once, as it does on an audio element
        withCookies { [weak self] cookies in
            guard let self, self.loadId == loadId else { return }
            self.loadPending = false
            self.replaceQueue(with: track, position: self.pendingPosition, cookies: cookies)
            if self.wantsPlay { self.startPlayback() } else { self.player.pause() }
            self.trackChanged()
        }
    }

    /// The tracks that follow the current one, in order. Sent again whenever the queue changes.
    /// `index` is the place in `trail` of the track the page takes to be current: a list made for
    /// a track the queue has since moved on from is dropped, and the page sends the right one once
    /// it has caught up.
    func setUpcoming(_ tracks: [Track], loadId: Int, after index: Int?) {
        guard loadId == self.loadId else { return }
        withCookies { [weak self] cookies in
            guard let self, self.loadId == loadId, let current = self.current else { return }
            if let index, index != self.trail.count - 1 { return }
            let wanted = Array(tracks.prefix(Self.maxUpcoming))

            // Keep what already matches: the next item is usually buffered by now.
            var keep = 0
            while keep < wanted.count, keep < self.upcoming.count,
                  self.upcoming[keep].track.url == wanted[keep].url, !self.upcoming[keep].failed,
                  !self.hasMoved(self.upcoming[keep]) {
                self.upcoming[keep].track = wanted[keep]
                self.upcoming[keep].gainBox.gain = wanted[keep].gain
                keep += 1
            }
            // Tracks only added at the end leave a running fade alone: the page tops the list up
            // on every change of track.
            if keep < self.upcoming.count {
                self.cancelCrossfade()
            }
            for entry in self.upcoming[keep...] {
                self.player.remove(entry.item)
                self.forget(entry)
            }
            self.upcoming.removeSubrange(keep...)

            var last = self.upcoming.last?.item ?? current.item
            // After the tail ended the queue player holds nothing to insert behind.
            guard self.player.items().contains(last) else { return }
            for track in wanted[keep...] {
                let entry = self.makeEntry(track, cookies: cookies)
                guard self.player.canInsert(entry.item, after: last) else { break }
                self.player.insert(entry.item, after: last)
                self.upcoming.append(entry)
                last = entry.item
            }
            self.refreshRemoteCommands()
        }
    }

    func play(seq: Int) {
        self.seq = seq
        wantsPlay = true
        guard !loadPending, let current else { return }
        if player.currentItem == nil {
            // Played out, or failed: the queue player dropped it, so it is loaded again.
            reloadCurrent(current.track, position: 0)
            return
        }
        if endedAtTail {
            // The sleep timer held a finished song here: Play starts it over.
            endedAtTail = false
            player.seek(to: .zero, toleranceBefore: .zero, toleranceAfter: .zero)
        }
        startPlayback()
        emitState()
    }

    func pause(seq: Int) {
        cancelCrossfade()
        self.seq = seq
        wantsPlay = false
        guard !loadPending else { return }
        player.pause()
        emitState()
        updateNowPlaying()
    }

    func seek(to time: Double, seq: Int) {
        cancelCrossfade()
        self.seq = seq
        if loadPending {
            pendingPosition = max(0, time)
            return
        }
        guard let current else { return }
        if player.currentItem == nil {
            reloadCurrent(current.track, position: time)
            return
        }
        endedAtTail = false
        player.seek(to: CMTime(seconds: max(0, time), preferredTimescale: 1000),
                    toleranceBefore: .zero, toleranceAfter: .zero) { [weak self] _ in
            DispatchQueue.main.async {
                self?.emitState()
                self?.updateNowPlaying()
            }
        }
    }

    /// New words (or updated ReplayGain scaling) for the track that is loaded.
    func setMetadata(_ track: Track, loadId: Int) {
        guard loadId == self.loadId, let current, current.track.url == track.url else { return }
        current.track = track
        current.gainBox.gain = track.gain
        if !current.audioMixAttached, current.item.status == .readyToPlay,
           let mix = ReplayGainTap.makeAudioMix(
               for: current.item,
               gainBox: current.gainBox,
               equalizerBox: equalizerBox
           ) {
            current.item.audioMix = mix
            current.audioMixAttached = true
        }
        loadArtwork()
        updateNowPlaying()
    }

    func setEqualizer(enabled: Bool, bands: [Float]) {
        equalizerBox.update(enabled: enabled, bands: bands)
    }

    func setRate(_ value: Float) {
        rate = value
        player.defaultRate = value
        if player.timeControlStatus != .paused { player.rate = value }
        if let fade = activeFade {
            fade.outgoingPlayer.defaultRate = value
            if fade.outgoingPlayer.timeControlStatus != .paused { fade.outgoingPlayer.rate = value }
        }
        updateNowPlaying()
    }

    func setVolume(_ value: Float) {
        userVolume = value.isFinite ? max(0, min(1, value)) : 1
        if let fade = activeFade {
            let elapsed = max(0, Date().timeIntervalSince(fade.startedAt))
            let progress = min(1, elapsed / fade.duration)
            let gains = Self.equalPowerGains(progress: progress)
            fade.outgoingPlayer.volume = userVolume * gains.outgoing
            player.volume = userVolume * gains.incoming
        } else {
            player.volume = userVolume
        }
    }

    func stop() {
        cancelCrossfade()
        dropPreparedFade()
        loadId += 1
        loadPending = false
        wantsPlay = false
        clearSleepTimer()
        player.pause()
        player.removeAllItems()
        standbyPlayer.pause()
        standbyPlayer.removeAllItems()
        if let current { forget(current) }
        upcoming.forEach(forget)
        current = nil
        upcoming = []
        trail = []
        nativeQueueOwned = false
        nativeHistory = []
        endedAtTail = false
        artworkGeneration += 1
        artworkTask?.cancel()
        artworkTask = nil
        artwork = nil
        endBackgroundTask()
        MPNowPlayingInfoCenter.default().nowPlayingInfo = nil
        refreshRemoteCommands()
        // The widget keeps the last track, and its Play opens the app: nothing is loaded here.
        widgets.demote()
    }

    /// Which of Next and Previous the page can carry out (a station can supply a next track that
    /// is not in the queue yet).
    func setCommands(next: Bool, previous: Bool) {
        nextEnabledByPage = next
        previousEnabledByPage = previous
        refreshRemoteCommands()
    }

    /// How the queue player handles the end of the current item (`one` loops it in place).
    func setRepeatMode(_ mode: String) {
        let normalized = (mode == "all" || mode == "one") ? mode : "off"
        guard repeatMode != normalized else { return }
        repeatMode = normalized
        if normalized == "one" { cancelCrossfade() }
        updateActionAtItemEnd()
    }

    /// Schedule or clear a background sleep timer (`duration`, `end_of_track`, or `off`).
    func setSleepTimer(mode: String, endsAtMs: Double? = nil) {
        clearSleepTimer()
        if mode == "end_of_track" {
            sleepTimerMode = .endOfTrack
            updateActionAtItemEnd()
            return
        }
        guard mode == "duration", let endsAtMs, endsAtMs.isFinite else { return }
        let delay = (endsAtMs / 1000.0) - Date().timeIntervalSince1970
        if delay <= 0 {
            pauseForSleepTimer()
            return
        }
        sleepTimerMode = .duration
        let workItem = DispatchWorkItem { [weak self] in
            guard let self else { return }
            self.sleepTimerWorkItem = nil
            self.sleepTimerMode = .off
            self.updateActionAtItemEnd()
            self.pauseForSleepTimer()
        }
        sleepTimerWorkItem = workItem
        DispatchQueue.main.asyncAfter(wallDeadline: .now() + delay, execute: workItem)
    }

    func clearSleepTimer() {
        sleepTimerWorkItem?.cancel()
        sleepTimerWorkItem = nil
        if sleepTimerMode != .off {
            sleepTimerMode = .off
            updateActionAtItemEnd()
        }
    }

    private func updateActionAtItemEnd() {
        player.actionAtItemEnd = (repeatMode == "one" || sleepTimerMode == .endOfTrack) ? .none : .advance
    }

    /// The sleep timer's track played out. Reported as the end of the queue, which is what the page
    /// takes for a song's end: it clears its own timer there and stays on this song.
    private func finishAtEndOfTrack() {
        cancelCrossfade()
        wantsPlay = false
        endedAtTail = true
        player.pause() // before the timer goes: without it the queue may move on again
        clearSleepTimer()
        emit("ended", ["loadId": loadId, "index": max(0, trail.count - 1)])
        emitState()
        updateNowPlaying()
    }

    private func pauseForSleepTimer() {
        cancelCrossfade()
        wantsPlay = false
        guard !loadPending else { return }
        player.pause()
        emitState()
        updateNowPlaying()
    }

    /// Crossfade overlap and album-gapless preferences forwarded from the web settings store.
    func setTransitionSettings(crossfadeSeconds: Double, preserveAlbumGapless: Bool) {
        self.crossfadeSeconds = crossfadeSeconds
        self.preserveAlbumGapless = preserveAlbumGapless
        if !(crossfadeSeconds > 0) {
            cancelCrossfade()
        }
    }

    static func effectiveCrossfadeSeconds(
        crossfadeSeconds: Double,
        preserveAlbumGapless: Bool,
        repeatMode: String,
        currentAlbum: String,
        nextAlbum: String,
        currentDuration: Double,
        nextDuration: Double
    ) -> Double {
        let configured = crossfadeSeconds.isFinite && crossfadeSeconds > 0
            ? min(12, max(0, crossfadeSeconds))
            : 0
        guard configured > 0 else { return 0 }
        guard repeatMode != "one" else { return 0 }
        if preserveAlbumGapless {
            let a = currentAlbum.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            let b = nextAlbum.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            if !a.isEmpty, a == b { return 0 }
        }
        let minDuration = configured * 2
        if currentDuration.isFinite, currentDuration > 0, currentDuration < minDuration { return 0 }
        if nextDuration.isFinite, nextDuration > 0, nextDuration < minDuration { return 0 }
        return configured
    }

    static func equalPowerGains(progress: Double) -> (outgoing: Float, incoming: Float) {
        let t = progress.isFinite ? max(0, min(1, progress)) : 1
        let angle = t * Double.pi * 0.5
        return (outgoing: Float(cos(angle)), incoming: Float(sin(angle)))
    }

    /// The page picked a lock-screen command up, so it is not carried out here as well. False
    /// when it already has been: the page was too slow, and must leave it at that.
    func acknowledgeRemote(_ id: Int) -> Bool {
        guard let dealtWith = pendingRemotes.removeValue(forKey: id) else { return false }
        dealtWith()
        return true
    }

    func state() -> [String: Any] {
        statePayload(includeTrail: true, includeUpcoming: true)
    }

    func statePayload(includeTrail: Bool, includeUpcoming: Bool) -> [String: Any] {
        let item = player.currentItem
        let duration = item?.duration.seconds ?? .nan
        let position = player.currentTime().seconds
        // "paused" is someone's doing (Pause, a call, headphones coming out). Anything else that
        // keeps a wanted song silent is "waiting", which the page's stall watchdog acts on.
        let status: String
        if item == nil || !wantsPlay || interrupted {
            status = "paused"
        } else {
            status = player.timeControlStatus == .playing ? "playing" : "waiting"
        }
        var payload: [String: Any] = [
            "loadId": loadPending ? -1 : loadId,
            "seq": seq,
            "index": max(0, trail.count - 1),
            "status": status,
            "position": position.isFinite ? max(0, position) : 0,
            "duration": duration.isFinite && duration > 0 ? duration : 0,
            "ended": endedAtTail,
            // The sleep timer stopped here with songs still to come, so nothing may start them.
            "held": endedAtTail && !upcoming.isEmpty
        ]
        if includeTrail {
            payload["trail"] = trail
        }
        if includeUpcoming {
            payload["upcoming"] = upcoming.map(\.track.url.absoluteString)
        }
        return payload
    }

    // MARK: - Dual-player crossfade

    private func attachActivePlayerObservers() {
        detachActivePlayerObservers()
        let active = player
        observations.append(active.observe(\.timeControlStatus) { [weak self, weak active] _, _ in
            DispatchQueue.main.async {
                guard let self, let active, self.player === active else { return }
                self.playbackStatusChanged()
            }
        })
        observations.append(active.observe(\.currentItem) { [weak self, weak active] _, _ in
            DispatchQueue.main.async {
                guard let self, let active, self.player === active else { return }
                self.currentItemChanged()
            }
        })
        tickCount = 0
        timeObserver = active.addPeriodicTimeObserver(
            forInterval: CMTime(seconds: 0.25, preferredTimescale: 10), queue: .main
        ) { [weak self, weak active] _ in
            guard let self, let active, self.player === active else { return }
            self.maybeStartCrossfade()
            self.tickCount += 1
            if self.tickCount % 4 == 0 {
                self.emitState()
            }
        }
    }

    private func detachActivePlayerObservers() {
        observations.forEach { $0.invalidate() }
        observations = []
        if let timeObserver {
            player.removeTimeObserver(timeObserver)
            self.timeObserver = nil
        }
    }

    private func maybeStartCrossfade() {
        if let preparedFade, preparedFade.source !== upcoming.first || hasMoved(preparedFade.entry) {
            dropPreparedFade()
        }
        guard activeFade == nil,
              !loadPending,
              wantsPlay,
              !interrupted,
              crossfadeSeconds > 0,
              repeatMode != "one",
              sleepTimerMode != .endOfTrack, // the next song must not start
              player.timeControlStatus == .playing,
              let current,
              let next = upcoming.first,
              !Self.hasFailed(current),
              !Self.hasFailed(next),
              !hasMoved(next)
        else { return }

        let duration = current.item.duration.seconds
        let position = player.currentTime().seconds
        guard duration.isFinite, duration > 0, position.isFinite else { return }

        let nextDuration = next.item.duration.seconds
        let effective = Self.effectiveCrossfadeSeconds(
            crossfadeSeconds: crossfadeSeconds,
            preserveAlbumGapless: preserveAlbumGapless,
            repeatMode: repeatMode,
            currentAlbum: current.track.album,
            nextAlbum: next.track.album,
            currentDuration: duration,
            nextDuration: nextDuration
        )
        guard effective > 0 else { return }

        // In seconds of listening: a sped-up song reaches its end sooner.
        let remaining = (duration - position) / Double(rate > 0 ? rate : 1)
        guard remaining > 0, remaining <= effective + Self.fadePreparationLead else { return }
        prepareCrossfade(to: next)

        // Not buffered in time: the queue player moves on by itself, without a fade.
        guard remaining <= effective,
              let prepared = preparedFade, prepared.source === next,
              !Self.hasFailed(prepared.entry),
              prepared.entry.item.status == .readyToPlay
        else { return }
        startCrossfade(from: current, to: prepared, duration: min(effective, remaining))
    }

    /// Buffer the next track on the standby player shortly before the fade. It gets an item of its
    /// own: AVFoundation does not let an item that belonged to one player be put into another.
    private func prepareCrossfade(to next: Entry) {
        if let preparedFade, preparedFade.source === next { return }
        guard fadePreparationSource !== next else { return } // its cookies are on their way
        dropPreparedFade()
        fadePreparationSource = next
        withCookies { [weak self] cookies in
            guard let self, self.fadePreparationSource === next else { return }
            self.fadePreparationSource = nil
            guard self.activeFade == nil, self.upcoming.first === next else { return }
            let entry = self.makeEntry(next.track, cookies: cookies)
            self.standbyPlayer.pause()
            self.standbyPlayer.removeAllItems()
            self.standbyPlayer.volume = 0
            guard self.standbyPlayer.canInsert(entry.item, after: nil) else {
                self.forget(entry)
                return
            }
            self.standbyPlayer.insert(entry.item, after: nil)
            self.preparedFade = PreparedFade(source: next, entry: entry, cookies: cookies)
        }
    }

    private func dropPreparedFade() {
        fadePreparationSource = nil
        guard let prepared = preparedFade else { return }
        preparedFade = nil
        forget(prepared.entry)
        standbyPlayer.removeAllItems()
    }

    private func startCrossfade(from outgoing: Entry, to prepared: PreparedFade, duration: Double) {
        let outgoingPlayer = player
        let incomingPlayer = standbyPlayer
        let incoming = prepared.entry
        preparedFade = nil

        // The queued entry may have been given newer words or gain since this one was made.
        incoming.track = prepared.source.track
        incoming.gainBox.gain = prepared.source.track.gain

        let following = upcoming.dropFirst().map(\.track)
        // The outgoing player keeps only the track that fades out.
        for entry in upcoming {
            outgoingPlayer.remove(entry.item)
            forget(entry)
        }

        incomingPlayer.automaticallyWaitsToMinimizeStalling = true
        incomingPlayer.defaultRate = rate
        incomingPlayer.actionAtItemEnd = .advance
        var last = incoming.item
        var queued: [Entry] = []
        for track in following {
            let entry = makeEntry(track, cookies: prepared.cookies)
            guard incomingPlayer.canInsert(entry.item, after: last) else {
                forget(entry)
                break
            }
            incomingPlayer.insert(entry.item, after: last)
            queued.append(entry)
            last = entry.item
        }

        detachActivePlayerObservers()
        player = incomingPlayer
        standbyPlayer = outgoingPlayer
        attachActivePlayerObservers()

        upcoming = queued
        current = incoming
        // Already in the player before it was observed, so no arrival is left to wait for.
        expectedItem = nil
        trail.append(incoming.track.url.absoluteString)

        let fade = ActiveFade(
            outgoingPlayer: outgoingPlayer,
            outgoingEntry: outgoing,
            startedAt: Date(),
            duration: duration
        )
        activeFade = fade
        outgoingPlayer.volume = userVolume
        incomingPlayer.volume = 0

        startPlayback()
        trackChanged()

        fadeTimer?.invalidate()
        fadeTimer = Timer.scheduledTimer(withTimeInterval: 0.05, repeats: true) { [weak self] _ in
            self?.stepCrossfade()
        }
    }

    private func stepCrossfade() {
        guard let fade = activeFade else {
            fadeTimer?.invalidate()
            fadeTimer = nil
            return
        }
        let elapsed = max(0, Date().timeIntervalSince(fade.startedAt))
        let progress = min(1, elapsed / fade.duration)
        let gains = Self.equalPowerGains(progress: progress)
        fade.outgoingPlayer.volume = userVolume * gains.outgoing
        player.volume = userVolume * gains.incoming
        if progress >= 1 {
            cancelCrossfade()
        }
    }

    private func cancelCrossfade() {
        fadeTimer?.invalidate()
        fadeTimer = nil
        guard let fade = activeFade else { return }
        activeFade = nil
        fade.outgoingPlayer.pause()
        fade.outgoingPlayer.removeAllItems()
        fade.outgoingPlayer.volume = userVolume
        forget(fade.outgoingEntry)
        player.volume = userVolume
    }

    // MARK: - The queue

    private func replaceQueue(with track: Track, position: Double, cookies: [HTTPCookie]) {
        if let old = current { forget(old) }
        upcoming.forEach(forget)
        upcoming = []
        let entry = makeEntry(track, cookies: cookies)
        current = entry
        expectedItem = entry.item
        player.removeAllItems()
        player.insert(entry.item, after: nil)
        if position > 0 {
            entry.item.seek(to: CMTime(seconds: position, preferredTimescale: 1000),
                            toleranceBefore: .zero, toleranceAfter: .zero, completionHandler: nil)
        }
    }

    /// Put the current track back on the queue player without it counting as a new load.
    private func reloadCurrent(_ track: Track, position: Double) {
        let loadId = self.loadId
        endedAtTail = false
        withCookies { [weak self] cookies in
            guard let self, self.loadId == loadId else { return }
            self.replaceQueue(with: track, position: position, cookies: cookies)
            if self.wantsPlay { self.startPlayback() } else { self.player.pause() }
            self.trackChanged()
        }
    }

    private func makeEntry(_ track: Track, cookies: [HTTPCookie]) -> Entry {
        // A downloaded track plays from the device, and keeps its stream's address as its name:
        // the page never has to know which of the two it hears.
        let file = DownloadCenter.shared.localAudio(for: track.url)
        let asset = file.map { AVURLAsset(url: $0) }
            ?? AVURLAsset(url: track.url, options: [
                AVURLAssetHTTPCookiesKey: Self.cookies(cookies, for: track.url)
            ])
        let item = AVPlayerItem(asset: asset)
        item.audioTimePitchAlgorithm = .timeDomain // a slowed song keeps its pitch
        let entry = Entry(track: track, item: item, isLocal: file != nil)
        entry.statusObservation = item.observe(\.status) { [weak self, weak entry] item, _ in
            DispatchQueue.main.async {
                guard let self, let entry else { return }
                if item.status == .failed {
                    self.entryFailed(entry, error: item.error)
                } else if item.status == .readyToPlay {
                    if !entry.audioMixAttached,
                       let mix = ReplayGainTap.makeAudioMix(
                           for: item,
                           gainBox: entry.gainBox,
                           equalizerBox: self.equalizerBox
                       ) {
                        item.audioMix = mix
                        entry.audioMixAttached = true
                    }
                    if entry === self.current {
                        self.emitState() // the duration is known now
                        self.updateNowPlaying()
                    }
                }
            }
        }
        return entry
    }

    /// Whether the track's download arrived, or was removed, since its item was made. One that still
    /// streams would fail the moment the connection goes, with its file right here.
    private func hasMoved(_ entry: Entry) -> Bool {
        entry.isLocal != (DownloadCenter.shared.localAudio(for: entry.track.url) != nil)
    }

    @objc private func downloadsChanged() {
        guard !loadPending, upcoming.contains(where: hasMoved) else { return }
        setUpcoming(upcoming.map(\.track), loadId: loadId, after: trail.count - 1)
    }

    private func forget(_ entry: Entry) {
        entry.statusObservation?.invalidate()
        entry.statusObservation = nil
    }

    private func startPlayback() {
        // iOS does not promise an end to every interruption: playing again is the end of one.
        interrupted = false
        endBackgroundTask()
        activateSession()
        player.play()
        if rate != 1 { player.rate = rate }
    }

    @objc private func itemDidPlayToEnd(_ notification: Notification) {
        guard let item = notification.object as? AVPlayerItem else { return }
        DispatchQueue.main.async {
            guard let current = self.current,
                  current.item === item,
                  !Self.hasFailed(current)
            else { return }
            if self.sleepTimerMode == .endOfTrack {
                self.finishAtEndOfTrack()
                return
            }
            guard self.repeatMode == "one" else { return }
            item.seek(to: .zero, toleranceBefore: .zero, toleranceAfter: .zero) { [weak self] finished in
                guard finished else { return }
                DispatchQueue.main.async {
                    guard let self, self.repeatMode == "one",
                          self.current?.item === item, self.wantsPlay
                    else { return }
                    self.startPlayback()
                    self.emitState()
                    self.updateNowPlaying()
                }
            }
        }
    }

    @objc private func itemFailedToPlayToEnd(_ notification: Notification) {
        guard let item = notification.object as? AVPlayerItem else { return }
        let error = notification.userInfo?[AVPlayerItemFailedToPlayToEndTimeErrorKey] as? Error
        DispatchQueue.main.async {
            guard let current = self.current, current.item === item else { return }
            self.entryFailed(current, error: error)
        }
    }

    private func currentItemChanged() {
        guard !loadPending else { return } // the queue is about to be replaced
        let item = player.currentItem
        if let item, item === expectedItem {
            expectedItem = nil
            return
        }
        guard let previous = current, previous.item !== item else { return }

        if let item, let next = upcoming.first, next.item === item {
            guard !Self.hasFailed(previous) else {
                // The queue moved on from a track that failed. Stop here and let the page decide
                // between a reload and a skip.
                player.pause()
                entryFailed(previous, error: previous.item.error)
                return
            }
            upcoming.removeFirst()
            forget(previous)
            current = next
            endedAtTail = false
            trail.append(next.track.url.absoluteString)
            if sleepTimerMode == .endOfTrack {
                clearSleepTimer()
                wantsPlay = false
                player.pause()
            }
            trackChanged()
            return
        }

        if item == nil, !Self.hasFailed(previous), !endedAtTail {
            if sleepTimerMode == .endOfTrack {
                finishAtEndOfTrack()
                return
            }
            // Nothing follows in the queue. The page supplies what does (a station's next batch),
            // and it gets a moment in the background to do so.
            endedAtTail = true
            beginBackgroundTask()
            emit("ended", ["loadId": loadId, "index": max(0, trail.count - 1)])
            emitState()
        }
    }

    private static func hasFailed(_ entry: Entry) -> Bool {
        entry.failed || entry.item.status == .failed || entry.item.error != nil
    }

    private func entryFailed(_ entry: Entry, error: Error?) {
        guard !entry.failed else { return }
        entry.failed = true

        if entry === current {
            // Nothing may play on past a failed track before the page has had its say.
            for next in upcoming {
                player.remove(next.item)
                forget(next)
            }
            upcoming = []
            let nsError = error as NSError?
            emit("error", [
                "loadId": loadId,
                "index": max(0, trail.count - 1),
                "url": entry.track.url.absoluteString,
                "message": nsError?.localizedDescription ?? "Playback failed.",
                "kind": Self.isFormatError(nsError) ? "format" : "network"
            ])
            refreshRemoteCommands()
            return
        }

        // A track that failed while it waited its turn: drop it and everything behind it. The
        // song before it then ends at the tail, and the page loads this one itself and hears why.
        if let index = upcoming.firstIndex(where: { $0 === entry }) {
            for stale in upcoming[index...] {
                player.remove(stale.item)
                forget(stale)
            }
            upcoming.removeSubrange(index...)
            refreshRemoteCommands()
        }
    }

    /// A file AVFoundation could not make sense of, as opposed to one it could not fetch.
    private static func isFormatError(_ error: NSError?) -> Bool {
        guard let error else { return false }
        if error.domain == AVFoundationErrorDomain {
            let codes: [AVError.Code] = [
                .fileFormatNotRecognized, .fileFailedToParse, .failedToParse, .decoderNotFound,
                .decodeFailed, .undecodableMediaData, .formatUnsupported
            ]
            return codes.contains { $0.rawValue == error.code }
        }
        if let underlying = error.userInfo[NSUnderlyingErrorKey] as? NSError {
            return isFormatError(underlying)
        }
        return false
    }

    // MARK: - Reporting

    private func emit(_ event: String, _ data: [String: Any]) {
        delegate?.audioEngine(self, didEmit: event, data: data)
    }

    func emitState(includeTrail: Bool = false) {
        guard current != nil, !loadPending else { return }
        emit("state", statePayload(includeTrail: includeTrail, includeUpcoming: false))
    }

    private func playbackStatusChanged() {
        emitState()
        updateNowPlaying()
    }

    private func trackChanged() {
        refreshRemoteCommands()
        loadArtwork()
        updateNowPlaying()
        emitState(includeTrail: true)
    }

    // MARK: - Cookies

    private func withCookies(_ body: @escaping ([HTTPCookie]) -> Void) {
        if cookieWaiters.isEmpty, Date().timeIntervalSince(cookiesFetchedAt) < Self.cookieLifetime {
            body(cookies)
            return
        }
        cookieWaiters.append(body)
        guard cookieWaiters.count == 1 else { return } // a fetch is on its way
        guard let delegate else {
            // Cold start (e.g. CarPlay before the WebView has loaded): read the synced session
            // cookies directly from WKWebsiteDataStore.default().
            WKWebsiteDataStore.default().httpCookieStore.getAllCookies { [weak self] fetched in
                DispatchQueue.main.async {
                    guard let self else { return }
                    self.cookies = fetched
                    self.cookiesFetchedAt = Date()
                    self.flushCookieWaiters()
                }
            }
            return
        }
        delegate.audioEngineCookies(self) { [weak self] fetched in
            DispatchQueue.main.async {
                guard let self else { return }
                self.cookies = fetched
                self.cookiesFetchedAt = Date()
                self.flushCookieWaiters()
            }
        }
    }

    private func flushCookieWaiters() {
        let waiters = cookieWaiters
        cookieWaiters = []
        waiters.forEach { $0(cookies) }
    }

    /// The cookies a request to `url` would carry, and no others: a cover on someone else's CDN
    /// must never be sent the session.
    static func cookies(_ all: [HTTPCookie], for url: URL) -> [HTTPCookie] {
        guard let host = url.host?.lowercased() else { return [] }
        return all.filter { cookie in
            if cookie.isSecure, url.scheme?.lowercased() != "https" { return false }
            let domain = cookie.domain.lowercased()
            if domain.hasPrefix(".") {
                let bare = String(domain.dropFirst())
                return host == bare || host.hasSuffix(domain)
            }
            return host == domain
        }
    }

    // MARK: - The audio session

    private func configureSession() {
        try? AVAudioSession.sharedInstance().setCategory(.playback, mode: .default)
    }

    private func activateSession() {
        let session = AVAudioSession.sharedInstance()
        if session.category != .playback { configureSession() }
        try? session.setActive(true)
    }

    @objc private func sessionInterrupted(_ notification: Notification) {
        guard let raw = notification.userInfo?[AVAudioSessionInterruptionTypeKey] as? UInt,
              let type = AVAudioSession.InterruptionType(rawValue: raw) else { return }
        DispatchQueue.main.async {
            switch type {
            case .began:
                self.cancelCrossfade()
                self.interrupted = true
                self.emitState()
            case .ended:
                guard self.interrupted else { return }
                self.interrupted = false
                let rawOptions = notification.userInfo?[AVAudioSessionInterruptionOptionKey] as? UInt
                let options = AVAudioSession.InterruptionOptions(rawValue: rawOptions ?? 0)
                if options.contains(.shouldResume), self.wantsPlay, self.player.currentItem != nil {
                    self.startPlayback()
                } else {
                    self.wantsPlay = false // iOS says to stay quiet: a pause, not a stall
                }
                self.emitState()
                self.updateNowPlaying()
            @unknown default:
                break
            }
        }
    }

    @objc private func routeChanged(_ notification: Notification) {
        guard let raw = notification.userInfo?[AVAudioSessionRouteChangeReasonKey] as? UInt,
              AVAudioSession.RouteChangeReason(rawValue: raw) == .oldDeviceUnavailable else { return }
        // Headphones came out: music must not carry on from the speaker.
        DispatchQueue.main.async {
            self.cancelCrossfade()
            self.wantsPlay = false
            self.player.pause()
            self.emitState()
            self.updateNowPlaying()
        }
    }

    private func beginBackgroundTask() {
        guard backgroundTask == .invalid else { return }
        backgroundTask = UIApplication.shared.beginBackgroundTask(withName: "next-track") { [weak self] in
            self?.endBackgroundTask()
        }
    }

    private func endBackgroundTask() {
        guard backgroundTask != .invalid else { return }
        UIApplication.shared.endBackgroundTask(backgroundTask)
        backgroundTask = .invalid
    }

    // MARK: - Lock screen, Control Center, headsets

    private func registerRemoteCommands() {
        let commands = MPRemoteCommandCenter.shared()
        func add(_ command: MPRemoteCommand, _ handler: @escaping (MPRemoteCommandEvent) -> MPRemoteCommandHandlerStatus) {
            remoteTargets.append((command, command.addTarget(handler: handler)))
        }
        add(commands.playCommand) { [weak self] _ in self?.remote("play") ?? .commandFailed }
        add(commands.pauseCommand) { [weak self] _ in self?.remote("pause") ?? .commandFailed }
        add(commands.togglePlayPauseCommand) { [weak self] _ in self?.remote("toggle") ?? .commandFailed }
        add(commands.nextTrackCommand) { [weak self] _ in self?.remote("next") ?? .commandFailed }
        add(commands.previousTrackCommand) { [weak self] _ in self?.remote("previous") ?? .commandFailed }
        add(commands.changePlaybackPositionCommand) { [weak self] event in
            guard let event = event as? MPChangePlaybackPositionCommandEvent else {
                return .commandFailed
            }
            return self?.remote("seek", time: event.positionTime) ?? .commandFailed
        }
        // Either the track pair or the seek pair shows, never both: keep the track pair.
        commands.skipForwardCommand.isEnabled = false
        commands.skipBackwardCommand.isEnabled = false
        refreshRemoteCommands()
    }

    private func refreshRemoteCommands() {
        let commands = MPRemoteCommandCenter.shared()
        let loaded = current != nil
        commands.playCommand.isEnabled = loaded
        commands.pauseCommand.isEnabled = loaded
        commands.togglePlayPauseCommand.isEnabled = loaded
        commands.changePlaybackPositionCommand.isEnabled = loaded
        commands.nextTrackCommand.isEnabled = loaded && (nextEnabledByPage || !upcoming.isEmpty)
        commands.previousTrackCommand.isEnabled = loaded && (previousEnabledByPage || nativeQueueOwned)
        // A widget's Next and Previous follow the same two facts.
        publishToWidgets()
    }

    /// Hand a command to the page, which knows what it means for the account's session; carry it
    /// out here only when the page does not answer (it is asleep). `dealtWith` runs once either
    /// has happened.
    @discardableResult
    private func remote(_ command: String, time: Double? = nil, fromWidget: Bool = false,
                        dealtWith: @escaping () -> Void = {}) -> MPRemoteCommandHandlerStatus {
        guard current != nil else { return .noActionableNowPlayingItem }
        // When playback is natively owned (CarPlay) or no WebView delegate is attached, execute
        // transport commands immediately instead of waiting for a WebView ack.
        if nativeQueueOwned || delegate == nil {
            carryOut(command, time: time, fromWidget: fromWidget)
            dealtWith()
            return .success
        }
        remoteId += 1
        let id = remoteId
        pendingRemotes[id] = dealtWith
        var data: [String: Any] = ["id": id, "command": command]
        if let time { data["time"] = time }
        if fromWidget { data["source"] = "widget" }
        emit("remote", data)
        DispatchQueue.main.asyncAfter(deadline: .now() + Self.remoteAckTimeout) { [weak self] in
            guard let self, let dealtWith = self.pendingRemotes.removeValue(forKey: id) else { return }
            self.carryOut(command, time: time, fromWidget: fromWidget)
            dealtWith()
        }
        return .success
    }

    private func carryOut(_ command: String, time: Double?, fromWidget: Bool) {
        switch command {
        case "play":
            play(seq: seq)
        case "pause":
            pause(seq: seq)
        case "toggle":
            if wantsPlay { pause(seq: seq) } else { play(seq: seq) }
        case "next":
            cancelCrossfade()
            guard !upcoming.isEmpty, player.items().count > 1, let playing = player.currentItem else { return }
            // `current` follows the player only once its KVO lands, so a second Next in the same
            // run of the main queue would still name the song before.
            let leaving = ([current].compactMap { $0 } + upcoming).first { $0.item === playing }?.track
            if let songId = leaving?.songId, let accountId = leaving?.accountId {
                skips.append(songId: songId, accountId: accountId,
                             position: player.currentTime().seconds,
                             source: fromWidget ? "widget" : "system")
            }
            if nativeQueueOwned, let leaving {
                nativeHistory.append(leaving)
            }
            player.advanceToNextItem()
            if wantsPlay { startPlayback() }
        case "previous":
            if nativeQueueOwned, player.currentTime().seconds <= 3.0, let previous = nativeHistory.popLast() {
                var queue = nativeHistory
                let prevIndex = queue.count
                queue.append(previous)
                if let currentTrack = current?.track {
                    queue.append(currentTrack)
                }
                queue.append(contentsOf: upcoming.map(\.track))
                loadNativeQueue(queue, startIndex: prevIndex, autoplay: wantsPlay)
            } else {
                seek(to: 0, seq: seq)
            }
        case "seek":
            if let time { seek(to: time, seq: seq) }
        default:
            break
        }
    }

    private func updateNowPlaying() {
        guard let current else { return }
        let track = current.track
        var info: [String: Any] = [
            MPMediaItemPropertyTitle: track.title,
            MPMediaItemPropertyArtist: track.artist,
            MPMediaItemPropertyAlbumTitle: track.album,
            MPNowPlayingInfoPropertyMediaType: MPNowPlayingInfoMediaType.audio.rawValue,
            MPNowPlayingInfoPropertyDefaultPlaybackRate: 1.0,
            MPNowPlayingInfoPropertyPlaybackRate:
                player.timeControlStatus == .playing ? Double(rate) : 0.0
        ]
        let position = player.currentTime().seconds
        if position.isFinite {
            info[MPNowPlayingInfoPropertyElapsedPlaybackTime] = max(0, position)
        }
        let duration = current.item.duration.seconds
        if duration.isFinite, duration > 0 {
            info[MPMediaItemPropertyPlaybackDuration] = duration
        }
        if let artwork, artwork.url == track.artworkUrl {
            info[MPMediaItemPropertyArtwork] = artwork.image
        }
        MPNowPlayingInfoCenter.default().nowPlayingInfo = info
        publishToWidgets()
    }

    // MARK: - Home Screen widgets

    /// Tell the widgets what the device is doing. Called on every change the lock screen hears
    /// of, and never on the position tick: a widget works the position out from when this was
    /// written. A snapshot that says what is already stored is skipped in memory with no disk I/O.
    private func publishToWidgets(completion: (() -> Void)? = nil) {
        guard let current, !loadPending, widgets.hasSharedContainer else {
            completion?()
            return
        }
        let track = current.track
        var art = track.artworkUrl.flatMap(WidgetPublisher.artFile(for:))
        if let file = art, !widgets.hasArt(file) {
            // A document never names a cover that is not there. This one follows when it is.
            art = nil
            if let artwork, artwork.url == track.artworkUrl {
                widgets.keep(artwork.picture, as: file) { [weak self] stored in
                    if stored { self?.publishToWidgets() }
                }
            }
        }
        let position = player.currentTime().seconds
        let duration = current.item.duration.seconds
        widgets.publish(.track(
            TrackInfo(title: track.title, artist: track.artist, album: track.album, art: art),
            .background(Transport(
                // "Waiting" counts as playing: music was asked for, so the button says Pause.
                playing: wantsPlay && !interrupted && player.currentItem != nil,
                position: position.isFinite ? max(0, position) : 0,
                duration: duration.isFinite && duration > 0 ? duration : 0,
                rate: Double(rate),
                asOf: Date(),
                canNext: nextEnabledByPage || !upcoming.isEmpty,
                canPrevious: previousEnabledByPage))),
            completion: completion)
    }

    /// A press on a Home Screen widget, which takes the lock screen's path: the page first, the
    /// device itself when the page does not answer. `done` hears whether the command took effect,
    /// and not before it has: iOS may suspend the app as soon as the widget's intent returns.
    func widgetCommand(_ command: WidgetCommand, done: @escaping (Bool) -> Void) {
        guard let entry = current, !loadPending else { return done(false) }
        let timeout = command == .play ? Self.widgetPlayTimeout : Self.widgetCommandTimeout
        remote(command.rawValue, fromWidget: true) { [weak self] in
            guard let self else { return done(false) }
            self.settle(command, from: entry, by: Date().addingTimeInterval(timeout), done: done)
        }
    }

    /// Wait for a command to show: the page answers a press before it acts on it, and a stream
    /// takes a moment to start.
    private func settle(_ command: WidgetCommand, from entry: Entry, by deadline: Date,
                        done: @escaping (Bool) -> Void) {
        let settled: Bool
        switch command {
        case .play:
            if let current, current.failed { return done(false) }
            settled = player.timeControlStatus == .playing
        case .pause:
            settled = !wantsPlay
        case .next:
            settled = current !== entry
        case .previous:
            settled = true
        }
        if settled {
            publishToWidgets {
                done(true)
            }
            return
        }
        if Date() >= deadline {
            // Only a Play that stayed silent is a failure the widget must show.
            return done(command != .play)
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.1) { [weak self] in
            guard let self else { return done(false) }
            self.settle(command, from: entry, by: deadline, done: done)
        }
    }

    private func loadArtwork() {
        artworkGeneration += 1
        artworkTask?.cancel()
        artworkTask = nil
        guard let url = current?.track.artworkUrl else {
            artwork = nil
            return
        }
        if artwork?.url == url {
            return
        }
        let generation = artworkGeneration
        if let localFile = localArtLookup(url) {
            let decode = decodeImage
            artworkQueue.async { [weak self] in
                guard let image = decode(localFile) else { return }
                DispatchQueue.main.async {
                    self?.showArtwork(image, url: url, generation: generation)
                }
            }
            return
        }
        withCookies { [weak self] cookies in
            guard let self,
                  self.artworkGeneration == generation,
                  self.current?.track.artworkUrl == url
            else { return }
            var request = URLRequest(url: url)
            request.httpShouldHandleCookies = false
            for (name, value) in HTTPCookie.requestHeaderFields(with: Self.cookies(cookies, for: url)) {
                request.setValue(value, forHTTPHeaderField: name)
            }
            let task = URLSession.shared.dataTask(with: request) { [weak self] data, _, _ in
                guard let data, let image = UIImage(data: data) else { return }
                DispatchQueue.main.async {
                    self?.showArtwork(image, url: url, generation: generation)
                }
            }
            self.artworkTask = task
            task.resume()
        }
    }

    private func showArtwork(_ image: UIImage, url: URL, generation: Int) {
        guard artworkGeneration == generation, current?.track.artworkUrl == url else { return }
        let art = MPMediaItemArtwork(boundsSize: image.size) { _ in image }
        artwork = (url, art, image)
        updateNowPlaying()
    }
}
