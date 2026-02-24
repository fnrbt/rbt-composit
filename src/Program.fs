/// Composit - F# Wayland Compositor
/// A minimal compositor that can display real Wayland clients
module Composit.Program

open System
open System.Buffers.Binary
open System.Runtime.InteropServices
open System.Runtime.CompilerServices
open FSharp.NativeInterop
open Composit.WlCore
open Composit.EventLoop
open Composit.Output
open Composit.Backend
open Composit.Display
open Composit.DrmBackend
open Composit.Compositor
open Composit.WindowDecorations
open Composit.Libinput
open Composit.Ui.Render
open Composit.Ui.Apps
open Composit.Ui.Widget
open Composit.Ui.Layout
open Renderer

#nowarn "9"

/// Helper to create Renderer.Rect (since Widget.Rect shadows it)
let inline rendererRect x y w h : Renderer.Types.Rect = { Pos = vec2 x y; Size = vec2 w h }

// ============================================================================
// Native I/O Helpers
// ============================================================================

module Native =
    [<DllImport("libc")>]
    extern int read(int fd, nativeint buf, unativeint count)

    [<DllImport("libc")>]
    extern int write(int fd, nativeint buf, unativeint count)

    [<DllImport("libc")>]
    extern nativeint memcpy(nativeint dest, nativeint src, unativeint n)

    [<DllImport("libc")>]
    extern int mincore(nativeint addr, unativeint length, byte[] vec)

    [<DllImport("libc")>]
    extern int close(int fd)

    [<DllImport("libc")>]
    extern int poll(nativeint fds, uint32 nfds, int timeout)

    // CMSG helpers for receiving file descriptors
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type Iovec =
        val mutable iov_base: nativeint
        val mutable iov_len: unativeint

    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type Msghdr =
        val mutable msg_name: nativeint
        val mutable msg_namelen: uint32
        val mutable msg_iov: nativeint
        val mutable msg_iovlen: unativeint
        val mutable msg_control: nativeint
        val mutable msg_controllen: unativeint
        val mutable msg_flags: int

    [<DllImport("libc", EntryPoint = "recvmsg")>]
    extern int recvmsg(int fd, Msghdr& msg, int flags)

    [<DllImport("libc", EntryPoint = "sendmsg")>]
    extern int sendmsg(int fd, Msghdr& msg, int flags)

    // Non-blocking flag
    let MSG_DONTWAIT = 0x40

// ============================================================================
// Compositor Server
// ============================================================================

/// Grab mode for interactive window operations
type GrabMode =
    | NoGrab
    | MoveGrab of toplevel: XdgToplevel * startX: float * startY: float * origX: int * origY: int
    | ResizeGrab of toplevel: XdgToplevel * startX: float * startY: float * origW: int * origH: int * edges: uint32
    | AppWindowMoveGrab of window: Composit.Ui.Apps.AppWindow * startX: float * startY: float * origX: int * origY: int

/// Drag and drop state
type DragState =
    | NoDrag
    | Dragging of source: WlDataSource option * origin: WlSurface * icon: WlSurface option * serial: uint32 * enterSurface: WlSurface option

type Server = {
    Loop: IoUringEventLoop
    WlDisplay: WlDisplay
    mutable DrmBackend: DrmBackendState option
    CompositorState: CompositorState
    mutable Clients: (Client * int * EventLoop.EventSource option) list  // Client, fd, event source
    mutable Running: bool
    mutable FrameCount: uint64
    mutable UseDrm: bool
    mutable LibinputCtx: LibinputContext option
    /// Pointer position (accumulated from relative motion)
    mutable PointerX: float
    mutable PointerY: float
    /// Screen dimensions for pointer clamping
    mutable ScreenWidth: int
    mutable ScreenHeight: int
    /// Headless framebuffer for software rendering
    mutable HeadlessFramebuffer: byte[] option
    /// Direct fbdev pointer (for virtio-gpu compatibility)
    mutable FbdevPtr: nativeint option
    mutable FbdevFd: int
    /// Current grab mode for interactive move/resize
    mutable Grab: GrabMode
    /// Drag and drop state
    mutable Drag: DragState
    /// Keyboard repeat state
    mutable RepeatKeycode: uint32 option
    mutable RepeatNextTime: int64  // Unix milliseconds for next repeat
    mutable RepeatInDelay: bool    // True if in initial delay, false if in repeat rate
    /// Modifier key state (for keybindings)
    mutable SuperPressed: bool
    /// XKB modifier depressed bitmask (for WS keyboard path)
    mutable ModifiersDepressed: uint32
    /// Built-in app windows
    AppWindows: AppWindowManager
    /// Unified z-order for all windows, first = front/top
    mutable SceneStack: SceneWindow list
    /// Always-on-top panel, not in SceneStack
    mutable PanelWindow: AppWindow option
    /// Launcher popup, rendered on top of panel
    mutable LauncherWindow: AppWindow option
    /// Currently focused window (scene-level focus)
    mutable FocusedWindow: SceneWindow option
    /// Video encoder (for streaming) — GPU (NVENC) or CPU (FFmpeg) backend
    mutable Encoder: EncoderBackend option
    /// WebSocket server (for remote desktop)
    mutable WsServer: Composit.WebSocketServer.WsServer option
}

and EncoderBackend =
    | GlNvenc of Composit.NvencEncoder.GlNvencPipeline
    | GpuNvenc of Composit.NvencEncoder.GpuEncoderPipeline
    | CpuFfmpeg of Composit.Encoder.VideoEncoder

/// Read message from client with possible file descriptors
let readClientMessage (fd: int) : (byte[] * int * int[]) option =
    // Buffer for message data
    let buf = Array.zeroCreate<byte> 4096
    let controlBuf = Array.zeroCreate<byte> 64

    use bufPin = fixed buf
    use controlPin = fixed controlBuf

    let mutable iov = Native.Iovec()
    iov.iov_base <- NativePtr.toNativeInt bufPin
    iov.iov_len <- unativeint buf.Length

    use iovPin = fixed &iov

    let mutable msg = Native.Msghdr()
    msg.msg_iov <- NativePtr.toNativeInt iovPin
    msg.msg_iovlen <- 1un
    msg.msg_control <- NativePtr.toNativeInt controlPin
    msg.msg_controllen <- unativeint controlBuf.Length

    let n = Native.recvmsg(fd, &msg, Native.MSG_DONTWAIT)
    if n <= 0 then
        // n = 0 means disconnected, n < 0 means error (including EAGAIN/EWOULDBLOCK for no data)
        // Return None only for disconnect (n = 0)
        if n = 0 then None else Some (buf, 0, [||])  // Empty read for EAGAIN
    else
        // Check for file descriptor in control message
        // Multiple fds may be packed in the control buffer
        let recvFds =
            if msg.msg_controllen > 0un then
                // CMSG header: len (8 bytes), level (4), type (4), then data
                // For SCM_RIGHTS, data is one or more fds (4 bytes each)
                let cmsgLen = int (NativePtr.read (NativePtr.ofNativeInt<unativeint> msg.msg_control))
                if cmsgLen >= 20 then  // Header (16) + at least one fd (4)
                    let dataLen = cmsgLen - 16  // Number of bytes of fd data
                    let numFds = dataLen / 4
                    [|
                        for i in 0 .. numFds - 1 do
                            let fdPtr = msg.msg_control + nativeint (16 + i * 4)
                            NativePtr.read (NativePtr.ofNativeInt<int> fdPtr)
                    |]
                else [||]
            else [||]

        Some (buf, n, recvFds)

/// Send data to client
let sendToClient (fd: int) (data: byte[]) (len: int) =
    use pin = fixed data
    Native.write(fd, NativePtr.toNativeInt pin, unativeint len) |> ignore

/// Send data to client with a file descriptor via SCM_RIGHTS
let sendToClientWithFd (clientFd: int) (data: byte[]) (len: int) (sendFd: int) =
    use dataPin = fixed data

    let mutable iov = Native.Iovec()
    iov.iov_base <- NativePtr.toNativeInt dataPin
    iov.iov_len <- unativeint len

    use iovPin = fixed &iov

    // Control message buffer: cmsghdr (16 bytes on 64-bit) + fd (4 bytes)
    // cmsghdr: cmsg_len (8 bytes), cmsg_level (4), cmsg_type (4)
    let controlBuf = Array.zeroCreate<byte> 24
    use controlPin = fixed controlBuf

    // Write cmsg_len = 20 (header size 16 + data size 4)
    BinaryPrimitives.WriteUInt64LittleEndian(Span(controlBuf, 0, 8), 20UL)
    // Write cmsg_level = SOL_SOCKET = 1
    BinaryPrimitives.WriteInt32LittleEndian(Span(controlBuf, 8, 4), 1)
    // Write cmsg_type = SCM_RIGHTS = 1
    BinaryPrimitives.WriteInt32LittleEndian(Span(controlBuf, 12, 4), 1)
    // Write the fd
    BinaryPrimitives.WriteInt32LittleEndian(Span(controlBuf, 16, 4), sendFd)

    let mutable msg = Native.Msghdr()
    msg.msg_iov <- NativePtr.toNativeInt iovPin
    msg.msg_iovlen <- 1un
    msg.msg_control <- NativePtr.toNativeInt controlPin
    msg.msg_controllen <- 24un

    Native.sendmsg(clientFd, &msg, 0) |> ignore

/// Save framebuffer as PPM (easily converted to PNG)
let saveFramebufferAsPpm (path: string) (fb: byte[]) (width: int) (height: int) =
    use file = System.IO.File.Create(path)
    use writer = new System.IO.StreamWriter(file)
    writer.WriteLine($"P6")
    writer.WriteLine($"{width} {height}")
    writer.WriteLine("255")
    writer.Flush()

    // Convert BGRA to RGB
    let rgb = Array.zeroCreate<byte> (width * height * 3)
    for y in 0..height-1 do
        for x in 0..width-1 do
            let srcOff = (y * width + x) * 4
            let dstOff = (y * width + x) * 3
            rgb.[dstOff] <- fb.[srcOff + 2]      // R (from BGRA position 2)
            rgb.[dstOff + 1] <- fb.[srcOff + 1]  // G
            rgb.[dstOff + 2] <- fb.[srcOff]      // B
    file.Write(rgb, 0, rgb.Length)
    printfn "[screenshot] Saved %s (%dx%d)" path width height

/// Save a small thumbnail and output as base64 for serial extraction
let saveFramebufferThumbnail (fb: byte[]) (width: int) (height: int) (scale: int) =
    let thumbW = width / scale
    let thumbH = height / scale

    // Create PPM in memory
    use ms = new System.IO.MemoryStream()
    use writer = new System.IO.StreamWriter(ms)
    writer.WriteLine("P6")
    writer.WriteLine($"{thumbW} {thumbH}")
    writer.WriteLine("255")
    writer.Flush()

    // Downscale and convert BGRA to RGB
    for y in 0..thumbH-1 do
        for x in 0..thumbW-1 do
            let srcX = x * scale
            let srcY = y * scale
            let srcOff = (srcY * width + srcX) * 4
            ms.WriteByte(fb.[srcOff + 2])  // R
            ms.WriteByte(fb.[srcOff + 1])  // G
            ms.WriteByte(fb.[srcOff])      // B

    // Output as base64
    let data = ms.ToArray()
    let b64 = Convert.ToBase64String(data)
    printfn "[thumbnail] Size: %dx%d, %d bytes, base64: %d chars" thumbW thumbH data.Length b64.Length
    printfn "THUMBNAIL_BASE64_START"
    printfn "%s" b64
    printfn "THUMBNAIL_BASE64_END"

/// Helper to draw a surface buffer at a given position using Memory<byte> for zero-copy access
let inline drawSurfaceBufferFromMemory (fbPixels: Span<uint32>) (width: int) (height: int) (memory: Memory<byte>) (stride: int) (bufWidth: int) (bufHeight: int) (dstX: int) (dstY: int) =
    let srcSpan = memory.Span
    for y in 0..bufHeight-1 do
        let dstRowY = dstY + y
        if dstRowY >= 0 && dstRowY < height then
            let srcRow = srcSpan.Slice(y * stride, bufWidth * 4)
            let srcPixels = MemoryMarshal.Cast<byte, uint32>(srcRow)
            for x in 0..bufWidth-1 do
                let dstColX = dstX + x
                if dstColX >= 0 && dstColX < width then
                    let pixel = srcPixels.[x]
                    // Simple alpha blending (if alpha < 255, blend)
                    let alpha = int ((pixel >>> 24) &&& 0xffu)
                    if alpha = 255 then
                        fbPixels.[dstRowY * width + dstColX] <- pixel
                    elif alpha > 0 then
                        let dst = fbPixels.[dstRowY * width + dstColX]
                        let srcR = int ((pixel >>> 16) &&& 0xffu)
                        let srcG = int ((pixel >>> 8) &&& 0xffu)
                        let srcB = int (pixel &&& 0xffu)
                        let dstR = int ((dst >>> 16) &&& 0xffu)
                        let dstG = int ((dst >>> 8) &&& 0xffu)
                        let dstB = int (dst &&& 0xffu)
                        let outR = (srcR * alpha + dstR * (255 - alpha)) / 255
                        let outG = (srcG * alpha + dstG * (255 - alpha)) / 255
                        let outB = (srcB * alpha + dstB * (255 - alpha)) / 255
                        fbPixels.[dstRowY * width + dstColX] <- 0xff000000u ||| (uint32 outR <<< 16) ||| (uint32 outG <<< 8) ||| uint32 outB

/// Helper to draw a surface buffer at a given position
let inline drawSurfaceBuffer (fbPixels: Span<uint32>) (width: int) (height: int) (buffer: WlBuffer) (dstX: int) (dstY: int) =
    if buffer.Width > 0 && buffer.Height > 0 then
        match buffer.Data with
        | Some (ShmData(memory, stride)) ->
            drawSurfaceBufferFromMemory fbPixels width height memory stride buffer.Width buffer.Height dstX dstY

        | Some (DmaBufGpu _) ->
            // GPU buffers cannot be rendered in software path
            // Would need to be composited via GPU
            ()

        | None ->
            // Legacy fallback: use RawData pointer
            if buffer.RawData <> 0n then
                let bufferSize = buffer.Height * buffer.Stride
                if bufferSize > 0 && bufferSize < 100_000_000 then
                    let srcSpan = Span<byte>(buffer.RawData.ToPointer(), bufferSize)
                    for y in 0..buffer.Height-1 do
                        let dstRowY = dstY + y
                        if dstRowY >= 0 && dstRowY < height then
                            let srcRow = srcSpan.Slice(y * buffer.Stride, buffer.Width * 4)
                            let srcPixels = MemoryMarshal.Cast<byte, uint32>(srcRow)
                            for x in 0..buffer.Width-1 do
                                let dstColX = dstX + x
                                if dstColX >= 0 && dstColX < width then
                                    let pixel = srcPixels.[x]
                                    let alpha = int ((pixel >>> 24) &&& 0xffu)
                                    if alpha = 255 then
                                        fbPixels.[dstRowY * width + dstColX] <- pixel
                                    elif alpha > 0 then
                                        let dst = fbPixels.[dstRowY * width + dstColX]
                                        let srcR = int ((pixel >>> 16) &&& 0xffu)
                                        let srcG = int ((pixel >>> 8) &&& 0xffu)
                                        let srcB = int (pixel &&& 0xffu)
                                        let dstR = int ((dst >>> 16) &&& 0xffu)
                                        let dstG = int ((dst >>> 8) &&& 0xffu)
                                        let dstB = int (dst &&& 0xffu)
                                        let outR = (srcR * alpha + dstR * (255 - alpha)) / 255
                                        let outG = (srcG * alpha + dstG * (255 - alpha)) / 255
                                        let outB = (srcB * alpha + dstB * (255 - alpha)) / 255
                                        fbPixels.[dstRowY * width + dstColX] <- 0xff000000u ||| (uint32 outR <<< 16) ||| (uint32 outG <<< 8) ||| uint32 outB

/// Calculate layer surface position based on anchor and margins
let calculateLayerSurfacePosition (ls: WlLayerSurface) (screenW: int) (screenH: int) =
    let anchor = ls.Anchor
    let mutable x = 0
    let mutable y = 0

    // Horizontal positioning
    if anchor &&& LayerShellAnchor.Left <> 0u && anchor &&& LayerShellAnchor.Right <> 0u then
        // Anchored both left and right - stretch
        x <- ls.MarginLeft
    elif anchor &&& LayerShellAnchor.Left <> 0u then
        x <- ls.MarginLeft
    elif anchor &&& LayerShellAnchor.Right <> 0u then
        x <- screenW - ls.Width - ls.MarginRight
    else
        // Centered horizontally
        x <- (screenW - ls.Width) / 2

    // Vertical positioning
    if anchor &&& LayerShellAnchor.Top <> 0u && anchor &&& LayerShellAnchor.Bottom <> 0u then
        // Anchored both top and bottom - stretch
        y <- ls.MarginTop
    elif anchor &&& LayerShellAnchor.Top <> 0u then
        y <- ls.MarginTop
    elif anchor &&& LayerShellAnchor.Bottom <> 0u then
        y <- screenH - ls.Height - ls.MarginBottom
    else
        // Centered vertically
        y <- (screenH - ls.Height) / 2

    (x, y)

