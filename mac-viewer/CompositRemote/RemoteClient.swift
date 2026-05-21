import AppKit
import Combine
import Foundation

final class RemoteClient: ObservableObject, RemoteInputSink {
    @Published private(set) var isConnected = false
    @Published private(set) var connectionState = "Disconnected"
    @Published private(set) var statsLine = "no packets"
    @Published private(set) var lastError = ""

    let frameStore = VideoFrameStore()

    var remoteSize: CGSize {
        frameStore.remoteSize
    }

    private var transport: UdpTransport?
    private let reassembler = H264FrameReassembler()
    private lazy var decoder = H264VideoDecoder { [weak self] pixelBuffer in
        self?.handleDecoded(pixelBuffer)
    }

    private let statsQueue = DispatchQueue(label: "dev.composit.remote.stats")
    private var keepaliveTimer: DispatchSourceTimer?
    private var packetCount: UInt64 = 0
    private var frameCount: UInt64 = 0
    private var decodedCount: UInt64 = 0
    private var fpsWindowStart = Date()
    private var decodedAtWindowStart: UInt64 = 0
    private var lastMousePosition = CGPoint(x: 960, y: 540)

    func connect(host: String, port: UInt16) {
        disconnect()
        connectionState = "Connecting \(host):\(port)"
        lastError = ""
        reassembler.reset()
        decoder.invalidate()

        let transport = UdpTransport()
        self.transport = transport

        transport.onState = { [weak self] state in
            DispatchQueue.main.async {
                self?.connectionState = state
                self?.isConnected = state == "connected"
            }
        }

        transport.onError = { [weak self] error in
            DispatchQueue.main.async {
                self?.lastError = error
            }
        }

        transport.onDatagram = { [weak self] data in
            self?.handleDatagram(data)
        }

        transport.start(host: host, port: port)
        startKeepalive()
        sendControl(CompositControl.clientHello)
        requestKeyframe()
    }

    func disconnect() {
        keepaliveTimer?.cancel()
        keepaliveTimer = nil
        transport?.stop()
        transport = nil
        decoder.invalidate()
        reassembler.reset()
        isConnected = false
        connectionState = "Disconnected"
    }

    func requestKeyframe() {
        sendControl(CompositControl.requestKeyframe)
    }

    func sendMouseMove(x: Int, y: Int) {
        lastMousePosition = CGPoint(x: x, y: y)
        var data = Data()
        data.append(CompositInputType.mouseMove.rawValue)
        data.appendUInt16LE(Int16(clamping: x))
        data.appendUInt16LE(Int16(clamping: y))
        transport?.send(data)
    }

    func sendMouseButton(button: Int, pressed: Bool) {
        var data = Data()
        data.append(CompositInputType.mouseButton.rawValue)
        data.append(UInt8(clamping: button))
        data.append(pressed ? 1 : 0)
        transport?.send(data)
    }

    func sendKey(scancode: UInt32, pressed: Bool) {
        var data = Data()
        data.append(pressed ? CompositInputType.keyDown.rawValue : CompositInputType.keyUp.rawValue)
        data.appendUInt32LE(scancode)
        transport?.send(data)
    }

    func sendScroll(dx: Int, dy: Int) {
        var data = Data()
        data.append(CompositInputType.scroll.rawValue)
        data.appendUInt16LE(Int16(clamping: dx))
        data.appendUInt16LE(Int16(clamping: dy))
        transport?.send(data)
    }

    private func sendControl(_ type: UInt8) {
        transport?.send(Data([type]))
    }

    private func startKeepalive() {
        let timer = DispatchSource.makeTimerSource(queue: DispatchQueue.global(qos: .utility))
        timer.schedule(deadline: .now(), repeating: .milliseconds(750))
        timer.setEventHandler { [weak self] in
            guard let self else { return }
            self.sendControl(CompositControl.clientHello)
            self.sendMouseMove(x: Int(self.lastMousePosition.x), y: Int(self.lastMousePosition.y))
        }
        timer.resume()
        keepaliveTimer = timer
    }

    private func handleDatagram(_ data: Data) {
        guard let packet = DirectVideoPacket.parse(data) else { return }

        statsQueue.async {
            self.packetCount &+= 1
        }

        guard let frame = reassembler.accept(packet) else {
            updateStats()
            return
        }

        statsQueue.async {
            self.frameCount &+= 1
        }

        decoder.decode(frame)
        updateStats()
    }

    private func handleDecoded(_ pixelBuffer: CVPixelBuffer) {
        frameStore.update(pixelBuffer: pixelBuffer)
        statsQueue.async {
            self.decodedCount &+= 1
            self.updateStatsLocked()
        }
    }

    private func updateStats() {
        statsQueue.async {
            self.updateStatsLocked()
        }
    }

    private func updateStatsLocked() {
        let now = Date()
        let elapsed = now.timeIntervalSince(fpsWindowStart)
        if elapsed >= 1.0 {
            let fps = Double(decodedCount - decodedAtWindowStart) / elapsed
            let packets = packetCount
            let frames = frameCount
            let decoded = decodedCount
            fpsWindowStart = now
            decodedAtWindowStart = decodedCount

            DispatchQueue.main.async {
                self.statsLine = String(format: "fps %.1f | packets %llu | frames %llu | decoded %llu",
                                        fps, packets, frames, decoded)
            }
        }
    }
}

