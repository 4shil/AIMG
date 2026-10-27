import AVFoundation
import AudioToolbox
import CBeutlAVFShim
import CBeutlAVFTypes
import CoreMedia
import CoreVideo
import Foundation
import VideoToolbox

// Writer state machine: create → start → append_video/append_audio* → finish → close.
// The C# SafeHandle closes exactly once; finishing is optional (close without finish discards the file).
final class Writer {
    private let writer: AVAssetWriter
    private var videoInput: AVAssetWriterInput?
    private var videoAdaptor: AVAssetWriterInputPixelBufferAdaptor?
    private var audioInput: AVAssetWriterInput?
    private var audioFormatDescription: CMAudioFormatDescription?
    private var audioChannelCount = 2
    private var audioLayoutTag = kAudioChannelLayoutTag_Stereo
    private(set) var audioBitrate: Int32 = 0
    private var videoIsHdr: Bool = false
    private var videoColorAttachments: [String: Any] = [:]
    private var started = false
    private var finished = false

    init(path: String, videoConfig: BeutlVideoEncoderConfig, audioConfig: BeutlAudioEncoderConfig) throws {
        let url = URL(fileURLWithPath: path)
        // Overwrite by default so repeated runs don't fail with "file exists".
        try? FileManager.default.removeItem(at: url)

        let writer: AVAssetWriter
        do {
            writer = try AVAssetWriter(outputURL: url, fileType: Self.fileType(for: url))
        } catch {
            throw BeutlAVFError.writerFailed(error.localizedDescription)
        }
        self.writer = writer

        try configureVideo(config: videoConfig)
        try configureAudio(config: audioConfig)
    }

    // .mov and .m4v get their own containers; .mp4 and any other extension get MP4.
    private static func fileType(for url: URL) -> AVFileType {
        switch url.pathExtension.lowercased() {
        case "mov": return .mov
        case "m4v": return .m4v
        default: return .mp4
        }
    }

    func start() throws {
        guard !started else { return }
        guard writer.startWriting() else {
            throw BeutlAVFError.writerFailed(writer.error?.localizedDescription ?? "startWriting failed")
        }
        writer.startSession(atSourceTime: .zero)
        started = true
    }

    // `rowBytes` disambiguates between SDR (width*4 — Bgra8888) and HDR (width*8 —
    // Rgba16161616) inputs. Callers on the C# side already carry this width in Bitmap.RowBytes.
    func appendVideo(
        bgra: UnsafeRawPointer,
        width: Int,
        height: Int,
        rowBytes: Int,
        ptsNum: Int64,
        ptsDen: Int32
    ) throws {
        guard started else { throw BeutlAVFError.writerFailed("Writer not started.") }
        guard let adaptor = videoAdaptor else { throw BeutlAVFError.writerFailed("Video input not configured.") }

        // The adaptor's pool becomes available after startSession; reusing buffers from it
        // avoids allocating a fresh CVPixelBuffer per frame (which for 4K is ~35 MB/frame
        // for BGRA and ~70 MB/frame for Rgba16161616).
        try waitUntilReady(input: adaptor.assetWriterInput)

        let pixelBuffer: CVPixelBuffer
        if let pool = adaptor.pixelBufferPool {
            var pb: CVPixelBuffer?
            let status = CVPixelBufferPoolCreatePixelBuffer(kCFAllocatorDefault, pool, &pb)
            guard status == kCVReturnSuccess, let buffer = pb else {
                throw BeutlAVFError.writerFailed("CVPixelBufferPoolCreatePixelBuffer failed: \(status)")
            }
            // Both BGRA and RGBA16LE ultimately go in via row-wise memcpy; the helper
            // picks the right copy size based on the destination pixel buffer's bytes-per-row.
            try PixelConvert.copyBGRAIntoPixelBuffer(source: bgra, srcRowBytes: rowBytes, into: buffer)
            pixelBuffer = buffer
        } else if videoIsHdr {
            pixelBuffer = try PixelConvert.makeCVPixelBufferRGBA16LE(
                source: bgra, width: width, height: height, srcRowBytes: rowBytes)
        } else {
            pixelBuffer = try PixelConvert.makeCVPixelBufferFromBGRA8888(
                source: bgra, width: width, height: height, srcRowBytes: rowBytes)
        }

        // The writer inherits stream color tags and RGB-to-YUV conversion from the source attachments.
        CVBufferSetAttachments(pixelBuffer, videoColorAttachments as CFDictionary, .shouldPropagate)
        let pts = CMTime(value: CMTimeValue(ptsNum), timescale: CMTimeScale(ptsDen))
        if !adaptor.append(pixelBuffer, withPresentationTime: pts) {
            throw BeutlAVFError.writerFailed(
                writer.error?.localizedDescription ?? "AVAssetWriterInputPixelBufferAdaptor.append returned false")
        }
    }