/// Draw layer surfaces for a specific layer
let drawLayerSurfaces (fbPixels: Span<uint32>) (width: int) (height: int) (server: Server) (layer: uint32) =
    for ls in server.CompositorState.LayerSurfaces do
        if ls.Layer = layer && ls.Configured && ls.Surface.Mapped then
            let x, y = calculateLayerSurfacePosition ls width height
            match ls.Surface.Current.Buffer with
            | Some buffer -> drawSurfaceBuffer fbPixels width height buffer x y
            | None -> ()

// =============================================================================
// Skia Scene Graph Rendering
// =============================================================================

/// Convert WlBuffer to SurfaceBuffer for scene graph (legacy compatibility)
let wlBufferToSurface (buffer: WlBuffer) : SurfaceBuffer =
    { Data = buffer.RawData; Width = buffer.Width; Height = buffer.Height; Stride = buffer.Stride }

/// Emit a Blit command for a client surface buffer onto a DrawContext
let drawSurfaceToContext (ctx: DrawContext) (buffer: WlBuffer) (x: float32) (y: float32) =
    if buffer.Width > 0 && buffer.Height > 0 then
        match buffer.Data with
        | Some (ShmData(memory, stride)) ->
            let expectedSize = stride * buffer.Height
            if memory.Length >= expectedSize then
                use handle = memory.Pin()
                let ptr = NativePtr.toNativeInt (NativePtr.ofVoidPtr<byte> handle.Pointer)
                // stride is in bytes; Framebuffer.fromNative assumes tightly packed uint32 (stride = w*4)
                // For SHM buffers the stride should match width * 4
                let fb = Framebuffer.fromNative ptr buffer.Width buffer.Height
                ctx.Emit(Blit(fb, vec2 (float x) (float y), 1.0))

        | Some (DmaBufGpu(_planes, _textureOpt)) ->
            // GPU path placeholder - DmaBuf requires GPU context
            ()

        | None ->
            // Legacy fallback: use RawData pointer if available
            if buffer.RawData <> 0n then
                let fb = Framebuffer.fromNative buffer.RawData buffer.Width buffer.Height
                ctx.Emit(Blit(fb, vec2 (float x) (float y), 1.0))

/// Compositor font (loaded once)
let mutable private compositorFont : Text.FontData option = None

let getCompositorFont () =
    match compositorFont with
    | Some f -> f
    | None ->
        let f = Text.loadFontFile "./NotoSans-Regular.ttf"
        compositorFont <- Some f
        f

/// Lighten/darken a color by offset (clamped to 0-255)
let private adjustColor (c: Color) (offset: int) : Color =
    let clamp v = byte (max 0 (min 255 v))
    Color.rgb (clamp (int c.R + offset)) (clamp (int c.G + offset)) (clamp (int c.B + offset))

/// Draw BeOS-style beveled border frame
/// Real BeOS: raised frame with highlight (bright) on top-left, shadow (dark) on bottom-right
/// Each layer goes from outer (most contrast) to inner (least contrast)
let drawBeosBorder (ctx: DrawContext) (geom: DecorationGeometry) (isActive: bool) =
    let t = Composit.Ui.Theme.active
    let ox, oy, ow, oh = geom.OuterX, geom.OuterY, geom.OuterWidth, geom.OuterHeight
    let tbh = t.TitleBarHeight
    let baseColor = if isActive then t.ActiveBorderColor else t.InactiveBorderColor

    // Fill background behind border
    let outerRect = rendererRect (float ox) (float (oy + tbh)) (float ow) (float (oh - tbh))
    ctx.Emit(FillRect(outerRect, baseColor))

    // 5 bevel layers for raised frame:
    // Each layer has (highlight, shadow) — highlight=top+left, shadow=bottom+right
    // High contrast needed to survive H.264 compression
    let layers = [|
        (Color.white,              adjustColor baseColor (-160))   // Layer 0: outermost — white hi, very dark sh
        (adjustColor baseColor 50, adjustColor baseColor (-120))   // Layer 1
        (adjustColor baseColor 30, adjustColor baseColor (-80))    // Layer 2: middle
        (adjustColor baseColor 15, adjustColor baseColor (-40))    // Layer 3
        (adjustColor baseColor 5,  adjustColor baseColor (-20))    // Layer 4: innermost — subtle
    |]
    for i in 0..min (t.BorderWidth - 1) 4 do
        let hi, sh = layers.[i]
        let bx, by = ox + i, oy + tbh + i
        let bw, bh = ow - i * 2, oh - tbh - i * 2
        // Top + Left = highlight (bright)
        ctx.Emit(Line(vec2 (float bx) (float by), vec2 (float (bx+bw-1)) (float by), hi, 1.0<px>))
        ctx.Emit(Line(vec2 (float bx) (float (by+1)), vec2 (float bx) (float (by+bh-1)), hi, 1.0<px>))
        // Bottom + Right = shadow (dark)
        ctx.Emit(Line(vec2 (float (bx+1)) (float (by+bh-1)), vec2 (float (bx+bw-1)) (float (by+bh-1)), sh, 1.0<px>))
        ctx.Emit(Line(vec2 (float (bx+bw-1)) (float (by+1)), vec2 (float (bx+bw-1)) (float (by+bh-2)), sh, 1.0<px>))

/// Draw BeOS-style tab with gradient and proper buttons
let drawBeosTab (ctx: DrawContext) (geom: DecorationGeometry) (title: string) (isActive: bool) =
    let t = Composit.Ui.Theme.active
    let font = getCompositorFont()
    let fontSize = 12.0
    let titleTextWidth = int (Text.measureWidth font fontSize title)
    let bs = t.ButtonSize
    let tabW = min (bs + 8 + titleTextWidth + 8 + bs + 8) geom.OuterWidth
    let tabX = geom.OuterX
    let tabY = geom.OuterY
    let tabH = t.TitleBarHeight

    // Tab gradient fill
    let gradTop = if isActive then t.ActiveTabGradientTop else t.InactiveTabGradientTop
    let gradBot = if isActive then t.ActiveTabGradientBottom else t.InactiveTabGradientBottom
    let tabMid = if isActive then t.ActiveTabColor else t.InactiveTabColor
    // Solid base
    ctx.Emit(FillRect(rendererRect (float tabX) (float tabY) (float tabW) (float tabH), tabMid))
    // Gradient overlay
    let tabPath = [
        PathSeg.MoveTo(vec2 (float tabX) (float tabY))
        PathSeg.LineTo(vec2 (float (tabX + tabW)) (float tabY))
        PathSeg.LineTo(vec2 (float (tabX + tabW)) (float (tabY + tabH)))
        PathSeg.LineTo(vec2 (float tabX) (float (tabY + tabH)))
        PathSeg.Close
    ]
    ctx.Emit(FillPath(tabPath,
        LinearGradient(vec2 0.0 (float tabY), vec2 0.0 (float (tabY + tabH)),
            [ { Offset = 0.0; StopColor = gradTop }; { Offset = 1.0; StopColor = gradBot } ],
            SpreadMode.Pad),
        FillRule.NonZero))

    // Tab bevel — 2 layers: outer bright/dark, inner mid
    let tabHi = adjustColor tabMid 64
    let tabMidHi = adjustColor tabMid 35
    let tabMidSh = adjustColor tabMid (-40)
    let tabSh = adjustColor tabMid (-80)
    // Outer highlight (top+left)
    ctx.Emit(Line(vec2 (float tabX) (float tabY), vec2 (float (tabX+tabW-1)) (float tabY), tabHi, 1.0<px>))
    ctx.Emit(Line(vec2 (float tabX) (float (tabY+1)), vec2 (float tabX) (float (tabY+tabH-1)), tabHi, 1.0<px>))
    // Inner highlight
    ctx.Emit(Line(vec2 (float (tabX+1)) (float (tabY+1)), vec2 (float (tabX+tabW-2)) (float (tabY+1)), tabMidHi, 1.0<px>))
    ctx.Emit(Line(vec2 (float (tabX+1)) (float (tabY+2)), vec2 (float (tabX+1)) (float (tabY+tabH-2)), tabMidHi, 1.0<px>))
    // Outer shadow (bottom+right)
    ctx.Emit(Line(vec2 (float tabX) (float (tabY+tabH-1)), vec2 (float (tabX+tabW-1)) (float (tabY+tabH-1)), tabSh, 1.0<px>))
    ctx.Emit(Line(vec2 (float (tabX+tabW-1)) (float tabY), vec2 (float (tabX+tabW-1)) (float (tabY+tabH-1)), tabSh, 1.0<px>))
    // Inner shadow
    ctx.Emit(Line(vec2 (float (tabX+1)) (float (tabY+tabH-2)), vec2 (float (tabX+tabW-2)) (float (tabY+tabH-2)), tabMidSh, 1.0<px>))
    ctx.Emit(Line(vec2 (float (tabX+tabW-2)) (float (tabY+1)), vec2 (float (tabX+tabW-2)) (float (tabY+tabH-2)), tabMidSh, 1.0<px>))

    // Close button (left side of tab) — beveled square with dot pattern
    let cbx = tabX + 4
    let cby = tabY + (tabH - bs) / 2
    let btnBg = adjustColor tabMid (-16)
    ctx.Emit(FillRect(rendererRect (float cbx) (float cby) (float bs) (float bs), btnBg))
    // Button bevel (2-layer raised)
    ctx.Emit(Line(vec2 (float cbx) (float cby), vec2 (float (cbx+bs-1)) (float cby), tabHi, 1.0<px>))
    ctx.Emit(Line(vec2 (float cbx) (float (cby+1)), vec2 (float cbx) (float (cby+bs-1)), tabHi, 1.0<px>))
    ctx.Emit(Line(vec2 (float cbx) (float (cby+bs-1)), vec2 (float (cbx+bs-1)) (float (cby+bs-1)), tabSh, 1.0<px>))
    ctx.Emit(Line(vec2 (float (cbx+bs-1)) (float cby), vec2 (float (cbx+bs-1)) (float (cby+bs-1)), tabSh, 1.0<px>))

    // Zoom button (right side of tab) — beveled with overlapping rectangles
    let zbx = tabX + tabW - bs - 4
    let zby = cby
    ctx.Emit(FillRect(rendererRect (float zbx) (float zby) (float bs) (float bs), btnBg))
    ctx.Emit(Line(vec2 (float zbx) (float zby), vec2 (float (zbx+bs-1)) (float zby), tabHi, 1.0<px>))
    ctx.Emit(Line(vec2 (float zbx) (float (zby+1)), vec2 (float zbx) (float (zby+bs-1)), tabHi, 1.0<px>))
    ctx.Emit(Line(vec2 (float zbx) (float (zby+bs-1)), vec2 (float (zbx+bs-1)) (float (zby+bs-1)), tabSh, 1.0<px>))
    ctx.Emit(Line(vec2 (float (zbx+bs-1)) (float zby), vec2 (float (zbx+bs-1)) (float (zby+bs-1)), tabSh, 1.0<px>))
    // Zoom glyph: small inner rectangle (BeOS zoom shows overlapping rects)
    let zix, ziy = zbx + 3, zby + 3
    let ziw, zih = bs - 6, bs - 6
    ctx.Emit(StrokeRect(rendererRect (float zix) (float ziy) (float ziw) (float zih), tabSh, 1.0<px>))

    // Title text
    let titleColor = if isActive then t.ActiveTitleText else t.InactiveTitleText
    let titleX = float (cbx + bs + 6)
    let titleY = float (tabY + tabH / 2 + 4)
    ctx.SetFill(Solid titleColor)
    ctx.SetFont(font, fontSize)
    ctx.FillText(titleX, titleY, title)

/// Draw window decorations to a DrawContext
let drawDecorationsToContext (ctx: DrawContext) (geom: DecorationGeometry) (title: string) (isActive: bool) =
    let t = Composit.Ui.Theme.active
    match t.TabStyle with
    | Composit.Ui.Theme.Tab ->
        // BeOS style: beveled border frame + gradient tab
        drawBeosBorder ctx geom isActive
        drawBeosTab ctx geom title isActive
    | Composit.Ui.Theme.FullWidth ->
        // Modern style: rounded border + full-width title bar
        let borderColor = if isActive then t.ActiveBorderColor else t.InactiveBorderColor
        let titleBarColor = if isActive then t.ActiveTabColor else t.InactiveTabColor
        let titleColor = if isActive then t.ActiveTitleText else t.InactiveTitleText
        let bw = t.BorderWidth
        let tbh = t.TitleBarHeight
        let cr = t.WindowCornerRadius

        // Outer frame
        let outerRect = rendererRect (float geom.OuterX) (float geom.OuterY) (float geom.OuterWidth) (float geom.OuterHeight)
        ctx.Emit(FillRoundedRect(outerRect, cr * 1.0<px>, borderColor))

        // Title bar
        let titleRect = rendererRect
                            (float (geom.OuterX + bw))
                            (float (geom.OuterY + bw))
                            (float (geom.OuterWidth - bw * 2))
                            (float tbh)
        ctx.Emit(FillRoundedRect(titleRect, 2.0<px>, titleBarColor))

        // Title text
        let font = getCompositorFont()
        let fontSize = 13.0
        let titleX = float (geom.OuterX + bw + 10)
        let titleY = float (geom.OuterY + bw + tbh / 2 + 4)
        ctx.SetFill(Solid titleColor)
        ctx.SetFont(font, fontSize)
        ctx.FillText(titleX, titleY, title)

        // Buttons
        let btnRect (br: WindowDecorations.ButtonRect) =
            rendererRect (float br.Left) (float br.Top) (float br.Width) (float br.Height)
        ctx.Emit(FillRoundedRect(btnRect geom.CloseButtonRect, float t.ButtonRadius * 1.0<px>, t.ErrorColor))
        ctx.Emit(FillRoundedRect(btnRect geom.MaximizeButtonRect, float t.ButtonRadius * 1.0<px>, t.SuccessColor))
        ctx.Emit(FillRoundedRect(btnRect geom.MinimizeButtonRect, float t.ButtonRadius * 1.0<px>, t.WarningColor))

/// Track last cursor shape sent to web clients (avoids redundant messages)
let mutable private lastSentCursorShape = 255uy

