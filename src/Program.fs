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
open SkiaSharp

#nowarn "9"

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
    /// Built-in app windows
    AppWindows: AppWindowManager
}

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

/// Draw a client surface image on Skia canvas
/// Handles both SHM (via Memory.Pin) and DmaBuf (via GPU texture) buffers
let drawSurfaceToCanvas (canvas: SKCanvas) (buffer: WlBuffer) (x: float32) (y: float32) =
    if buffer.Width > 0 && buffer.Height > 0 then
        match buffer.Data with
        | Some (ShmData(memory, stride)) ->
            let expectedSize = stride * buffer.Height
            if memory.Length >= expectedSize then
                use handle = memory.Pin()
                let ptr = NativePtr.toNativeInt (NativePtr.ofVoidPtr<byte> handle.Pointer)
                let info = SKImageInfo(buffer.Width, buffer.Height, SKColorType.Bgra8888, SKAlphaType.Premul)
                use img = SKImage.FromPixels(info, ptr, stride)
                if not (isNull img) then
                    canvas.DrawImage(img, x, y)

        | Some (DmaBufGpu(planes, textureOpt)) ->
            // GPU path - texture should be created lazily, then rendered via Skia GPU backend
            // For now, DmaBuf rendering requires a GPU context which we may not have
            // This is a placeholder - actual implementation would use GRBackendTexture
            match textureOpt with
            | Some texInfo ->
                // TODO: Draw via Skia GPU backend using GRBackendTexture
                // For now, just log that we have a texture
                ()
            | None ->
                // Texture not yet created - would be created on first render with GPU context
                ()

        | None ->
            // Legacy fallback: use RawData pointer if available
            if buffer.RawData <> 0n then
                let info = SKImageInfo(buffer.Width, buffer.Height, SKColorType.Bgra8888, SKAlphaType.Premul)
                use img = SKImage.FromPixels(info, buffer.RawData, buffer.Stride)
                if not (isNull img) then
                    canvas.DrawImage(img, x, y)

/// Draw window decorations using Skia
let drawDecorationsToCanvas (canvas: SKCanvas) (geom: DecorationGeometry) (title: string) (isActive: bool) =
    let titleBarColor = if isActive then SKColor(45uy, 45uy, 55uy) else SKColor(35uy, 35uy, 42uy)
    let borderColor = if isActive then SKColor(66uy, 133uy, 244uy, 180uy) else SKColor(50uy, 50uy, 60uy)
    let titleColor = if isActive then SKColors.White else SKColor(180uy, 180uy, 180uy)

    use paint = new SKPaint(IsAntialias = true)

    // Draw outer frame/border
    paint.Color <- borderColor
    let outerRect = SKRect.Create(float32 geom.OuterX, float32 geom.OuterY, float32 geom.OuterWidth, float32 geom.OuterHeight)
    canvas.DrawRoundRect(outerRect, 4.0f, 4.0f, paint)

    // Draw title bar
    paint.Color <- titleBarColor
    let titleRect = SKRect.Create(
        float32 (geom.OuterX + WindowDecorations.BorderWidth),
        float32 (geom.OuterY + WindowDecorations.BorderWidth),
        float32 (geom.OuterWidth - WindowDecorations.BorderWidth * 2),
        float32 WindowDecorations.TitleBarHeight)
    canvas.DrawRoundRect(titleRect, 2.0f, 2.0f, paint)

    // Draw title text
    paint.Color <- titleColor
    paint.TextSize <- 13.0f
    let titleX = float32 (geom.OuterX + WindowDecorations.BorderWidth + 10)
    let titleY = float32 (geom.OuterY + WindowDecorations.BorderWidth + WindowDecorations.TitleBarHeight / 2 + 4)
    canvas.DrawText(title, titleX, titleY, paint)

    // Draw window control buttons
    // Close button (red)
    paint.Color <- SKColor(234uy, 67uy, 53uy)
    canvas.DrawRoundRect(geom.CloseButtonRect, 2.0f, 2.0f, paint)

    // Maximize button (green)
    paint.Color <- SKColor(52uy, 168uy, 83uy)
    canvas.DrawRoundRect(geom.MaximizeButtonRect, 2.0f, 2.0f, paint)

    // Minimize button (yellow)
    paint.Color <- SKColor(251uy, 188uy, 5uy)
    canvas.DrawRoundRect(geom.MinimizeButtonRect, 2.0f, 2.0f, paint)

