/// Graphics - Hardware-accelerated rendering via DRM/EGL/Skia
///
/// This is the graphics subsystem, independent of the compositor.
/// It provides a SkiaSharp canvas for drawing, backed by DRM/KMS output.
module Composit.Graphics

open System
open System.Runtime.InteropServices
open SkiaSharp
open Composit.Drm
open Composit.Gbm
open Composit.Egl
open Composit.DrmBackend

// =============================================================================
// Signal Output (for QEMU test coordination)
// =============================================================================

/// Write a signal to stdout for QEMU controller to capture
let signal (name: string) =
    printfn "SCREENSHOT:%s" name
    Console.Out.Flush()

// =============================================================================
// Graphics State
// =============================================================================

type GraphicsBackend =
    | Software of
        framebuffer: byte[] *
        width: int *
        height: int
    | Hardware of
        drm: DrmBackendState *
        eglState: EglState *
        grContext: GRContext

type GraphicsState = {
    Backend: GraphicsBackend
    Width: int
    Height: int
    mutable Surface: SKSurface option
    mutable Canvas: SKCanvas option
    mutable FrameCount: uint64
}

// =============================================================================
// Software Backend
// =============================================================================

let createSoftwareBackend (width: int) (height: int) : GraphicsState =
    let framebuffer = Array.zeroCreate<byte> (width * height * 4)
    printfn "[graphics] Created software backend %dx%d" width height
    {
        Backend = Software(framebuffer, width, height)
        Width = width
        Height = height
        Surface = None
        Canvas = None
        FrameCount = 0UL
    }

// =============================================================================
// Hardware Backend (DRM + EGL + Skia GPU)
// =============================================================================

let createHardwareBackend () : GraphicsState option =
    printfn "[graphics] Initializing hardware backend..."

    // Use the existing DrmBackend initialization
    match DrmBackend.tryCreate() with
    | None ->
        printfn "[graphics] Failed to initialize DRM backend"
        None
    | Some drm ->
        printfn "[graphics] DRM backend initialized"

        // Get first output's dimensions and GBM surface
        match drm.Outputs with
        | [] ->
            printfn "[graphics] No outputs found"
            None
        | output :: _ ->
            let width = output.Mode.HDisplay
            let height = output.Mode.VDisplay
            printfn "[graphics] Output: %dx%d" width height

            // Get the GBM surface from the output
            let gbmSurface = output.GbmSurface.Handle

            // Initialize EGL from GBM
            match Egl.initFromGbm drm.GbmDevice.Handle gbmSurface width height with
            | None ->
                printfn "[graphics] Failed to initialize EGL"
                None
            | Some eglState ->
                printfn "[graphics] EGL initialized"

                // Create SkiaSharp GPU context
                let glInterface = GRGlInterface.CreateGles(fun name ->
                    Egl.Native.eglGetProcAddress(name))

                if isNull glInterface then
                    printfn "[graphics] Failed to create GL interface"
                    Egl.cleanup eglState
                    None
                elif not (glInterface.Validate()) then
                    printfn "[graphics] GL interface validation failed"
                    Egl.cleanup eglState
                    None
                else
                    let grContext = GRContext.CreateGl(glInterface)
                    if isNull grContext then
                        printfn "[graphics] Failed to create Skia GPU context"
                        Egl.cleanup eglState
                        None
                    else
                        printfn "[graphics] SkiaSharp GPU context created"

                        Some {
                            Backend = Hardware(drm, eglState, grContext)
                            Width = width
                            Height = height
                            Surface = None
                            Canvas = None
                            FrameCount = 0UL
                        }

// =============================================================================
// Frame Rendering API
// =============================================================================

/// Begin a frame - returns the canvas to draw on
let beginFrame (state: GraphicsState) : SKCanvas option =
    match state.Backend with
    | Software(framebuffer, width, height) ->
        // Create surface if needed
        let surface =
            match state.Surface with
            | Some s -> s
            | None ->
                let handle = GCHandle.Alloc(framebuffer, GCHandleType.Pinned)
                let info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul)
                let s = SKSurface.Create(info, handle.AddrOfPinnedObject(), width * 4)
                state.Surface <- Some s
                s
        state.Canvas <- Some (surface.Canvas)
        state.Canvas

    | Hardware(_, eglState, grContext) ->
        // Ensure EGL context is current
        Egl.makeCurrent eglState |> ignore

        // Create render target for default framebuffer
        let surface =
            match state.Surface with
            | Some s -> s
            | None ->
                // FBO 0 = default framebuffer, GL_RGBA8 = 0x8058
                let fbInfo = new GRGlFramebufferInfo(0u, 0x8058u)
                let renderTarget = new GRBackendRenderTarget(state.Width, state.Height, 0, 8, fbInfo)
                let s = SKSurface.Create(grContext, renderTarget, GRSurfaceOrigin.BottomLeft, SKColorType.Rgba8888)
                if isNull s then
                    printfn "[graphics] Failed to create Skia surface from render target"
                state.Surface <- Some s
                s

        if not (isNull surface) then
            state.Canvas <- Some (surface.Canvas)
            state.Canvas
        else
            None