/// Render entire scene to a DrawContext
let renderScene (ctx: DrawContext) (server: Server) (width: int) (height: int) =
    // Clear to desktop background color from theme
    ctx.Clear(Composit.Ui.Theme.active.DesktopColor)

    // Layer shell: background
    for ls in server.CompositorState.LayerSurfaces do
        if ls.Layer = LayerShellLayer.Background && ls.Configured && ls.Surface.Mapped then
            let x, y = calculateLayerSurfacePosition ls width height
            match ls.Surface.Current.Buffer with
            | Some buffer -> drawSurfaceToContext ctx buffer (float32 x) (float32 y)
            | None -> ()

    // Layer shell: bottom
    for ls in server.CompositorState.LayerSurfaces do
        if ls.Layer = LayerShellLayer.Bottom && ls.Configured && ls.Surface.Mapped then
            let x, y = calculateLayerSurfacePosition ls width height
            match ls.Surface.Current.Buffer with
            | Some buffer -> drawSurfaceToContext ctx buffer (float32 x) (float32 y)
            | None -> ()

    // Unified scene stack (back to front)
    let focusedId = server.FocusedWindow |> Option.map SceneWindow.id
    for sw in List.rev server.SceneStack do
        match sw with
        | WaylandWindow toplevel ->
            let surface = toplevel.XdgSurface.Surface
            if surface.Mapped then
                let isFullscreen = toplevel.States.Contains(XdgToplevelState.Fullscreen)
                let useSSD = not isFullscreen && not toplevel.UseClientDecorations
                let geomX = toplevel.XdgSurface.GeometryX
                let geomY = toplevel.XdgSurface.GeometryY
                let surfaceX, surfaceY =
                    if useSSD then
                        toplevel.X + WindowDecorations.BorderWidth - geomX,
                        toplevel.Y + WindowDecorations.TitleBarHeight + WindowDecorations.BorderWidth - geomY
                    elif isFullscreen then
                        toplevel.X - geomX, toplevel.Y - geomY
                    else
                        toplevel.X - geomX, toplevel.Y - geomY

                if useSSD then
                    match surface.Current.Buffer with
                    | Some buffer ->
                        let gw = if toplevel.XdgSurface.GeometryWidth > 0 then toplevel.XdgSurface.GeometryWidth else buffer.Width
                        let gh = if toplevel.XdgSurface.GeometryHeight > 0 then toplevel.XdgSurface.GeometryHeight else buffer.Height
                        let contentX = toplevel.X + WindowDecorations.BorderWidth
                        let contentY = toplevel.Y + WindowDecorations.TitleBarHeight + WindowDecorations.BorderWidth
                        let geom = WindowDecorations.calculateGeometry contentX contentY gw gh
                        let isActive = focusedId = Some (SceneWindow.id sw)
                        drawDecorationsToContext ctx geom toplevel.Title isActive
                    | None -> ()

                match surface.Current.Buffer with
                | Some buffer -> drawSurfaceToContext ctx buffer (float32 surfaceX) (float32 surfaceY)
                | None -> ()

                for subsurface in server.CompositorState.Subsurfaces do
                    if subsurface.Parent.Id = surface.Id then
                        match subsurface.Surface.Current.Buffer with
                        | Some buffer ->
                            let subX = surfaceX + subsurface.X
                            let subY = surfaceY + subsurface.Y
                            drawSurfaceToContext ctx buffer (float32 subX) (float32 subY)
                        | None -> ()

        | BuiltinWindow window ->
            let appFb = renderAppWindowToFramebuffer window
            let contentX = window.X + WindowDecorations.BorderWidth
            let contentY = window.Y + WindowDecorations.TitleBarHeight + WindowDecorations.BorderWidth
            let geom = WindowDecorations.calculateGeometry contentX contentY window.Width window.Height
            let isActive = focusedId = Some (SceneWindow.id sw)
            drawDecorationsToContext ctx geom window.Title isActive
            ctx.Emit(Blit(appFb, vec2 (float contentX) (float contentY), 1.0))

    // Popups
    for popup in List.rev server.CompositorState.Popups do
        let surface = popup.XdgSurface.Surface
        if surface.Mapped then
            match surface.Current.Buffer with
            | Some buffer -> drawSurfaceToContext ctx buffer (float32 popup.X) (float32 popup.Y)
            | None -> ()

    // Layer shell: top
    for ls in server.CompositorState.LayerSurfaces do
        if ls.Layer = LayerShellLayer.Top && ls.Configured && ls.Surface.Mapped then
            let x, y = calculateLayerSurfacePosition ls width height
            match ls.Surface.Current.Buffer with
            | Some buffer -> drawSurfaceToContext ctx buffer (float32 x) (float32 y)
            | None -> ()

    // Panel (always on top, no decorations)
    match server.PanelWindow with
    | Some panel ->
        let appFb = renderAppWindowToFramebuffer panel
        ctx.Emit(Blit(appFb, vec2 (float panel.X) (float panel.Y), 1.0))
    | None -> ()

    // Launcher popup (on top of panel, no decorations)
    match server.LauncherWindow with
    | Some launcher when launcher.Height > 0 ->
        let appFb = renderAppWindowToFramebuffer launcher
        ctx.Emit(Blit(appFb, vec2 (float launcher.X) (float launcher.Y), 1.0))
    | _ -> ()

    // Layer shell: overlay
    for ls in server.CompositorState.LayerSurfaces do
        if ls.Layer = LayerShellLayer.Overlay && ls.Configured && ls.Surface.Mapped then
            let x, y = calculateLayerSurfacePosition ls width height
            match ls.Surface.Current.Buffer with
            | Some buffer -> drawSurfaceToContext ctx buffer (float32 x) (float32 y)
            | None -> ()

    // Drag icon
    match server.Drag with
    | Dragging(_, _, Some iconSurface, _, _) when iconSurface.Current.Buffer.IsSome ->
        let buffer = iconSurface.Current.Buffer.Value
        drawSurfaceToContext ctx buffer (float32 (int server.PointerX)) (float32 (int server.PointerY))
    | _ -> ()

    // Cursor — remoting mode sends shape to web client instead of rendering
    match server.WsServer with
    | Some ws ->
        let cursorByte =
            if server.CompositorState.CursorHidden then 0uy
            else
                match server.CompositorState.CurrentCursorShape with
                | Some shape -> byte shape
                | None -> 1uy  // default arrow
        if cursorByte <> lastSentCursorShape then
            ws.SendCursorShape(cursorByte)
            lastSentCursorShape <- cursorByte
    | None ->
        // Non-remoting: render cursor in video frame
        match server.CompositorState.Cursor.Surface with
        | Some cursorSurface when cursorSurface.Current.Buffer.IsSome ->
            let buffer = cursorSurface.Current.Buffer.Value
            let cursorX = int server.PointerX - server.CompositorState.Cursor.HotspotX
            let cursorY = int server.PointerY - server.CompositorState.Cursor.HotspotY
            drawSurfaceToContext ctx buffer (float32 cursorX) (float32 cursorY)
        | _ ->
            let r = rendererRect (float server.PointerX) (float server.PointerY) 8.0 8.0
            ctx.Emit(FillRect(r, Color.white))

/// Raster backend (created once, reused per frame)
let mutable private rasterBackend : Backend option = None

let getRasterBackend () =
    match rasterBackend with
    | Some b -> b
    | None ->
        let b = Raster.create()
        rasterBackend <- Some b
        b

/// Persistent GL backend for GPU compositing (created once at startup if available)
let mutable private gpuBackend : GlBackend.PersistentGlBackend option = None

/// Try to create the GPU compositing backend
let tryInitGpuBackend (w: int) (h: int) =
    try
        let gb = GlBackend.createPersistent w h
        gpuBackend <- Some gb
        printfn "[renderer] GPU compositing backend initialized (%dx%d)" w h
        true
    with ex ->
        eprintfn "[renderer] GPU backend unavailable, using raster: %s" ex.Message
        false

/// Track whether the FBO was rendered but not read back to HeadlessFramebuffer
let mutable private fbNeedsReadback = false

/// Render to headless framebuffer using renderer.
/// When skipReadback=true (GPU encode path), renders to FBO but skips glReadPixels.
let renderToHeadless (server: Server) (skipReadback: bool) =
    match server.HeadlessFramebuffer with
    | Some fb ->
        let width = server.ScreenWidth
        let height = server.ScreenHeight

        // Build scene as command list
        let ctx = DrawContext()
        renderScene ctx server width height
        let cmds = ctx.ToCmds()

        match gpuBackend with
        | Some gpu ->
            // GPU path: render via GL backend
            gpu.Backend.Init width height
            gpu.Backend.Submit cmds
            gpu.Backend.Finish() |> ignore
            if skipReadback then
                // GPU encode path: scene is in FBO texture, encoding grabs it via CUDA-GL interop
                fbNeedsReadback <- true
            else
                // Read back pixels into the headless framebuffer
                fbNeedsReadback <- false
                let resultFb = gpu.Readback()
                let srcSpan = resultFb.Px.Span
                use fbHandle = fixed fb
                let dstPtr = NativePtr.toNativeInt fbHandle
                let dstFb = Framebuffer.fromNative dstPtr width height
                let dstSpan = dstFb.Px.Span
                srcSpan.CopyTo(dstSpan)
        | None ->
            // Software path: render via raster backend directly into framebuffer
            fbNeedsReadback <- false
            let backend = getRasterBackend()
            use fbHandle = fixed fb
            let fbPtr = NativePtr.toNativeInt fbHandle
            let targetFb = Framebuffer.fromNative fbPtr width height
            backend.InitInto targetFb
            backend.Submit cmds
            backend.Finish() |> ignore
    | None ->
        if server.FrameCount = 1UL then
            printfn "[renderer] WARNING: No headless framebuffer available"

/// Lazily readback FBO to HeadlessFramebuffer (for screencopy/screenshots when GPU encode skipped readback)
let readbackIfNeeded (server: Server) =
    if fbNeedsReadback then
        fbNeedsReadback <- false
        match server.HeadlessFramebuffer, gpuBackend with
        | Some fb, Some gpu ->
            let width = server.ScreenWidth
            let height = server.ScreenHeight
            let resultFb = gpu.Readback()
            let srcSpan = resultFb.Px.Span
            use fbHandle = fixed fb
            let dstPtr = NativePtr.toNativeInt fbHandle
            let dstFb = Framebuffer.fromNative dstPtr width height
            let dstSpan = dstFb.Px.Span
            srcSpan.CopyTo(dstSpan)
        | _ -> ()

/// Composite surfaces to nativeint framebuffer using renderer
let compositeSurfacesRenderer (server: Server) (fb: nativeint) (_fbStride: int) (fbWidth: int) (fbHeight: int) =
    // Build scene as command list
    let ctx = DrawContext()
    renderScene ctx server fbWidth fbHeight
    let cmds = ctx.ToCmds()

    match gpuBackend with
    | Some gpu ->
        // GPU path
        gpu.Backend.Init fbWidth fbHeight
        gpu.Backend.Submit cmds
        gpu.Backend.Finish() |> ignore
        let resultFb = gpu.Readback()
        let srcSpan = resultFb.Px.Span
        let dstFb = Framebuffer.fromNative fb fbWidth fbHeight
        let dstSpan = dstFb.Px.Span
        srcSpan.CopyTo(dstSpan)
    | None ->
        // Software path
        let backend = getRasterBackend()
        let targetFb = Framebuffer.fromNative fb fbWidth fbHeight
        backend.InitInto targetFb
        backend.Submit cmds
        backend.Finish() |> ignore

/// Result of hit testing a point against toplevels with decorations
type TopLevelHitResult =
    | NoToplevelHit
    | ClientAreaHit of toplevel: XdgToplevel * relX: int * relY: int
    | DecorationHit of toplevel: XdgToplevel * hit: DecorationHit

/// Find toplevel under cursor with decoration-aware hit testing
let hitTestToplevels (toplevels: XdgToplevel list) (x: float) (y: float) : TopLevelHitResult =
    let px = int x
    let py = int y

    // Test in front-to-back order (first in list is topmost)
    toplevels
    |> List.tryPick (fun toplevel ->
        let surface = toplevel.XdgSurface.Surface
        if not surface.Mapped then None
        else
            let isFullscreen = toplevel.States.Contains(XdgToplevelState.Fullscreen)
            let useSSD = not isFullscreen && not toplevel.UseClientDecorations
            let geomX = toplevel.XdgSurface.GeometryX
            let geomY = toplevel.XdgSurface.GeometryY
            let gw = if toplevel.XdgSurface.GeometryWidth > 0 then toplevel.XdgSurface.GeometryWidth else toplevel.Width
            let gh = if toplevel.XdgSurface.GeometryHeight > 0 then toplevel.XdgSurface.GeometryHeight else toplevel.Height

            if useSSD then
                // SSD: hit test against decoration geometry
                let contentX = toplevel.X + WindowDecorations.BorderWidth
                let contentY = toplevel.Y + WindowDecorations.TitleBarHeight + WindowDecorations.BorderWidth
                let geom = WindowDecorations.calculateGeometry contentX contentY gw gh

                if px >= geom.OuterX && px < geom.OuterX + geom.OuterWidth &&
                   py >= geom.OuterY && py < geom.OuterY + geom.OuterHeight then
                    let hit = WindowDecorations.hitTest geom x y
                    match hit with
                    | WindowDecorations.NoHit ->
                        let relX = px - contentX + geomX
                        let relY = py - contentY + geomY
                        if relX >= 0 && relX < gw && relY >= 0 && relY < gh then
                            Some (ClientAreaHit(toplevel, relX, relY))
                        else
                            None
                    | _ ->
                        Some (DecorationHit(toplevel, hit))
                else
                    None
            else
                // CSD or fullscreen: hit test against full buffer area (includes shadows)
                // The surface is drawn at (toplevel.X - geomX, toplevel.Y - geomY)
                let bufW, bufH =
                    match surface.Current.Buffer with
                    | Some buf -> buf.Width, buf.Height
                    | None -> gw + geomX, gh + geomY
                let surfX = toplevel.X - geomX
                let surfY = toplevel.Y - geomY
                if px >= surfX && px < surfX + bufW &&
                   py >= surfY && py < surfY + bufH then
                    let relX = px - surfX
                    let relY = py - surfY
                    Some (ClientAreaHit(toplevel, relX, relY))
                else
                    None)
    |> Option.defaultValue NoToplevelHit


/// Send xdg_toplevel configure with Activated state added or removed
let sendActivatedState (server: Server) (toplevel: XdgToplevel) (activated: bool) =
    let surface = toplevel.XdgSurface.Surface
    match findClientForSurface server.CompositorState.Clients surface.Id with
    | Some client ->
        if activated then
            toplevel.States <- toplevel.States.Add(XdgToplevelState.Activated)
        else
            toplevel.States <- toplevel.States.Remove(XdgToplevelState.Activated)
        let serial = CompositorState.nextSerial server.CompositorState
        toplevel.XdgSurface.ConfigureSerial <- serial
        let statesArray = toplevel.States |> Set.toArray
        let mutable off = 0
        // Send 0x0 to let the client keep its current size (only state change)
        off <- Events.xdgToplevelConfigure client.SendBuffer off toplevel.Id 0 0 statesArray
        off <- Events.xdgSurfaceConfigure client.SendBuffer off toplevel.XdgSurface.Id serial
        client.SendOffset <- off
        if client.SendOffset > 0 then
            sendToClient client.Fd client.SendBuffer client.SendOffset
    | None -> ()

// ============================================================================
// Unified Scene Graph Helpers
// ============================================================================

/// Result of hit testing a point against the unified scene stack
type SceneHitResult =
    | NoSceneHit
    | SceneToplevelClientHit of XdgToplevel * relX: int * relY: int
    | SceneDecorationHit of SceneWindow * DecorationHit
    | SceneBuiltinClientHit of AppWindow

/// Hit test the unified scene stack (front-to-back order)
let hitTestScene (sceneStack: SceneWindow list) (x: float) (y: float) : SceneHitResult =
    let px = int x
    let py = int y

    sceneStack
    |> List.tryPick (fun sw ->
        match sw with
        | WaylandWindow toplevel ->
            let surface = toplevel.XdgSurface.Surface
            if not surface.Mapped then None
            else
                let isFullscreen = toplevel.States.Contains(XdgToplevelState.Fullscreen)
                let useSSD = not isFullscreen && not toplevel.UseClientDecorations
                let geomX = toplevel.XdgSurface.GeometryX
                let geomY = toplevel.XdgSurface.GeometryY
                let gw = if toplevel.XdgSurface.GeometryWidth > 0 then toplevel.XdgSurface.GeometryWidth else toplevel.Width
                let gh = if toplevel.XdgSurface.GeometryHeight > 0 then toplevel.XdgSurface.GeometryHeight else toplevel.Height

                if useSSD then
                    let contentX = toplevel.X + WindowDecorations.BorderWidth
                    let contentY = toplevel.Y + WindowDecorations.TitleBarHeight + WindowDecorations.BorderWidth
                    let geom = WindowDecorations.calculateGeometry contentX contentY gw gh
                    if px >= geom.OuterX && px < geom.OuterX + geom.OuterWidth &&
                       py >= geom.OuterY && py < geom.OuterY + geom.OuterHeight then
                        let hit = WindowDecorations.hitTest geom x y
                        match hit with
                        | WindowDecorations.NoHit ->
                            let relX = px - contentX + geomX
                            let relY = py - contentY + geomY
                            if relX >= 0 && relX < gw && relY >= 0 && relY < gh then
                                Some (SceneToplevelClientHit(toplevel, relX, relY))
                            else None
                        | _ -> Some (SceneDecorationHit(sw, hit))
                    else None
                else
                    let bufW, bufH =
                        match surface.Current.Buffer with
                        | Some buf -> buf.Width, buf.Height
                        | None -> gw + geomX, gh + geomY
                    let surfX = toplevel.X - geomX
                    let surfY = toplevel.Y - geomY
                    if px >= surfX && px < surfX + bufW &&
                       py >= surfY && py < surfY + bufH then
                        let relX = px - surfX
                        let relY = py - surfY
                        Some (SceneToplevelClientHit(toplevel, relX, relY))
                    else None

        | BuiltinWindow w ->
            let contentX = w.X + WindowDecorations.BorderWidth
            let contentY = w.Y + WindowDecorations.TitleBarHeight + WindowDecorations.BorderWidth
            let geom = WindowDecorations.calculateGeometry contentX contentY w.Width w.Height
            if px >= geom.OuterX && px < geom.OuterX + geom.OuterWidth &&
               py >= geom.OuterY && py < geom.OuterY + geom.OuterHeight then
                let hit = WindowDecorations.hitTest geom x y
                match hit with
                | WindowDecorations.NoHit ->
                    if px >= contentX && px < contentX + w.Width && py >= contentY && py < contentY + w.Height then
                        Some (SceneBuiltinClientHit w)
                    else None
                | _ -> Some (SceneDecorationHit(sw, hit))
            else None)
    |> Option.defaultValue NoSceneHit

