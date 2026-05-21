import Foundation

enum CompositControl {
    static let clientHello: UInt8 = 0x10
    static let requestKeyframe: UInt8 = 0x11
}

enum CompositInputType: UInt8 {
    case mouseMove = 1
    case mouseButton = 2
    case keyDown = 3
    case keyUp = 4
    case scroll = 5
}

struct DirectVideoPacket {
    let sequence: UInt32
    let timestampMs: UInt32
    let fragmentIndex: UInt16
    let fragmentCount: UInt16
    let frameType: UInt8
    let flags: UInt8
    let payload: Data

    var isKeyframe: Bool { frameType == 0 }

    static func parse(_ data: Data) -> DirectVideoPacket? {
        guard data.count >= 16 else { return nil }
        let payloadLength = Int(data.u16LE(at: 14))
        guard data.count >= 16 + payloadLength else { return nil }

        return DirectVideoPacket(
            sequence: data.u32LE(at: 0),
            timestampMs: data.u32LE(at: 4),
            fragmentIndex: data.u16LE(at: 8),
            fragmentCount: max(1, data.u16LE(at: 10)),
            frameType: data[12],
            flags: data[13],
            payload: data.subdata(in: 16 ..< 16 + payloadLength)
        )
    }
}

extension Data {
    func u16LE(at offset: Int) -> UInt16 {
        UInt16(self[offset]) | (UInt16(self[offset + 1]) << 8)
    }

    func u32LE(at offset: Int) -> UInt32 {
        UInt32(self[offset])
            | (UInt32(self[offset + 1]) << 8)
            | (UInt32(self[offset + 2]) << 16)
            | (UInt32(self[offset + 3]) << 24)
    }

    mutating func appendUInt16LE(_ value: Int16) {
        var v = value.littleEndian
        Swift.withUnsafeBytes(of: &v) { append(contentsOf: $0) }
    }

    mutating func appendUInt32LE(_ value: UInt32) {
        var v = value.littleEndian
        Swift.withUnsafeBytes(of: &v) { append(contentsOf: $0) }
    }

    mutating func appendUInt32BE(_ value: UInt32) {
        var v = value.bigEndian
        Swift.withUnsafeBytes(of: &v) { append(contentsOf: $0) }
    }
}