/// End a frame - flushes rendering and presents to display
let endFrame (state: GraphicsState) : unit =
    match state.Backend with
    | Software(_, _, _) ->
        match state.Surface with
        | Some surface -> surface.Flush()
        | None -> ()
        state.FrameCount <- state.FrameCount + 1UL

    | Hardware(drm, eglState, grContext) ->
        match state.Surface with
        | Some surface ->
            // Flush Skia
            surface.Flush()
            grContext.Flush()

            // Debug: check if pixels were rendered by reading back
            if state.FrameCount < 3UL then
                Egl.Gles.glFinish()  // Ensure all rendering is complete
                let pixel = Array.zeroCreate<byte> 4
                let handle = System.Runtime.InteropServices.GCHandle.Alloc(pixel, System.Runtime.InteropServices.GCHandleType.Pinned)
                try
                    // GL_RGBA = 0x1908, GL_UNSIGNED_BYTE = 0x1401
                    Egl.Gles.glReadPixels(100, 100, 1, 1, 0x1908u, 0x1401u, handle.AddrOfPinnedObject())
                    printfn "[graphics] glReadPixels at (100,100): R=%d G=%d B=%d A=%d" pixel.[0] pixel.[1] pixel.[2] pixel.[3]
                finally
                    handle.Free()
        | None -> ()

        // Swap EGL buffers - this will render to the GBM surface
        let swapOk = Egl.swapBuffers eglState
        if state.FrameCount < 3UL then
            printfn "[graphics] EGL swapBuffers: %b" swapOk

        // Present the frame via DRM
        match drm.Outputs with
        | output :: _ ->
            let drmOk = DrmBackend.swapBuffers drm output
            if state.FrameCount < 3UL then
                printfn "[graphics] DRM swapBuffers: %b" drmOk
        | [] -> ()

        state.FrameCount <- state.FrameCount + 1UL

/// Get the framebuffer for software backend (for saving screenshots)
let getFramebuffer (state: GraphicsState) : byte[] option =
    match state.Backend with
    | Software(fb, _, _) -> Some fb
    | Hardware _ -> None

/// Clean up graphics resources
let cleanup (state: GraphicsState) =
    match state.Surface with
    | Some s -> s.Dispose()
    | None -> ()

    match state.Backend with
    | Software _ -> ()
    | Hardware(drm, eglState, grContext) ->
        grContext.Dispose()
        Egl.cleanup eglState
        DrmBackend.destroy drm

// =============================================================================
// Simple Test Program
// =============================================================================

/// Run a simple graphics test (draws colored frames)
let runTest () =
    printfn "[graphics] Starting graphics test..."
    signal "graphics_init"

    // Try hardware first, fall back to software
    let state =
        match createHardwareBackend() with
        | Some s ->
            printfn "[graphics] Using hardware backend"
            s
        | None ->
            printfn "[graphics] Falling back to software backend"
            createSoftwareBackend 1024 768

    signal "backend_ready"
    printfn "[graphics] Backend ready: %dx%d" state.Width state.Height

    // Draw some test frames
    let colors = [|
        SKColors.DarkRed
        SKColors.DarkGreen
        SKColors.DarkBlue
        SKColors.DarkCyan
        SKColors.DarkMagenta
        SKColors.DarkOrange
    |]

    for i in 0..59 do  // 60 frames = ~1 second at 60fps
        match beginFrame state with
        | Some canvas ->
            // Clear with cycling color
            let color = colors.[i % colors.Length]
            canvas.Clear(color)

            // Draw some shapes
            use paint = new SKPaint()
            paint.Color <- SKColors.White
            paint.IsAntialias <- true

            // Draw frame counter
            paint.TextSize <- 48.0f
            canvas.DrawText($"Frame {i}", 50.0f, 100.0f, paint)

            // Draw a rectangle
            paint.Style <- SKPaintStyle.Fill
            paint.Color <- SKColors.Yellow
            let rect = SKRect.Create(100.0f, 150.0f, 200.0f, 100.0f)
            canvas.DrawRect(rect, paint)

            // Draw a circle
            paint.Color <- SKColors.Cyan
            canvas.DrawCircle(400.0f, 300.0f, 80.0f, paint)

            // Draw some text
            paint.Color <- SKColors.White
            paint.TextSize <- 24.0f
            canvas.DrawText("Composit Graphics Test", 50.0f, 450.0f, paint)
            canvas.DrawText($"Resolution: {state.Width}x{state.Height}", 50.0f, 480.0f, paint)

            match state.Backend with
            | Hardware _ -> canvas.DrawText("Backend: Hardware (EGL/GLES)", 50.0f, 510.0f, paint)
            | Software _ -> canvas.DrawText("Backend: Software", 50.0f, 510.0f, paint)

            endFrame state

            // Take screenshot at specific frames
            if i = 10 then signal "frame_10"
            if i = 30 then signal "frame_30"
            if i = 59 then signal "frame_60"

            // Small delay for visibility
            System.Threading.Thread.Sleep(16)
        | None ->
            printfn "[graphics] Failed to begin frame %d" i

    signal "test_complete"
    printfn "[graphics] Test complete, cleaning up..."
    cleanup state
    printfn "[graphics] Done"