/// Set focus to a new SceneWindow (or None to unfocus all).
/// Handles keyboard leave/enter, activated/deactivated state for Wayland windows,
/// and clears CompositorState.FocusedSurface when a BuiltinWindow has focus.
let setFocus (server: Server) (newFocus: SceneWindow option) =
    let oldFocus = server.FocusedWindow
    let sameWindow =
        match oldFocus, newFocus with
        | Some o, Some n -> SceneWindow.id o = SceneWindow.id n
        | None, None -> true
        | _ -> false
    if sameWindow then () else

    // Leave old Wayland window
    match oldFocus with
    | Some (WaylandWindow oldTl) ->
        let oldSurface = oldTl.XdgSurface.Surface
        match findClientForSurface server.CompositorState.Clients oldSurface.Id with
        | Some oldClient ->
            sendKeyboardLeave oldClient server.CompositorState oldSurface
            if oldClient.SendOffset > 0 then
                sendToClient oldClient.Fd oldClient.SendBuffer oldClient.SendOffset
                oldClient.SendOffset <- 0
        | None -> ()
        sendActivatedState server oldTl false
    | _ -> ()

    // Enter new Wayland window
    match newFocus with
    | Some (WaylandWindow newTl) ->
        let newSurface = newTl.XdgSurface.Surface
        server.CompositorState.FocusedSurface <- Some newSurface
        match findClientForSurface server.CompositorState.Clients newSurface.Id with
        | Some newClient ->
            sendKeyboardEnter newClient server.CompositorState newSurface
            if newClient.SendOffset > 0 then
                sendToClient newClient.Fd newClient.SendBuffer newClient.SendOffset
                newClient.SendOffset <- 0
            // Send current modifier state after enter (required by many clients)
            sendKeyboardModifiers newClient server.CompositorState server.ModifiersDepressed 0u 0u 0u
            if newClient.SendOffset > 0 then
                sendToClient newClient.Fd newClient.SendBuffer newClient.SendOffset
                newClient.SendOffset <- 0
            sendSelectionOffer newClient server.CompositorState
            if newClient.SendOffset > 0 then
                sendToClient newClient.Fd newClient.SendBuffer newClient.SendOffset
                newClient.SendOffset <- 0
            sendPrimarySelectionOffer newClient server.CompositorState
            if newClient.SendOffset > 0 then
                sendToClient newClient.Fd newClient.SendBuffer newClient.SendOffset
                newClient.SendOffset <- 0
        | None -> ()
        sendActivatedState server newTl true
    | Some (BuiltinWindow _) ->
        server.CompositorState.FocusedSurface <- None
    | None ->
        server.CompositorState.FocusedSurface <- None

    server.FocusedWindow <- newFocus

/// Raise a SceneWindow to the front of SceneStack.
/// Also keeps CompositorState.Toplevels in sync for Wayland windows.
let raiseSceneWindow (server: Server) (sw: SceneWindow) =
    let swId = SceneWindow.id sw
    server.SceneStack <- sw :: (server.SceneStack |> List.filter (fun s -> SceneWindow.id s <> swId))
    match sw with
    | WaylandWindow tl ->
        server.CompositorState.Toplevels <-
            tl :: (server.CompositorState.Toplevels |> List.filter (fun t -> t.Id <> tl.Id))
    | BuiltinWindow _ -> ()

/// Sync SceneStack with newly-mapped / unmapped Wayland toplevels.
/// Call once per frame before rendering.
let syncSceneStack (server: Server) =
    // Add newly-mapped toplevels not yet in SceneStack
    let existingTlIds =
        server.SceneStack |> List.choose (function WaylandWindow tl -> Some tl.Id | _ -> None) |> Set.ofList
    for tl in server.CompositorState.Toplevels do
        if tl.XdgSurface.Surface.Mapped && not (existingTlIds.Contains tl.Id) then
            server.SceneStack <- WaylandWindow tl :: server.SceneStack

    // Remove unmapped/gone toplevels from SceneStack
    let activeTlIds =
        server.CompositorState.Toplevels
        |> List.filter (fun tl -> tl.XdgSurface.Surface.Mapped)
        |> List.map (fun tl -> tl.Id) |> Set.ofList
    server.SceneStack <-
        server.SceneStack |> List.filter (function
            | WaylandWindow tl -> activeTlIds.Contains tl.Id
            | BuiltinWindow _ -> true)

    // If focused window was removed, pick next visible window or None
    match server.FocusedWindow with
    | Some (WaylandWindow tl) when not (activeTlIds.Contains tl.Id) ->
        let next = server.SceneStack |> List.tryFind SceneWindow.isVisible
        setFocus server next
    | _ -> ()

/// Auto-focus first mapped surface if nothing is focused at scene level
let updateFocus (server: Server) =
    // Only auto-focus if no window is focused at all (scene level)
    if server.FocusedWindow.IsNone && server.CompositorState.FocusedSurface.IsNone then
        // Find first mapped toplevel in SceneStack and focus it
        match server.SceneStack |> List.tryFind (function WaylandWindow tl -> tl.XdgSurface.Surface.Mapped | _ -> false) with
        | Some sw ->
            setFocus server (Some sw)
            raiseSceneWindow server sw
        | None -> ()

/// Main render loop iteration
let renderFrame (server: Server) =
    server.FrameCount <- server.FrameCount + 1UL

    // Flush stdout occasionally
    if server.FrameCount % 60UL = 0UL then
        Console.Out.Flush()

    // Tick built-in app windows (updates clock, system stats, etc.)
    server.AppWindows.Tick()

    // Sync scene stack with Wayland toplevel lifecycle
    syncSceneStack server

    // Check for surfaces that need focus
    updateFocus server

    match server.DrmBackend with
    | Some drm ->
        // Render to DRM framebuffer via dumb buffer (more compatible than GBM)
        for output in drm.Outputs do
            if output.DumbPtr <> 0n && output.DumbFb <> 0u then
                // Use dumb buffer - directly mapped, no GBM needed
                if server.FrameCount = 1UL then
                    printfn "[drm-debug] Using dumb buffer: ptr=%x pitch=%d FB=%d" (int64 output.DumbPtr) output.DumbPitch output.DumbFb

                compositeSurfacesRenderer server output.DumbPtr output.DumbPitch output.Mode.HDisplay output.Mode.VDisplay

                // Debug: check first pixel after rendering
                if server.FrameCount = 1UL then
                    let pixel = NativePtr.read (NativePtr.ofNativeInt<uint32> output.DumbPtr)
                    printfn "[drm-debug] First pixel after render: 0x%08X" pixel

                // Set CRTC to display the dumb buffer
                let ret = DrmBackend.DrmBackendImpl.setModeSync drm.DrmFd output.Crtc.Id output.DumbFb output.Connector.Id output.Mode
                if server.FrameCount = 1UL then
                    printfn "[drm-debug] setModeSync (dumb) returned: %d" ret

                let time = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
                for (client, _, _) in server.Clients do
                    sendFrameCallbacks client server.CompositorState time
                    if client.SendOffset > 0 then
                        sendToClient client.Fd client.SendBuffer client.SendOffset
                        client.SendOffset <- 0
            else
                // Fallback to GBM if dumb buffer not available
                match output.CurrentBo with
                | Some bo ->
                    match Gbm.GbmBo.map bo 0 0 output.Mode.HDisplay output.Mode.VDisplay (int Gbm.GbmTransfer.Write) with
                    | Some (ptr, stride, mapData) ->
                        compositeSurfacesRenderer server ptr stride output.Mode.HDisplay output.Mode.VDisplay
                        Gbm.GbmBo.unmap bo mapData
                        if output.CurrentFb <> 0u then
                            DrmBackend.DrmBackendImpl.setModeSync drm.DrmFd output.Crtc.Id output.CurrentFb output.Connector.Id output.Mode |> ignore
                        let time = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
                        for (client, _, _) in server.Clients do
                            sendFrameCallbacks client server.CompositorState time
                            if client.SendOffset > 0 then
                                sendToClient client.Fd client.SendBuffer client.SendOffset
                                client.SendOffset <- 0
                    | None -> ()
                | None -> ()

    | None ->
        // Headless mode - render to software buffer (skip readback if GPU NVENC will grab texture directly)
        let skipReadback =
            match server.Encoder with
            | Some (GlNvenc _) -> true
            | Some (GpuNvenc p) -> p.GlResource.IsSome
            | _ -> false
        renderToHeadless server skipReadback

        // Send frame callbacks
        let time = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
        for (client, _, _) in server.Clients do
            sendFrameCallbacks client server.CompositorState time
            if client.SendOffset > 0 then
                sendToClient client.Fd client.SendBuffer client.SendOffset
                client.SendOffset <- 0


/// Process messages from a client (callback version for event loop)
let processClientData (server: Server) (client: Client) =
    match readClientMessage client.Fd with
    | None ->
        false
    | Some (buf, len, _) when len = 0 ->
        // No data available (EAGAIN) - this shouldn't happen with event loop, but handle it
        true
    | Some (buf, len, fds) ->
        // Add received fds to client's queue
        for fd in fds do
            client.ReceivedFds.Enqueue(fd)

        // Parse messages
        let mutable off = 0
        while off + 8 <= len do
            let objectId = BitConverter.ToUInt32(buf, off)
            let sizeOp = BitConverter.ToUInt32(buf, off + 4)
            let size = int (sizeOp >>> 16)
            let opcode = uint16 (sizeOp &&& 0xFFFFu)

            if off + size <= len then
                // Reset send buffer
                client.SendOffset <- 0

                // Dispatch message (fd is now obtained from client.ReceivedFds queue inside dispatch)
                dispatchMessage client server.CompositorState objectId opcode buf (off + 8) None

                // Send response if any
                if client.SendOffset > 0 then
                    if client.FdsToSend.Count > 0 then
                        let sendFd = client.FdsToSend.Dequeue()
                        sendToClientWithFd client.Fd client.SendBuffer client.SendOffset sendFd
                    else
                        sendToClient client.Fd client.SendBuffer client.SendOffset

            off <- off + size
        true