/// Render entire scene to Skia canvas
let renderSceneToCanvas (canvas: SKCanvas) (server: Server) (width: int) (height: int) =
    // Clear to dark blue background
    canvas.Clear(SKColor(0x1auy, 0x1auy, 0x2euy))

    // Layer shell: background
    for ls in server.CompositorState.LayerSurfaces do
        if ls.Layer = LayerShellLayer.Background && ls.Configured && ls.Surface.Mapped then
            let x, y = calculateLayerSurfacePosition ls width height
            match ls.Surface.Current.Buffer with
            | Some buffer -> drawSurfaceToCanvas canvas buffer (float32 x) (float32 y)
            | None -> ()

    // Layer shell: bottom
    for ls in server.CompositorState.LayerSurfaces do
        if ls.Layer = LayerShellLayer.Bottom && ls.Configured && ls.Surface.Mapped then
            let x, y = calculateLayerSurfacePosition ls width height
            match ls.Surface.Current.Buffer with
            | Some buffer -> drawSurfaceToCanvas canvas buffer (float32 x) (float32 y)
            | None -> ()

    // Toplevels (back to front)
    for toplevel in List.rev server.CompositorState.Toplevels do
        let surface = toplevel.XdgSurface.Surface
        if surface.Mapped then
            let isFullscreen = toplevel.States.Contains(XdgToplevelState.Fullscreen)
            let useSSD = not isFullscreen && not toplevel.UseClientDecorations
            let geomX = toplevel.XdgSurface.GeometryX
            let geomY = toplevel.XdgSurface.GeometryY
            // For SSD: content goes inside our decorations
            // For CSD: position so the geometry rect (excluding shadow) is at toplevel.X,Y
            let surfaceX, surfaceY =
                if useSSD then
                    toplevel.X + WindowDecorations.BorderWidth - geomX,
                    toplevel.Y + WindowDecorations.TitleBarHeight + WindowDecorations.BorderWidth - geomY
                elif isFullscreen then
                    toplevel.X - geomX, toplevel.Y - geomY
                else
                    toplevel.X - geomX, toplevel.Y - geomY

            // Draw server-side decorations (only for SSD windows)
            if useSSD then
                match surface.Current.Buffer with
                | Some buffer ->
                    let gw = if toplevel.XdgSurface.GeometryWidth > 0 then toplevel.XdgSurface.GeometryWidth else buffer.Width
                    let gh = if toplevel.XdgSurface.GeometryHeight > 0 then toplevel.XdgSurface.GeometryHeight else buffer.Height
                    let contentX = toplevel.X + WindowDecorations.BorderWidth
                    let contentY = toplevel.Y + WindowDecorations.TitleBarHeight + WindowDecorations.BorderWidth
                    let geom = WindowDecorations.calculateGeometry contentX contentY gw gh
                    let isActive = server.CompositorState.FocusedSurface |> Option.map (fun f -> f.Id = surface.Id) |> Option.defaultValue false
                    drawDecorationsToCanvas canvas geom toplevel.Title isActive
                | None -> ()

            // Draw client surface
            match surface.Current.Buffer with
            | Some buffer -> drawSurfaceToCanvas canvas buffer (float32 surfaceX) (float32 surfaceY)
            | None -> ()

            // Draw subsurfaces
            for subsurface in server.CompositorState.Subsurfaces do
                if subsurface.Parent.Id = surface.Id then
                    match subsurface.Surface.Current.Buffer with
                    | Some buffer ->
                        let subX = surfaceX + subsurface.X
                        let subY = surfaceY + subsurface.Y
                        drawSurfaceToCanvas canvas buffer (float32 subX) (float32 subY)
                    | None -> ()

    // Popups
    for popup in List.rev server.CompositorState.Popups do
        let surface = popup.XdgSurface.Surface
        if surface.Mapped then
            match surface.Current.Buffer with
            | Some buffer -> drawSurfaceToCanvas canvas buffer (float32 popup.X) (float32 popup.Y)
            | None -> ()

    // Layer shell: top
    for ls in server.CompositorState.LayerSurfaces do
        if ls.Layer = LayerShellLayer.Top && ls.Configured && ls.Surface.Mapped then
            let x, y = calculateLayerSurfacePosition ls width height
            match ls.Surface.Current.Buffer with
            | Some buffer -> drawSurfaceToCanvas canvas buffer (float32 x) (float32 y)
            | None -> ()

    // Built-in app windows (Clock, System Monitor)
    for window in server.AppWindows.Windows do
        use appSurface = renderAppWindowToSurface window
        use appImage = appSurface.Snapshot()
        canvas.DrawImage(appImage, float32 window.X, float32 window.Y)

    // Layer shell: overlay
    for ls in server.CompositorState.LayerSurfaces do
        if ls.Layer = LayerShellLayer.Overlay && ls.Configured && ls.Surface.Mapped then
            let x, y = calculateLayerSurfacePosition ls width height
            match ls.Surface.Current.Buffer with
            | Some buffer -> drawSurfaceToCanvas canvas buffer (float32 x) (float32 y)
            | None -> ()

    // Drag icon
    match server.Drag with
    | Dragging(_, _, Some iconSurface, _, _) when iconSurface.Current.Buffer.IsSome ->
        let buffer = iconSurface.Current.Buffer.Value
        drawSurfaceToCanvas canvas buffer (float32 (int server.PointerX)) (float32 (int server.PointerY))
    | _ -> ()

    // Cursor
    match server.CompositorState.Cursor.Surface with
    | Some cursorSurface when cursorSurface.Current.Buffer.IsSome ->
        let buffer = cursorSurface.Current.Buffer.Value
        let cursorX = int server.PointerX - server.CompositorState.Cursor.HotspotX
        let cursorY = int server.PointerY - server.CompositorState.Cursor.HotspotY
        drawSurfaceToCanvas canvas buffer (float32 cursorX) (float32 cursorY)
    | _ ->
        // Default cursor (small white square)
        use paint = new SKPaint(Color = SKColors.White)
        canvas.DrawRect(SKRect.Create(float32 server.PointerX, float32 server.PointerY, 8.0f, 8.0f), paint)