    func appendAudio(
        pcm: UnsafeMutableRawPointer,
        numSamples: Int,
        ptsSamples: Int64,
        sampleRate: Int
    ) throws {
        guard started else { throw BeutlAVFError.writerFailed("Writer not started.") }
        guard let input = audioInput else { throw BeutlAVFError.writerFailed("Audio input not configured.") }

        if audioFormatDescription == nil {
            var asbd = AudioEncoderLayout.pcmFormat(sampleRate: sampleRate, channelCount: audioChannelCount)
            var layout = AudioEncoderLayout.layout(audioLayoutTag)
            let status = CMAudioFormatDescriptionCreate(
                allocator: kCFAllocatorDefault, asbd: &asbd,
                layoutSize: MemoryLayout<AudioChannelLayout>.size, layout: &layout,
                magicCookieSize: 0, magicCookie: nil, extensions: nil,
                formatDescriptionOut: &audioFormatDescription)
            guard status == noErr else {
                throw BeutlAVFError.writerFailed("CMAudioFormatDescriptionCreate failed: \(status)")
            }
        }
        guard let fmt = audioFormatDescription,
            CMAudioFormatDescriptionGetStreamBasicDescription(fmt)?.pointee.mSampleRate == Float64(sampleRate) else {
            throw BeutlAVFError.writerFailed("The audio provider changed its sample rate during encoding.")
        }

        let dataLength = numSamples * audioChannelCount * MemoryLayout<Float>.size
        // Copy the caller's PCM into memory the CMBlockBuffer owns.
        var blockBuffer: CMBlockBuffer?
        let bbStatus = CMBlockBufferCreateWithMemoryBlock(
            allocator: kCFAllocatorDefault,
            memoryBlock: nil,
            blockLength: dataLength,
            blockAllocator: kCFAllocatorDefault,
            customBlockSource: nil,
            offsetToData: 0,
            dataLength: dataLength,
            flags: 0,
            blockBufferOut: &blockBuffer)
        guard bbStatus == noErr, let bb = blockBuffer else {
            throw BeutlAVFError.writerFailed("CMBlockBufferCreateWithMemoryBlock failed: \(bbStatus)")
        }
        let copyStatus = CMBlockBufferReplaceDataBytes(
            with: pcm, blockBuffer: bb, offsetIntoDestination: 0, dataLength: dataLength)
        guard copyStatus == noErr else {
            throw BeutlAVFError.writerFailed("CMBlockBufferReplaceDataBytes failed: \(copyStatus)")
        }

        let pts = CMTime(value: CMTimeValue(ptsSamples), timescale: CMTimeScale(sampleRate))
        var sampleBuffer: CMSampleBuffer?
        let sbStatus = CMAudioSampleBufferCreateReadyWithPacketDescriptions(
            allocator: kCFAllocatorDefault,
            dataBuffer: bb,
            formatDescription: fmt,
            sampleCount: numSamples,
            presentationTimeStamp: pts,
            packetDescriptions: nil,
            sampleBufferOut: &sampleBuffer)
        guard sbStatus == noErr, let sb = sampleBuffer else {
            throw BeutlAVFError.writerFailed("CMAudioSampleBufferCreateReadyWithPacketDescriptions failed: \(sbStatus)")
        }

        try waitUntilReady(input: input)

        if !input.append(sb) {
            throw BeutlAVFError.writerFailed(
                writer.error?.localizedDescription ?? "AVAssetWriterInput.append returned false")
        }
    }

    // Wait until the input can accept more media data. If the writer transitions to
    // .failed or .cancelled while we're back-pressured, isReadyForMoreMediaData never flips
    // back to true, so we must surface that as an error instead of sleeping forever.
    // Uses exponential backoff (0.5ms → 10ms cap) so a 1ms hot loop doesn't peg a core
    // when the encoder applies sustained back-pressure during HDR/4K encodes.
    private func waitUntilReady(input: AVAssetWriterInput) throws {
        var sleepInterval: TimeInterval = 0.0005
        let maxSleepInterval: TimeInterval = 0.010
        while !input.isReadyForMoreMediaData {
            switch writer.status {
            case .failed:
                throw BeutlAVFError.writerFailed(
                    writer.error?.localizedDescription ?? "AVAssetWriter transitioned to .failed")
            case .cancelled:
                throw BeutlAVFError.writerFailed("AVAssetWriter was cancelled")
            case .completed:
                throw BeutlAVFError.writerFailed("AVAssetWriter already finished; cannot append more data")
            default:
                break
            }
            Thread.sleep(forTimeInterval: sleepInterval)
            sleepInterval = min(sleepInterval * 2, maxSleepInterval)
        }
    }

    func finish() throws {
        guard started, !finished else { return }
        videoInput?.markAsFinished()
        audioInput?.markAsFinished()

        let semaphore = DispatchSemaphore(value: 0)
        writer.finishWriting { semaphore.signal() }
        semaphore.wait()

        finished = true

        if writer.status == .failed {
            throw BeutlAVFError.writerFailed(writer.error?.localizedDescription ?? "finishWriting failed")
