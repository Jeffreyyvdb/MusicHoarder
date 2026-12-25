import Foundation
import os

enum EqualizerFilterType {
    case lowShelf
    case peaking
    case highShelf
}

struct BiquadCoefficients: Equatable {
    var b0: Double
    var b1: Double
    var b2: Double
    var a1: Double
    var a2: Double

    static let unity = BiquadCoefficients(b0: 1, b1: 0, b2: 0, a1: 0, a2: 0)
}

typealias EqualizerBandTuple = (Float, Float, Float, Float, Float, Float, Float, Float, Float, Float)

struct EqualizerSnapshot {
    var version: UInt64
    var enabled: Bool
    var bands: EqualizerBandTuple
    var headroomLinear: Float
    var hasActiveBands: Bool

    static let flat = EqualizerSnapshot(
        version: 0,
        enabled: false,
        bands: (0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
        headroomLinear: 1,
        hasActiveBands: false
    )

    @inline(__always)
    func gain(at index: Int) -> Float {
        switch index {
        case 0: return bands.0
        case 1: return bands.1
        case 2: return bands.2
        case 3: return bands.3
        case 4: return bands.4
        case 5: return bands.5
        case 6: return bands.6
        case 7: return bands.7
        case 8: return bands.8
        case 9: return bands.9
        default: return 0
        }
    }
}

enum EqualizerDSP {
    static let bandCount = 10
    static let frequencies: [Double] = [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000]
    static let filterTypes: [EqualizerFilterType] = [
        .lowShelf,
        .peaking,
        .peaking,
        .peaking,
        .peaking,
        .peaking,
        .peaking,
        .peaking,
        .peaking,
        .highShelf
    ]
    static let peakingQ: Double = 2.0.squareRoot()
    static let minGainDb: Float = -12
    static let maxGainDb: Float = 12

    static func clampGain(_ value: Float) -> Float {
        guard value.isFinite else { return 0 }
        let snapped = (value * 2).rounded() / 2
        let clamped = max(minGainDb, min(maxGainDb, snapped))
        return clamped == 0 ? 0 : clamped
    }

    static func makeSnapshot(version: UInt64, enabled: Bool, bands: [Float]) -> EqualizerSnapshot {
        let b0 = bands.count > 0 ? clampGain(bands[0]) : 0
        let b1 = bands.count > 1 ? clampGain(bands[1]) : 0
        let b2 = bands.count > 2 ? clampGain(bands[2]) : 0
        let b3 = bands.count > 3 ? clampGain(bands[3]) : 0
        let b4 = bands.count > 4 ? clampGain(bands[4]) : 0
        let b5 = bands.count > 5 ? clampGain(bands[5]) : 0
        let b6 = bands.count > 6 ? clampGain(bands[6]) : 0
        let b7 = bands.count > 7 ? clampGain(bands[7]) : 0
        let b8 = bands.count > 8 ? clampGain(bands[8]) : 0
        let b9 = bands.count > 9 ? clampGain(bands[9]) : 0

        let tuple: EqualizerBandTuple = (b0, b1, b2, b3, b4, b5, b6, b7, b8, b9)
        let maxBoost = max(0, max(b0, max(b1, max(b2, max(b3, max(b4, max(b5, max(b6, max(b7, max(b8, b9))))))))))
        let hasActive =
            abs(b0) >= 0.01 || abs(b1) >= 0.01 || abs(b2) >= 0.01 || abs(b3) >= 0.01 ||
            abs(b4) >= 0.01 || abs(b5) >= 0.01 || abs(b6) >= 0.01 || abs(b7) >= 0.01 ||
            abs(b8) >= 0.01 || abs(b9) >= 0.01

        let headroom: Float = (enabled && maxBoost > 0) ? powf(10.0, -maxBoost / 20.0) : 1.0
        return EqualizerSnapshot(
            version: version,
            enabled: enabled,
            bands: tuple,
            headroomLinear: headroom,
            hasActiveBands: hasActive
        )
    }