/// Render to headless framebuffer using Skia
let renderToHeadlessSkia (server: Server) =
    match server.HeadlessFramebuffer with
    | Some fb ->
        let width = server.ScreenWidth
        let height = server.ScreenHeight

        // Create Skia surface wrapping the framebuffer
        let info = SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul)
        use fbHandle = fixed fb
        let fbPtr = NativePtr.toNativeInt fbHandle
        use surface = SKSurface.Create(info, fbPtr, width * 4)

        if surface <> null then
            let canvas = surface.Canvas
            renderSceneToCanvas canvas server width height
            surface.Flush()
        else
            if server.FrameCount = 1UL then
                printfn "[skia] ERROR: Failed to create SKSurface for headless rendering (%dx%d)" width height
    | None ->
        if server.FrameCount = 1UL then
            printfn "[skia] WARNING: No headless framebuffer available"

/// Composite surfaces to nativeint framebuffer using Skia
let compositeSurfacesSkia (server: Server) (fb: nativeint) (fbStride: int) (fbWidth: int) (fbHeight: int) =
    let info = SKImageInfo(fbWidth, fbHeight, SKColorType.Bgra8888, SKAlphaType.Premul)
    use surface = SKSurface.Create(info, fb, fbStride)

    if surface <> null then
        let canvas = surface.Canvas
        renderSceneToCanvas canvas server fbWidth fbHeight
        surface.Flush()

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
                // CSD or fullscreen: hit test against geometry bounds
                if px >= toplevel.X && px < toplevel.X + gw &&
                   py >= toplevel.Y && py < toplevel.Y + gh then
                    let relX = px - toplevel.X + geomX
                    let relY = py - toplevel.Y + geomY
                    Some (ClientAreaHit(toplevel, relX, relY))
                else
                    None)
    |> Option.defaultValue NoToplevelHit