/// Handle libinput events
let handleInputEvent (server: Server) (evt: InputEvent) =
    match evt with
    | DeviceAdded(name, hasKb, hasPtr) ->
        printfn "[input] Device added: %s (keyboard=%b, pointer=%b)" name hasKb hasPtr

    | DeviceRemoved name ->
        printfn "[input] Device removed: %s" name

    | KeyboardKey evt ->
        let pressed = (evt.State = KeyState.Pressed)
        printfn "[input] Key %d %s" evt.Keycode (if pressed then "pressed" else "released")

        // Track Super key state (KEY_LEFTMETA = 125, KEY_RIGHTMETA = 126)
        if evt.Keycode = 125u || evt.Keycode = 126u then
            server.SuperPressed <- pressed

        // Handle compositor keybindings (Super+Q = close window)
        // KEY_Q = 16
        let mutable consumedByCompositor = false
        if pressed && server.SuperPressed && evt.Keycode = 16u then
            // Close focused window
            match server.CompositorState.FocusedSurface with
            | Some surface ->
                match server.CompositorState.Toplevels |> List.tryFind (fun tl ->
                    tl.XdgSurface.Surface.Id = surface.Id) with
                | Some toplevel ->
                    match findClientForSurface server.CompositorState.Clients surface.Id with
                    | Some client ->
                        sendToplevelClose client toplevel
                        if client.SendOffset > 0 then
                            sendToClient client.Fd client.SendBuffer client.SendOffset
                        printfn "[keybind] Super+Q: Requesting close for '%s'" toplevel.Title
                        consumedByCompositor <- true
                    | None -> ()
                | None -> ()
            | None -> ()

        // Handle keyboard repeat setup (only for non-consumed keys)
        if not consumedByCompositor && pressed then
            // Start repeat timer: delay=600ms, then rate=25Hz (40ms)
            let now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            server.RepeatKeycode <- Some evt.Keycode
            server.RepeatNextTime <- now + 600L  // Initial delay
            server.RepeatInDelay <- true
        else
            // On release, cancel repeat if it matches the key
            match server.RepeatKeycode with
            | Some keycode when keycode = evt.Keycode ->
                server.RepeatKeycode <- None
            | _ -> ()

        // Send to focused surface's client (unless consumed by compositor)
        if not consumedByCompositor then
            match server.CompositorState.FocusedSurface with
            | Some surface ->
                match findClientForSurface server.CompositorState.Clients surface.Id with
                | Some client ->
                    sendKeyboardKey client server.CompositorState evt.TimeMs evt.Keycode pressed
                    if client.SendOffset > 0 then
                        sendToClient client.Fd client.SendBuffer client.SendOffset
                | None -> ()
            | None -> ()

    | PointerMotion evt ->
        // Check for pointer lock
        let isLocked = server.CompositorState.ActiveLockedPointer.IsSome

        // Update pointer position (with clamping) unless locked
        if not isLocked then
            server.PointerX <- max 0.0 (min (float (server.ScreenWidth - 1)) (server.PointerX + evt.Dx))
            server.PointerY <- max 0.0 (min (float (server.ScreenHeight - 1)) (server.PointerY + evt.Dy))

        // Handle active grab (move/resize)
        match server.Grab with
        | MoveGrab(toplevel, startX, startY, origX, origY) ->
            // Update toplevel position based on pointer delta
            toplevel.X <- origX + int (server.PointerX - startX)
            toplevel.Y <- origY + int (server.PointerY - startY)
        | ResizeGrab(toplevel, startX, startY, origW, origH, edges) ->
            // Calculate new size based on pointer delta and edges
            // Edges: 1=top, 2=bottom, 4=left, 8=right (can be combined)
            let dx = int (server.PointerX - startX)
            let dy = int (server.PointerY - startY)

            let mutable newW = origW
            let mutable newH = origH
            let mutable newX = toplevel.X
            let mutable newY = toplevel.Y

            // Right edge
            if edges &&& 8u <> 0u then
                newW <- max 1 (origW + dx)
            // Left edge
            if edges &&& 4u <> 0u then
                newW <- max 1 (origW - dx)
                newX <- toplevel.X + dx
            // Bottom edge
            if edges &&& 2u <> 0u then
                newH <- max 1 (origH + dy)
            // Top edge
            if edges &&& 1u <> 0u then
                newH <- max 1 (origH - dy)
                newY <- toplevel.Y + dy

            // Apply min/max constraints
            if toplevel.MinWidth > 0 then newW <- max toplevel.MinWidth newW
            if toplevel.MinHeight > 0 then newH <- max toplevel.MinHeight newH
            if toplevel.MaxWidth > 0 then newW <- min toplevel.MaxWidth newW
            if toplevel.MaxHeight > 0 then newH <- min toplevel.MaxHeight newH

            toplevel.Width <- newW
            toplevel.Height <- newH
            if edges &&& 4u <> 0u then toplevel.X <- newX
            if edges &&& 1u <> 0u then toplevel.Y <- newY

            // Send configure to notify client of new size
            match findClientForSurface server.CompositorState.Clients toplevel.XdgSurface.Surface.Id with
            | Some client ->
                let serial = CompositorState.nextSerial server.CompositorState
                toplevel.XdgSurface.ConfigureSerial <- serial
                let statesArray = toplevel.States |> Set.toArray
                let mutable off = 0
                off <- Events.xdgToplevelConfigure client.SendBuffer off toplevel.Id newW newH statesArray
                off <- Events.xdgSurfaceConfigure client.SendBuffer off toplevel.XdgSurface.Id serial
                client.SendOffset <- off
                if client.SendOffset > 0 then
                    sendToClient client.Fd client.SendBuffer client.SendOffset
            | None -> ()
        | AppWindowMoveGrab(appWin, startX, startY, origX, origY) ->
            appWin.X <- origX + int (server.PointerX - startX)
            appWin.Y <- origY + int (server.PointerY - startY)
        | NoGrab -> ()

        // Send relative pointer motion to all registered relative pointers
        let timestampUs = uint64 evt.TimeMs * 1000UL
        let timestampHi = uint32 (timestampUs >>> 32)
        let timestampLo = uint32 timestampUs
        let dxFixed = int (evt.Dx * 256.0)
        let dyFixed = int (evt.Dy * 256.0)

        for relPtr in server.CompositorState.RelativePointers do
            // Find the client that owns this relative pointer
            for client in server.CompositorState.Clients do
                if client.Objects.ContainsKey(relPtr.Id) then
                    let off = Events.relativePointerRelativeMotion client.SendBuffer 0 relPtr.Id timestampHi timestampLo dxFixed dyFixed dxFixed dyFixed
                    client.SendOffset <- off
                    if client.SendOffset > 0 then
                        sendToClient client.Fd client.SendBuffer client.SendOffset

        // If locked, don't send regular motion events
        if isLocked then ()
        else
            let px = int server.PointerX
            let py = int server.PointerY

            // Hit test popups first (they render on top)
            let popupHit =
                server.CompositorState.Popups
                |> List.tryPick (fun popup ->
                    let s = popup.XdgSurface.Surface
                    if s.Mapped then
                        let w, h =
                            match s.Current.Buffer with
                            | Some buf -> buf.Width, buf.Height
                            | None -> popup.Positioner.Width, popup.Positioner.Height
                        if px >= popup.X && px < popup.X + w &&
                           py >= popup.Y && py < popup.Y + h then
                            Some (popup, px - popup.X, py - popup.Y)
                        else None
                    else None)

            let surfaceUnderCursor, relX, relY =
                match popupHit with
                | Some (popup, rx, ry) -> Some popup.XdgSurface.Surface, rx, ry
                | None ->
                    // Hit test unified scene stack
                    let hitResult = hitTestScene server.SceneStack server.PointerX server.PointerY
                    match hitResult with
                    | SceneToplevelClientHit(toplevel, rx, ry) -> Some toplevel.XdgSurface.Surface, rx, ry
                    | _ -> None, 0, 0

            // Handle pointer enter/leave events
            let previousSurface = server.CompositorState.PointerFocusedSurface
            let surfaceChanged =
                match previousSurface, surfaceUnderCursor with
                | None, None -> false
                | Some prev, Some curr -> prev.Id <> curr.Id
                | _ -> true

            if surfaceChanged then
                // Send leave event to old surface
                match previousSurface with
                | Some oldSurface ->
                    match findClientForSurface server.CompositorState.Clients oldSurface.Id with
                    | Some oldClient ->
                        sendPointerLeave oldClient server.CompositorState oldSurface
                        sendPointerFrame oldClient
                        if oldClient.SendOffset > 0 then
                            sendToClient oldClient.Fd oldClient.SendBuffer oldClient.SendOffset
                    | None -> ()
                | None -> ()

                // Send enter event to new surface
                match surfaceUnderCursor with
                | Some newSurface ->
                    match findClientForSurface server.CompositorState.Clients newSurface.Id with
                    | Some newClient ->
                        sendPointerEnter newClient server.CompositorState newSurface relX relY
                        sendPointerFrame newClient
                        if newClient.SendOffset > 0 then
                            sendToClient newClient.Fd newClient.SendBuffer newClient.SendOffset
                    | None -> ()
                | None -> ()

                // Update pointer focus
                server.CompositorState.PointerFocusedSurface <- surfaceUnderCursor

            // Send motion event to current surface
            match surfaceUnderCursor with
            | Some surface ->
                match findClientForSurface server.CompositorState.Clients surface.Id with
                | Some client ->
                    sendPointerMotion client evt.TimeMs relX relY
                    sendPointerFrame client
                    if client.SendOffset > 0 then
                        sendToClient client.Fd client.SendBuffer client.SendOffset
                | None -> ()
            | None -> ()

    | PointerButton evt ->
        let pressed = (evt.State = ButtonState.Pressed)
        printfn "[input] Button %d %s at (%.0f, %.0f)" evt.Button (if pressed then "pressed" else "released") server.PointerX server.PointerY

        // Release grab on button release (left button = 0x110 = BTN_LEFT)
        if not pressed && evt.Button = 0x110u then
            match server.Grab with
            | MoveGrab(toplevel, _, _, _, _) ->
                printfn "[grab] Ended move grab for toplevel %d" toplevel.Id
                server.Grab <- NoGrab
            | ResizeGrab(toplevel, _, _, _, _, _) ->
                printfn "[grab] Ended resize grab for toplevel %d" toplevel.Id
                server.Grab <- NoGrab
            | AppWindowMoveGrab _ ->
                server.Grab <- NoGrab
            | NoGrab -> ()

        let px = int server.PointerX
        let py = int server.PointerY

        // Hit test popups first (they render on top)
        let popupHit =
            server.CompositorState.Popups
            |> List.tryFind (fun popup ->
                let s = popup.XdgSurface.Surface
                if s.Mapped then
                    let w, h =
                        match s.Current.Buffer with
                        | Some buf -> buf.Width, buf.Height
                        | None -> popup.Positioner.Width, popup.Positioner.Height
                    px >= popup.X && px < popup.X + w &&
                    py >= popup.Y && py < popup.Y + h
                else false)

        match popupHit with
        | Some popup ->
            // Click inside popup — deliver button event to popup surface
            let surface = popup.XdgSurface.Surface
            match findClientForSurface server.CompositorState.Clients surface.Id with
            | Some client ->
                sendPointerButton client server.CompositorState evt.TimeMs evt.Button pressed
                sendPointerFrame client
                if client.SendOffset > 0 then
                    sendToClient client.Fd client.SendBuffer client.SendOffset
            | None -> ()
        | None ->

        // Click outside all popups — dismiss them
        if pressed && not server.CompositorState.Popups.IsEmpty then
            for popup in server.CompositorState.Popups do
                match findClientForSurface server.CompositorState.Clients popup.XdgSurface.Surface.Id with
                | Some client ->
                    client.SendOffset <- Events.xdgPopupDone client.SendBuffer 0 popup.Id
                    if client.SendOffset > 0 then
                        sendToClient client.Fd client.SendBuffer client.SendOffset
                        client.SendOffset <- 0
                | None -> ()

        // Hit test unified scene stack
        let sceneHit = hitTestScene server.SceneStack server.PointerX server.PointerY

        match sceneHit with
        | SceneToplevelClientHit(toplevel, relX, relY) ->
            let surface = toplevel.XdgSurface.Surface
            let sw = WaylandWindow toplevel

            if pressed then
                setFocus server (Some sw)
                raiseSceneWindow server sw

            // Send button event to client
            match findClientForSurface server.CompositorState.Clients surface.Id with
            | Some client ->
                sendPointerButton client server.CompositorState evt.TimeMs evt.Button pressed
                sendPointerFrame client
                if client.SendOffset > 0 then
                    sendToClient client.Fd client.SendBuffer client.SendOffset
            | None -> ()

        | SceneBuiltinClientHit appWin ->
            if pressed then
                let sw = BuiltinWindow appWin
                setFocus server (Some sw)
                raiseSceneWindow server sw
                // Dispatch click to widget tree
                let contentX = appWin.X + WindowDecorations.BorderWidth
                let contentY = appWin.Y + WindowDecorations.TitleBarHeight + WindowDecorations.BorderWidth
                let localX = float32 (px - contentX)
                let localY = float32 (py - contentY)
                let widget = appWin.Builder()
                let bounds = { X = 0.0f; Y = 0.0f; Width = float32 appWin.Width; Height = float32 appWin.Height }
                let layoutNode = Composit.Ui.Layout.layout widget bounds
                let (onClick, _) = Composit.Ui.Layout.hitTest layoutNode localX localY
                match onClick with
                | Some handler -> handler(); appWin.NeedsRedraw <- true
                | None -> ()

        | SceneDecorationHit(sw, decorationHit) ->
            if pressed then
                setFocus server (Some sw)
                raiseSceneWindow server sw

                match decorationHit with
                | WindowDecorations.CloseButton ->
                    match sw with
                    | WaylandWindow toplevel ->
                        printfn "[decoration] Close button clicked for '%s'" toplevel.Title
                        match findClientForSurface server.CompositorState.Clients toplevel.XdgSurface.Surface.Id with
                        | Some client ->
                            sendToplevelClose client toplevel
                            if client.SendOffset > 0 then
                                sendToClient client.Fd client.SendBuffer client.SendOffset
                        | None -> ()
                    | BuiltinWindow _ -> ()

                | WindowDecorations.MaximizeButton ->
                    match sw with
                    | WaylandWindow toplevel ->
                        printfn "[decoration] Maximize button clicked for '%s'" toplevel.Title
                        let isMaximized = toplevel.States.Contains(XdgToplevelState.Maximized)
                        if isMaximized then
                            toplevel.States <- toplevel.States.Remove(XdgToplevelState.Maximized)
                        else
                            toplevel.States <- toplevel.States.Add(XdgToplevelState.Maximized)
                        match findClientForSurface server.CompositorState.Clients toplevel.XdgSurface.Surface.Id with
                        | Some client ->
                            let serial = CompositorState.nextSerial server.CompositorState
                            toplevel.XdgSurface.ConfigureSerial <- serial
                            let statesArray = toplevel.States |> Set.toArray
                            let mutable off = 0
                            off <- Events.xdgToplevelConfigure client.SendBuffer off toplevel.Id toplevel.Width toplevel.Height statesArray
                            off <- Events.xdgSurfaceConfigure client.SendBuffer off toplevel.XdgSurface.Id serial
                            client.SendOffset <- off
                            if client.SendOffset > 0 then
                                sendToClient client.Fd client.SendBuffer client.SendOffset
                        | None -> ()
                    | BuiltinWindow _ -> ()

                | WindowDecorations.MinimizeButton ->
                    match sw with
                    | WaylandWindow toplevel ->
                        printfn "[decoration] Minimize button clicked for '%s'" toplevel.Title
                        toplevel.XdgSurface.Surface.Mapped <- false
                    | BuiltinWindow _ -> ()

                | WindowDecorations.TitleBar ->
                    if evt.Button = 0x110u then
                        match sw with
                        | WaylandWindow toplevel ->
                            server.Grab <- MoveGrab(toplevel, server.PointerX, server.PointerY, toplevel.X, toplevel.Y)
                            printfn "[grab] Started move grab for '%s' via title bar" toplevel.Title
                        | BuiltinWindow appWin ->
                            server.Grab <- AppWindowMoveGrab(appWin, server.PointerX, server.PointerY, appWin.X, appWin.Y)

                | WindowDecorations.Border edge ->
                    match sw with
                    | WaylandWindow toplevel ->
                        if evt.Button = 0x110u then
                            let edges =
                                match edge with
                                | WindowDecorations.Top -> 1u
                                | WindowDecorations.Bottom -> 2u
                                | WindowDecorations.Left -> 4u
                                | WindowDecorations.Right -> 8u
                                | WindowDecorations.TopLeft -> 5u
                                | WindowDecorations.TopRight -> 9u
                                | WindowDecorations.BottomLeft -> 6u
                                | WindowDecorations.BottomRight -> 10u
                            server.Grab <- ResizeGrab(toplevel, server.PointerX, server.PointerY, toplevel.Width, toplevel.Height, edges)
                            printfn "[grab] Started resize grab for '%s' via border (edges=%d)" toplevel.Title edges
                    | BuiltinWindow _ -> ()

                | WindowDecorations.NoHit -> ()

        | NoSceneHit -> ()

    | PointerScroll evt ->
        // Find surface under cursor for scroll events
        match server.CompositorState.PointerFocusedSurface with
        | Some surface ->
            match findClientForSurface server.CompositorState.Clients surface.Id with
            | Some client ->
                // Send axis events for each axis that has data
                // Convert scroll value to fixed 24.8 format (multiply by 256)
                // Wayland expects values in surface-local pixels
                match evt.Vertical with
                | Some v ->
                    let fixedValue = int (v * 256.0 * 10.0)  // Scale up for better precision
                    sendPointerAxis client evt.TimeMs 0u fixedValue  // 0 = vertical
                | None -> ()

                match evt.Horizontal with
                | Some h ->
                    let fixedValue = int (h * 256.0 * 10.0)
                    sendPointerAxis client evt.TimeMs 1u fixedValue  // 1 = horizontal
                | None -> ()

                sendPointerFrame client
                if client.SendOffset > 0 then
                    sendToClient client.Fd client.SendBuffer client.SendOffset
            | None -> ()
        | None -> ()

    | TouchDown evt ->
        printfn "[input] Touch down slot=%d at (%.0f, %.0f)" evt.Slot evt.X evt.Y

        // Scale coordinates to screen dimensions
        let x = int (evt.X * float server.ScreenWidth / 1920.0)
        let y = int (evt.Y * float server.ScreenHeight / 1080.0)

        // Find window under touch point
        let sceneHit = hitTestScene server.SceneStack (float x) (float y)
        match sceneHit with
        | SceneToplevelClientHit(toplevel, relX, relY) ->
            let surface = toplevel.XdgSurface.Surface
            match findClientForSurface server.CompositorState.Clients surface.Id with
            | Some client ->
                sendTouchDown client server.CompositorState surface evt.TimeMs evt.Slot relX relY
                sendTouchFrame client
                if client.SendOffset > 0 then
                    sendToClient client.Fd client.SendBuffer client.SendOffset
            | None -> ()
        | _ -> ()

    | TouchUp evt ->
        printfn "[input] Touch up slot=%d" evt.Slot

        // Send touch up to focused surface
        match server.CompositorState.FocusedSurface with
        | Some surface ->
            match findClientForSurface server.CompositorState.Clients surface.Id with
            | Some client ->
                sendTouchUp client server.CompositorState evt.TimeMs evt.Slot
                sendTouchFrame client
                if client.SendOffset > 0 then
                    sendToClient client.Fd client.SendBuffer client.SendOffset
            | None -> ()
        | None -> ()

    | TouchMotion evt ->
        // Scale coordinates
        let x = int (evt.X * float server.ScreenWidth / 1920.0)
        let y = int (evt.Y * float server.ScreenHeight / 1080.0)

        // Find window and send motion
        let sceneHit = hitTestScene server.SceneStack (float x) (float y)
        match sceneHit with
        | SceneToplevelClientHit(toplevel, relX, relY) ->
            let surface = toplevel.XdgSurface.Surface
            match findClientForSurface server.CompositorState.Clients surface.Id with
            | Some client ->
                sendTouchMotion client evt.TimeMs evt.Slot relX relY
                sendTouchFrame client
                if client.SendOffset > 0 then
                    sendToClient client.Fd client.SendBuffer client.SendOffset
            | None -> ()
        | _ -> ()

    | TouchFrame ->
        // Frame event is already sent after each touch event above
        ()

    | TouchCancel ->
        printfn "[input] Touch cancel"
        // Send cancel to all clients with touch objects
        for (client, _, _) in server.Clients do
            sendTouchCancel client
            if client.SendOffset > 0 then
                sendToClient client.Fd client.SendBuffer client.SendOffset