    static func computeCoefficients(
        type: EqualizerFilterType,
        frequency: Double,
        sampleRate: Double,
        gainDb: Double,
        q: Double = peakingQ
    ) -> BiquadCoefficients {
        let clamped = Double(clampGain(Float(gainDb)))
        guard sampleRate.isFinite, sampleRate > 0,
              frequency.isFinite, frequency > 0,
              frequency < sampleRate * 0.5,
              abs(clamped) >= 0.01
        else {
            return .unity
        }

        let a = pow(10.0, clamped / 40.0)
        let w0 = (2.0 * Double.pi * frequency) / sampleRate
        let cosW0 = cos(w0)
        let sinW0 = sin(w0)

        let b0: Double
        let b1: Double
        let b2: Double
        let a0: Double
        let a1: Double
        let a2: Double

        switch type {
        case .peaking:
            let alpha = sinW0 / (2.0 * q)
            b0 = 1.0 + alpha * a
            b1 = -2.0 * cosW0
            b2 = 1.0 - alpha * a
            a0 = 1.0 + alpha / a
            a1 = -2.0 * cosW0
            a2 = 1.0 - alpha / a

        case .lowShelf:
            let alpha = sinW0 / 2.0.squareRoot()
            let twoSqrtAAlpha = 2.0 * a.squareRoot() * alpha
            b0 = a * ((a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha)
            b1 = 2.0 * a * ((a - 1.0) - (a + 1.0) * cosW0)
            b2 = a * ((a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha)
            a0 = (a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha
            a1 = -2.0 * ((a - 1.0) + (a + 1.0) * cosW0)
            a2 = (a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha

        case .highShelf:
            let alpha = sinW0 / 2.0.squareRoot()
            let twoSqrtAAlpha = 2.0 * a.squareRoot() * alpha
            b0 = a * ((a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha)
            b1 = -2.0 * a * ((a - 1.0) + (a + 1.0) * cosW0)
            b2 = a * ((a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha)
            a0 = (a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha
            a1 = 2.0 * ((a - 1.0) - (a + 1.0) * cosW0)
            a2 = (a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha
        }

        return BiquadCoefficients(
            b0: b0 / a0,
            b1: b1 / a0,
            b2: b2 / a0,
            a1: a1 / a0,
            a2: a2 / a0
        )
    }
}

/// Non-blocking equalizer state container shared between the main thread (`AudioEngine`)
/// and AVFoundation's real-time audio rendering thread (`MTAudioProcessingTap`).
final class EqualizerStateBox {
    private let lock: UnsafeMutablePointer<os_unfair_lock>
    private var state = EqualizerSnapshot.flat

    init() {
        self.lock = UnsafeMutablePointer<os_unfair_lock>.allocate(capacity: 1)
        self.lock.initialize(to: os_unfair_lock())
    }

    deinit {
        lock.deinitialize(count: 1)
        lock.deallocate()
    }

    func update(enabled: Bool, bands: [Float]) {
        os_unfair_lock_lock(lock)
        let nextVersion = state.version &+ 1
        state = EqualizerDSP.makeSnapshot(version: nextVersion, enabled: enabled, bands: bands)
        os_unfair_lock_unlock(lock)
    }

    /// Non-blocking read for the real-time audio render callback. If the main thread is mid-update,
    /// returns `false` without blocking so the audio thread keeps using its previous snapshot.
    @discardableResult
    func tryRead(into destination: inout EqualizerSnapshot) -> Bool {
        guard os_unfair_lock_trylock(lock) else { return false }
        destination = state
        os_unfair_lock_unlock(lock)
        return true
    }

    func snapshot() -> EqualizerSnapshot {
        os_unfair_lock_lock(lock)
        let copy = state
        os_unfair_lock_unlock(lock)
        return copy
    }
}

/// Real-time 10-band Transposed Direct Form II biquad processor with pre-allocated channel state.
/// Performs zero heap allocations inside `process(...)`.
final class EqualizerProcessor {
    private var sampleRate: Double = 44100
    private var channelCount: Int = 2
    private var appliedVersion: UInt64 = UInt64.max
    private var activeSnapshot = EqualizerSnapshot.flat
    private var coefficients: [BiquadCoefficients]
    private var bandActive: [Bool]
    private var z1: [Double]
    private var z2: [Double]

    init(sampleRate: Double = 44100, channels: Int = 2) {
        self.coefficients = Array(repeating: .unity, count: EqualizerDSP.bandCount)
        self.bandActive = Array(repeating: false, count: EqualizerDSP.bandCount)
        let safeChannels = max(1, channels)
        self.channelCount = safeChannels
        self.z1 = Array(repeating: 0, count: safeChannels * EqualizerDSP.bandCount)
        self.z2 = Array(repeating: 0, count: safeChannels * EqualizerDSP.bandCount)
        self.sampleRate = sampleRate.isFinite && sampleRate > 0 ? sampleRate : 44100
    }

    /// Called once in `MTAudioProcessingTap` `prepare` off the hot sample loop.
    func prepare(sampleRate: Double, channels: Int) {
        let safeRate = sampleRate.isFinite && sampleRate > 0 ? sampleRate : 44100
        let safeChannels = max(1, channels)
        self.sampleRate = safeRate
        if safeChannels != self.channelCount {
            self.channelCount = safeChannels
            self.z1 = Array(repeating: 0, count: safeChannels * EqualizerDSP.bandCount)
            self.z2 = Array(repeating: 0, count: safeChannels * EqualizerDSP.bandCount)
        } else {
            resetState()
        }
        appliedVersion = UInt64.max
    }

    func resetState() {
        for i in 0..<z1.count {
            z1[i] = 0
            z2[i] = 0
        }
    }

    /// Recomputes filter coefficients in-place when snapshot version changes (zero allocations).
    func syncSnapshot(_ snapshot: EqualizerSnapshot) {
        guard snapshot.version != appliedVersion else { return }
        let wasEnabled = activeSnapshot.enabled && activeSnapshot.hasActiveBands
        let nowEnabled = snapshot.enabled && snapshot.hasActiveBands
        activeSnapshot = snapshot
        appliedVersion = snapshot.version

        if !nowEnabled {
            if wasEnabled { resetState() }
            for i in 0..<EqualizerDSP.bandCount {
                coefficients[i] = .unity
                bandActive[i] = false
            }
            return
        }

        for i in 0..<EqualizerDSP.bandCount {
            let gainDb = Double(snapshot.gain(at: i))
            if abs(gainDb) >= 0.01 {
                coefficients[i] = EqualizerDSP.computeCoefficients(
                    type: EqualizerDSP.filterTypes[i],
                    frequency: EqualizerDSP.frequencies[i],
                    sampleRate: sampleRate,
                    gainDb: gainDb
                )
                bandActive[i] = true
            } else {
                coefficients[i] = .unity
                bandActive[i] = false
            }
        }
    }

    /// Processes float PCM samples in-place with EQ, headroom compensation, ReplayGain, and clamping.
    func process(
        samples: UnsafeMutablePointer<Float>,
        sampleCount: Int,
        channelsInBuffer: Int,
        channelOffset: Int,
        replayGain: Float
    ) {
        let eqActive = activeSnapshot.enabled && activeSnapshot.hasActiveBands
        let totalGain = replayGain * (eqActive ? activeSnapshot.headroomLinear : 1.0)
        if !eqActive && abs(totalGain - 1.0) < 0.0001 {
            return
        }

        if !eqActive {
            for i in 0..<sampleCount {
                let scaled = samples[i] * totalGain
                samples[i] = max(-1.0, min(1.0, scaled))
            }
            return
        }

        let safeBufChannels = max(1, channelsInBuffer)
        let maxTrackedChannel = max(1, channelCount)
        let gainDouble = Double(totalGain)

        for i in 0..<sampleCount {
            let channel = (channelOffset + (i % safeBufChannels)) % maxTrackedChannel
            let stateBase = channel * EqualizerDSP.bandCount
            var x = Double(samples[i])

            for band in 0..<EqualizerDSP.bandCount {
                if !bandActive[band] { continue }
                let c = coefficients[band]
                let idx = stateBase + band
                let y = c.b0 * x + z1[idx]
                z1[idx] = c.b1 * x - c.a1 * y + z2[idx]
                z2[idx] = c.b2 * x - c.a2 * y
                x = y
            }

            let out = Float(x * gainDouble)
            samples[i] = max(-1.0, min(1.0, out))
        }
    }
}