/// Render to headless framebuffer using Span for zero-copy access
let renderToHeadlessBuffer (server: Server) =
    match server.HeadlessFramebuffer with
    | Some fb ->
        let width = server.ScreenWidth
        let height = server.ScreenHeight
        let fbSpan = Span<byte>(fb)

        // Clear to dark blue (BGRA: 0x2e, 0x1a, 0x1a, 0xff)
        let clearColor = 0xff1a1a2eu  // ARGB as uint32
        let fbPixels = MemoryMarshal.Cast<byte, uint32>(fbSpan)
        fbPixels.Fill(clearColor)

        // Layer shell z-order: background → bottom → toplevels → popups → top → overlay → cursor

        // Draw background layer
        drawLayerSurfaces fbPixels width height server LayerShellLayer.Background

        // Draw bottom layer
        drawLayerSurfaces fbPixels width height server LayerShellLayer.Bottom

        // Draw each mapped toplevel surface (reverse to draw back-to-front, newest on top)
        for toplevel in List.rev server.CompositorState.Toplevels do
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
                    else
                        toplevel.X - geomX, toplevel.Y - geomY

                // Draw server-side decorations (only for SSD windows)
                if useSSD then
                    match surface.Current.Buffer with
                    | Some buffer ->
                        let gw = if toplevel.XdgSurface.GeometryWidth > 0 then toplevel.XdgSurface.GeometryWidth else buffer.Width
                        let gh = if toplevel.XdgSurface.GeometryHeight > 0 then toplevel.XdgSurface.GeometryHeight else buffer.Height
                        let contentX = toplevel.X + WindowDecorations.BorderWidth
                        let contentY = toplevel.Y + WindowDecorations.TitleBarHeight + WindowDecorations.BorderWidth
                        let geom = WindowDecorations.calculateGeometry contentX contentY gw gh
                        let isActive =
                            match server.CompositorState.FocusedSurface with
                            | Some focused -> focused.Id = surface.Id
                            | None -> false
                        WindowDecorations.drawDecorationToBuffer fbPixels width height geom toplevel.Title isActive
                    | None -> ()

                // Draw main surface
                match surface.Current.Buffer with
                | Some buffer -> drawSurfaceBuffer fbPixels width height buffer surfaceX surfaceY
                | None -> ()

                // Draw subsurfaces relative to this surface
                for subsurface in server.CompositorState.Subsurfaces do
                    if subsurface.Parent.Id = surface.Id then
                        match subsurface.Surface.Current.Buffer with
                        | Some buffer ->
                            let subX = surfaceX + subsurface.X
                            let subY = surfaceY + subsurface.Y
                            drawSurfaceBuffer fbPixels width height buffer subX subY
                        | None -> ()

        // Draw popups on top of their parents
        for popup in List.rev server.CompositorState.Popups do
            let surface = popup.XdgSurface.Surface
            if surface.Mapped then
                match surface.Current.Buffer with
                | Some buffer -> drawSurfaceBuffer fbPixels width height buffer popup.X popup.Y
                | None -> ()

        // Draw top layer
        drawLayerSurfaces fbPixels width height server LayerShellLayer.Top

        // Draw overlay layer
        drawLayerSurfaces fbPixels width height server LayerShellLayer.Overlay

        // Draw built-in app windows
        use fbHandle = fixed fb
        let fbPtr = NativePtr.toNativeInt fbHandle
        server.AppWindows.RenderAll(fbPtr, width, height)

        // Draw drag icon if dragging
        match server.Drag with
        | Dragging(_, _, Some iconSurface, _, _) when iconSurface.Current.Buffer.IsSome ->
            let buffer = iconSurface.Current.Buffer.Value
            let iconX = int server.PointerX
            let iconY = int server.PointerY
            drawSurfaceBuffer fbPixels width height buffer iconX iconY
        | _ -> ()

        // Draw cursor on top (use client-set cursor if available)
        match server.CompositorState.Cursor.Surface with
        | Some cursorSurface when cursorSurface.Current.Buffer.IsSome ->
            let buffer = cursorSurface.Current.Buffer.Value
            let cursorX = int server.PointerX - server.CompositorState.Cursor.HotspotX
            let cursorY = int server.PointerY - server.CompositorState.Cursor.HotspotY
            drawSurfaceBuffer fbPixels width height buffer cursorX cursorY
        | _ ->
            // Draw default cursor (small white square) if no cursor surface
            let cx = int server.PointerX
            let cy = int server.PointerY
            for dy in 0..7 do
                for dx in 0..7 do
                    let px = cx + dx
                    let py = cy + dy
                    if px >= 0 && px < width && py >= 0 && py < height then
                        fbPixels.[py * width + px] <- 0xffffffffu  // White
    | None -> ()

