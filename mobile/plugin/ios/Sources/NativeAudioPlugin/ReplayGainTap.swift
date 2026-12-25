import AVFoundation
import Foundation
import MediaToolbox
import os

/// Thread-safe mutable linear gain holder shared between the main thread (`AudioEngine`)
/// and AVFoundation's real-time audio rendering thread (`MTAudioProcessingTap`).
final class ReplayGainBox {
    private let lock: UnsafeMutablePointer<os_unfair_lock>
    private var _gain: Float

    init(gain: Float) {
        self.lock = UnsafeMutablePointer<os_unfair_lock>.allocate(capacity: 1)
        self.lock.initialize(to: os_unfair_lock())
        self._gain = Self.clamp(gain)
    }

    deinit {
        lock.deinitialize(count: 1)
        lock.deallocate()
    }

    var gain: Float {
        get {
            os_unfair_lock_lock(lock)
            let value = _gain
            os_unfair_lock_unlock(lock)
            return value
        }
        set {
            let clamped = Self.clamp(newValue)
            os_unfair_lock_lock(lock)
            _gain = clamped
            os_unfair_lock_unlock(lock)
        }
    }

    /// Non-blocking read for the real-time audio render callback.
    func tryRead(fallback: Float) -> Float {
        guard os_unfair_lock_trylock(lock) else { return fallback }
        let value = _gain
        os_unfair_lock_unlock(lock)
        return value
    }

    private static func clamp(_ value: Float) -> Float {
        value.isFinite && value >= 0 ? min(value, 10) : 1
    }
}

private final class TapContext {
    let gainBox: ReplayGainBox
    let equalizerBox: EqualizerStateBox
    let processor: EqualizerProcessor
    var lastGain: Float
    var lastSnapshot: EqualizerSnapshot

    init(gainBox: ReplayGainBox, equalizerBox: EqualizerStateBox) {
        self.gainBox = gainBox
        self.equalizerBox = equalizerBox
        self.processor = EqualizerProcessor()
        self.lastGain = gainBox.gain
        self.lastSnapshot = equalizerBox.snapshot()
    }
}

/// Builds a per-item `AVAudioMix` backed by an `MTAudioProcessingTap` that applies the 10-band
/// graphic equalizer and ReplayGain scaling (with headroom and clipping safety) to float PCM.
enum ReplayGainTap {
    static func makeAudioMix(
        for item: AVPlayerItem,
        gainBox: ReplayGainBox,
        equalizerBox: EqualizerStateBox = EqualizerStateBox()
    ) -> AVAudioMix? {
        guard let audioTrack = item.tracks.compactMap(\.assetTrack).first(where: { $0.mediaType == .audio }) else {
            return nil
        }

        let context = TapContext(gainBox: gainBox, equalizerBox: equalizerBox)
        let clientInfo = Unmanaged.passRetained(context).toOpaque()
        var callbacks = MTAudioProcessingTapCallbacks(
            version: kMTAudioProcessingTapCallbacksVersion_0,
            clientInfo: clientInfo,
            init: { _, clientInfo, tapStorageOut in
                tapStorageOut.pointee = clientInfo
            },
            finalize: { tap in
                let storage = MTAudioProcessingTapGetStorage(tap)
                Unmanaged<TapContext>.fromOpaque(storage).release()
            },
            prepare: { tap, _, processingFormat in
                let storage = MTAudioProcessingTapGetStorage(tap)
                let ctx = Unmanaged<TapContext>.fromOpaque(storage).takeUnretainedValue()
                let format = processingFormat.pointee
                ctx.processor.prepare(
                    sampleRate: format.mSampleRate,
                    channels: Int(format.mChannelsPerFrame)
                )
            },
            unprepare: { tap in
                let storage = MTAudioProcessingTapGetStorage(tap)
                let ctx = Unmanaged<TapContext>.fromOpaque(storage).takeUnretainedValue()
                ctx.processor.resetState()
            },
            process: { tap, numberFrames, _, bufferListInOut, numberFramesOut, flagsOut in
                var sourceFrames: CMItemCount = 0
                let status = MTAudioProcessingTapGetSourceAudio(
                    tap, numberFrames, bufferListInOut, flagsOut, nil, &sourceFrames
                )
                numberFramesOut.pointee = sourceFrames
                guard status == noErr, sourceFrames > 0 else { return }

                let storage = MTAudioProcessingTapGetStorage(tap)
                let ctx = Unmanaged<TapContext>.fromOpaque(storage).takeUnretainedValue()

                let gain = ctx.gainBox.tryRead(fallback: ctx.lastGain)
                ctx.lastGain = gain
                ctx.equalizerBox.tryRead(into: &ctx.lastSnapshot)
                ctx.processor.syncSnapshot(ctx.lastSnapshot)

                let eqActive = ctx.lastSnapshot.enabled && ctx.lastSnapshot.hasActiveBands
                if !eqActive && abs(gain - 1.0) < 0.0001 { return }

                let buffers = UnsafeMutableAudioBufferListPointer(bufferListInOut)
                var channelOffset = 0
                for buffer in buffers {
                    let channelsInBuffer = max(1, Int(buffer.mNumberChannels))
                    if let data = buffer.mData {
                        let sampleCount = Int(buffer.mDataByteSize) / MemoryLayout<Float>.size
                        let samples = data.bindMemory(to: Float.self, capacity: sampleCount)
                        ctx.processor.process(
                            samples: samples,
                            sampleCount: sampleCount,
                            channelsInBuffer: channelsInBuffer,
                            channelOffset: channelOffset,
                            replayGain: gain
                        )
                    }
                    channelOffset += channelsInBuffer
                }
            }
        )

        var tapRef: MTAudioProcessingTap?
        let status = MTAudioProcessingTapCreate(
            kCFAllocatorDefault,
            &callbacks,
            kMTAudioProcessingTapCreationFlag_PostEffects,
            &tapRef
        )
        guard status == noErr, let tap = tapRef else {
            Unmanaged<TapContext>.fromOpaque(clientInfo).release()
            return nil
        }

        let params = AVMutableAudioMixInputParameters(track: audioTrack)
        params.audioTapProcessor = tap
        let mix = AVMutableAudioMix()
        mix.inputParameters = [params]
        return mix
    }
}
