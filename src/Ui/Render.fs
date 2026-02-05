/// Render UI apps to SkiaSharp surfaces
module Composit.Ui.Render

open SkiaSharp
open Composit.Ui.Widget
open Composit.Ui.Layout
open Composit.Ui.Apps

/// Render an app window to a canvas
let renderAppWindow (canvas: SKCanvas) (window: AppWindow) =
    // Build the widget tree
    let widget = window.Builder()

    // Layout within window bounds (excluding title bar which compositor draws)
    let bounds = {
        X = 0.0f
        Y = 0.0f
        Width = float32 window.Width
        Height = float32 window.Height
    }

    // Measure and layout
    let layoutNode = layout widget bounds

    // Paint
    paint canvas layoutNode

/// Create a SkiaSharp surface for an app window and render to it
let renderAppWindowToSurface (window: AppWindow) : SKSurface =
    let info = SKImageInfo(window.Width, window.Height, SKColorType.Bgra8888, SKAlphaType.Premul)
    let surface = SKSurface.Create(info)
    let canvas = surface.Canvas

    // Clear with surface color
    canvas.Clear(Colors.surface)

    // Render the app
    renderAppWindow canvas window

    surface

/// Copy a SkiaSharp surface to a pixel buffer at a given position
let blitSurface (surface: SKSurface) (dstPixels: nativeint) (dstWidth: int) (dstHeight: int)
                (dstX: int) (dstY: int) (srcWidth: int) (srcHeight: int) =
    use pixmap = surface.PeekPixels()
    if pixmap <> null then
        let srcPtr = pixmap.GetPixels()
        for y in 0 .. srcHeight - 1 do
            let dy = dstY + y
            if dy >= 0 && dy < dstHeight then
                for x in 0 .. srcWidth - 1 do
                    let dx = dstX + x
                    if dx >= 0 && dx < dstWidth then
                        let srcIdx = y * srcWidth + x
                        let dstIdx = dy * dstWidth + dx
                        let pixel = FSharp.NativeInterop.NativePtr.get
                                        (FSharp.NativeInterop.NativePtr.ofNativeInt<uint32> srcPtr) srcIdx
                        FSharp.NativeInterop.NativePtr.set
                            (FSharp.NativeInterop.NativePtr.ofNativeInt<uint32> dstPixels) dstIdx pixel

/// State for managing built-in app windows
type AppWindowManager() =
    let mutable windows: AppWindow list = []
    let mutable tickCounter = 0

    /// Add a window
    member _.AddWindow(window: AppWindow) =
        windows <- window :: windows

    /// Get all windows
    member _.Windows = windows

    /// Tick all apps (call once per frame or periodically)
    member _.Tick() =
        tickCounter <- tickCounter + 1
        // Update clock every frame
        Clock.tick()
        // Update desktop panel clock
        DesktopPanel.tickClock()
        // Update system monitor every 60 frames (~1 second at 60fps)
        if tickCounter % 60 = 0 then
            SystemMonitor.tick()
        // Mark all windows as needing redraw when their data changes
        for w in windows do
            w.NeedsRedraw <- true

    /// Render all windows to a framebuffer
    member _.RenderAll(fbPtr: nativeint, fbWidth: int, fbHeight: int) =
        for window in windows do
            if window.NeedsRedraw then
                use surface = renderAppWindowToSurface window
                blitSurface surface fbPtr fbWidth fbHeight window.X window.Y window.Width window.Height
                window.NeedsRedraw <- false
