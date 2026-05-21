import Foundation

enum H264AnnexB {
    static func nalUnits(in data: Data) -> [Data] {
        let bytes = [UInt8](data)
        var ranges: [Range<Int>] = []
        var i = 0
        var currentStart: Int?

        while i + 3 < bytes.count {
            let startCodeLength: Int?
            if bytes[i] == 0 && bytes[i + 1] == 0 && bytes[i + 2] == 1 {
                startCodeLength = 3
            } else if i + 4 < bytes.count && bytes[i] == 0 && bytes[i + 1] == 0 && bytes[i + 2] == 0 && bytes[i + 3] == 1 {
                startCodeLength = 4
            } else {
                startCodeLength = nil
            }

            if let startCodeLength {
                if let start = currentStart, start < i {
                    ranges.append(start ..< i)
                }
                currentStart = i + startCodeLength
                i += startCodeLength
            } else {
                i += 1
            }
        }

        if let start = currentStart, start < bytes.count {
            ranges.append(start ..< bytes.count)
        }

        return ranges.map { data.subdata(in: $0) }.filter { !$0.isEmpty }
    }

    static func parameterSets(from units: [Data]) -> (sps: Data, pps: Data)? {
        let sps = units.first { nalType($0) == 7 }
        let pps = units.first { nalType($0) == 8 }
        if let sps, let pps { return (sps, pps) }
        return nil
    }

    static func avccSample(from units: [Data]) -> Data {
        var out = Data()
        for unit in units {
            let type = nalType(unit)
            guard type != 7 && type != 8 else { continue }
            out.appendUInt32BE(UInt32(unit.count))
            out.append(unit)
        }
        return out
    }

    static func nalType(_ unit: Data) -> UInt8 {
        guard let first = unit.first else { return 0 }
        return first & 0x1F
    }
}