/// Process WebSocket input messages (remote desktop)
let processWsInput (server: Server) =
    match server.WsServer with
    | None -> ()
    | Some ws ->
        let messages = ws.PollInput()
        if messages.IsEmpty then ()
        else
        let time = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
        for msg in messages do
            match msg with
            | Composit.Streaming.MouseMove(x, y) ->
                // Set absolute pointer position
                server.PointerX <- max 0.0 (min (float (server.ScreenWidth - 1)) (float x))
                server.PointerY <- max 0.0 (min (float (server.ScreenHeight - 1)) (float y))

                let px = int server.PointerX
                let py = int server.PointerY

                // Handle active grab (move/resize)
                match server.Grab with
                | MoveGrab(toplevel, startX, startY, origX, origY) ->
                    toplevel.X <- origX + int (server.PointerX - startX)
                    toplevel.Y <- origY + int (server.PointerY - startY)
                | ResizeGrab(toplevel, startX, startY, origW, origH, edges) ->
                    let dx = int (server.PointerX - startX)
                    let dy = int (server.PointerY - startY)
                    let mutable newW = origW
                    let mutable newH = origH
                    if edges &&& 8u <> 0u then newW <- max 1 (origW + dx)
                    if edges &&& 4u <> 0u then newW <- max 1 (origW - dx)
                    if edges &&& 2u <> 0u then newH <- max 1 (origH + dy)
                    if edges &&& 1u <> 0u then newH <- max 1 (origH - dy)
                    if toplevel.MinWidth > 0 then newW <- max toplevel.MinWidth newW
                    if toplevel.MinHeight > 0 then newH <- max toplevel.MinHeight newH
                    if toplevel.MaxWidth > 0 then newW <- min toplevel.MaxWidth newW
                    if toplevel.MaxHeight > 0 then newH <- min toplevel.MaxHeight newH
                    toplevel.Width <- newW
                    toplevel.Height <- newH
                    match findClientForSurface server.CompositorState.Clients toplevel.XdgSurface.Surface.Id with
                    | Some client ->
                        let serial = CompositorState.nextSerial server.CompositorState
                        toplevel.XdgSurface.ConfigureSerial <- serial
                        let statesArray = toplevel.States |> Set.toArray
                        let mutable off = 0
                        off <- Events.xdgToplevelConfigure client.SendBuffer off toplevel.Id newW newH statesArray
                        off <- Events.xdgSurfaceConfigure client.SendBuffer off toplevel.XdgSurface.Id serial
                        client.SendOffset <- off
                        if client.SendOffset > 0 then
                            sendToClient client.Fd client.SendBuffer client.SendOffset
                    | None -> ()
                | AppWindowMoveGrab(appWin, startX, startY, origX, origY) ->
                    appWin.X <- origX + int (server.PointerX - startX)
                    appWin.Y <- origY + int (server.PointerY - startY)
                | NoGrab -> ()

                // Hit test popups first (they render on top)
                let popupHit =
                    server.CompositorState.Popups
                    |> List.tryPick (fun popup ->
                        let s = popup.XdgSurface.Surface
                        if s.Mapped then
                            let w, h =
                                match s.Current.Buffer with
                                | Some buf -> buf.Width, buf.Height
                                | None -> popup.Positioner.Width, popup.Positioner.Height
                            if px >= popup.X && px < popup.X + w &&
                               py >= popup.Y && py < popup.Y + h then
                                Some (popup, px - popup.X, py - popup.Y)
                            else None
                        else None)

                let surfaceUnderCursor, relX, relY =
                    match popupHit with
                    | Some (popup, rx, ry) -> Some popup.XdgSurface.Surface, rx, ry
                    | None ->
                        let sceneHit = hitTestScene server.SceneStack server.PointerX server.PointerY
                        match sceneHit with
                        | SceneToplevelClientHit(toplevel, rx, ry) -> Some toplevel.XdgSurface.Surface, rx, ry
                        | _ -> None, 0, 0

                // Handle pointer enter/leave events
                let previousSurface = server.CompositorState.PointerFocusedSurface
                let surfaceChanged =
                    match previousSurface, surfaceUnderCursor with
                    | None, None -> false
                    | Some prev, Some curr -> prev.Id <> curr.Id
                    | _ -> true

                if surfaceChanged then
                    // Send leave to old surface
                    match previousSurface with
                    | Some oldSurface ->
                        match findClientForSurface server.CompositorState.Clients oldSurface.Id with
                        | Some oldClient ->
                            sendPointerLeave oldClient server.CompositorState oldSurface
                            sendPointerFrame oldClient
                            if oldClient.SendOffset > 0 then
                                sendToClient oldClient.Fd oldClient.SendBuffer oldClient.SendOffset
                        | None -> ()
                    | None -> ()

                    // Send enter to new surface
                    match surfaceUnderCursor with
                    | Some newSurface ->
                        match findClientForSurface server.CompositorState.Clients newSurface.Id with
                        | Some newClient ->
                            sendPointerEnter newClient server.CompositorState newSurface relX relY
                            sendPointerFrame newClient
                            if newClient.SendOffset > 0 then
                                sendToClient newClient.Fd newClient.SendBuffer newClient.SendOffset
                        | None -> ()
                    | None -> ()

                    server.CompositorState.PointerFocusedSurface <- surfaceUnderCursor

                // Send motion event
                match surfaceUnderCursor with
                | Some surface ->
                    match findClientForSurface server.CompositorState.Clients surface.Id with
                    | Some client ->
                        sendPointerMotion client time relX relY
                        sendPointerFrame client
                        if client.SendOffset > 0 then
                            sendToClient client.Fd client.SendBuffer client.SendOffset
                    | None -> ()
                | None -> ()

            | Composit.Streaming.MouseButton(button, pressed) ->
                // Map web client button codes to evdev: 1→BTN_LEFT(0x110), 2→BTN_RIGHT(0x111), 3→BTN_MIDDLE(0x112)
                let evdevButton = uint32 (0x10F + button)

                // Release grab on button release
                if not pressed && evdevButton = 0x110u then
                    match server.Grab with
                    | MoveGrab _ | ResizeGrab _ | AppWindowMoveGrab _ -> server.Grab <- NoGrab
                    | NoGrab -> ()

                let px = int server.PointerX
                let py = int server.PointerY

                // Hit test popups first
                let popupHit =
                    server.CompositorState.Popups
                    |> List.tryFind (fun popup ->
                        let s = popup.XdgSurface.Surface
                        if s.Mapped then
                            let w, h =
                                match s.Current.Buffer with
                                | Some buf -> buf.Width, buf.Height
                                | None -> popup.Positioner.Width, popup.Positioner.Height
                            px >= popup.X && px < popup.X + w &&
                            py >= popup.Y && py < popup.Y + h
                        else false)

                match popupHit with
                | Some popup ->
                    let surface = popup.XdgSurface.Surface
                    match findClientForSurface server.CompositorState.Clients surface.Id with
                    | Some client ->
                        sendPointerButton client server.CompositorState time evdevButton pressed
                        sendPointerFrame client
                        if client.SendOffset > 0 then
                            sendToClient client.Fd client.SendBuffer client.SendOffset
                    | None -> ()
                | None ->

                // Dismiss popups on click outside
                if pressed && not server.CompositorState.Popups.IsEmpty then
                    for popup in server.CompositorState.Popups do
                        match findClientForSurface server.CompositorState.Clients popup.XdgSurface.Surface.Id with
                        | Some client ->
                            client.SendOffset <- Events.xdgPopupDone client.SendBuffer 0 popup.Id
                            if client.SendOffset > 0 then
                                sendToClient client.Fd client.SendBuffer client.SendOffset
                                client.SendOffset <- 0
                        | None -> ()

                // Check launcher popup first (on top of panel)
                let launcherHit =
                    match server.LauncherWindow with
                    | Some lw when lw.Height > 0 ->
                        px >= lw.X && px < lw.X + lw.Width &&
                        py >= lw.Y && py < lw.Y + lw.Height
                    | _ -> false

                if launcherHit && pressed then
                    match server.LauncherWindow with
                    | Some lw ->
                        let localX = float32 (px - lw.X)
                        let localY = float32 (py - lw.Y)
                        let widget = lw.Builder()
                        let bounds = { X = 0.0f; Y = 0.0f; Width = float32 lw.Width; Height = float32 lw.Height }
                        let layoutNode = Composit.Ui.Layout.layout widget bounds
                        let (onClick, _) = Composit.Ui.Layout.hitTest layoutNode localX localY
                        match onClick with
                        | Some handler -> handler(); lw.NeedsRedraw <- true
                        | None -> ()
                    | None -> ()

                // Check panel (absorbs clicks, no focus change)
                let panelHit =
                    match server.PanelWindow with
                    | Some panel ->
                        px >= panel.X && px < panel.X + panel.Width &&
                        py >= panel.Y && py < panel.Y + panel.Height
                    | None -> false

                if panelHit && pressed && not launcherHit then
                    match server.PanelWindow with
                    | Some panel ->
                        let localX = float32 (px - panel.X)
                        let localY = float32 (py - panel.Y)
                        let widget = panel.Builder()
                        let bounds = { X = 0.0f; Y = 0.0f; Width = float32 panel.Width; Height = float32 panel.Height }
                        let layoutNode = Composit.Ui.Layout.layout widget bounds
                        let (onClick, _) = Composit.Ui.Layout.hitTest layoutNode localX localY
                        match onClick with
                        | Some handler ->
                            handler(); panel.NeedsRedraw <- true
                            // Panel toggle may have opened/closed launcher
                            match server.LauncherWindow with Some lw -> lw.NeedsRedraw <- true | None -> ()
                        | None -> ()
                    | None -> ()

                // Close launcher if clicking outside both panel and launcher
                if pressed && not panelHit && not launcherHit then
                    Composit.Ui.Apps.DesktopPanel.closeLauncher()

                if not panelHit && not launcherHit then
                    // Hit test unified scene stack
                    let sceneHit = hitTestScene server.SceneStack server.PointerX server.PointerY

                    match sceneHit with
                    | SceneToplevelClientHit(toplevel, relX, relY) ->
                        let surface = toplevel.XdgSurface.Surface
                        let sw = WaylandWindow toplevel

                        if pressed then
                            setFocus server (Some sw)
                            raiseSceneWindow server sw

                        match findClientForSurface server.CompositorState.Clients surface.Id with
                        | Some client ->
                            sendPointerButton client server.CompositorState time evdevButton pressed
                            sendPointerFrame client
                            if client.SendOffset > 0 then
                                sendToClient client.Fd client.SendBuffer client.SendOffset
                        | None -> ()

                    | SceneBuiltinClientHit appWin ->
                        if pressed then
                            let sw = BuiltinWindow appWin
                            setFocus server (Some sw)
                            raiseSceneWindow server sw
                            // Dispatch click to widget tree
                            let contentX = appWin.X + WindowDecorations.BorderWidth
                            let contentY = appWin.Y + WindowDecorations.TitleBarHeight + WindowDecorations.BorderWidth
                            let localX = float32 (px - contentX)
                            let localY = float32 (py - contentY)
                            let widget = appWin.Builder()
                            let bounds = { X = 0.0f; Y = 0.0f; Width = float32 appWin.Width; Height = float32 appWin.Height }
                            let layoutNode = Composit.Ui.Layout.layout widget bounds
                            let (onClick, _) = Composit.Ui.Layout.hitTest layoutNode localX localY
                            match onClick with
                            | Some handler -> handler(); appWin.NeedsRedraw <- true
                            | None -> ()

                    | SceneDecorationHit(sw, decorationHit) ->
                        if pressed then
                            setFocus server (Some sw)
                            raiseSceneWindow server sw

                            match decorationHit with
                            | WindowDecorations.CloseButton ->
                                match sw with
                                | WaylandWindow toplevel ->
                                    match findClientForSurface server.CompositorState.Clients toplevel.XdgSurface.Surface.Id with
                                    | Some client ->
                                        sendToplevelClose client toplevel
                                        if client.SendOffset > 0 then
                                            sendToClient client.Fd client.SendBuffer client.SendOffset
                                    | None -> ()
                                | BuiltinWindow _ -> ()
                            | WindowDecorations.TitleBar ->
                                if evdevButton = 0x110u then
                                    match sw with
                                    | WaylandWindow toplevel ->
                                        server.Grab <- MoveGrab(toplevel, server.PointerX, server.PointerY, toplevel.X, toplevel.Y)
                                    | BuiltinWindow appWin ->
                                        server.Grab <- AppWindowMoveGrab(appWin, server.PointerX, server.PointerY, appWin.X, appWin.Y)
                            | WindowDecorations.Border edge ->
                                match sw with
                                | WaylandWindow toplevel ->
                                    if evdevButton = 0x110u then
                                        let edges =
                                            match edge with
                                            | WindowDecorations.Top -> 1u | WindowDecorations.Bottom -> 2u
                                            | WindowDecorations.Left -> 4u | WindowDecorations.Right -> 8u
                                            | WindowDecorations.TopLeft -> 5u | WindowDecorations.TopRight -> 9u
                                            | WindowDecorations.BottomLeft -> 6u | WindowDecorations.BottomRight -> 10u
                                        server.Grab <- ResizeGrab(toplevel, server.PointerX, server.PointerY, toplevel.Width, toplevel.Height, edges)
                                | BuiltinWindow _ -> ()
                            | _ -> ()
                    | NoSceneHit -> ()

            | Composit.Streaming.KeyDown scancode ->
                // Track Super key (KEY_LEFTMETA=125, KEY_RIGHTMETA=126)
                if scancode = 125u || scancode = 126u then
                    server.SuperPressed <- true

                let modsBefore = server.ModifiersDepressed
                // Update XKB modifier bitmask
                // Shift=bit0(1), CapsLock=bit1(2), Ctrl=bit2(4), Alt=bit3(8), NumLock=bit4(16), Super=bit6(64)
                match scancode with
                | 42u | 54u  -> server.ModifiersDepressed <- server.ModifiersDepressed ||| 1u   // LShift/RShift
                | 29u | 97u  -> server.ModifiersDepressed <- server.ModifiersDepressed ||| 4u   // LCtrl/RCtrl
                | 56u | 100u -> server.ModifiersDepressed <- server.ModifiersDepressed ||| 8u   // LAlt/RAlt
                | 125u| 126u -> server.ModifiersDepressed <- server.ModifiersDepressed ||| 64u  // LMeta/RMeta
                | _ -> ()

                // Compositor keybindings
                let mutable consumed = false
                if server.SuperPressed && scancode = 16u then
                    match server.CompositorState.FocusedSurface with
                    | Some surface ->
                        match server.CompositorState.Toplevels |> List.tryFind (fun tl -> tl.XdgSurface.Surface.Id = surface.Id) with
                        | Some toplevel ->
                            match findClientForSurface server.CompositorState.Clients surface.Id with
                            | Some client ->
                                sendToplevelClose client toplevel
                                if client.SendOffset > 0 then
                                    sendToClient client.Fd client.SendBuffer client.SendOffset
                                consumed <- true
                            | None -> ()
                        | None -> ()
                    | None -> ()

                if not consumed then
                    // Keyboard repeat
                    let now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    server.RepeatKeycode <- Some scancode
                    server.RepeatNextTime <- now + 600L
                    server.RepeatInDelay <- true

                    match server.CompositorState.FocusedSurface with
                    | Some surface ->
                        match findClientForSurface server.CompositorState.Clients surface.Id with
                        | Some client ->
                            sendKeyboardKey client server.CompositorState time scancode true
                            if client.SendOffset > 0 then
                                sendToClient client.Fd client.SendBuffer client.SendOffset
                            // Send modifiers after key if modifier state changed
                            if modsBefore <> server.ModifiersDepressed then
                                sendKeyboardModifiers client server.CompositorState server.ModifiersDepressed 0u 0u 0u
                                if client.SendOffset > 0 then
                                    sendToClient client.Fd client.SendBuffer client.SendOffset
                        | None -> ()
                    | None -> ()

            | Composit.Streaming.KeyUp scancode ->
                if scancode = 125u || scancode = 126u then
                    server.SuperPressed <- false

                let modsBefore = server.ModifiersDepressed
                // Update XKB modifier bitmask
                match scancode with
                | 42u | 54u  -> server.ModifiersDepressed <- server.ModifiersDepressed &&& ~~~1u   // LShift/RShift
                | 29u | 97u  -> server.ModifiersDepressed <- server.ModifiersDepressed &&& ~~~4u   // LCtrl/RCtrl
                | 56u | 100u -> server.ModifiersDepressed <- server.ModifiersDepressed &&& ~~~8u   // LAlt/RAlt
                | 125u| 126u -> server.ModifiersDepressed <- server.ModifiersDepressed &&& ~~~64u  // LMeta/RMeta
                | _ -> ()

                // Cancel repeat
                match server.RepeatKeycode with
                | Some kc when kc = scancode -> server.RepeatKeycode <- None
                | _ -> ()

                match server.CompositorState.FocusedSurface with
                | Some surface ->
                    match findClientForSurface server.CompositorState.Clients surface.Id with
                    | Some client ->
                        sendKeyboardKey client server.CompositorState time scancode false
                        if client.SendOffset > 0 then
                            sendToClient client.Fd client.SendBuffer client.SendOffset
                        // Send modifiers after key if modifier state changed
                        if modsBefore <> server.ModifiersDepressed then
                            sendKeyboardModifiers client server.CompositorState server.ModifiersDepressed 0u 0u 0u
                            if client.SendOffset > 0 then
                                sendToClient client.Fd client.SendBuffer client.SendOffset
                    | None -> ()
                | None -> ()

            | Composit.Streaming.Scroll(dx, dy) ->
                match server.CompositorState.PointerFocusedSurface with
                | Some surface ->
                    match findClientForSurface server.CompositorState.Clients surface.Id with
                    | Some client ->
                        // dy: vertical axis (axis 0), dx: horizontal axis (axis 1)
                        // Convert to fixed 24.8 format, scale for reasonable scroll speed
                        if dy <> 0 then
                            let fixedValue = dy * 256 * 15  // 15 pixels per scroll unit
                            sendPointerAxis client time 0u fixedValue
                        if dx <> 0 then
                            let fixedValue = dx * 256 * 15
                            sendPointerAxis client time 1u fixedValue
                        sendPointerFrame client
                        if client.SendOffset > 0 then
                            sendToClient client.Fd client.SendBuffer client.SendOffset
                    | None -> ()
                | None -> ()

/// Remove a client and clean up its event source and protocol objects
let removeClient (server: Server) (fd: int) =
    // Find the client and clean up
    match server.Clients |> List.tryFind (fun (_, f, _) -> f = fd) with
    | Some (client, _, eventSource) ->
        // Remove event source from event loop
        match eventSource with Some es -> server.Loop.RemoveSource(es) | None -> ()

        // Collect actual object references owned by this client (use reference equality
        // since protocol object IDs are client-scoped and can collide across clients)
        let clientSurfaces =
            client.Objects |> Map.toSeq |> Seq.choose (fun (_, obj) ->
                match obj with Surface s -> Some s | _ -> None) |> Array.ofSeq
        let clientToplevels =
            client.Objects |> Map.toSeq |> Seq.choose (fun (_, obj) ->
                match obj with XdgToplevelObj tl -> Some tl | _ -> None) |> Array.ofSeq
        let clientPopups =
            client.Objects |> Map.toSeq |> Seq.choose (fun (_, obj) ->
                match obj with XdgPopupObj p -> Some p | _ -> None) |> Array.ofSeq
        let clientLayerSurfaces =
            client.Objects |> Map.toSeq |> Seq.choose (fun (_, obj) ->
                match obj with LayerSurfaceObj ls -> Some ls | _ -> None) |> Array.ofSeq

        let isClientSurface s = clientSurfaces |> Array.exists (fun cs -> obj.ReferenceEquals(s, cs))

        let state = server.CompositorState

        // Remove toplevels owned by this client
        state.Toplevels <- state.Toplevels |> List.filter (fun tl ->
            not (clientToplevels |> Array.exists (fun ct -> obj.ReferenceEquals(tl, ct))))
        state.MinimizedToplevels <- state.MinimizedToplevels |> List.filter (fun tl ->
            not (clientToplevels |> Array.exists (fun ct -> obj.ReferenceEquals(tl, ct))))

        // Remove popups owned by this client
        state.Popups <- state.Popups |> List.filter (fun p ->
            not (clientPopups |> Array.exists (fun cp -> obj.ReferenceEquals(p, cp))))

        // Remove layer surfaces owned by this client
        state.LayerSurfaces <- state.LayerSurfaces |> List.filter (fun ls ->
            not (clientLayerSurfaces |> Array.exists (fun cl -> obj.ReferenceEquals(ls, cl))))

        // Unmap and remove surfaces owned by this client
        for s in state.Surfaces do
            if isClientSurface s then s.Mapped <- false
        state.Surfaces <- state.Surfaces |> List.filter (fun s -> not (isClientSurface s))

        // Clear focused surface if it belonged to this client
        match state.FocusedSurface with
        | Some s when isClientSurface s -> state.FocusedSurface <- None
        | _ -> ()
        match state.PointerFocusedSurface with
        | Some s when isClientSurface s -> state.PointerFocusedSurface <- None
        | _ -> ()

        // Clean up shared memory pools (unmap + close fd)
        for (poolId, obj) in Map.toSeq client.Objects do
            match obj with
            | ShmPool pool ->
                Shm.unmapPool pool.RawData pool.Size
                (pool.Manager :> System.IDisposable).Dispose()
                Native.close(pool.Fd) |> ignore
                state.ShmPools <- state.ShmPools.Remove(poolId)
            | _ -> ()

        // Remove from CompositorState.Clients
        state.Clients <- state.Clients |> List.filter (fun c -> c.Fd <> fd)
    | None -> ()

    server.Clients <- server.Clients |> List.filter (fun (_, f, _) -> f <> fd)
    Native.close(fd) |> ignore
    printfn "[server] Client %d disconnected" fd

