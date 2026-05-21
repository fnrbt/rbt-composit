import AppKit
import Foundation

enum InputMapper {
    static func remotePoint(from viewPoint: CGPoint, in viewSize: CGSize, remoteSize: CGSize) -> CGPoint? {
        guard viewSize.width > 0, viewSize.height > 0, remoteSize.width > 0, remoteSize.height > 0 else {
            return nil
        }

        let scale = min(viewSize.width / remoteSize.width, viewSize.height / remoteSize.height)
        let drawnWidth = remoteSize.width * scale
        let drawnHeight = remoteSize.height * scale
        let originX = (viewSize.width - drawnWidth) / 2
        let originY = (viewSize.height - drawnHeight) / 2

        let topLeftY = viewSize.height - viewPoint.y
        let localX = viewPoint.x - originX
        let localY = topLeftY - originY
        guard localX >= 0, localY >= 0, localX < drawnWidth, localY < drawnHeight else {
            return nil
        }

        return CGPoint(x: localX / scale, y: localY / scale)
    }

    static func linuxScancode(forMacKeyCode keyCode: UInt16) -> UInt32? {
        macToLinuxScancode[keyCode]
    }

    static func linuxButton(for event: NSEvent) -> Int {
        switch event.buttonNumber {
        case 0: return 1
        case 1: return 2
        case 2: return 3
        default: return Int(event.buttonNumber + 1)
        }
    }

    static func modifierMask(forMacKeyCode keyCode: UInt16) -> NSEvent.ModifierFlags? {
        switch keyCode {
        case 55, 54: return .command
        case 56, 60: return .shift
        case 58, 61: return .option
        case 59, 62: return .control
        case 57: return .capsLock
        default: return nil
        }
    }

    private static let macToLinuxScancode: [UInt16: UInt32] = [
        0: 30, 1: 31, 2: 32, 3: 33, 4: 35, 5: 34, 6: 44, 7: 45,
        8: 46, 9: 47, 11: 48, 12: 16, 13: 17, 14: 18, 15: 19,
        16: 21, 17: 20, 18: 2, 19: 3, 20: 4, 21: 5, 22: 7,
        23: 6, 24: 13, 25: 10, 26: 8, 27: 12, 28: 9, 29: 11,
        30: 27, 31: 24, 32: 22, 33: 26, 34: 23, 35: 25, 36: 28,
        37: 38, 38: 36, 39: 40, 40: 37, 41: 39, 42: 43, 43: 51,
        44: 53, 45: 49, 46: 50, 47: 52, 48: 15, 49: 57, 50: 41,
        51: 14, 53: 1,

        55: 125, 54: 126, 56: 42, 60: 54, 58: 56, 61: 100,
        59: 29, 62: 97, 57: 58,

        65: 83, 67: 55, 69: 78, 75: 98, 76: 96, 78: 74,
        81: 13, 82: 82, 83: 79, 84: 80, 85: 81, 86: 75, 87: 76,
        88: 77, 89: 71, 91: 72, 92: 73,

        96: 63, 97: 64, 98: 65, 99: 61, 100: 66, 101: 67,
        103: 87, 109: 68, 111: 88, 115: 102, 116: 104,
        117: 111, 118: 62, 119: 107, 120: 60, 121: 109,
        122: 59, 123: 105, 124: 106, 125: 108, 126: 103
    ]
}

