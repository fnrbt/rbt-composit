import AppKit
import CoreImage
import MetalKit
import SwiftUI

protocol RemoteInputSink: AnyObject {
    var remoteSize: CGSize { get }
    func sendMouseMove(x: Int, y: Int)
    func sendMouseButton(button: Int, pressed: Bool)
    func sendKey(scancode: UInt32, pressed: Bool)
    func sendScroll(dx: Int, dy: Int)
}

struct MetalVideoView: NSViewRepresentable {
    @ObservedObject var frameStore: VideoFrameStore
    let inputSink: RemoteInputSink

    func makeCoordinator() -> Coordinator {
        Coordinator(frameStore: frameStore)
    }

    func makeNSView(context: Context) -> InputMetalView {
        let view = InputMetalView()
        view.device = MTLCreateSystemDefaultDevice()
        view.colorPixelFormat = .bgra8Unorm
        view.framebufferOnly = false
        view.enableSetNeedsDisplay = true
        view.isPaused = true
        view.clearColor = MTLClearColor(red: 0, green: 0, blue: 0, alpha: 1)
        view.inputSink = inputSink
        view.remoteSize = frameStore.remoteSize

        if let device = view.device {
            context.coordinator.configure(device: device)
        }
        view.delegate = context.coordinator
        return view
    }

    func updateNSView(_ nsView: InputMetalView, context: Context) {
        nsView.inputSink = inputSink
        nsView.remoteSize = frameStore.remoteSize
        nsView.needsDisplay = true
    }

    final class Coordinator: NSObject, MTKViewDelegate {
        private let frameStore: VideoFrameStore
        private var commandQueue: MTLCommandQueue?
        private var ciContext: CIContext?
        private let colorSpace = CGColorSpaceCreateDeviceRGB()

        init(frameStore: VideoFrameStore) {
            self.frameStore = frameStore
        }

        func configure(device: MTLDevice) {
            commandQueue = device.makeCommandQueue()
            ciContext = CIContext(mtlDevice: device)
        }

        func mtkView(_ view: MTKView, drawableSizeWillChange size: CGSize) {
        }

        func draw(in view: MTKView) {
            guard let drawable = view.currentDrawable,
                  let commandQueue,
                  let commandBuffer = commandQueue.makeCommandBuffer() else {
                return
            }

            if let descriptor = view.currentRenderPassDescriptor,
               let encoder = commandBuffer.makeRenderCommandEncoder(descriptor: descriptor) {
                encoder.endEncoding()
            }

            if let pixelBuffer = frameStore.snapshot(), let ciContext {
                let image = CIImage(cvPixelBuffer: pixelBuffer)
                let target = CGRect(origin: .zero, size: view.drawableSize)
                let scale = min(target.width / image.extent.width, target.height / image.extent.height)
                let scaled = image.transformed(by: CGAffineTransform(scaleX: scale, y: scale))
                let translated = scaled.transformed(by: CGAffineTransform(
                    translationX: (target.width - scaled.extent.width) / 2,
                    y: (target.height - scaled.extent.height) / 2
                ))

                ciContext.render(
                    translated,
                    to: drawable.texture,
                    commandBuffer: commandBuffer,
                    bounds: target,
                    colorSpace: colorSpace
                )
            }

            commandBuffer.present(drawable)
            commandBuffer.commit()
        }
    }
}

final class InputMetalView: MTKView {
    weak var inputSink: RemoteInputSink?
    var remoteSize = CGSize(width: 1920, height: 1080)
    private var tracking: NSTrackingArea?
    private var modifierState: [UInt16: Bool] = [:]

    override var acceptsFirstResponder: Bool { true }

    override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        window?.acceptsMouseMovedEvents = true
    }

    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        if let tracking {
            removeTrackingArea(tracking)
        }
        let options: NSTrackingArea.Options = [.activeAlways, .mouseMoved, .mouseEnteredAndExited, .inVisibleRect]
        let newTracking = NSTrackingArea(rect: bounds, options: options, owner: self, userInfo: nil)
        addTrackingArea(newTracking)
        tracking = newTracking
    }

    override func mouseDown(with event: NSEvent) {
        window?.makeFirstResponder(self)
        sendPointer(event)
        inputSink?.sendMouseButton(button: InputMapper.linuxButton(for: event), pressed: true)
    }

    override func mouseUp(with event: NSEvent) {
        sendPointer(event)
        inputSink?.sendMouseButton(button: InputMapper.linuxButton(for: event), pressed: false)
    }

    override func rightMouseDown(with event: NSEvent) {
        window?.makeFirstResponder(self)
        sendPointer(event)
        inputSink?.sendMouseButton(button: 2, pressed: true)
    }

    override func rightMouseUp(with event: NSEvent) {
        sendPointer(event)
        inputSink?.sendMouseButton(button: 2, pressed: false)
    }

    override func otherMouseDown(with event: NSEvent) {
        window?.makeFirstResponder(self)
        sendPointer(event)
        inputSink?.sendMouseButton(button: InputMapper.linuxButton(for: event), pressed: true)
    }

    override func otherMouseUp(with event: NSEvent) {
        sendPointer(event)
        inputSink?.sendMouseButton(button: InputMapper.linuxButton(for: event), pressed: false)
    }

    override func mouseMoved(with event: NSEvent) {
        sendPointer(event)
    }

    override func mouseDragged(with event: NSEvent) {
        sendPointer(event)
    }

    override func rightMouseDragged(with event: NSEvent) {
        sendPointer(event)
    }

    override func otherMouseDragged(with event: NSEvent) {
        sendPointer(event)
    }

    override func scrollWheel(with event: NSEvent) {
        let dx = Int(event.scrollingDeltaX.rounded())
        let dy = Int((-event.scrollingDeltaY).rounded())
        inputSink?.sendScroll(dx: dx, dy: dy)
    }

    override func keyDown(with event: NSEvent) {
        guard !event.isARepeat, let scancode = InputMapper.linuxScancode(forMacKeyCode: event.keyCode) else {
            return
        }
        inputSink?.sendKey(scancode: scancode, pressed: true)
    }

    override func keyUp(with event: NSEvent) {
        guard let scancode = InputMapper.linuxScancode(forMacKeyCode: event.keyCode) else {
            return
        }
        inputSink?.sendKey(scancode: scancode, pressed: false)
    }

    override func flagsChanged(with event: NSEvent) {
        guard let scancode = InputMapper.linuxScancode(forMacKeyCode: event.keyCode),
              let mask = InputMapper.modifierMask(forMacKeyCode: event.keyCode) else {
            return
        }

        let pressed = event.modifierFlags.contains(mask)
        if modifierState[event.keyCode] != pressed {
            modifierState[event.keyCode] = pressed
            inputSink?.sendKey(scancode: scancode, pressed: pressed)
        }
    }

    private func sendPointer(_ event: NSEvent) {
        guard let inputSink else { return }
        let location = convert(event.locationInWindow, from: nil)
        guard let point = InputMapper.remotePoint(from: location, in: bounds.size, remoteSize: remoteSize) else {
            return
        }
        inputSink.sendMouseMove(x: Int(point.x.rounded()), y: Int(point.y.rounded()))
    }
}

