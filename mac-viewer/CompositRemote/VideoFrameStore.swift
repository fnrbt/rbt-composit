import CoreGraphics
import CoreVideo
import Foundation

final class VideoFrameStore: ObservableObject {
    @Published private(set) var frameCounter: UInt64 = 0
    @Published private(set) var remoteSize = CGSize(width: 1920, height: 1080)

    private let lock = NSLock()
    private var latestPixelBuffer: CVPixelBuffer?

    func update(pixelBuffer: CVPixelBuffer) {
        let width = CVPixelBufferGetWidth(pixelBuffer)
        let height = CVPixelBufferGetHeight(pixelBuffer)

        lock.lock()
        latestPixelBuffer = pixelBuffer
        lock.unlock()

        DispatchQueue.main.async {
            self.remoteSize = CGSize(width: width, height: height)
            self.frameCounter &+= 1
        }
    }

    func snapshot() -> CVPixelBuffer? {
        lock.lock()
        defer { lock.unlock() }
        return latestPixelBuffer
    }
}
