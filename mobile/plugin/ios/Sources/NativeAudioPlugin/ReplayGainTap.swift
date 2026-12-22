import AVFoundation
import Foundation
import MediaToolbox

/// Thread-safe mutable linear gain holder shared between the main thread (`AudioEngine`)
/// and AVFoundation's real-time audio rendering thread (`MTAudioProcessingTap`).
final class ReplayGainBox {
    private let lock = NSLock()
    private var _gain: Float

    init(gain: Float) {
        self._gain = Self.clamp(gain)
    }

    var gain: Float {
        get {
            lock.lock()
            let value = _gain
            lock.unlock()
            return value
        }
        set {
            let clamped = Self.clamp(newValue)
            lock.lock()
            _gain = clamped
            lock.unlock()
        }
    }

    private static func clamp(_ value: Float) -> Float {
        value.isFinite && value >= 0 ? min(value, 10) : 1
    }
}

/// Builds a per-item `AVAudioMix` backed by an `MTAudioProcessingTap` that scales float PCM
/// buffers by `gainBox.gain` (supporting both attenuation and boost with hard-clipping safety).
enum ReplayGainTap {
    static func makeAudioMix(for item: AVPlayerItem, gainBox: ReplayGainBox) -> AVAudioMix? {
        guard let audioTrack = item.tracks.compactMap(\.assetTrack).first(where: { $0.mediaType == .audio }) else {
            return nil
        }

        let clientInfo = Unmanaged.passRetained(gainBox).toOpaque()
        var callbacks = MTAudioProcessingTapCallbacks(
            version: kMTAudioProcessingTapCallbacksVersion_0,
            clientInfo: clientInfo,
            init: { _, clientInfo, tapStorageOut in
                tapStorageOut.pointee = clientInfo
            },
            finalize: { tap in
                let storage = MTAudioProcessingTapGetStorage(tap)
                Unmanaged<ReplayGainBox>.fromOpaque(storage).release()
            },
            prepare: nil,
            unprepare: nil,
            process: { tap, numberFrames, _, bufferListInOut, numberFramesOut, flagsOut in
                var sourceFrames: CMItemCount = 0
                let status = MTAudioProcessingTapGetSourceAudio(
                    tap, numberFrames, bufferListInOut, flagsOut, nil, &sourceFrames
                )
                numberFramesOut.pointee = sourceFrames
                guard status == noErr, sourceFrames > 0 else { return }

                let storage = MTAudioProcessingTapGetStorage(tap)
                let box = Unmanaged<ReplayGainBox>.fromOpaque(storage).takeUnretainedValue()
                let gain = box.gain
                if abs(gain - 1.0) < 0.0001 { return }

                let buffers = UnsafeMutableAudioBufferListPointer(bufferListInOut)
                for buffer in buffers {
                    guard let data = buffer.mData else { continue }
                    let sampleCount = Int(buffer.mDataByteSize) / MemoryLayout<Float>.size
                    let samples = data.bindMemory(to: Float.self, capacity: sampleCount)
                    for i in 0..<sampleCount {
                        let scaled = samples[i] * gain
                        samples[i] = max(-1.0, min(1.0, scaled))
                    }
                }
            }
        )

        var tapRef: Unmanaged<MTAudioProcessingTap>?
        let status = MTAudioProcessingTapCreate(
            kCFAllocatorDefault,
            &callbacks,
            kMTAudioProcessingTapCreationFlag_PostEffects,
            &tapRef
        )
        guard status == noErr, let tap = tapRef?.takeRetainedValue() else {
            Unmanaged<ReplayGainBox>.fromOpaque(clientInfo).release()
            return nil
        }

        let params = AVMutableAudioMixInputParameters(track: audioTrack)
        params.audioTapProcessor = tap
        let mix = AVMutableAudioMix()
        mix.inputParameters = [params]
        return mix
    }
}