/// Composite surfaces to framebuffer
let compositeSurfaces (server: Server) (fb: nativeint) (fbStride: int) (fbWidth: int) (fbHeight: int) =
    // Clear to dark blue
    for y in 0..fbHeight-1 do
        let rowPtr = fb + nativeint (y * fbStride)
        for x in 0..fbWidth-1 do
            NativePtr.set (NativePtr.ofNativeInt<uint32> rowPtr) x 0xFF1a1a2eu

    // Draw each mapped surface (reverse to draw back-to-front, newest on top)
    for toplevel in List.rev server.CompositorState.Toplevels do
        let surface = toplevel.XdgSurface.Surface
        if surface.Mapped then
            let isFullscreen = toplevel.States.Contains(XdgToplevelState.Fullscreen)
            let useSSD = not isFullscreen && not toplevel.UseClientDecorations
            let geomX = toplevel.XdgSurface.GeometryX
            let geomY = toplevel.XdgSurface.GeometryY

            match surface.Current.Buffer with
            | Some buffer ->
                let surfaceX, surfaceY =
                    if useSSD then
                        toplevel.X + WindowDecorations.BorderWidth - geomX,
                        toplevel.Y + WindowDecorations.TitleBarHeight + WindowDecorations.BorderWidth - geomY
                    else
                        toplevel.X - geomX, toplevel.Y - geomY

                // Draw server-side decorations (only for SSD windows)
                if useSSD then
                    let gw = if toplevel.XdgSurface.GeometryWidth > 0 then toplevel.XdgSurface.GeometryWidth else buffer.Width
                    let gh = if toplevel.XdgSurface.GeometryHeight > 0 then toplevel.XdgSurface.GeometryHeight else buffer.Height
                    let contentX = toplevel.X + WindowDecorations.BorderWidth
                    let contentY = toplevel.Y + WindowDecorations.TitleBarHeight + WindowDecorations.BorderWidth
                    let geom = WindowDecorations.calculateGeometry contentX contentY gw gh
                    let isActive =
                        match server.CompositorState.FocusedSurface with
                        | Some focused -> focused.Id = surface.Id
                        | None -> false
                    let fbSpan = Span<uint32>(fb.ToPointer(), fbWidth * fbHeight)
                    WindowDecorations.drawDecorationToBuffer fbSpan fbWidth fbHeight geom toplevel.Title isActive

                // Copy buffer to framebuffer
                let srcPtr = buffer.RawData
                if srcPtr <> 0n then
                    for y in 0..buffer.Height-1 do
                        let dstRowY = surfaceY + y
                        if dstRowY >= 0 && dstRowY < fbHeight then
                            let srcRow = srcPtr + nativeint (y * buffer.Stride)
                            let dstRow = fb + nativeint (dstRowY * fbStride)

                            for x in 0..buffer.Width-1 do
                                let dstColX = surfaceX + x
                                if dstColX >= 0 && dstColX < fbWidth then
                                    let pixel = NativePtr.get (NativePtr.ofNativeInt<uint32> srcRow) x
                                    NativePtr.set (NativePtr.ofNativeInt<uint32> dstRow) dstColX pixel
            | None -> ()

/// Auto-focus first mapped surface if nothing is focused
let updateFocus (server: Server) =
    if server.CompositorState.FocusedSurface.IsNone then
        // Find first mapped surface and focus it
        match server.CompositorState.Toplevels |> List.tryFind (fun tl -> tl.XdgSurface.Surface.Mapped) with
        | Some toplevel ->
            let surface = toplevel.XdgSurface.Surface
            server.CompositorState.FocusedSurface <- Some surface
            printfn "[focus] Auto-focused surface %d" surface.Id

            // Send keyboard enter and selection offer
            match findClientForSurface server.CompositorState.Clients surface.Id with
            | Some client ->
                sendKeyboardEnter client server.CompositorState surface
                if client.SendOffset > 0 then
                    sendToClient client.Fd client.SendBuffer client.SendOffset
                // Send current clipboard selection if any
                sendSelectionOffer client server.CompositorState
                if client.SendOffset > 0 then
                    sendToClient client.Fd client.SendBuffer client.SendOffset
            | None -> ()
        | None -> ()

