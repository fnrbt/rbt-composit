import Foundation
import VideoToolbox

final class H264VideoDecoder {
    private var formatDescription: CMVideoFormatDescription?
    private var session: VTDecompressionSession?
    private var lastSPS = Data()
    private var lastPPS = Data()
    private let output: (CVPixelBuffer) -> Void

    init(output: @escaping (CVPixelBuffer) -> Void) {
        self.output = output
    }

    deinit {
        invalidate()
    }

    func invalidate() {
        if let session {
            VTDecompressionSessionInvalidate(session)
        }
        session = nil
        formatDescription = nil
        lastSPS.removeAll()
        lastPPS.removeAll()
    }

    func decode(_ frame: CompleteVideoFrame) {
        let units = H264AnnexB.nalUnits(in: frame.nalData)
        guard !units.isEmpty else { return }

        if frame.isKeyframe, let sets = H264AnnexB.parameterSets(from: units) {
            if sets.sps != lastSPS || sets.pps != lastPPS || session == nil {
                configure(sps: sets.sps, pps: sets.pps)
            }
        }

        guard let formatDescription, let session else { return }

        let sampleData = H264AnnexB.avccSample(from: units)
        guard !sampleData.isEmpty else { return }
        guard let sampleBuffer = makeSampleBuffer(data: sampleData, timestampMs: frame.timestampMs, formatDescription: formatDescription) else {
            return
        }

        var flagsOut = VTDecodeInfoFlags()
        let status = VTDecompressionSessionDecodeFrame(
            session,
            sampleBuffer: sampleBuffer,
            flags: VTDecodeFrameFlags._EnableAsynchronousDecompression,
            frameRefcon: nil,
            infoFlagsOut: &flagsOut
        )

        if status != noErr {
            invalidate()
        }
    }

    private func configure(sps: Data, pps: Data) {
        invalidate()

        var description: CMVideoFormatDescription?
        let status: OSStatus = sps.withUnsafeBytes { spsRaw in
            pps.withUnsafeBytes { ppsRaw in
                guard let spsPtr = spsRaw.bindMemory(to: UInt8.self).baseAddress,
                      let ppsPtr = ppsRaw.bindMemory(to: UInt8.self).baseAddress else {
                    return OSStatus(-1)
                }

                var parameterSetPointers: [UnsafePointer<UInt8>?] = [spsPtr, ppsPtr]
                var parameterSetSizes = [sps.count, pps.count]
                return parameterSetPointers.withUnsafeBufferPointer { pointerBuffer in
                    parameterSetSizes.withUnsafeBufferPointer { sizeBuffer in
                        CMVideoFormatDescriptionCreateFromH264ParameterSets(
                            allocator: kCFAllocatorDefault,
                            parameterSetCount: 2,
                            parameterSetPointers: pointerBuffer.baseAddress!,
                            parameterSetSizes: sizeBuffer.baseAddress!,
                            nalUnitHeaderLength: 4,
                            formatDescriptionOut: &description
                        )
                    }
                }
            }
        }

        guard status == noErr, let description else { return }

        var callback = VTDecompressionOutputCallbackRecord(
            decompressionOutputCallback: decompressionCallback,
            decompressionOutputRefCon: Unmanaged.passUnretained(self).toOpaque()
        )

        let attributes: [String: Any] = [
            kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
            kCVPixelBufferMetalCompatibilityKey as String: true,
            kCVPixelBufferIOSurfacePropertiesKey as String: [:]
        ]

        var newSession: VTDecompressionSession?
        let sessionStatus = VTDecompressionSessionCreate(
            allocator: kCFAllocatorDefault,
            formatDescription: description,
            decoderSpecification: nil,
            imageBufferAttributes: attributes as CFDictionary,
            outputCallback: &callback,
            decompressionSessionOut: &newSession
        )

        guard sessionStatus == noErr, let newSession else { return }

        self.formatDescription = description
        self.session = newSession
        self.lastSPS = sps
        self.lastPPS = pps
    }

    private func makeSampleBuffer(data: Data, timestampMs: UInt32, formatDescription: CMVideoFormatDescription) -> CMSampleBuffer? {
        var blockBuffer: CMBlockBuffer?
        let createStatus = CMBlockBufferCreateWithMemoryBlock(
            allocator: kCFAllocatorDefault,
            memoryBlock: nil,
            blockLength: data.count,
            blockAllocator: kCFAllocatorDefault,
            customBlockSource: nil,
            offsetToData: 0,
            dataLength: data.count,
            flags: 0,
            blockBufferOut: &blockBuffer
        )
        guard createStatus == noErr, let blockBuffer else { return nil }

        let replaceStatus = data.withUnsafeBytes { raw in
            CMBlockBufferReplaceDataBytes(
                with: raw.baseAddress!,
                blockBuffer: blockBuffer,
                offsetIntoDestination: 0,
                dataLength: data.count
            )
        }
        guard replaceStatus == noErr else { return nil }

        var timing = CMSampleTimingInfo(
            duration: .invalid,
            presentationTimeStamp: CMTime(value: Int64(timestampMs), timescale: 1000),
            decodeTimeStamp: .invalid
        )
        var sampleSize = data.count
        var sampleBuffer: CMSampleBuffer?
        let sampleStatus = CMSampleBufferCreateReady(
            allocator: kCFAllocatorDefault,
            dataBuffer: blockBuffer,
            formatDescription: formatDescription,
            sampleCount: 1,
            sampleTimingEntryCount: 1,
            sampleTimingArray: &timing,
            sampleSizeEntryCount: 1,
            sampleSizeArray: &sampleSize,
            sampleBufferOut: &sampleBuffer
        )
        guard sampleStatus == noErr else { return nil }
        return sampleBuffer
    }
}

private let decompressionCallback: VTDecompressionOutputCallback = { refCon, _, status, _, imageBuffer, _, _ in
    guard status == noErr,
          let refCon,
          let imageBuffer else { return }
    let decoder = Unmanaged<H264VideoDecoder>.fromOpaque(refCon).takeUnretainedValue()
    decoder.output(imageBuffer)
}
