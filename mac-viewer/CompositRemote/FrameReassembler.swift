import Foundation

struct CompleteVideoFrame {
    let timestampMs: UInt32
    let isKeyframe: Bool
    let nalData: Data
}

final class H264FrameReassembler {
    private struct PendingFrame {
        let fragmentCount: Int
        let isKeyframe: Bool
        let createdAt: UInt64
        var fragments: [Data?]
        var received: Int
    }

    private var pending: [UInt32: PendingFrame] = [:]
    private var packetCounter: UInt64 = 0

    func reset() {
        pending.removeAll()
        packetCounter = 0
    }

    func accept(_ packet: DirectVideoPacket) -> CompleteVideoFrame? {
        packetCounter += 1
        pruneOldFrames()

        let fragCount = Int(packet.fragmentCount)
        let fragIndex = Int(packet.fragmentIndex)
        guard fragIndex >= 0 && fragIndex < fragCount else { return nil }

        if fragCount == 1 {
            return CompleteVideoFrame(
                timestampMs: packet.timestampMs,
                isKeyframe: packet.isKeyframe,
                nalData: packet.payload
            )
        }

        var frame = pending[packet.timestampMs] ?? PendingFrame(
            fragmentCount: fragCount,
            isKeyframe: packet.isKeyframe,
            createdAt: packetCounter,
            fragments: Array(repeating: nil, count: fragCount),
            received: 0
        )

        guard frame.fragmentCount == fragCount else {
            pending.removeValue(forKey: packet.timestampMs)
            return nil
        }

        if frame.fragments[fragIndex] == nil {
            frame.fragments[fragIndex] = packet.payload
            frame.received += 1
        }

        if frame.received == frame.fragmentCount {
            var data = Data()
            for fragment in frame.fragments {
                guard let fragment else {
                    pending[packet.timestampMs] = frame
                    return nil
                }
                data.append(fragment)
            }
            pending.removeValue(forKey: packet.timestampMs)
            return CompleteVideoFrame(
                timestampMs: packet.timestampMs,
                isKeyframe: frame.isKeyframe,
                nalData: data
            )
        }

        pending[packet.timestampMs] = frame
        return nil
    }

    private func pruneOldFrames() {
        guard pending.count > 64 else { return }
        let cutoff = packetCounter > 240 ? packetCounter - 240 : 0
        pending = pending.filter { $0.value.createdAt >= cutoff }
    }
}