/// Main render loop iteration
let renderFrame (server: Server) =
    server.FrameCount <- server.FrameCount + 1UL

    // Log frame count occasionally
    if server.FrameCount % 60UL = 0UL then
        printfn "[compositor] Frame %d (DRM=%b, Headless=%b, surfaces=%d)" server.FrameCount server.DrmBackend.IsSome server.HeadlessFramebuffer.IsSome server.CompositorState.Surfaces.Length
        Console.Out.Flush()

    // Tick built-in app windows (updates clock, system stats, etc.)
    server.AppWindows.Tick()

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

                compositeSurfacesSkia server output.DumbPtr output.DumbPitch output.Mode.HDisplay output.Mode.VDisplay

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
                        compositeSurfacesSkia server ptr stride output.Mode.HDisplay output.Mode.VDisplay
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

        // Log occasionally
        if server.FrameCount % 60UL = 0UL then
            printfn "[compositor] Frame %d, %d surfaces" server.FrameCount server.CompositorState.Surfaces.Length

    | None ->
        // Headless mode - render to software buffer
        renderToHeadlessSkia server

        // Send frame callbacks
        let time = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
        for (client, _, _) in server.Clients do
            sendFrameCallbacks client server.CompositorState time
            if client.SendOffset > 0 then
                sendToClient client.Fd client.SendBuffer client.SendOffset
                client.SendOffset <- 0

        // Log occasionally
        if server.FrameCount % 60UL = 0UL then
            printfn "[compositor] Frame %d (headless), %d surfaces" server.FrameCount server.CompositorState.Surfaces.Length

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
            // Hit test with decoration awareness
            let hitResult = hitTestToplevels server.CompositorState.Toplevels server.PointerX server.PointerY

            // Determine surface under cursor (only client area hits count for pointer focus)
            let surfaceUnderCursor =
                match hitResult with
                | ClientAreaHit(toplevel, _, _) -> Some toplevel.XdgSurface.Surface
                | _ -> None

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
                        match hitResult with
                        | ClientAreaHit(_, relX, relY) ->
                            sendPointerEnter newClient server.CompositorState newSurface relX relY
                            sendPointerFrame newClient
                            if newClient.SendOffset > 0 then
                                sendToClient newClient.Fd newClient.SendBuffer newClient.SendOffset
                        | _ -> ()
                    | None -> ()
                | None -> ()

                // Update pointer focus
                server.CompositorState.PointerFocusedSurface <- surfaceUnderCursor

            // Send motion event to current surface (only for client area)
            match hitResult with
            | ClientAreaHit(toplevel, relX, relY) ->
                match findClientForSurface server.CompositorState.Clients toplevel.XdgSurface.Surface.Id with
                | Some client ->
                    sendPointerMotion client evt.TimeMs relX relY
                    sendPointerFrame client
                    if client.SendOffset > 0 then
                        sendToClient client.Fd client.SendBuffer client.SendOffset
                | None -> ()
            | _ -> ()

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
            | NoGrab -> ()

        // Hit test with decoration awareness
        let hitResult = hitTestToplevels server.CompositorState.Toplevels server.PointerX server.PointerY

        match hitResult with
        | ClientAreaHit(toplevel, relX, relY) ->
            let surface = toplevel.XdgSurface.Surface

            // Click focuses the surface
            if pressed && server.CompositorState.FocusedSurface <> Some surface then
                // Send leave to old focused surface
                match server.CompositorState.FocusedSurface with
                | Some oldSurface ->
                    match findClientForSurface server.CompositorState.Clients oldSurface.Id with
                    | Some oldClient ->
                        sendKeyboardLeave oldClient server.CompositorState oldSurface
                        if oldClient.SendOffset > 0 then
                            sendToClient oldClient.Fd oldClient.SendBuffer oldClient.SendOffset
                    | None -> ()
                | None -> ()

                // Set new focus and send enter
                server.CompositorState.FocusedSurface <- Some surface
                match findClientForSurface server.CompositorState.Clients surface.Id with
                | Some client ->
                    sendKeyboardEnter client server.CompositorState surface
                    if client.SendOffset > 0 then
                        sendToClient client.Fd client.SendBuffer client.SendOffset
                    // Send current clipboard selection
                    sendSelectionOffer client server.CompositorState
                    if client.SendOffset > 0 then
                        sendToClient client.Fd client.SendBuffer client.SendOffset
                    // Send primary selection
                    sendPrimarySelectionOffer client server.CompositorState
                    if client.SendOffset > 0 then
                        sendToClient client.Fd client.SendBuffer client.SendOffset
                | None -> ()
                printfn "[input] Focus changed to surface %d" surface.Id

            // Raise window on click (move to front of Toplevels list)
            if pressed then
                server.CompositorState.Toplevels <-
                    toplevel :: (server.CompositorState.Toplevels |> List.filter (fun t -> t.Id <> toplevel.Id))

            // Send button event to client
            match findClientForSurface server.CompositorState.Clients surface.Id with
            | Some client ->
                sendPointerButton client server.CompositorState evt.TimeMs evt.Button pressed
                sendPointerFrame client
                if client.SendOffset > 0 then
                    sendToClient client.Fd client.SendBuffer client.SendOffset
            | None -> ()

        | DecorationHit(toplevel, decorationHit) ->
            let surface = toplevel.XdgSurface.Surface

            // Decoration clicks also focus and raise the window
            if pressed then
                // Focus the window
                if server.CompositorState.FocusedSurface <> Some surface then
                    match server.CompositorState.FocusedSurface with
                    | Some oldSurface ->
                        match findClientForSurface server.CompositorState.Clients oldSurface.Id with
                        | Some oldClient ->
                            sendKeyboardLeave oldClient server.CompositorState oldSurface
                            if oldClient.SendOffset > 0 then
                                sendToClient oldClient.Fd oldClient.SendBuffer oldClient.SendOffset
                        | None -> ()
                    | None -> ()

                    server.CompositorState.FocusedSurface <- Some surface
                    match findClientForSurface server.CompositorState.Clients surface.Id with
                    | Some client ->
                        sendKeyboardEnter client server.CompositorState surface
                        if client.SendOffset > 0 then
                            sendToClient client.Fd client.SendBuffer client.SendOffset
                        sendSelectionOffer client server.CompositorState
                        if client.SendOffset > 0 then
                            sendToClient client.Fd client.SendBuffer client.SendOffset
                    | None -> ()

                // Raise window
                server.CompositorState.Toplevels <-
                    toplevel :: (server.CompositorState.Toplevels |> List.filter (fun t -> t.Id <> toplevel.Id))

                // Handle decoration-specific actions
                match decorationHit with
                | WindowDecorations.CloseButton ->
                    printfn "[decoration] Close button clicked for '%s'" toplevel.Title
                    match findClientForSurface server.CompositorState.Clients surface.Id with
                    | Some client ->
                        sendToplevelClose client toplevel
                        if client.SendOffset > 0 then
                            sendToClient client.Fd client.SendBuffer client.SendOffset
                    | None -> ()

                | WindowDecorations.MaximizeButton ->
                    printfn "[decoration] Maximize button clicked for '%s'" toplevel.Title
                    // Toggle maximized state
                    let isMaximized = toplevel.States.Contains(XdgToplevelState.Maximized)
                    if isMaximized then
                        toplevel.States <- toplevel.States.Remove(XdgToplevelState.Maximized)
                    else
                        toplevel.States <- toplevel.States.Add(XdgToplevelState.Maximized)
                    // Send configure with new state
                    match findClientForSurface server.CompositorState.Clients surface.Id with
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

                | WindowDecorations.MinimizeButton ->
                    printfn "[decoration] Minimize button clicked for '%s'" toplevel.Title
                    // For now, just unmap the surface (basic minimize)
                    surface.Mapped <- false

                | WindowDecorations.TitleBar ->
                    // Start move grab on left button press
                    if evt.Button = 0x110u then  // BTN_LEFT
                        server.Grab <- MoveGrab(toplevel, server.PointerX, server.PointerY, toplevel.X, toplevel.Y)
                        printfn "[grab] Started move grab for '%s' via title bar" toplevel.Title

                | WindowDecorations.Border edge ->
                    // Start resize grab on left button press
                    if evt.Button = 0x110u then  // BTN_LEFT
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

                | WindowDecorations.NoHit -> ()

        | NoToplevelHit -> ()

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

        // Find toplevel under touch point
        let hitResult = hitTestToplevels server.CompositorState.Toplevels (float x) (float y)
        match hitResult with
        | ClientAreaHit(toplevel, relX, relY) ->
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

        // Find toplevel and send motion
        let hitResult = hitTestToplevels server.CompositorState.Toplevels (float x) (float y)
        match hitResult with
        | ClientAreaHit(toplevel, relX, relY) ->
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