/// Handle new client connection
let handleNewClient (server: Server) (clientFd: int) =
    printfn "[server] New client connected: fd=%d" clientFd
    let client = createClient clientFd

    // Add client fd to event loop for monitoring
    let eventSource = server.Loop.AddFd(clientFd, EventLoop.PollFlags.In, fun (fd, flags, _) ->
        if flags.HasFlag(EventLoop.PollFlags.Hup) || flags.HasFlag(EventLoop.PollFlags.Err) then
            printfn "[server] Client %d error/hangup" fd
            removeClient server fd
        else if flags.HasFlag(EventLoop.PollFlags.In) then
            if not (processClientData server client) then
                removeClient server fd
    )

    server.Clients <- (client, clientFd, Some eventSource) :: server.Clients
    server.CompositorState.Clients <- client :: server.CompositorState.Clients

/// Main entry point
[<EntryPoint>]
let main argv =
    printfn "==================================="
    printfn "  Composit - F# Wayland Compositor"
    printfn "==================================="
    printfn ""

    // Check for QEMU test mode
    if argv |> Array.contains "--qemu-test" then
        printfn "Running QEMU EGL/GLES test..."
        let useEgl = argv |> Array.contains "--egl"
        let compositorPath =
            argv |> Array.tryFindIndex ((=) "--compositor")
            |> Option.bind (fun i -> if i + 1 < argv.Length then Some argv.[i + 1] else None)
            |> Option.orElseWith (fun () ->
                // Auto-detect publish directory - prefer musl build for Alpine VM
                let muslDir = System.IO.Path.Combine(System.Environment.CurrentDirectory, "publish-musl")
                let glibcDir = System.IO.Path.Combine(System.Environment.CurrentDirectory, "publish")
                if System.IO.Directory.Exists(muslDir) &&
                   System.IO.File.Exists(System.IO.Path.Combine(muslDir, "Composit")) then
                    printfn "Auto-detected musl publish directory: %s" muslDir
                    Some muslDir
                elif System.IO.Directory.Exists(glibcDir) &&
                     System.IO.File.Exists(System.IO.Path.Combine(glibcDir, "Composit")) then
                    printfn "Warning: Using glibc build - may not work on Alpine. Run 'dotnet publish -r linux-musl-x64 --self-contained -o publish-musl' for better compatibility."
                    Some glibcDir
                else
                    printfn "Warning: No publish directory found. Run 'dotnet publish -c Release -r linux-musl-x64 --self-contained -o publish-musl' first."
                    None)
        Composit.QemuTest.Runner.runTest compositorPath useEgl
        0
    else

    // Check for flags
    let headless = argv |> Array.contains "--headless"
    let screenshotPath =
        argv |> Array.tryFindIndex ((=) "--screenshot")
        |> Option.bind (fun i -> if i + 1 < argv.Length then Some argv.[i + 1] else None)
    let screenshotFrame =
        argv |> Array.tryFindIndex ((=) "--screenshot-frame")
        |> Option.bind (fun i -> if i + 1 < argv.Length then Some (uint64 argv.[i + 1]) else None)
        |> Option.defaultValue 120UL  // Default: save after 2 seconds at 60fps
    let testControlPort =
        argv |> Array.tryFindIndex ((=) "--test-control-port")
        |> Option.bind (fun i -> if i + 1 < argv.Length then Some (int argv.[i + 1]) else None)
    let noPanel = argv |> Array.contains "--no-panel"
    let wsPort =
        argv |> Array.tryFindIndex ((=) "--ws-port")
        |> Option.bind (fun i -> if i + 1 < argv.Length then Some (int argv.[i + 1]) else None)
    let streamPort =
        argv |> Array.tryFindIndex ((=) "--stream-port")
        |> Option.bind (fun i -> if i + 1 < argv.Length then Some (int argv.[i + 1]) else None)

    try
        // Create event loop
        printfn "[init] Creating io_uring event loop..."
        use loop = new IoUringEventLoop(256u)

        // Create Wayland display
        printfn "[init] Creating Wayland display..."
        use wlDisplay = new WlDisplay(loop)
        let socketName = wlDisplay.AddSocketAuto()
        printfn "[init] Listening on WAYLAND_DISPLAY=%s" socketName

        // Try to create DRM backend
        let drmBackend =
            if headless then
                printfn "[init] Headless mode requested"
                None
            else
                printfn "[init] Trying DRM backend..."
                match DrmBackend.tryCreate() with
                | Some drm ->
                    printfn "[init] DRM backend initialized"
                    for output in drm.Outputs do
                        printfn "[init] Output: %dx%d" output.Mode.HDisplay output.Mode.VDisplay
                    Some drm
                | None ->
                    printfn "[init] DRM backend failed, falling back to headless"
                    None

        // Try to create libinput context for input devices
        printfn "[init] Trying libinput..."
        let libinputCtx =
            if headless then
                printfn "[init] Skipping libinput in headless mode"
                None
            else
                match LibinputContext.CreateUdev("seat0") with
                | Some ctx ->
                    printfn "[init] Libinput initialized (fd=%d)" ctx.Fd
                    Some ctx
                | None ->
                    printfn "[init] Libinput failed (may need root/input group)"
                    None

        // Get screen dimensions
        let screenW, screenH =
            match drmBackend with
            | Some drm when drm.Outputs.Length > 0 ->
                drm.Outputs.[0].Mode.HDisplay, drm.Outputs.[0].Mode.VDisplay
            | _ -> 1920, 1080

        // Allocate headless framebuffer if not using DRM
        let headlessFb =
            if drmBackend.IsNone then
                printfn "[init] Allocating headless framebuffer (%dx%d)" screenW screenH
                Some (Array.zeroCreate<byte> (screenW * screenH * 4))
            else
                None

        // fbdev support (not implemented yet - virtio-gpu GBM path has issues)
        let fbdevFd, fbdevPtr = -1, None

        // Server state
        let compState = CompositorState.create()
        compState.ScreenWidth <- screenW
        compState.ScreenHeight <- screenH
        let server = {
            Loop = loop
            WlDisplay = wlDisplay
            DrmBackend = drmBackend
            CompositorState = compState
            Clients = []
            Running = true
            FrameCount = 0UL
            UseDrm = drmBackend.IsSome
            LibinputCtx = libinputCtx
            PointerX = float screenW / 2.0
            PointerY = float screenH / 2.0
            ScreenWidth = screenW
            ScreenHeight = screenH
            HeadlessFramebuffer = headlessFb
            FbdevPtr = fbdevPtr
            FbdevFd = fbdevFd
            Grab = NoGrab
            Drag = NoDrag
            RepeatKeycode = None
            RepeatNextTime = 0L
            RepeatInDelay = true
            SuperPressed = false
            ModifiersDepressed = 0u
            AppWindows = AppWindowManager()
            SceneStack = []
            PanelWindow = None
            LauncherWindow = None
            FocusedWindow = None
            Encoder = None
            WsServer = None
        }

        // Apply the active theme to widget/menu colors
        Composit.Ui.Widget.Colors.applyTheme Composit.Ui.Theme.active
        Composit.Ui.Menu.MenuColors.applyTheme Composit.Ui.Theme.active
        WindowDecorations.syncFromTheme()
        printfn "[init] Theme: %s" Composit.Ui.Theme.active.Name

        // Try to initialize GPU compositing backend
        if headless then
            tryInitGpuBackend screenW screenH |> ignore

        // Add built-in app windows
        let panelH = if noPanel then 0 else 36
        if not noPanel then
            let panel = createDesktopPanel screenW
            server.AppWindows.AddWindow(panel)
            server.PanelWindow <- Some panel
            let launcher = createLauncherPopup()
            server.AppWindows.AddWindow(launcher)
            server.LauncherWindow <- Some launcher
        // Positions are outer-frame origin (same convention as Wayland toplevels)
        let clockWin = createClockWindow 50 (panelH + 10)
        let sysMonWin = createSystemMonitorWindow 50 (panelH + 180)
        let aboutWin = createAboutWindow 300 (panelH + 10)
        let prefsWin = createPreferencesWindow 550 (panelH + 10)
        let beosWin = createBeOSDemoWindow 900 (panelH + 10)
        server.AppWindows.AddWindow(clockWin)
        server.AppWindows.AddWindow(sysMonWin)
        server.AppWindows.AddWindow(aboutWin)
        server.AppWindows.AddWindow(prefsWin)
        server.AppWindows.AddWindow(beosWin)

        // Build initial SceneStack (first = front/top, excluding Panel)
        server.SceneStack <- [
            BuiltinWindow beosWin
            BuiltinWindow prefsWin
            BuiltinWindow aboutWin
            BuiltinWindow sysMonWin
            BuiltinWindow clockWin
        ]
        // Default focus to BeOS Widget Demo
        server.FocusedWindow <- Some (BuiltinWindow beosWin)

        // Wire up panel callbacks
        Composit.Ui.Apps.DesktopPanel.onLaunchApp <- fun cmd ->
            printfn "[panel] Launching: %s" cmd
            try
                let psi = System.Diagnostics.ProcessStartInfo("docker")
                psi.ArgumentList.Add("exec")
                psi.ArgumentList.Add("-d")
                psi.ArgumentList.Add("wayland-client-apps-1")
                psi.ArgumentList.Add(cmd)
                psi.UseShellExecute <- false
                System.Diagnostics.Process.Start(psi) |> ignore
            with ex ->
                printfn "[panel] Failed to launch %s: %s" cmd ex.Message

        Composit.Ui.Apps.DesktopPanel.onFocusWindow <- fun id ->
            printfn "[panel] Focus window %d" id
            match server.SceneStack |> List.tryFind (fun sw -> SceneWindow.id sw = id) with
            | Some sw ->
                setFocus server (Some sw)
                raiseSceneWindow server sw
            | None -> ()

        Composit.Ui.Apps.DesktopPanel.onCloseWindow <- fun id ->
            printfn "[panel] Close window %d" id
            match server.SceneStack |> List.tryFind (fun sw -> SceneWindow.id sw = id) with
            | Some (WaylandWindow toplevel) ->
                match findClientForSurface server.CompositorState.Clients toplevel.XdgSurface.Surface.Id with
                | Some client ->
                    sendToplevelClose client toplevel
                    if client.SendOffset > 0 then
                        sendToClient client.Fd client.SendBuffer client.SendOffset
                | None -> ()
            | _ -> ()

        // Initialize video encoder and WebSocket server if streaming is requested
        match wsPort with
        | Some port ->
            try
                let webHtmlPath = System.IO.Path.Combine(AppContext.BaseDirectory, "web", "index.html")
                let webContent =
                    if System.IO.File.Exists(webHtmlPath) then
                        System.IO.File.ReadAllText(webHtmlPath)
                    else
                        printfn "[ws] WARNING: web/index.html not found at %s" webHtmlPath
                        "<html><body>Composit - no web client found</body></html>"
                let ws = Composit.WebSocketServer.WsServer(port, webContent)
                ws.Start()
                server.WsServer <- Some ws
                printfn "[init] WebSocket server on port %d" port
            with ex ->
                printfn "[init] Failed to start WebSocket server: %s" ex.Message
        | None -> ()

        match wsPort with
        | Some _ ->
            // Try encoders in order: GL-direct NVENC (zero-copy) → CUDA NVENC → CPU FFmpeg
            let mutable encoderSet = false
            // 1. Try GL-direct NVENC (zero-copy, no CUDA)
            match gpuBackend with
            | Some gpu ->
                try
                    // Register the Y-flipped texture (GL FBO is bottom-up, NVENC reads top-down)
                    let texId = gpu.GetFlippedTexture()
                    let pipeline = Composit.NvencEncoder.createGlNvencPipeline screenW screenH 5_000_000 texId
                    server.Encoder <- Some (GlNvenc pipeline)
                    encoderSet <- true
                    printfn "[init] GL-direct NVENC encoder initialized (zero-copy, %dx%d)" screenW screenH
                with ex ->
                    printfn "[init] GL-direct NVENC unavailable: %s, trying CUDA path..." ex.Message
            | None -> ()
            // 2. Fall back to CUDA NVENC
            if not encoderSet then
                try
                    let pipeline = Composit.NvencEncoder.createGpuPipeline screenW screenH 5_000_000
                    server.Encoder <- Some (GpuNvenc pipeline)
                    encoderSet <- true
                    printfn "[init] GPU encoder (NVENC/CUDA) initialized (%dx%d)" screenW screenH
                with ex ->
                    printfn "[init] NVENC unavailable: %s, trying FFmpeg..." ex.Message
            // 3. Fall back to CPU FFmpeg
            if not encoderSet then
                try
                    let encoder = new Composit.Encoder.VideoEncoder(screenW, screenH, 5_000_000L)
                    server.Encoder <- Some (CpuFfmpeg encoder)
                    printfn "[init] CPU encoder (FFmpeg) initialized (%dx%d)" screenW screenH
                with ex ->
                    printfn "[init] Failed to initialize encoder: %s (streaming will be disabled)" ex.Message
        | None -> ()

        // Start test control server if requested
        let testControlServer =
            match testControlPort with
            | Some port ->
                let handlers: Composit.TestControl.CommandHandlers = {
                    Screenshot = fun path ->
                        readbackIfNeeded server
                        match server.HeadlessFramebuffer with
                        | Some fb ->
                            saveFramebufferAsPpm path fb server.ScreenWidth server.ScreenHeight
                            Ok { Path = path; Width = server.ScreenWidth; Height = server.ScreenHeight }
                        | None -> Error "No headless framebuffer"

                    Click = fun (x, y) ->
                        // Simulate pointer motion + button press + release
                        server.PointerX <- float x
                        server.PointerY <- float y
                        let time = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
                        let sceneHit = hitTestScene server.SceneStack server.PointerX server.PointerY
                        match sceneHit with
                        | SceneToplevelClientHit(toplevel, relX, relY) ->
                            let surface = toplevel.XdgSurface.Surface
                            match findClientForSurface server.CompositorState.Clients surface.Id with
                            | Some client ->
                                // pointer enter + motion + button down + up + frame
                                sendPointerEnter client server.CompositorState surface relX relY
                                if client.SendOffset > 0 then
                                    sendToClient client.Fd client.SendBuffer client.SendOffset
                                sendPointerButton client server.CompositorState time 0x110u true  // BTN_LEFT
                                if client.SendOffset > 0 then
                                    sendToClient client.Fd client.SendBuffer client.SendOffset
                                sendPointerButton client server.CompositorState time 0x110u false
                                if client.SendOffset > 0 then
                                    sendToClient client.Fd client.SendBuffer client.SendOffset
                                sendPointerFrame client
                                if client.SendOffset > 0 then
                                    sendToClient client.Fd client.SendBuffer client.SendOffset
                                Ok ()
                            | None -> Error "No client for surface"
                        | _ -> Ok ()  // Click on empty area, no error

                    MoveMouse = fun (x, y) ->
                        // Inject a synthetic MouseMove into the WS input path
                        // This ensures proper pointer enter/leave/motion events
                        server.PointerX <- float x
                        server.PointerY <- float y
                        let time = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
                        let px = int server.PointerX
                        let py = int server.PointerY

                        // Hit test popups first
                        let popupHit =
                            server.CompositorState.Popups
                            |> List.tryPick (fun popup ->
                                let s = popup.XdgSurface.Surface
                                if s.Mapped then
                                    let w, h =
                                        match s.Current.Buffer with
                                        | Some buf -> buf.Width, buf.Height
                                        | None -> popup.Positioner.Width, popup.Positioner.Height
                                    if px >= popup.X && px < popup.X + w &&
                                       py >= popup.Y && py < popup.Y + h then
                                        Some (popup, px - popup.X, py - popup.Y)
                                    else None
                                else None)

                        let surfaceUnderCursor, relX, relY =
                            match popupHit with
                            | Some (popup, rx, ry) -> Some popup.XdgSurface.Surface, rx, ry
                            | None ->
                                let sceneHit = hitTestScene server.SceneStack server.PointerX server.PointerY
                                match sceneHit with
                                | SceneToplevelClientHit(toplevel, rx, ry) -> Some toplevel.XdgSurface.Surface, rx, ry
                                | _ -> None, 0, 0

                        // Handle pointer enter/leave
                        let previousSurface = server.CompositorState.PointerFocusedSurface
                        let surfaceChanged =
                            match previousSurface, surfaceUnderCursor with
                            | None, None -> false
                            | Some prev, Some curr -> prev.Id <> curr.Id
                            | _ -> true

                        if surfaceChanged then
                            match previousSurface with
                            | Some oldSurface ->
                                match findClientForSurface server.CompositorState.Clients oldSurface.Id with
                                | Some oldClient ->
                                    sendPointerLeave oldClient server.CompositorState oldSurface
                                    sendPointerFrame oldClient
                                    if oldClient.SendOffset > 0 then
                                        sendToClient oldClient.Fd oldClient.SendBuffer oldClient.SendOffset
                                | None -> ()
                            | None -> ()
                            match surfaceUnderCursor with
                            | Some newSurface ->
                                match findClientForSurface server.CompositorState.Clients newSurface.Id with
                                | Some newClient ->
                                    sendPointerEnter newClient server.CompositorState newSurface relX relY
                                    sendPointerFrame newClient
                                    if newClient.SendOffset > 0 then
                                        sendToClient newClient.Fd newClient.SendBuffer newClient.SendOffset
                                | None -> ()
                            | None -> ()
                            server.CompositorState.PointerFocusedSurface <- surfaceUnderCursor

                        // Send motion
                        match surfaceUnderCursor with
                        | Some surface ->
                            match findClientForSurface server.CompositorState.Clients surface.Id with
                            | Some client ->
                                sendPointerMotion client time relX relY
                                sendPointerFrame client
                                if client.SendOffset > 0 then
                                    sendToClient client.Fd client.SendBuffer client.SendOffset
                            | None -> ()
                        | None -> ()
                        Ok ()

                    KeyPress = fun keycode ->
                        let time = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
                        match server.CompositorState.FocusedSurface with
                        | Some surface ->
                            match findClientForSurface server.CompositorState.Clients surface.Id with
                            | Some client ->
                                sendKeyboardKey client server.CompositorState time keycode true
                                if client.SendOffset > 0 then
                                    sendToClient client.Fd client.SendBuffer client.SendOffset
                                Ok ()
                            | None -> Error "No client for focused surface"
                        | None -> Error "No focused surface"

                    KeyRelease = fun keycode ->
                        let time = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
                        match server.CompositorState.FocusedSurface with
                        | Some surface ->
                            match findClientForSurface server.CompositorState.Clients surface.Id with
                            | Some client ->
                                sendKeyboardKey client server.CompositorState time keycode false
                                if client.SendOffset > 0 then
                                    sendToClient client.Fd client.SendBuffer client.SendOffset
                                Ok ()
                            | None -> Error "No client for focused surface"
                        | None -> Error "No focused surface"

                    LaunchProgram = fun command ->
                        try
                            // Use sh -c to handle shell features (pipes, quotes, etc.)
                            let escaped = command.Replace("'", "'\\''")
                            let psi = System.Diagnostics.ProcessStartInfo("/bin/sh")
                            psi.ArgumentList.Add("-c")
                            psi.ArgumentList.Add(command)
                            psi.UseShellExecute <- false
                            psi.RedirectStandardOutput <- false
                            psi.RedirectStandardError <- false
                            // Inherit WAYLAND_DISPLAY from compositor
                            let proc = System.Diagnostics.Process.Start(psi)
                            printfn "[test-control] Launched '%s' (PID %d)" command proc.Id
                            Ok proc.Id
                        with ex -> Error (sprintf "Failed to launch: %s" ex.Message)

                    MoveWindow = fun (id, x, y) ->
                        let idx = id - 1
                        let toplevels = server.CompositorState.Toplevels
                        if idx >= 0 && idx < toplevels.Length then
                            let toplevel = toplevels.[idx]
                            toplevel.X <- x
                            toplevel.Y <- y
                            Ok ()
                        else Error (sprintf "Window %d not found (have %d windows)" id toplevels.Length)

                    ResizeWindow = fun (id, w, h) ->
                        let idx = id - 1
                        let toplevels = server.CompositorState.Toplevels
                        if idx >= 0 && idx < toplevels.Length then
                            let toplevel = toplevels.[idx]
                            toplevel.Width <- w
                            toplevel.Height <- h
                            // Send configure to client
                            match findClientForSurface server.CompositorState.Clients toplevel.XdgSurface.Surface.Id with
                            | Some client ->
                                let serial = CompositorState.nextSerial server.CompositorState
                                let mutable off = 0
                                off <- Compositor.Events.xdgToplevelConfigure client.SendBuffer off toplevel.Id w h [||]
                                off <- Compositor.Events.xdgSurfaceConfigure client.SendBuffer off toplevel.XdgSurface.Id serial
                                client.SendOffset <- off
                                if client.SendOffset > 0 then
                                    sendToClient client.Fd client.SendBuffer client.SendOffset
                            | None -> ()
                            Ok ()
                        else Error (sprintf "Window %d not found (have %d windows)" id toplevels.Length)

                    CloseWindow = fun id ->
                        let idx = id - 1
                        let toplevels = server.CompositorState.Toplevels
                        if idx >= 0 && idx < toplevels.Length then
                            let toplevel = toplevels.[idx]
                            match findClientForSurface server.CompositorState.Clients toplevel.XdgSurface.Surface.Id with
                            | Some client ->
                                sendToplevelClose client toplevel
                                if client.SendOffset > 0 then
                                    sendToClient client.Fd client.SendBuffer client.SendOffset
                                Ok ()
                            | None -> Error "No client for window"
                        else Error (sprintf "Window %d not found (have %d windows)" id toplevels.Length)

                    FocusWindow = fun id ->
                        let idx = id - 1
                        let toplevels = server.CompositorState.Toplevels
                        if idx >= 0 && idx < toplevels.Length then
                            let toplevel = toplevels.[idx]
                            let surface = toplevel.XdgSurface.Surface
                            server.CompositorState.FocusedSurface <- Some surface
                            match findClientForSurface server.CompositorState.Clients surface.Id with
                            | Some client ->
                                sendKeyboardEnter client server.CompositorState surface
                                if client.SendOffset > 0 then
                                    sendToClient client.Fd client.SendBuffer client.SendOffset
                            | None -> ()
                            Ok ()
                        else Error (sprintf "Window %d not found (have %d windows)" id toplevels.Length)

                    GetState = fun () ->
                        {
                            ScreenWidth = server.ScreenWidth
                            ScreenHeight = server.ScreenHeight
                            PointerX = server.PointerX
                            PointerY = server.PointerY
                            FocusedWindowId =
                                match server.CompositorState.FocusedSurface with
                                | Some s ->
                                    server.CompositorState.Toplevels
                                    |> List.tryFind (fun tl -> tl.XdgSurface.Surface.Id = s.Id)
                                    |> Option.map (fun tl -> int tl.Id)
                                | None -> None
                            WindowCount = server.CompositorState.Toplevels.Length
                            ClientCount = server.Clients.Length
                        }

                    GetWindows = fun () ->
                        server.CompositorState.Toplevels
                        |> List.mapi (fun idx tl ->
                            let focused =
                                match server.CompositorState.FocusedSurface with
                                | Some s -> tl.XdgSurface.Surface.Id = s.Id
                                | None -> false
                            {
                                Composit.TestControl.WindowInfo.Id = idx + 1  // 1-indexed
                                Title = tl.Title
                                AppId = tl.AppId
                                X = tl.X; Y = tl.Y
                                Width = tl.Width; Height = tl.Height
                                Focused = focused
                            })

                    Quit = fun () -> server.Running <- false
                }
                let srv = Composit.TestControl.createServer port handlers
                srv.Start()
                Some srv
            | None -> None

        // Set environment
        Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", socketName)

        printfn ""
        printfn "[compositor] Running!"
        printfn "[compositor] WAYLAND_DISPLAY=%s" socketName
        if server.UseDrm then
            printfn "[compositor] Mode: DRM (real display)"
        else
            printfn "[compositor] Mode: Headless"
        match testControlPort with
        | Some port -> printfn "[compositor] Test control server on port %d" port
        | None -> ()
        match wsPort with
        | Some port ->
            printfn "[compositor] WebSocket server on port %d" port
            match server.Encoder with
            | Some (GlNvenc _) -> printfn "[compositor] Video encoder: NVENC (GL-direct, zero-copy)"
            | Some (GpuNvenc _) -> printfn "[compositor] Video encoder: NVENC (CUDA)"
            | Some (CpuFfmpeg _) -> printfn "[compositor] Video encoder: FFmpeg (CPU)"
            | None -> ()
        | None -> ()
        printfn "[compositor] Press Ctrl+C to exit"
        printfn ""
        printfn "To test, run in another terminal:"
        printfn "  WAYLAND_DISPLAY=%s weston-simple-shm" socketName
        printfn ""

        // Ctrl+C handler
        Console.CancelKeyPress.Add(fun args ->
            printfn ""
            printfn "[compositor] Shutting down..."
            args.Cancel <- true
            server.Running <- false
        )

        // Listen for client connections
        wlDisplay.AddClientConnectedHandler(fun fd ->
            handleNewClient server fd
        )

        // Add libinput to event loop
        match server.LibinputCtx with
        | Some ctx ->
            server.Loop.AddFd(ctx.Fd, EventLoop.PollFlags.In, fun (fd, flags, _) ->
                if flags.HasFlag(EventLoop.PollFlags.In) then
                    ctx.ProcessEvents(handleInputEvent server)
            ) |> ignore
            printfn "[init] Libinput added to event loop"
        | None -> ()

        // Start accepting connections
        wlDisplay.Start()

        // Main loop
        let frameTime = 1000 / 60  // 60 fps target
        let mutable screenshotSaved = false
        let mutable loopCount = 0UL
        while server.Running do
            // Poll for events - this handles client connections and data via io_uring callbacks
            loop.Dispatch(frameTime) |> ignore

            // Process display events (new clients)
            wlDisplay.FlushClients()

            // Process WebSocket input (remote desktop)
            processWsInput server

            // Process keyboard repeat
            match server.RepeatKeycode with
            | Some keycode ->
                let now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                if now >= server.RepeatNextTime then
                    // Send repeat key event
                    let time = uint32 (now &&& 0xFFFFFFFFL)
                    match server.CompositorState.FocusedSurface with
                    | Some surface ->
                        match findClientForSurface server.CompositorState.Clients surface.Id with
                        | Some client ->
                            sendKeyboardKey client server.CompositorState time keycode true
                            if client.SendOffset > 0 then
                                sendToClient client.Fd client.SendBuffer client.SendOffset
                            sendKeyboardModifiers client server.CompositorState server.ModifiersDepressed 0u 0u 0u
                            if client.SendOffset > 0 then
                                sendToClient client.Fd client.SendBuffer client.SendOffset
                        | None -> ()
                    | None -> ()

                    // Schedule next repeat
                    if server.RepeatInDelay then
                        // Switch from delay to rate interval (40ms = 25Hz)
                        server.RepeatInDelay <- false
                        server.RepeatNextTime <- now + 40L
                    else
                        server.RepeatNextTime <- now + 40L
            | None -> ()

            // Check for pending grab activation
            match server.CompositorState.PendingGrab with
            | MoveRequest(toplevelId, _) ->
                // Find the toplevel and start move grab
                match server.CompositorState.Toplevels |> List.tryFind (fun tl -> tl.Id = toplevelId) with
                | Some toplevel ->
                    server.Grab <- MoveGrab(toplevel, server.PointerX, server.PointerY, toplevel.X, toplevel.Y)
                    printfn "[grab] Started move grab for toplevel %d" toplevelId
                | None -> ()
                server.CompositorState.PendingGrab <- NoGrabRequest
            | ResizeRequest(toplevelId, _, edges) ->
                // Find the toplevel and start resize grab
                match server.CompositorState.Toplevels |> List.tryFind (fun tl -> tl.Id = toplevelId) with
                | Some toplevel ->
                    server.Grab <- ResizeGrab(toplevel, server.PointerX, server.PointerY, toplevel.Width, toplevel.Height, edges)
                    printfn "[grab] Started resize grab for toplevel %d (edges=%d)" toplevelId edges
                | None -> ()
                server.CompositorState.PendingGrab <- NoGrabRequest
            | NoGrabRequest -> ()

            // Update desktop panel window list from unified scene stack
            if not noPanel then
                let focusedId = server.FocusedWindow |> Option.map SceneWindow.id
                let windowInfos =
                    server.SceneStack
                    |> List.filter SceneWindow.isVisible
                    |> List.map (fun sw ->
                        let swId = SceneWindow.id sw
                        let appId =
                            match sw with
                            | WaylandWindow tl -> tl.AppId
                            | BuiltinWindow _ -> ""
                        { Composit.Ui.Menu.WindowInfo.Id = swId
                          Title = SceneWindow.title sw
                          AppId = appId
                          Focused = focusedId = Some swId } : Composit.Ui.Menu.WindowInfo)
                Composit.Ui.Apps.DesktopPanel.updateWindows windowInfos

            // Render frame
            renderFrame server

            // Process screencopy frames after rendering (copies framebuffer to client buffers)
            // Only readback from GPU if there are pending screencopy requests
            let hasPendingScreencopy = server.CompositorState.PendingScreencopyFrames |> List.exists (fun f -> f.CopyRequested && not f.Ready)
            if hasPendingScreencopy then readbackIfNeeded server
            match server.HeadlessFramebuffer with
            | Some fb ->
                processScreencopyFrames server.Clients server.CompositorState fb server.ScreenWidth server.ScreenHeight
                // Send screencopy responses to clients
                for (client, _, _) in server.Clients do
                    if client.SendOffset > 0 then
                        sendToClient client.Fd client.SendBuffer client.SendOffset
                        client.SendOffset <- 0
            | None -> ()

            // Encode and stream video frame
            match server.Encoder, server.WsServer with
            | Some encoderBackend, Some ws ->
                let ts = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
                match encoderBackend with
                | GlNvenc pipeline ->
                    if ws.ConsumeKeyframeRequest() then
                        printfn "[encode] Keyframe requested for new client"
                        pipeline.Encoder.RequestKeyframe()
                    // Blit main FBO → flipped texture (Y-flip for NVENC)
                    match gpuBackend with
                    | Some gpu -> gpu.GetFlippedTexture() |> ignore
                    | None -> ()
                    let nalData = Composit.NvencEncoder.encodeGlDirect pipeline
                    if nalData.Length > 0 then
                        let isKey = pipeline.Encoder.LastFrameWasKeyframe
                        if isKey then printfn "[encode] IDR frame sent (%d bytes)" nalData.Length
                        ws.SendFrame(nalData, isKey, ts)
                | GpuNvenc pipeline ->
                    if ws.ConsumeKeyframeRequest() then
                        pipeline.Encoder.RequestKeyframe()
                    match pipeline.GlResource with
                    | Some _ ->
                        // Zero-copy GL interop path: encode directly from FBO texture
                        let nalData = Composit.NvencEncoder.encodeFromGlTexture pipeline
                        if nalData.Length > 0 then
                            ws.SendFrame(nalData, pipeline.Encoder.LastFrameWasKeyframe, ts)
                    | None ->
                        // Fallback: CPU readback → CUDA kernel → NVENC
                        match server.HeadlessFramebuffer with
                        | Some fb ->
                            let nalData = Composit.NvencEncoder.encodeWithCuda pipeline fb
                            if nalData.Length > 0 then
                                ws.SendFrame(nalData, pipeline.Encoder.LastFrameWasKeyframe, ts)
                        | None -> ()
                | CpuFfmpeg encoder ->
                    // CPU path: encode from headless framebuffer
                    match server.HeadlessFramebuffer with
                    | Some fb ->
                        if ws.ConsumeKeyframeRequest() then
                            encoder.RequestKeyframe()
                        let nalData = encoder.Encode(fb)
                        if nalData.Length > 0 then
                            ws.SendFrame(nalData, encoder.LastFrameWasKeyframe, ts)
                    | None -> ()
            | _ -> ()

            // Save screenshot if requested
            if not screenshotSaved then
                match screenshotPath with
                | Some path when server.FrameCount >= screenshotFrame ->
                    readbackIfNeeded server
                    match server.HeadlessFramebuffer with
                    | Some fb ->
                        // Save screenshot when we reach the target frame count
                        // Built-in applets will always be visible, plus any client windows that have connected
                        let mappedCount = server.CompositorState.Toplevels |> List.filter (fun tl -> tl.XdgSurface.Surface.Mapped) |> List.length
                        saveFramebufferAsPpm path fb server.ScreenWidth server.ScreenHeight
                        // Also output a larger thumbnail via serial for extraction (640x360)
                        saveFramebufferThumbnail fb server.ScreenWidth server.ScreenHeight 3  // 640x360 thumbnail
                        screenshotSaved <- true
                        printfn "[compositor] Screenshot saved (%d client windows + built-in applets)" mappedCount
                        // Don't exit immediately - keep running so test can finish
                    | None -> ()
                | _ -> ()

        // Cleanup
        printfn "[cleanup] Shutting down..."

        // Destroy GPU backend
        match gpuBackend with
        | Some gpu -> gpu.Destroy()
        | None -> ()

        // Stop streaming
        match server.WsServer with
        | Some ws -> (ws :> IDisposable).Dispose()
        | None -> ()
        match server.Encoder with
        | Some (GlNvenc pipeline) -> Composit.NvencEncoder.destroyGlNvencPipeline pipeline
        | Some (GpuNvenc pipeline) -> Composit.NvencEncoder.destroyGpuPipeline pipeline
        | Some (CpuFfmpeg enc) -> (enc :> IDisposable).Dispose()
        | None -> ()

        // Stop test control server
        match testControlServer with
        | Some srv -> (srv :> IDisposable).Dispose()
        | None -> ()

        match server.LibinputCtx with
        | Some ctx -> (ctx :> IDisposable).Dispose()
        | None -> ()

        match server.DrmBackend with
        | Some drm -> DrmBackend.destroy drm
        | None -> ()

        printfn "[cleanup] Done!"
        0

    with ex ->
        printfn "[error] %s" ex.Message
        printfn "[error] %s" ex.StackTrace
        1