/// Remove a client and clean up its event source
let removeClient (server: Server) (fd: int) =
    // Find and remove the event source from the event loop
    match server.Clients |> List.tryFind (fun (_, f, _) -> f = fd) with
    | Some (client, _, Some es) ->
        server.Loop.RemoveSource(es)
        // Also remove from CompositorState.Clients
        server.CompositorState.Clients <- server.CompositorState.Clients |> List.filter (fun c -> c.Fd <> fd)
    | Some (_, _, None) ->
        server.CompositorState.Clients <- server.CompositorState.Clients |> List.filter (fun c -> c.Fd <> fd)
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

    // Check for Skia rendering test (CPU + GPU)
    if argv |> Array.contains "--skia-test" then
        Composit.Graphics.runSkiaTest()
    // Check for graphics test mode (standalone, no compositor)
    elif argv |> Array.contains "--graphics-test" then
        printfn "Running graphics test..."
        Composit.Graphics.runTest()
        0
    // Check for QEMU test mode
    elif argv |> Array.contains "--qemu-test" then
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
            AppWindows = AppWindowManager()
        }

        // Add built-in app windows
        if not noPanel then
            server.AppWindows.AddWindow(createDesktopPanel screenW)
        server.AppWindows.AddWindow(createClockWindow 50 (if noPanel then 50 else 50))
        server.AppWindows.AddWindow(createSystemMonitorWindow 50 (if noPanel then 220 else 220))

        // Wire up panel callbacks
        Composit.Ui.Apps.DesktopPanel.onLaunchApp <- fun cmd ->
            printfn "[panel] Launching: %s" cmd
            try
                let psi = System.Diagnostics.ProcessStartInfo(cmd)
                psi.UseShellExecute <- false
                psi.RedirectStandardOutput <- false
                psi.RedirectStandardError <- false
                System.Diagnostics.Process.Start(psi) |> ignore
            with ex ->
                printfn "[panel] Failed to launch %s: %s" cmd ex.Message

        Composit.Ui.Apps.DesktopPanel.onFocusWindow <- fun id ->
            printfn "[panel] Focus window %d" id
            match server.CompositorState.Toplevels |> List.tryFind (fun tl -> tl.Id = uint32 id) with
            | Some toplevel ->
                let surface = toplevel.XdgSurface.Surface
                // Send leave to old focused surface
                match server.CompositorState.FocusedSurface with
                | Some oldSurface when oldSurface <> surface ->
                    match findClientForSurface server.CompositorState.Clients oldSurface.Id with
                    | Some oldClient ->
                        sendKeyboardLeave oldClient server.CompositorState oldSurface
                        if oldClient.SendOffset > 0 then
                            sendToClient oldClient.Fd oldClient.SendBuffer oldClient.SendOffset
                    | None -> ()
                | _ -> ()
                // Set new focus
                server.CompositorState.FocusedSurface <- Some surface
                match findClientForSurface server.CompositorState.Clients surface.Id with
                | Some client ->
                    sendKeyboardEnter client server.CompositorState surface
                    if client.SendOffset > 0 then
                        sendToClient client.Fd client.SendBuffer client.SendOffset
                | None -> ()
            | None -> ()

        Composit.Ui.Apps.DesktopPanel.onCloseWindow <- fun id ->
            printfn "[panel] Close window %d" id
            match server.CompositorState.Toplevels |> List.tryFind (fun tl -> tl.Id = uint32 id) with
            | Some toplevel ->
                match findClientForSurface server.CompositorState.Clients toplevel.XdgSurface.Surface.Id with
                | Some client ->
                    sendToplevelClose client toplevel
                    if client.SendOffset > 0 then
                        sendToClient client.Fd client.SendBuffer client.SendOffset
                | None -> ()
            | None -> ()

        // Start test control server if requested
        let testControlServer =
            match testControlPort with
            | Some port ->
                let handlers: Composit.TestControl.CommandHandlers = {
                    Screenshot = fun path ->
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
                        let hitResult = hitTestToplevels server.CompositorState.Toplevels server.PointerX server.PointerY
                        match hitResult with
                        | ClientAreaHit(toplevel, relX, relY) ->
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
                        server.PointerX <- float x
                        server.PointerY <- float y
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

            // Update desktop panel window list
            if not noPanel then
                let windowInfos =
                    server.CompositorState.Toplevels
                    |> List.mapi (fun idx tl ->
                        let focused =
                            match server.CompositorState.FocusedSurface with
                            | Some s -> tl.XdgSurface.Surface.Id = s.Id
                            | None -> false
                        { Composit.Ui.Menu.WindowInfo.Id = idx + 1  // 1-indexed
                          Title = if tl.Title = "" then tl.AppId else tl.Title
                          AppId = tl.AppId
                          Focused = focused } : Composit.Ui.Menu.WindowInfo)
                Composit.Ui.Apps.DesktopPanel.updateWindows windowInfos

            // Render frame
            renderFrame server

            // Process screencopy frames after rendering (copies framebuffer to client buffers)
            match server.HeadlessFramebuffer with
            | Some fb ->
                processScreencopyFrames server.Clients server.CompositorState fb server.ScreenWidth server.ScreenHeight
                // Send screencopy responses to clients
                for (client, _, _) in server.Clients do
                    if client.SendOffset > 0 then
                        sendToClient client.Fd client.SendBuffer client.SendOffset
                        client.SendOffset <- 0
            | None -> ()

            // Save screenshot if requested
            if not screenshotSaved then
                match screenshotPath with
                | Some path when server.FrameCount >= screenshotFrame ->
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
