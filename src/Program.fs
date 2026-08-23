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
open Composit.Desktop
open Composit.WindowDecorations
open Composit.Libinput
open Composit.Shell.Render
open Composit.Shell.Apps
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
    extern int dup(int fd)

    [<DllImport("libc")>]
    extern int poll(nativeint fds, uint32 nfds, int timeout)

    // SO_PEERCRED: read the connecting process's pid (to tag the Xwayland client).
    [<DllImport("libc")>]
    extern int getsockopt(int sockfd, int level, int optname, byte[] optval, int[] optlen)

    // stat(2) — to read a DRM node's st_rdev (dev_t) for dmabuf-feedback main_device.
    [<DllImport("libc", SetLastError = true)>]
    extern int stat(string pathname, byte[] statbuf)

    /// Peer pid of a connected unix socket, or 0 on failure. struct ucred = {pid;uid;gid}.
    let peerPid (fd: int) : int =
        let buf = Array.zeroCreate<byte> 12
        let len = [| 12 |]
        if getsockopt(fd, 1 (*SOL_SOCKET*), 17 (*SO_PEERCRED*), buf, len) = 0 then
            System.BitConverter.ToInt32(buf, 0)
        else 0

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
    | AppWindowMoveGrab of window: Composit.Shell.Apps.AppWindow * startX: float * startY: float * origX: int * origY: int
    | AppWindowResizeGrab of window: Composit.Shell.Apps.AppWindow * startX: float * startY: float * origW: int * origH: int * edges: uint32
    | Wm2ButtonGrab of window: Composit.Shell.Apps.SceneWindow * startMs: int64 * deleteArmed: bool

// wm2 menu model + geometry live in the WM-policy layer:
open Composit.Wm.Wm2Menu

type Server = {
    Loop: IoUringEventLoop
    WlDisplay: WlDisplay
    mutable DrmBackend: DrmBackendState option
    CompositorState: CompositorState
    mutable Clients: (Client * int * EventLoop.EventSource option) list  // Client, fd, event source
    mutable Running: bool
    mutable FrameCount: uint64
    /// Event-driven rendering: the main loop only composites when this is set
    /// (see `requestFrame`). Starts true so the first frame is always drawn.
    mutable NeedsFrame: bool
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
    /// Keyboard repeat state
    mutable RepeatKeycode: uint32 option
    mutable RepeatNextTime: int64  // Unix milliseconds for next repeat
    mutable RepeatInDelay: bool    // True if in initial delay, false if in repeat rate
    /// Modifier key state (for keybindings)
    mutable SuperPressed: bool
    /// XKB modifier depressed bitmask (for WS keyboard path)
    mutable ModifiersDepressed: uint32
    /// True while the focused client has been switched to a virtual keyboard's keymap;
    /// the next real key restores the compositor keymap.
    mutable FocusKeymapIsVirtual: bool
    /// Built-in app windows
    AppWindows: AppWindowManager
    /// Unified z-order for all windows, first = front/top
    mutable SceneStack: SceneWindow list
    /// wm2-style hidden/iconic windows, restored through the root menu
    mutable HiddenWindows: SceneWindow list
    /// Active wm2 root menu, if any
    mutable Wm2Menu: Wm2MenuState option
    /// Temporary cursor override used by wm2's long-hold delete affordance.
    mutable Wm2CursorOverride: byte option
    /// Always-on-top panel, not in SceneStack
    mutable PanelWindow: AppWindow option
    /// Launcher popup, rendered on top of panel
    mutable LauncherWindow: AppWindow option
    /// Notification-center popup, rendered on top of panel (right-aligned)
    mutable NotifWindow: AppWindow option
    /// Quick-settings (control center) popup, rendered on top of panel (right-aligned)
    mutable QuickWindow: AppWindow option
    /// The Wayland client that is Xwayland (tagged via SO_PEERCRED), so its
    /// surfaces can be resolved from WL_SURFACE_ID for the X11 WM half.
    mutable XwaylandClient: Client option
    /// Synthetic toplevel Uid → the X11 window it represents (for close/focus bridging).
    XwaylandToplevels: System.Collections.Generic.Dictionary<int, Composit.XwaylandWm.X11Window>
    /// Toplevel Uid → pre-tile geometry (x,y,w,h), so Super+Down can restore a
    /// snapped/maximized window to where it was before tiling.
    WindowTileMemory: System.Collections.Generic.Dictionary<int, int * int * int * int>
    /// Virtual desktops: the workspace currently shown (0-based).
    mutable CurrentWorkspace: int
    /// SceneWindow.id → its workspace. Unassigned windows default to workspace 0.
    WindowWorkspace: System.Collections.Generic.Dictionary<int, int>
    /// Currently focused window (scene-level focus)
    mutable FocusedWindow: SceneWindow option
    /// Auto-placement offset for new windows
    mutable NextPlacementX: int
    mutable NextPlacementY: int
    /// Video encoder (for streaming) — GPU (NVENC) or CPU (FFmpeg) backend
    mutable Encoder: EncoderBackend option
    /// WebSocket server (for remote desktop)
    mutable WsServer: Composit.WebSocketServer.WsServer option
    /// Direct UDP streaming server (for native remote desktop clients)
    mutable StreamServer: Composit.Streaming.StreamingServer option
    /// WebRTC video sender (browser viewers; signaling rides the WsServer)
    mutable WebRtcSender: Composit.WebRtcSender option
}

and EncoderBackend =
    | GlNvenc of Composit.NvencEncoder.GlNvencPipeline
    | GpuNvenc of Composit.NvencEncoder.GpuEncoderPipeline
    | IntelVaapi of Composit.VaapiEncoder.VaapiEncoder
    | CpuFfmpeg of Composit.Encoder.VideoEncoder

/// Ask the main loop to composite a frame. Everything that changes what is on
/// screen (input, focus/stacking, workspace and theme switches, menus, the lock
/// curtain, builtin-window repaints) funnels through here, so an idle desktop
/// costs nothing.
let inline requestFrame (server: Server) = server.NeedsFrame <- true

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

/// Flush accumulated events in client.SendBuffer and reset offset
let flushClient (client: Client) =
    if client.SendOffset > 0 then
        sendToClient client.Fd client.SendBuffer client.SendOffset
        client.SendOffset <- 0

/// Ensure pointer focus is on the given surface, sending leave/enter events if needed.
/// Call before sendPointerButton when a click targets a surface that may not have pointer focus
/// (e.g., when a dialog appeared under the cursor without mouse movement).
let ensurePointerFocus (state: CompositorState) (surface: WlSurface) (relX: int) (relY: int) =
    let needsChange =
        match state.PointerFocusedSurface with
        | Some prev -> prev.Id <> surface.Id
        | None -> true
    if needsChange then
        match state.PointerFocusedSurface with
        | Some oldSurface ->
            match findClientForSurface state.Clients oldSurface with
            | Some oldClient ->
                sendPointerLeave oldClient state oldSurface
                sendPointerFrame oldClient
                flushClient oldClient
            | None -> ()
        | None -> ()
        match findClientForSurface state.Clients surface with
        | Some newClient ->
            sendPointerEnter newClient state surface relX relY
            sendPointerFrame newClient
            flushClient newClient
        | None -> ()
        state.PointerFocusedSurface <- Some surface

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
    // Close our copy of the transferred fd: the receiver got a dup via SCM_RIGHTS.
    // If we keep it open, a pipe's write-end never fully closes, so the reading
    // end never sees EOF (e.g. clipboard/DnD data transfers hang or never flush).
    Native.close(sendFd) |> ignore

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

/// CRC32 (PNG polynomial) over a byte span.
let private crc32Table =
    let t = Array.zeroCreate<uint32> 256
    for n in 0..255 do
        let mutable c = uint32 n
        for _ in 0..7 do
            c <- if c &&& 1u <> 0u then 0xEDB88320u ^^^ (c >>> 1) else c >>> 1
        t.[n] <- c
    t

let private crc32 (data: byte[]) =
    let mutable c = 0xFFFFFFFFu
    for b in data do
        c <- crc32Table.[int ((c ^^^ uint32 b) &&& 0xFFu)] ^^^ (c >>> 8)
    c ^^^ 0xFFFFFFFFu

/// Save a BGRA framebuffer as a PNG (truecolor RGB), no external dependencies.
/// Used by the headless e2e screenshot path — pure software, no video encoding.
let saveFramebufferAsPng (path: string) (fb: byte[]) (width: int) (height: int) =
    let beU32 (v: uint32) = [| byte (v >>> 24); byte (v >>> 16); byte (v >>> 8); byte v |]
    let chunk (typ: string) (data: byte[]) =
        let typeBytes = System.Text.Encoding.ASCII.GetBytes typ
        let crc = crc32 (Array.append typeBytes data)
        Array.concat [ beU32 (uint32 data.Length); typeBytes; data; beU32 crc ]

    // Raw image: each row prefixed with filter byte 0, pixels as RGB (BGRA -> RGB).
    let stride = width * 3
    let raw = Array.zeroCreate<byte> (height * (stride + 1))
    for y in 0..height-1 do
        let rowOff = y * (stride + 1)
        raw.[rowOff] <- 0uy  // filter: none
        for x in 0..width-1 do
            let s = (y * width + x) * 4
            let d = rowOff + 1 + x * 3
            raw.[d] <- fb.[s + 2]      // R
            raw.[d + 1] <- fb.[s + 1]  // G
            raw.[d + 2] <- fb.[s]      // B

    let idat =
        use ms = new System.IO.MemoryStream()
        (use z = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.Fastest)
         z.Write(raw, 0, raw.Length))
        ms.ToArray()

    let ihdr = Array.concat [ beU32 (uint32 width); beU32 (uint32 height); [| 8uy; 2uy; 0uy; 0uy; 0uy |] ]
    use file = System.IO.File.Create(path)
    file.Write([| 0x89uy; 0x50uy; 0x4Euy; 0x47uy; 0x0Duy; 0x0Auy; 0x1Auy; 0x0Auy |], 0, 8)
    let ihdrChunk = chunk "IHDR" ihdr
    file.Write(ihdrChunk, 0, ihdrChunk.Length)
    let idatChunk = chunk "IDAT" idat
    file.Write(idatChunk, 0, idatChunk.Length)
    let iendChunk = chunk "IEND" [||]
    file.Write(iendChunk, 0, iendChunk.Length)
    printfn "[screenshot] Saved PNG %s (%dx%d)" path width height

/// Save a renderer framebuffer as PPM for direct paint fixtures.
let saveRendererFramebufferAsPpm (path: string) (fb: Renderer.Types.Framebuffer) =
    match Renderer.Types.Framebuffer.tryGetArray fb with
    | None -> failwith "Renderer framebuffer is not array-backed"
    | Some pixels ->
        use file = System.IO.File.Create(path)
        use writer = new System.IO.StreamWriter(file)
        writer.WriteLine("P6")
        writer.WriteLine($"{fb.W} {fb.H}")
        writer.WriteLine("255")
        writer.Flush()

        let rgb = Array.zeroCreate<byte> (fb.W * fb.H * 3)
        for y in 0 .. fb.H - 1 do
            for x in 0 .. fb.W - 1 do
                let p = pixels.[y * fb.W + x]
                let dst = (y * fb.W + x) * 3
                rgb.[dst] <- Renderer.Types.Pixel.r p
                rgb.[dst + 1] <- Renderer.Types.Pixel.g p
                rgb.[dst + 2] <- Renderer.Types.Pixel.b p
        file.Write(rgb, 0, rgb.Length)
        printfn "[fixture] Saved %s (%dx%d)" path fb.W fb.H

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

/// Cached managed-array framebuffer per buffer to avoid native memory leak from UnmanagedMemoryManager
let private managedFbCache = System.Collections.Generic.Dictionary<uint32, Framebuffer>()

/// True while building the scene command list for the GPU backend (vs the software
/// raster backend). When true, SHM client surfaces emit BlitTexture (a persistent GL
/// texture uploaded once on commit) instead of Blit (CPU pixels re-uploaded each
/// frame); the software path keeps using Blit since it has no GL context.
let mutable private renderingForGpu = false

/// Emit a Blit command for a client surface buffer onto a DrawContext
let drawSurfaceToContext (ctx: DrawContext) (buffer: WlBuffer) (x: float32) (y: float32) =
    if buffer.Width > 0 && buffer.Height > 0 then
        // Skip if buffer data has been invalidated (buffer/pool destroyed)
        match buffer.Data with
        | Some (ShmData(memory, stride)) when renderingForGpu && buffer.GlTex2D <> 0u ->
            // GPU path: draw the persistent texture uploaded once on commit (no copy).
            ctx.Emit(BlitTexture(buffer.GlTex2D, vec2 (float x) (float y), buffer.Width, buffer.Height, 1.0))
        | Some (ShmData(memory, stride)) when memory.Length >= stride * (buffer.Height - 1) + buffer.Width * 4 ->
            let fb =
                match managedFbCache.TryGetValue(buffer.Id) with
                | true, fb when fb.W = buffer.Width && fb.H = buffer.Height -> fb
                | _ ->
                    let fb = Framebuffer.create buffer.Width buffer.Height Color.black
                    managedFbCache.[buffer.Id] <- fb
                    fb
            let rowBytes = buffer.Width * 4
            let srcSpan = memory.Span
            let dstSpan = System.Runtime.InteropServices.MemoryMarshal.AsBytes(fb.Px.Span)
            if stride = rowBytes then
                srcSpan.Slice(0, rowBytes * buffer.Height).CopyTo(dstSpan)
            else
                for row in 0 .. buffer.Height - 1 do
                    srcSpan.Slice(row * stride, rowBytes).CopyTo(dstSpan.Slice(row * rowBytes, rowBytes))
            ctx.Emit(Blit(fb, vec2 (float x) (float y), 1.0))
        | Some (DmaBufGpu(_, Some texInfo)) ->
            // Zero-copy GPU client buffer: the dmabuf was imported to an EGLImage /
            // GL_TEXTURE_EXTERNAL_OES texture by importDmabufTextures (run with the GL
            // context current before the scene is submitted). GPU path only — the
            // software backend skips BlitExternalTexture.
            ctx.Emit(BlitExternalTexture(texInfo.GlTextureId, vec2 (float x) (float y), buffer.Width, buffer.Height, 1.0))
        | _ when buffer.RawData <> 0n ->
            let fb =
                match managedFbCache.TryGetValue(buffer.Id) with
                | true, fb when fb.W = buffer.Width && fb.H = buffer.Height -> fb
                | _ ->
                    let fb = Framebuffer.create buffer.Width buffer.Height Color.black
                    managedFbCache.[buffer.Id] <- fb
                    fb
            let rowBytes = buffer.Width * 4
            let stride = if buffer.Stride > 0 then buffer.Stride else rowBytes
            let src = Span<byte>(NativePtr.toVoidPtr (NativePtr.ofNativeInt<byte> buffer.RawData), stride * (buffer.Height - 1) + rowBytes)
            let dst = System.Runtime.InteropServices.MemoryMarshal.AsBytes(fb.Px.Span)
            if stride = rowBytes then
                src.CopyTo(dst)
            else
                for row in 0 .. buffer.Height - 1 do
                    src.Slice(row * stride, rowBytes).CopyTo(dst.Slice(row * rowBytes, rowBytes))
            ctx.Emit(Blit(fb, vec2 (float x) (float y), 1.0))
        | _ -> () // Buffer data invalidated, skip rendering

/// Compositor font (loaded once)
let mutable private compositorFont : Text.FontData option = None
let mutable private compositorBoldFont : Text.FontData option = None
let mutable private menuFont : Text.FontData option = None

/// Regular UI font path: a normal scalable TrueType (NotoSans), used by the
/// compositor's own text (getCompositorFont) and the widgets library
/// (Composit.Ui.Layout.initFont). The wm2 Lucida bitmaps are NOT used here —
/// only the title (Lucida Bold 14px) and menu (Lucida Medium 14px) use them, at
/// native size, because bitmap fonts only look right unscaled.
let regularFontPath () =
    [ System.Environment.GetEnvironmentVariable "COMPOSIT_FONT"
      // Normal scalable TrueType for the widgets/UI. The wm2 Lucida bitmaps are
      // fixed-size, so they're used only for the title + menu (which render at
      // their native 14px); everything else scales cleanly with a TTF.
      System.IO.Path.Combine(System.Environment.CurrentDirectory, "NotoSans-Regular.ttf")
      System.IO.Path.Combine(AppContext.BaseDirectory, "NotoSans-Regular.ttf")
      System.IO.Path.GetFullPath(System.IO.Path.Combine(System.Environment.CurrentDirectory, "..", "renderer", "NotoSans-Regular.ttf")) ]
    |> List.filter (fun p -> not (System.String.IsNullOrWhiteSpace p))
    |> List.tryFind System.IO.File.Exists
    |> Option.defaultValue "./NotoSans-Regular.ttf"

let getCompositorFont () =
    match compositorFont with
    | Some f -> f
    | None ->
        let f = Text.loadFontFile (regularFontPath ())
        compositorFont <- Some f
        f

let getCompositorBoldFont () =
    match compositorBoldFont with
    | Some f -> f
    | None ->
        let fontPath =
            [ System.Environment.GetEnvironmentVariable "COMPOSIT_BOLD_FONT"
              System.IO.Path.Combine(System.Environment.CurrentDirectory, "DejaVuSans-Bold.ttf")
              System.IO.Path.Combine(AppContext.BaseDirectory, "DejaVuSans-Bold.ttf")
              "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf"
              "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf" ]
            |> List.filter (fun p -> not (System.String.IsNullOrWhiteSpace p))
            |> List.tryFind System.IO.File.Exists
        let f =
            match fontPath with
            | Some path -> Text.loadFontFile path
            | None -> getCompositorFont()
        compositorBoldFont <- Some f
        f

/// wm2 menu font: the original wm2's menu font was
/// "-*-lucida-medium-r-*-*-14-*-75-75-*" — Lucida Medium 14px. Loaded as the
/// 75dpi PCF bitmap and rendered at its native 14px (crisp, no scaling). Falls
/// back to the regular TrueType UI font if the X11 fonts aren't installed.
let getMenuFont () =
    match menuFont with
    | Some f -> f
    | None ->
        let path =
            [ "/usr/share/fonts/X11/75dpi/luRS14.pcf.gz"
              "/usr/share/fonts/X11/100dpi/luRS12.pcf.gz" ]
            |> List.tryFind System.IO.File.Exists
        let f = match path with Some p -> Text.loadFontFile p | None -> getCompositorFont()
        menuFont <- Some f
        f

let private getMotifTitleFont () =
    let fontPath = Environment.GetEnvironmentVariable("COMPOSIT_MOTIF_TITLE_FONT")
    if not (String.IsNullOrWhiteSpace fontPath) && System.IO.File.Exists fontPath then
        Text.loadFontFile fontPath
    else
        getCompositorBoldFont()

let private motifEnvFloat (name: string) fallback =
    let value = Environment.GetEnvironmentVariable(name)
    if String.IsNullOrWhiteSpace value then
        fallback
    else
        match Double.TryParse(value, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
        | true, parsed -> parsed
        | false, _ -> fallback

let private measuredTabWidth (theme: Composit.Shell.Theme.Theme) (title: string) (clientWidth: int) =
    match theme.TabStyle with
    | Composit.Shell.Theme.Tab ->
        let outerWidth = clientWidth + theme.BorderWidth * 2
        let font = getCompositorFont()
        let titleTextWidth = int (Text.measureWidth font 12.0 title)
        let controlsWidth = theme.ButtonSize * 3 + WindowDecorations.ButtonSpacing + 22
        Some (min outerWidth (max (theme.ButtonSize * 3 + WindowDecorations.ButtonSpacing * 2 + 16) (titleTextWidth + controlsWidth)))
    | _ -> None

let private calculateDecorationGeometry (theme: Composit.Shell.Theme.Theme) (title: string) (contentX: int) (contentY: int) (contentWidth: int) (contentHeight: int) =
    WindowDecorations.calculateGeometryForThemeWithTabWidth theme (measuredTabWidth theme title contentWidth) contentX contentY contentWidth contentHeight

let private displayTitle (title: string) (appId: string) =
    if String.IsNullOrWhiteSpace title then appId else title

let private toplevelDecorationTheme (toplevel: XdgToplevel) =
    match toplevel.DecorationTheme with
    | Some theme -> theme
    | None ->
        Composit.Shell.Theme.decorationThemeFor {
            Kind = Composit.Shell.Theme.WaylandClient
            Title = displayTitle toplevel.Title toplevel.AppId
            AppId = toplevel.AppId
        }

let private builtinDecorationTheme (window: AppWindow) =
    match window.DecorationTheme with
    | Some theme -> theme
    | None ->
        Composit.Shell.Theme.decorationThemeFor {
            Kind = Composit.Shell.Theme.BuiltinApp
            Title = window.Title
            AppId = ""
        }

/// Lighten/darken a color by offset (clamped to 0-255)
let private adjustColor (c: Color) (offset: int) : Color =
    let clamp v = byte (max 0 (min 255 v))
    Color.rgb (clamp (int c.R + offset)) (clamp (int c.G + offset)) (clamp (int c.B + offset))

let private fillRectWithPaint (ctx: DrawContext) x y w h paint =
    let p = [
        PathSeg.MoveTo(vec2 x y)
        PathSeg.LineTo(vec2 (x + w) y)
        PathSeg.LineTo(vec2 (x + w) (y + h))
        PathSeg.LineTo(vec2 x (y + h))
        PathSeg.Close
    ]
    ctx.Emit(FillPath(p, paint, FillRule.NonZero))

let private fillRendererRectWithPaint (ctx: DrawContext) (r: Renderer.Types.Rect) paint =
    fillRectWithPaint ctx (float r.Pos.X) (float r.Pos.Y) (float r.Size.X) (float r.Size.Y) paint

let private drawBevelBox (ctx: DrawContext) x y w h fillColor hi midHi midSh sh =
    ctx.Emit(FillRect(rendererRect (float x) (float y) (float w) (float h), fillColor))
    ctx.Emit(Line(vec2 (float x) (float y), vec2 (float (x + w - 1)) (float y), hi, 1.0<px>))
    ctx.Emit(Line(vec2 (float x) (float (y + 1)), vec2 (float x) (float (y + h - 1)), hi, 1.0<px>))
    ctx.Emit(Line(vec2 (float (x + 1)) (float (y + 1)), vec2 (float (x + w - 2)) (float (y + 1)), midHi, 1.0<px>))
    ctx.Emit(Line(vec2 (float (x + 1)) (float (y + 2)), vec2 (float (x + 1)) (float (y + h - 2)), midHi, 1.0<px>))
    ctx.Emit(Line(vec2 (float x) (float (y + h - 1)), vec2 (float (x + w - 1)) (float (y + h - 1)), sh, 1.0<px>))
    ctx.Emit(Line(vec2 (float (x + w - 1)) (float y), vec2 (float (x + w - 1)) (float (y + h - 1)), sh, 1.0<px>))
    ctx.Emit(Line(vec2 (float (x + 1)) (float (y + h - 2)), vec2 (float (x + w - 2)) (float (y + h - 2)), midSh, 1.0<px>))
    ctx.Emit(Line(vec2 (float (x + w - 2)) (float (y + 1)), vec2 (float (x + w - 2)) (float (y + h - 2)), midSh, 1.0<px>))

let private motifActiveMenuButtonRows = [|
    "4A5E79536885536885536885536885536885536885536885536885536885536885536885536885536885536885536885536885"
    "84A1C78AB1E585ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE3"
    "84A1C76292D25588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC"
    "84A1C76292D25588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC"
    "84A1C76292D25588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC"
    "84A1C76292D25588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC"
    "84A1C76292D25588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC"
    "84A1C76292D25588CC598BCEA2C4F19EC1EF9EC1EF9EC1EF9EC1EF9EC1EF9EC1EF9EC1EF9EC1EF8DADD73D577A5588CC5588CC"
    "84A1C76292D25588CC598BCE96BAEB5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC4F7DB93D577A5588CC5588CC"
    "84A1C76292D25588CC598BCE96BAEB5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC4F7DB93D577A5588CC5588CC"
    "84A1C76292D25588CC598BCE96BAEB5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC4F7DB93D577A5588CC5588CC"
    "84A1C76292D25588CC598BCE93B5E245679445679445679445679445679445679445679445679442618B3D577A5588CC5588CC"
    "84A1C76292D25588CC5689CC6C97D1486DA0486DA0486DA0486DA0486DA0486DA0486DA0486DA0486DA04B74AC5588CC5588CC"
    "84A1C76292D25588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC"
    "84A1C76292D25588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC"
    "84A1C76292D25588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC"
    "84A1C76292D25588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC"
|]

let private motifActiveMinButtonRows = [|
    "5368855368855368855368855368855368855368855368855368855368855368855368855368855368855368855368854E627E"
    "97BCEC85ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE3779CCD"
    "85ADE35588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC4F7DB9"
    "85ADE35588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC4F7DB9"
    "85ADE35588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC4F7DB9"
    "85ADE35588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC4F7DB9"
    "85ADE35588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC4F7DB9"
    "85ADE35588CC5588CC5588CC5588CC5588CCA2C4F19EC1EF9EC1EF9EC1EF6983A5486DA05588CC5588CC5588CC5588CC4F7DB9"
    "85ADE35588CC5588CC5588CC5588CC5588CC9EC1EF5588CC5588CC5588CC456694486DA05588CC5588CC5588CC5588CC4F7DB9"
    "85ADE35588CC5588CC5588CC5588CC5588CC9EC1EF5588CC5588CC5588CC456694486DA05588CC5588CC5588CC5588CC4F7DB9"
    "85ADE35588CC5588CC5588CC5588CC5588CC9EC1EF5588CC5588CC5588CC456694486DA05588CC5588CC5588CC5588CC4F7DB9"
    "85ADE35588CC5588CC5588CC5588CC5588CC9DBFEC4567944567944567943D5678486DA05588CC5588CC5588CC5588CC4F7DB9"
    "85ADE35588CC5588CC5588CC5588CC5588CC719DD7486DA0486DA0486DA0486DA0507DBA5588CC5588CC5588CC5588CC4F7DB9"
    "85ADE35588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC4F7DB9"
    "85ADE35588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC4F7DB9"
    "85ADE35588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC4F7DB9"
    "85ADE35588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC4F7DB9"
|]

let private motifActiveMaxButtonRows = [|
    "5368855368855368855368855368855368855368855368855368855368855368855368855368855368855368855368854E627E"
    "97BCEC85ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE385ADE3779CCD"
    "85ADE35588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC4F7DB9"
    "85ADE35588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC4F7DB9"
    "85ADE35588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC4F7DB9"
    "85ADE35588CC5588CC5588CC8AB1E695BAEB95BAEB95BAEB95BAEB95BAEB95BAEB95BAEB95BAEB4A62845384C65588CC4F7DB9"
    "85ADE35588CC5588CC5588CC95BAEB5E8FD0598BCE598BCE598BCE598BCE598BCE598BCE598BCE3B516F5383C55588CC4F7DB9"
    "85ADE35588CC5588CC5588CC95BAEB598BCE5588CC5588CC5588CC5588CC5588CC5588CC5588CC3A506F5383C55588CC4F7DB9"
    "85ADE35588CC5588CC5588CC95BAEB598BCE5588CC5588CC5588CC5588CC5588CC5588CC5588CC3A506F5383C55588CC4F7DB9"
    "85ADE35588CC5588CC5588CC95BAEB598BCE5588CC5588CC5588CC5588CC5588CC5588CC5588CC3A506F5383C55588CC4F7DB9"
    "85ADE35588CC5588CC5588CC95BAEB598BCE5588CC5588CC5588CC5588CC5588CC5588CC5588CC3A506F5383C55588CC4F7DB9"
    "85ADE35588CC5588CC5588CC95BAEB598BCE5588CC5588CC5588CC5588CC5588CC5588CC5588CC3A506F5383C55588CC4F7DB9"
    "85ADE35588CC5588CC5588CC95BAEB598BCE5588CC5588CC5588CC5588CC5588CC5588CC5588CC3A506F5383C55588CC4F7DB9"
    "85ADE35588CC5588CC5588CC95BAEB598BCE5588CC5588CC5588CC5588CC5588CC5588CC5588CC3A506F5383C55588CC4F7DB9"
    "85ADE35588CC5588CC5588CC95BAEB4157773A506F3A506F3A506F3A506F3A506F3A506F3A506F35465F5383C55588CC4F7DB9"
    "85ADE35588CC5588CC5588CC598BCD5384C55383C55383C55383C55383C55383C55383C55383C55383C55487CB5588CC4F7DB9"
    "85ADE35588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC5588CC4F7DB9"
|]

let private motifInactiveTopLeftRows = [|
    "9C9C9C9898989C9C9C9F9F9F9D9D9D9D9D9D9B9B9B9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D9D7676766A6A6A9C9C9C"
    "9D9D9DA2A2A29595959393939494949595959696969595959595959595959595959595959595959595959595959595959595959595959595959595959595957070706868689E9E9E"
    "9C9C9C9595957070706E6E6E6F6F6F6F6F6F7070706F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F5959596A6A6A7D7D7D"
    "9C9C9C9090906F6F6F6A6A6A5B5B5B5959595858585A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A4C4C4C595959666666"
    "9C9C9C9393937070705B5B5B4F4F4F6868686A6A6A6969696969696969696969696969696969696969696969696969696969696969696969696969696969695757574F4F4F666666"
    "9D9D9D9696966E6E6E5B5B5B6868688E8E8E8282828181818181818181818181818181818181818181818181818181818181818181818181818181818181816464646969698F8F8F"
    "9D9D9D9A9A9A6D6D6D5959596969698181817070706F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F6F595959686868828282"
    "9D9D9D9696966F6F6F5A5A5A6A6A6A8080807070707070707070707171717070706E6E6E7171717272726E6E6E6E6E6E6E6E6E7474746C6C6C7171717272725A5A5A696969818181"
    "9D9D9D9595957070705A5A5A6A6A6A8181817070707070707070706F6F6F7171716D6D6D6A6A6A6A6A6A7070707575757070706E6E6E7171716B6B6B6F6F6F5B5B5B696969818181"
    "9D9D9D9595957070705A5A5A6A6A6A8181817070706F6F6F7272726A6A6A7272727272727171717676766E6E6E6C6C6C7070706D6D6D7575756A6A6A6D6D6D5D5D5D696969818181"
    "9D9D9D9595957070705A5A5A6A6A6A8181817070706D6D6D8080807373737777777676767272727474747979797979797575757474746A6A6A7676766F6F6F585858696969818181"
    "9D9D9D9595957070705A5A5A6A6A6A8181817070707171719A9A9A8C8C8C8F8F8F9292929393939292928F8F8F9191919494948888884343436868687070705B5B5B696969818181"
    "9D9D9D9595957070705A5A5A6A6A6A8181817070706C6C6C9797977575756E6E6E6E6E6E6F6F6F6F6F6F7070706E6E6E717171727272363636717171727272585858696969818181"
    "9D9D9D9595957070705A5A5A6A6A6A8181817070707171719B9B9B6F6F6F6D6D6D7070707070707070707171716E6E6E7272726E6E6E3E3E3E7070707070705A5A5A696969818181"
    "9D9D9D9595957070705A5A5A6A6A6A8181817070706F6F6F9D9D9D6868686E6E6E7373737272726F6F6F7070707070707171716B6B6B3C3C3C6F6F6F6F6F6F5D5D5D696969818181"
    "9D9D9D9595957070705A5A5A6A6A6A8181817070707171719090905151514646464444444545454343434747474444444747474B4B4B3B3B3B7070706F6F6F595959696969818181"
    "9D9D9D9595957070705A5A5A6A6A6A8181817070706B6B6B7F7F7F6464646464646969696A6A6A6969696C6C6C6565656868686060606060607474746E6E6E575757696969818181"
    "9D9D9D9595957070705A5A5A6A6A6A8181817070706F6F6F7171716F6F6F6C6C6C6F6F6F6D6D6D6A6A6A6B6B6B6C6C6C7676766E6E6E7070707171717171715E5E5E696969818181"
    "9D9D9D9595957070705A5A5A6A6A6A8181817070707373736C6C6C7171716D6D6D6E6E6E7171717272727272727171716F6F6F6E6E6E717171707070696969585858696969818181"
    "9D9D9D9595957070705A5A5A6A6A6A8181817070706F6F6F6B6B6B7272727373737070707070706D6D6D6F6F6F7171716A6A6A7171717070707272726C6C6C5A5A5A696969818181"
    "9D9D9D9595957070705A5A5A6A6A6A8181817070707070707272726E6E6E7171716D6D6D7171717171716E6E6E6F6F6F6D6D6D7272726E6E6E6E6E6E7070705B5B5B696969818181"
    "7676767272725A5A5A4D4D4D6A6A6A7474745A5A5A5858585C5C5C5858585C5C5C5959595B5B5B5959595A5A5A5A5A5A5959595B5B5B5B5B5B5A5A5A5C5C5C4C4C4C696969747474"
    "6969696969696868685757577F7F7FA9A9A8959594959594959594959594959594959594959594959594959594959594959594959594959594959594959594959594AEAEADAAA9A9"
|]

let private motifInactiveLeftStripRows = [|
    "818181656565959594"
    "7070705A5A5A959594"
    "7070705A5A5A959594"
    "7070705A5A5A959594"
    "7070705A5A5A959594"
    "7070705A5A5A959594"
    "7070705A5A5A959594"
    "7070705A5A5A959594"
    "7070705A5A5A959594"
    "7070705A5A5A959594"
    "7070705A5A5A959594"
    "7070705A5A5A959594"
    "7070705A5A5A959594"
    "7070705A5A5A959594"
    "7070705A5A5A959594"
    "7070705A5A5A959594"
    "7070705A5A5A959594"
    "7070705A5A5A959594"
    "7070705A5A5A959594"
    "7070705A5A5A959594"
    "7070705A5A5A959594"
    "7070705A5A5A8A8989"
    "7070705A5A5A8B8988"
    "7070705A5A5A8B8988"
    "7070705A5A5A8B8988"
    "7070705A5A5A8B8988"
    "7070705A5A5A8B8988"
    "7070705A5A5A8B8988"
    "7070705A5A5A8B8988"
    "7070705A5A5A8B8988"
    "7070705A5A5A8B8988"
    "7070705A5A5A8B8988"
    "7070705A5A5A8B8988"
    "7070705A5A5A8B8988"
    "7070705A5A5A8B8988"
    "7070705A5A5A8B8988"
|]

let private motifDaveDevuTitleRows = [|
    "5688CD5688CD5688CD5688CD5588CE5F94DA9ECBEBB2BFDF7B97CD5588CC5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5587CD5587CD5688CD5688CD5689CB5688CB5688CD5688CD5688CD5688CD5688CD5588CD5588CD5688CD5688CE5F94D89FCCEBB2BFDF7C96CD5688CC5688CD5587CC5587CC5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5588CD5489CD5588CD5588CC5488CC5588CD5688CD5688CD5688CD5488CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD"
    "5688CD5688CD5688CD5688CD5688CC679CE0CEF7FEEEE3EC95A0CE5588CC5688CE5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5587CD568BD078ACE0ADCEEDCADCF0CBD9ECB6C3E0869ED25B88CC5688CD5688CD5688CD5688CD5688CD5588CD659CE0CEF7FEEDE3EB94A1CD5688CC5588CD5488CC5587CC5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5488CD5588CD5688CE6197D68EBDE6B6D1EDC8DAEFC7D4EAACB8DA688CCD5688CD5688CE5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD"
    "5688CD5688CD5688CD5688CD5689CB679DE1CEF7FEEDE3EC95A0CE5688CC5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5992D797C8EED9E3F0BFCBE5A2BAE099BAE4B5D4F2DAE3EFABB1D66089CC5688CD5688CB5688CC5688CD5588CD669BE2CEF7FEEEE4EC95A1CD5688CC5588CD5588CD5587CC5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5687CC5488CD5688CD5688D078AEE6D2F1FBF3F5FBEFF6FCF9FBFBF6F6F9D2C4D95E87CB5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD"
    "5688CD5790D597CBEFE4F2FAE4E2ECABB7E4D0F7FEEEE4EC95A1CE5688CE77B3E5C4DFF5E5F1F8F1F4F8E0E1EDA7B1D56289CD6CAAE2C8E6F9EEDDE47895CE5688CC5B95DDCAF1FAE4E1EB929CCD5689D073ABE2BBDCF5E8F2FBECEBF3BEC0DA688BCC5688CD568CD38AC0EBD5DCEA93A2D25F8CCE5B8BCC598ACE5E94D384B9EBD2DFEC9CA6D05888CC5790D597CBEFE4F2FAE4E2ECABB6E4D0F7FEEDE3EC95A0CE5688CC568AD17EB6E7CCE5F8EDF4FBE6E4EFABB3D6638ACD6CA9E2C7E6F9EEDEE57895CE5688CC5B95DDCAF2FAE3E2EC909DD286BDEADDF4FAD2C5DA698FCD558BDABDF1FAEBEBF2A2A4CF6CA0DA8FB0DA6F94CF5E92D499D4F5F8FDFDF4F1EA7F8BCB5C97D6A4D6F6F1EDEFA3ACD55D88CC5688CD5688CD5688CD5688CC5688CB5587CC5587CC5688CD5688CD5688CD5688CD5688CD5688CD5688CD"
    "5489D18CCAF1EEFAFCFBFAFAE6EAF8EDF6FCF8FCFEEDE4EB94A1CD5588D08BC7EED8E3F2C9D7EEC8DEF4EEFAFEF6EFF2ABADD25997DAB1DBF6F8F9F3A7A4D15A88CC6BB7EFF6FCFBD9D4E0708BCF75B1E6D4F0FBF9F5F7D6DDF0D8EDFAFCFCFDD8CBDA6489CC67A3DEBAD8ECA3ACD46298DAB1DBF5F3F8F9E0D9EDD3ECF6B4B6D996C9EDC0C5DD6D8ED18CCAF1EEFAFCFBFAF9E6E9F6EDF4FBF8FCFEEDE3EC94A0CF5589D183C2F0EBF8FDF8F2F5CFD9EEDEF1FCF8F3F5BBBAD66298DAB1DBF6F8F9F3A6A3D05988CC6BB7EFF6FCFBD9D4E06F8BD289C0ECE6FBFDDAC8DA6A8FCD5389DBC4F8FEF5F2F5A8A5CD5688CD5688CD5688CD5688CD76BEF0F3FBFEF5EDE87C8ACB5E98D8A8D9F8F8F2F1A7ADD55E88CC5688CD5688CD5688CD5788CD5588CD5489CD578BCE5A8BCE5989CD5688CC5688CC5688CD5889CD5688CD"
    "5799DDBFE4F8FBFDFAC8B7D55789CD77B7EEECFDFDEDE3EA94A0CD5688CC6093D16A9AD477A4D983A9DBAADBF8FBF9F8C8C5DB6589D18AC4EEE7F8FBD8C4D85F8CD19DDEFDFAF5F7BBB4D35992D69FCFF2F3FCFACCC4DF7E9ED573A9E7E2FDFEF1EEF0959AD17DB3E7BFD1E58098D390CBF2E9E6ED9AACD89BD1F5F1F3F7B2ADD57EB3E8BECFE481A6DDBFE4F8FAFDF8C9B6D45689CC77B7EEECFEFEEDE3EC94A0CE5898DCBEE3F8F9FDF8BFB2D7719CD685B8EDE9FDFCE0D9E78295D28AC4EEE7F8FBD8C4D85F8CD19CDEFDFAF5F7BBB4D35688D189C0EDE6FCFDD9C7DB6A8FCE548ADAC4F8FEF5F2F5A8A5CD5688CD5688CD5689CE639DDDBAE5F8F8F7F8C6BAD45988CC5B91D386B9E6B7C7E2869ED25A88CC5688CD5688CD5688CD5688CD578ACF699EDB99C2E8BCCFE8A8B7DC779BD26894D26E9EDA92AFD65D88CC"
    "5BA3E2CFEAFAFEFCF29B96CD5588CD669DE1D2F9FEEDE3EC94A0CE568DD288BFEBDCF1FAF2F0F7E1E9F6E7F4FCFDFBF9CDC9DE6B89CD66A8E4D0ECFBF8E5E6789DE1D4F9FDEEE9ED8D96CC5B99DAADDAF8FCFEFDF3F3F9EAEFF8E9EFF8E9EFF8E1E4F09EA5D486BBE9BCCAE17494D8ACDCF4D6C7DA5E8BCB5E9FE5DAF2F7B3ADD47BB2E5BCCEE485B0E2CEE9FAFEFCF29B96CD5588CD669DE2D2F9FDEDE3EC94A0CE5DA3E2CFEAFBFDFEFDF0F1F8E9EFF8E9EFF8E9EFF7D7D5E6889ACD66A8E5D0ECFBF7E6E6789DE1D3F8FDEEEAEE8D96CC5589D289C0ECE6FCFDD9C7DB6A8FCD538BDAC6F8FEF5F2F5A8A5CD5587CC578CD06FA5E0BAE0F7F0F1F6C8C2DA6589CC5488CC5587CC5688CD5688CD5488CD5588CD5688CD5688CD5688CD5688CD5E97D7A0D0F2DBE4F2D3E1F3DDEBF7E6EBF4D4DFF2DAE9F5C7C0D85C88CC"
    "5A9EDFC8E7F9FCFCF4A69ECE5588CD6AA4E5DAFAFEEEE3EC95A0CE5A9EDFC7E7F8FCFBF6BCB6DA7BA3D9A2D8F8FCFBF8CDCADE6B89CC5691D9ABDBF5F6F9F6BECFF3F7FDFDDACEDC6588CB5996D9A7D5F5F8FDFAD2CDE596B1DC8DAEDC8DB0DF98B8DE7996D183B9E7BDCCE07895D6A3D9F4DCD2DF6E92CE6EAEEBE2F2F7BAB8DB99C6EBBBC5DF74A4E0C8E7F9FCFCF4A69ECE5688CE6AA3E5DBF9FEEDE3EC95A1CE5B9EDFC7E7F9FBFDF9C5C0E08CAFDB8DAFDD91B4DF94AFD96F8FCD5691D9ABDAF5F6FAF4BED0F2F6FCFCDACEDC6588CB5589D187BFEBE4FBFDE0CCDD6C90CC5997E0D9FBFEF5F2F5A8A5CD598DD179AEE3C5E4F7E9EAF2B8B9D8648ACB5688CD5587CC578CCF6C9ED882A5D76B92CF5788CC5688CD5688CD5688CD5688CD5D92D27CAADC7896D15D8FD273A6DD9EC2E8B8CCE7A7B8DD7092CE5588CD"
    "558FD6A4D6F4F4FCFCDDD1E291AEDFA7D1F4F3FDFEEEE3EC95A0CE5A9EDFC6E7F9FCFBF5B5B3DA83AEE2C3E9FBFDFBF8CDCADD6B88CB5588CF7CBFEDE9F7FDF7F9FDFAF9F7B1A8D05688CC568CD388BFECE3F7FCE4DDEBA2B7DE90B3DF9EBFE6B2CADF768CCE74AEE3BFD4E78C9ED27CB8E9DBE9F2C1CCE9BEDBF4ECF7FBDFDEEDC1CFE792A3D35C90D6A4D6F4F4FBFCDDD2E292AFDEA8D1F5F3FDFEEDE3EC95A1CE578FD59ED1F3F2FBFBDCD2E696B2DD91B5E1A4C5E6A6BADB6C8ACC5588CF7CBFEDE9F7FDF8FAFDFAF9F8B1A9D05688CC5588CF7BB5E7DAF4FDF3E7ECA7BBE0A7D1F3F6FEFEF5F2F5A8A5CE6DA5E1C2E7FAF9FDFCEBE5EEB4C4E5A6C0E4A3BCDD738CCC5D96D69CCEF2E2E3EC9CA8D45D88CC5688CD5688CD5688CD5588CD5588CC5688CC5587CD5688CE5588CD5588CD5688CD5587CD5588CD5688CD"
    "5588CE6AA7E0BDE0F7F4F9FBE4E5F1CBD6F0E4FAFEEEE4EC95A1CE568FD38EC3ECE0F2FBEEEBF2CBD6ECC3E0F9FCFBF9CDCADD6B88CB5587CC5D9EE2CFEEFBFDFEFEF4E9E87B8ECC5688CD5688CE6198D99AC7EDD9ECF8EBF1F8E6EDF6E3E9F2C5CBDF718ACC5F99DAAAD1EEBEC2DC729AD585B3E1AAC4E49EB2DD9BC1E5A3BADF839FD35F8BCC5688CE6AA7E0BDE0F7F4F9FBE4E5F1CBD6F0E4FAFDEDE3EC94A0CE5588CD67A0DDAAD1F1E3F1F9ECF1F8E6EDF7DFE5EFB2BADA698ACD5688CD5D9EE2CFEEFBFCFEFFF5E8E97B8FCC5688CD5688CD619ADBA9D4F4EDF6FBECEBF3CBD0EDDDFAFEF5F2F5A8A6D17CB3E8DDFAFFFEFEFEFDFEFEFDFDFEFDFDFEF7F5EE9193CB5F98D8A9DBF9FBF4F2A9AED55E88CC5688CD5688CD5688CD5588CD5488CD5587CC5587CC5688CD5588CD5588CD5688CD5688CD5688CD5688CD"
    "5688CD568ACF6A9CD780A8DA82A4D77398D479A7DA80A1D5678FCD5688CD5D92D378A3DA83A7D97C9ED46C9CD884A8D9779AD15C88CC5688CD568BD174A3D984A9DB81A0D35B88CC5688CD5687CC5688CD5F92D374A1D882A8DA83A7D97DA1D66E95D05A88CC568AD073ACE3C2DEF1C6CBE38AA3D66E97D26797D78BBBE6B2C8E37E93CC5587CC5688CD568ACF6A9CD780A8DA82A4D77398D479A7DA80A1D5678ECD5688CC5688CE6295D579A3D983A9DA82A6D97A9FD46992CF5988CD5688CD568BD174A3D984A9DB82A0D25B88CC5688CD5688CD5689CF6698D67DA6DA82A4D77195D376A7DB82A5D86D90CE6094D47CA8DB85A9DB85A9DB85A9DB85A9DB84A7D6668BCC588CD06D9FD984A6D76D92CF5888CC5688CD5688CD5688CD5588CD5588CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD"
    "5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD588CCF6FA6DFB1D4F2E1ECF7E5ECF5E5EDF8E2E5EFB1B9D9688DCC5588CC5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD"
    "5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5689CD5B8CCF6598D57DA6D97FA0D3668FCF5B8ACE5688CE5588CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD5688CD"
|]

let private drawMotifPixelRows (ctx: DrawContext) x y (rows: string[]) =
    let colorAt (row: string) col =
        let i = col * 6
        let r = Convert.ToByte(row.Substring(i, 2), 16)
        let g = Convert.ToByte(row.Substring(i + 2, 2), 16)
        let b = Convert.ToByte(row.Substring(i + 4, 2), 16)
        Color.rgb r g b
    let sameAt (row: string) a b =
        String.CompareOrdinal(row, a * 6, row, b * 6, 6) = 0
    for rowIndex in 0 .. rows.Length - 1 do
        let row = rows.[rowIndex]
        let mutable runStart = 0
        for col in 1 .. row.Length / 6 do
            if col = row.Length / 6 || not (sameAt row runStart col) then
                ctx.Emit(FillRect(rendererRect (float (x + runStart)) (float (y + rowIndex)) (float (col - runStart)) 1.0, colorAt row runStart))
                runStart <- col

/// Draw BeOS-style beveled border frame
/// Real BeOS: raised frame with highlight (bright) on top-left, shadow (dark) on bottom-right
/// Each layer goes from outer (most contrast) to inner (least contrast)
let drawBeosBorder (ctx: DrawContext) (geom: DecorationGeometry) (isActive: bool) (t: Composit.Shell.Theme.Theme) =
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
let drawBeosTab (ctx: DrawContext) (geom: DecorationGeometry) (title: string) (isActive: bool) (t: Composit.Shell.Theme.Theme) =
    let font = getCompositorFont()
    let fontSize = 12.0
    let bs = t.ButtonSize
    let tabW = geom.TabWidth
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
    let cbx = int geom.CloseButtonRect.Left
    let cby = int geom.CloseButtonRect.Top
    let btnBg = adjustColor tabMid (-16)
    drawBevelBox ctx cbx cby bs bs btnBg tabHi tabMidHi tabMidSh tabSh

    // Minimize button
    let mbx = int geom.MinimizeButtonRect.Left
    let mby = int geom.MinimizeButtonRect.Top
    drawBevelBox ctx mbx mby bs bs btnBg tabHi tabMidHi tabMidSh tabSh
    ctx.Emit(Line(vec2 (float (mbx + 3)) (float (mby + bs - 4)), vec2 (float (mbx + bs - 4)) (float (mby + bs - 4)), tabSh, 1.0<px>))

    // Zoom button (right side of tab) — beveled with overlapping rectangles
    let zbx = int geom.MaximizeButtonRect.Left
    let zby = int geom.MaximizeButtonRect.Top
    drawBevelBox ctx zbx zby bs bs btnBg tabHi tabMidHi tabMidSh tabSh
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

/// Draw Amber-style decorations: polished modern tab with rounded corners, gradient, shadow, traffic-light buttons
let drawAmberDecorations (ctx: DrawContext) (geom: DecorationGeometry) (title: string) (isActive: bool) (t: Composit.Shell.Theme.Theme) =
    let font = getCompositorFont()
    let bw = t.BorderWidth
    let tbh = t.TitleBarHeight
    let cr = t.WindowCornerRadius

    // Drop shadow on active windows
    if isActive then
        let shadowRect = rendererRect (float geom.OuterX) (float geom.OuterY) (float geom.OuterWidth) (float geom.OuterHeight)
        ctx.Emit(BoxShadow(shadowRect, 0.0, 3.0, 12, 0.0<px>, Color.rgba 0uy 0uy 0uy 90uy, false, Some (cr * 1.0<px>)))

    // Thin border frame
    let borderColor = if isActive then t.ActiveBorderColor else t.InactiveBorderColor
    let outerFrame = rendererRect (float geom.OuterX) (float geom.OuterY) (float geom.OuterWidth) (float geom.OuterHeight)
    ctx.Emit(FillRoundedRect(outerFrame, cr * 1.0<px>, borderColor))

    // Client area fill (inside border)
    let clientRect = rendererRect (float geom.ClientX) (float geom.ClientY) (float geom.ClientWidth) (float geom.ClientHeight)
    ctx.Emit(FillRect(clientRect, Color.rgb 230uy 230uy 225uy))

    // Tab with rounded top corners (6px TL/TR, 0 BL/BR)
    let tabRect = rendererRect (float geom.TitleBarX) (float geom.TitleBarY) (float geom.TitleBarWidth) (float tbh)
    let gradTop = if isActive then t.ActiveTabGradientTop else t.InactiveTabGradientTop
    let gradMid = if isActive then t.ActiveTabColor else t.InactiveTabColor
    let gradBot = if isActive then t.ActiveTabGradientBottom else t.InactiveTabGradientBottom

    // Solid base with rounded top corners
    ctx.Emit(FillRoundedRect4(tabRect, cr * 1.0<px>, cr * 1.0<px>, 0.0<px>, 0.0<px>, gradMid))

    // 3-stop gradient overlay via path
    let tabPath = [
        PathSeg.MoveTo(vec2 (float geom.TitleBarX) (float geom.TitleBarY))
        PathSeg.LineTo(vec2 (float (geom.TitleBarX + geom.TitleBarWidth)) (float geom.TitleBarY))
        PathSeg.LineTo(vec2 (float (geom.TitleBarX + geom.TitleBarWidth)) (float (geom.TitleBarY + tbh)))
        PathSeg.LineTo(vec2 (float geom.TitleBarX) (float (geom.TitleBarY + tbh)))
        PathSeg.Close
    ]
    ctx.Emit(FillPath(tabPath,
        LinearGradient(vec2 0.0 (float geom.TitleBarY), vec2 0.0 (float (geom.TitleBarY + tbh)),
            [ { Offset = 0.0; StopColor = gradTop }; { Offset = 0.5; StopColor = gradMid }; { Offset = 1.0; StopColor = gradBot } ],
            SpreadMode.Pad),
        FillRule.NonZero))

    // Traffic-light circular buttons: close=red, max=green, min=amber
    let bs = float t.ButtonSize
    let btnRadius = bs / 2.0
    let closeCenter = vec2 (float (ButtonRect.midX geom.CloseButtonRect)) (float (ButtonRect.midY geom.CloseButtonRect))
    let maxCenter = vec2 (float (ButtonRect.midX geom.MaximizeButtonRect)) (float (ButtonRect.midY geom.MaximizeButtonRect))
    let minCenter = vec2 (float (ButtonRect.midX geom.MinimizeButtonRect)) (float (ButtonRect.midY geom.MinimizeButtonRect))
    ctx.Emit(FillCircle(closeCenter, btnRadius * 1.0<px>, t.ErrorColor))
    ctx.Emit(FillCircle(maxCenter, btnRadius * 1.0<px>, t.SuccessColor))
    ctx.Emit(FillCircle(minCenter, btnRadius * 1.0<px>, t.WarningColor))

    // Title text
    let titleColor = if isActive then t.ActiveTitleText else t.InactiveTitleText
    let titleX = float (geom.TitleBarX + 10)
    let titleY = float (geom.TitleBarY + tbh / 2 + 4)
    ctx.SetFill(Solid titleColor)
    ctx.SetFont(font, 12.0)
    ctx.FillText(titleX, titleY, title)

/// Draw Slate-style decorations: clean Haiku-inspired with accent stripe, pill buttons
let drawSlateDecorations (ctx: DrawContext) (geom: DecorationGeometry) (title: string) (isActive: bool) (t: Composit.Shell.Theme.Theme) =
    let font = getCompositorFont()
    let bw = t.BorderWidth
    let tbh = t.TitleBarHeight
    let cr = t.WindowCornerRadius

    // Soft drop shadow
    if isActive then
        let shadowRect = rendererRect (float geom.OuterX) (float geom.OuterY) (float geom.OuterWidth) (float geom.OuterHeight)
        ctx.Emit(BoxShadow(shadowRect, 0.0, 1.0, 6, 0.0<px>, Color.rgba 0uy 0uy 0uy 50uy, false, Some (cr * 1.0<px>)))

    // Outer frame with subtle rounded corners
    let outerRect = rendererRect (float geom.OuterX) (float geom.OuterY) (float geom.OuterWidth) (float geom.OuterHeight)
    let borderColor = if isActive then t.ActiveBorderColor else t.InactiveBorderColor
    ctx.Emit(FillRoundedRect(outerRect, cr * 1.0<px>, borderColor))

    // Title bar with 2-stop gradient
    let titleRect = rendererRect (float geom.TitleBarX) (float geom.TitleBarY) (float geom.TitleBarWidth) (float tbh)
    let gradTop = if isActive then t.ActiveTabGradientTop else t.InactiveTabGradientTop
    let gradBot = if isActive then t.ActiveTabGradientBottom else t.InactiveTabGradientBottom
    let titleBarColor = if isActive then t.ActiveTabColor else t.InactiveTabColor
    ctx.Emit(FillRoundedRect(titleRect, 2.0<px>, titleBarColor))
    // Gradient overlay
    let tbPath = [
        PathSeg.MoveTo(vec2 (float geom.TitleBarX) (float geom.TitleBarY))
        PathSeg.LineTo(vec2 (float (geom.TitleBarX + geom.TitleBarWidth)) (float geom.TitleBarY))
        PathSeg.LineTo(vec2 (float (geom.TitleBarX + geom.TitleBarWidth)) (float (geom.TitleBarY + tbh)))
        PathSeg.LineTo(vec2 (float geom.TitleBarX) (float (geom.TitleBarY + tbh)))
        PathSeg.Close
    ]
    ctx.Emit(FillPath(tbPath,
        LinearGradient(vec2 0.0 (float geom.TitleBarY), vec2 0.0 (float (geom.TitleBarY + tbh)),
            [ { Offset = 0.0; StopColor = gradTop }; { Offset = 1.0; StopColor = gradBot } ],
            SpreadMode.Pad),
        FillRule.NonZero))

    // Active: thin 2px accent stripe at top (steel blue)
    if isActive then
        let stripeRect = rendererRect (float geom.TitleBarX) (float geom.TitleBarY) (float geom.TitleBarWidth) 2.0
        ctx.Emit(FillRect(stripeRect, Color.rgb 70uy 130uy 180uy))

    // Pill-shaped buttons (small rounded rects)
    let btnRect (br: WindowDecorations.ButtonRect) =
        rendererRect (float br.Left) (float br.Top) (float br.Width) (float br.Height)
    ctx.Emit(FillRoundedRect(btnRect geom.CloseButtonRect, float t.ButtonRadius * 1.0<px>, t.ErrorColor))
    ctx.Emit(FillRoundedRect(btnRect geom.MaximizeButtonRect, float t.ButtonRadius * 1.0<px>, t.SuccessColor))
    ctx.Emit(FillRoundedRect(btnRect geom.MinimizeButtonRect, float t.ButtonRadius * 1.0<px>, t.WarningColor))

    // Title text
    let titleColor = if isActive then t.ActiveTitleText else t.InactiveTitleText
    let titleX = float (geom.TitleBarX + 10)
    let titleY = float (geom.TitleBarY + tbh / 2 + 4)
    ctx.SetFill(Solid titleColor)
    ctx.SetFont(font, 13.0)
    ctx.FillText(titleX, titleY, title)

/// Draw Neon-style decorations: dramatic warm glow, radial gradient, circular buttons
let drawNeonDecorations (ctx: DrawContext) (geom: DecorationGeometry) (title: string) (isActive: bool) (t: Composit.Shell.Theme.Theme) =
    let font = getCompositorFont()
    let bw = t.BorderWidth
    let tbh = t.TitleBarHeight
    let cr = t.WindowCornerRadius

    // Warm glowing shadow on active windows
    if isActive then
        let shadowRect = rendererRect (float geom.OuterX) (float geom.OuterY) (float geom.OuterWidth) (float geom.OuterHeight)
        ctx.Emit(BoxShadow(shadowRect, 0.0, 0.0, 16, 0.0<px>, Color.rgba 255uy 180uy 0uy 100uy, false, Some (cr * 1.0<px>)))

    // Dark border frame
    let borderColor = if isActive then t.ActiveBorderColor else t.InactiveBorderColor
    let outerFrame = rendererRect (float geom.OuterX) (float geom.OuterY) (float geom.OuterWidth) (float geom.OuterHeight)
    ctx.Emit(FillRoundedRect(outerFrame, cr * 1.0<px>, borderColor))

    // Client fill
    let clientRect = rendererRect (float geom.ClientX) (float geom.ClientY) (float geom.ClientWidth) (float geom.ClientHeight)
    ctx.Emit(FillRect(clientRect, Color.rgb 42uy 42uy 47uy))

    // Tab with rounded top corners (8px)
    let tabRect = rendererRect (float geom.TitleBarX) (float geom.TitleBarY) (float geom.TitleBarWidth) (float tbh)
    let tabColor = if isActive then t.ActiveTabColor else t.InactiveTabColor
    ctx.Emit(FillRoundedRect4(tabRect, cr * 1.0<px>, cr * 1.0<px>, 0.0<px>, 0.0<px>, tabColor))

    if isActive then
        // Radial gradient on active tab: bright gold center → deep amber edges
        let centerX = float geom.TitleBarX + float geom.TitleBarWidth / 2.0
        let centerY = float geom.TitleBarY + float tbh / 2.0
        let radius = float geom.TitleBarWidth / 2.0
        let tabPath = [
            PathSeg.MoveTo(vec2 (float geom.TitleBarX) (float geom.TitleBarY))
            PathSeg.LineTo(vec2 (float (geom.TitleBarX + geom.TitleBarWidth)) (float geom.TitleBarY))
            PathSeg.LineTo(vec2 (float (geom.TitleBarX + geom.TitleBarWidth)) (float (geom.TitleBarY + tbh)))
            PathSeg.LineTo(vec2 (float geom.TitleBarX) (float (geom.TitleBarY + tbh)))
            PathSeg.Close
        ]
        ctx.Emit(FillPath(tabPath,
            RadialGradient(vec2 centerX centerY, radius * 1.0<px>,
                [ { Offset = 0.0; StopColor = Color.rgb 255uy 220uy 60uy }
                  { Offset = 1.0; StopColor = Color.rgb 180uy 110uy 0uy } ],
                SpreadMode.Pad),
            FillRule.NonZero))
    else
        // Inactive: dim gray gradient
        let tabPath = [
            PathSeg.MoveTo(vec2 (float geom.TitleBarX) (float geom.TitleBarY))
            PathSeg.LineTo(vec2 (float (geom.TitleBarX + geom.TitleBarWidth)) (float geom.TitleBarY))
            PathSeg.LineTo(vec2 (float (geom.TitleBarX + geom.TitleBarWidth)) (float (geom.TitleBarY + tbh)))
            PathSeg.LineTo(vec2 (float geom.TitleBarX) (float (geom.TitleBarY + tbh)))
            PathSeg.Close
        ]
        ctx.Emit(FillPath(tabPath,
            LinearGradient(vec2 0.0 (float geom.TitleBarY), vec2 0.0 (float (geom.TitleBarY + tbh)),
                [ { Offset = 0.0; StopColor = t.InactiveTabGradientTop }; { Offset = 1.0; StopColor = t.InactiveTabGradientBottom } ],
                SpreadMode.Pad),
            FillRule.NonZero))

    // Circular buttons with gradient fills
    let bs = float t.ButtonSize
    let btnRadius = bs / 2.0
    let closeCenter = vec2 (float (ButtonRect.midX geom.CloseButtonRect)) (float (ButtonRect.midY geom.CloseButtonRect))
    let maxCenter = vec2 (float (ButtonRect.midX geom.MaximizeButtonRect)) (float (ButtonRect.midY geom.MaximizeButtonRect))
    let minCenter = vec2 (float (ButtonRect.midX geom.MinimizeButtonRect)) (float (ButtonRect.midY geom.MinimizeButtonRect))
    ctx.Emit(FillCircle(closeCenter, btnRadius * 1.0<px>, t.ErrorColor))
    ctx.Emit(FillCircle(maxCenter, btnRadius * 1.0<px>, t.SuccessColor))
    ctx.Emit(FillCircle(minCenter, btnRadius * 1.0<px>, t.WarningColor))

    // Title text
    let titleColor = if isActive then t.ActiveTitleText else t.InactiveTitleText
    let titleX = float (geom.TitleBarX + 10)
    let titleY = float (geom.TitleBarY + tbh / 2 + 4)
    ctx.SetFill(Solid titleColor)
    ctx.SetFont(font, 13.0)
    ctx.FillText(titleX, titleY, title)

// ---------------------------------------------------------------------------
// Motif metal lighting overlay. A single overhead key light is biased
// upper-left, so:
//   - top edge   → brightest at the left, fades toward the right
//   - left frame → bright cool rim + vertical sheen (brighter at top)
//   - right frame→ shadow tint, slightly deeper toward the bottom
//   - bottom    → dark anti-light, deepest at the bottom-right corner
//   - corners   → top-left pools brightly, top-right has a faint glow,
//                 bottom-right gets an extra darkening pool
// Three variants ramp intensity + vertical sheen + corner sparkle:
//   Polish — subtle (intensity 0.6, no inner sheen, no sparkle)
//   Chrome — medium (intensity 1.0, vertical sheen, faint sparkle)
//   Mirror — strong (intensity 1.5, strong sheen, bright corner sparkle)
// All output is premultiplied (GL uses ONE / 1-SRC_A blending), so alpha=0
// leaves the underlying FVWM pixel art untouched.
// ---------------------------------------------------------------------------

type private MetalParams = {
    Intensity: float32      // overall alpha multiplier
    Sheen: float32          // 0..1 — strength of the vertical "wet metal" stripe
    Sparkle: float32        // 0..1 — extra corner-pool brightness
    AsymBias: float32       // 0..1 — how much top/bottom asymmetry to apply
}

let private metalParamsFor = function
    | Composit.Shell.Theme.Polish  -> { Intensity = 0.60f; Sheen = 0.0f; Sparkle = 0.0f; AsymBias = 1.0f }
    | Composit.Shell.Theme.Brushed -> { Intensity = 0.55f; Sheen = 0.6f; Sparkle = 0.0f; AsymBias = 1.0f }
    | Composit.Shell.Theme.Ridged  -> { Intensity = 0.55f; Sheen = 1.0f; Sparkle = 0.0f; AsymBias = 1.0f }
    | _ -> { Intensity = 0.0f; Sheen = 0.0f; Sparkle = 0.0f; AsymBias = 0.0f }

let private polishPalette (active: bool) =
    // Dark color only — deep navy on active, cool dark grey on inactive
    // (slight blue tint so the gradient reads against the FVWM inactive grey).
    if active then
        struct (0.04f, 0.08f, 0.16f)
    else
        struct (0.05f, 0.06f, 0.09f)

/// Per-element dark vignette in the rect's own local space. Output is
/// darkest at the rect's bottom-right corner, untouched at the top-left.
/// Each Motif element (title, button, frame segment) emits its own
/// vignette over its own rect — like individually-cast polished pieces
/// each shaded by the same upper-left key light.
let private polishElementShader (l: float32) (t: float32) (r: float32) (b: float32)
                                (active: bool) (p: MetalParams)
                                (strengthMul: float32) =
    let struct (dR, dG, dB) = polishPalette active
    // Inactive windows now get nearly the same strength as active so the
    // metallic vignette is visible on unfocused windows too.
    let strength     = (if active then 0.60f else 0.55f) * p.Intensity * strengthMul
    let edgeStrength = (if active then 0.55f else 0.50f) * p.Intensity * strengthMul
    let concentration = 1.5f + p.Sheen * 0.9f
    let w = r - l
    let h = b - t
    <@ fun (vPos: Gpu.vec2) ->
        let xRel = vPos.x - l
        let yRel = vPos.y - t
        let nx = Gpu.GpuMath.clamp (xRel / w) 0.0f 1.0f
        let ny = Gpu.GpuMath.clamp (yRel / h) 0.0f 1.0f
        // Diagonal gradient, slight x-bias.
        let diag = nx * 0.55f + ny * 0.45f
        let vignette = Gpu.GpuMath.pow' diag concentration
        // Tight corner accent — extra darkening in the bottom-right corner.
        let cdx = 1.0f - nx
        let cdy = 1.0f - ny
        let cornerAtten = Gpu.GpuMath.max' 0.0f (1.0f - (cdx * cdx + cdy * cdy) * 3.5f)
        let cornerSharp = Gpu.GpuMath.pow' cornerAtten 2.0f
        let a = Gpu.GpuMath.clamp (vignette * strength + cornerSharp * edgeStrength)
                                  0.0f 0.90f
        Gpu.mkVec4 (dR * a) (dG * a) (dB * a) a @>

/// Brushed-metal horizontal bands. Modulation is Y-only (cosine in y),
/// so every element — whether wide title bar or tall side frame — gets
/// horizontal bands. Frequency is tuned per element so wide elements get
/// fine grain across their height and tall elements get visible bands
/// spread down their length.
let private brushedElementShader (l: float32) (t: float32) (r: float32) (b: float32)
                                 (active: bool) (p: MetalParams)
                                 (strengthMul: float32)
                                 (freqY: float32) (stripeAmp: float32) =
    let struct (dR, dG, dB) = polishPalette active
    let strength = (if active then 0.55f else 0.50f) * p.Intensity * strengthMul
    let concentration = 1.4f
    let w = r - l
    let h = b - t
    <@ fun (vPos: Gpu.vec2) ->
        let xRel = vPos.x - l
        let yRel = vPos.y - t
        let nx = Gpu.GpuMath.clamp (xRel / w) 0.0f 1.0f
        let ny = Gpu.GpuMath.clamp (yRel / h) 0.0f 1.0f
        let diag = nx * 0.55f + ny * 0.45f
        let vignette = Gpu.GpuMath.pow' diag concentration
        // Pure horizontal banding — no X component, no vertical stripes.
        let stripe = 0.5f + 0.5f * Gpu.GpuMath.cos' (yRel * freqY)
        let a = Gpu.GpuMath.clamp
                  (vignette * strength + stripe * stripeAmp)
                  0.0f 0.90f
        Gpu.mkVec4 (dR * a) (dG * a) (dB * a) a @>

/// Periodic dark horizontal notch lines using `mod()` — knurled/industrial
/// trim. Y-only, no vertical line artifacts. `phaseY` shifts the notch
/// positions so they don't fall on the element's top/bottom edges (which
/// are already dark FVWM outlines).
let private ridgedElementShader (l: float32) (t: float32) (r: float32) (b: float32)
                                (active: bool) (p: MetalParams)
                                (strengthMul: float32)
                                (notchSpacingY: float32) (notchPhaseY: float32)
                                (notchWidth: float32) (notchAmp: float32) =
    let struct (dR, dG, dB) = polishPalette active
    let strength = (if active then 0.45f else 0.40f) * p.Intensity * strengthMul
    let concentration = 1.4f
    let w = r - l
    let h = b - t
    <@ fun (vPos: Gpu.vec2) ->
        let xRel = vPos.x - l
        let yRel = vPos.y - t
        let nx = Gpu.GpuMath.clamp (xRel / w) 0.0f 1.0f
        let ny = Gpu.GpuMath.clamp (yRel / h) 0.0f 1.0f
        let diag = nx * 0.55f + ny * 0.45f
        let vignette = Gpu.GpuMath.pow' diag concentration
        // Folded modulo — triangle wave; distance from nearest notch line.
        let modY = Gpu.GpuMath.mod' (yRel + notchPhaseY) notchSpacingY
        let distY = Gpu.GpuMath.min' modY (notchSpacingY - modY)
        let notch = Gpu.GpuMath.smoothstep notchWidth 0.0f distY
        let a = Gpu.GpuMath.clamp
                  (vignette * strength + notch * notchAmp)
                  0.0f 0.90f
        Gpu.mkVec4 (dR * a) (dG * a) (dB * a) a @>

let private emitElement (ctx: DrawContext) (l: int) (t: int) (w: int) (h: int)
                        (active: bool) (p: MetalParams) (strengthMul: float32)
                        (variant: Composit.Shell.Theme.MotifMetalVariant) =
    if w <= 0 || h <= 0 then () else
    let rect = rendererRect (float l) (float t) (float w) (float h)
    let fl, ft, fr, fb = float32 l, float32 t, float32 (l + w), float32 (t + h)
    // Decide which axis the procedural pattern runs along based on aspect
    // ratio. Element is "wide" if width >> height (e.g. title bars); "tall"
    // otherwise (side frames). Buttons are squarish — give both axes some.
    let aspect = float32 w / float32 h
    let isWide = aspect > 2.0f
    let isTall = aspect < 0.5f
    let expr =
        match variant with
        | Composit.Shell.Theme.Brushed ->
            let amp = (if active then 0.20f else 0.16f) * p.Intensity * strengthMul
            // Pure horizontal banding everywhere; frequency tuned to the
            // element's vertical extent so we see roughly 2-7 bands.
            let freqY =
                if isWide then 0.72f       // title/bottom: ~2-3 bands in 23px
                elif isTall then 0.13f     // side frame: ~6-7 bands down its length
                else 0.36f                 // button: ~1 visible band across 17px
            brushedElementShader fl ft fr fb active p strengthMul freqY amp
        | Composit.Shell.Theme.Ridged ->
            let amp = (if active then 0.55f else 0.45f) * p.Intensity * strengthMul
            let notchW = 1.4f
            // Horizontal notch lines. For wide elements we drop one notch
            // mid-height; for tall elements we space them every 22 px down
            // the length; for buttons, one notch through the middle.
            let spacingY, phaseY =
                if isWide then 28.0f, 14.0f - float32 h * 0.5f
                elif isTall then 22.0f, 0.0f
                else float32 h, float32 h * 0.5f
            ridgedElementShader fl ft fr fb active p strengthMul
                                spacingY phaseY notchW amp
        | _ ->
            polishElementShader fl ft fr fb active p strengthMul
    ctx.Emit(ShaderFill(rect, expr))

/// Title-band overlay — emitted BEFORE the buttons and title text are drawn,
/// so they composite on top of the shader.
let private emitMotifTitleArea (ctx: DrawContext) (variant: Composit.Shell.Theme.MotifMetalVariant)
                               (geom: DecorationGeometry) (isActive: bool) =
    if variant = Composit.Shell.Theme.Pixel then () else
    let p = metalParamsFor variant
    let titleH = geom.ClientY - geom.OuterY
    emitElement ctx geom.OuterX geom.OuterY geom.OuterWidth titleH isActive p 0.9f variant

/// Per-button overlay — emitted AFTER the button's pixel art so each button
/// gets its own polished bezel gradient on top.
let private emitMotifButton (ctx: DrawContext) (variant: Composit.Shell.Theme.MotifMetalVariant)
                            (br: WindowDecorations.ButtonRect) (isActive: bool) =
    if variant = Composit.Shell.Theme.Pixel then () else
    let p = metalParamsFor variant
    emitElement ctx (int br.Left) (int br.Top) (int br.Width) (int br.Height) isActive p 1.15f variant

/// Frame-segment overlays — emitted AFTER the side and bottom pixel art so
/// the shader is visible on top of the FVWM bevel scanlines. Each side is
/// split at the FVWM mid-notch so the upper and lower halves get their own
/// independent gradients (rather than one window-tall strip that smears the
/// gradient out invisibly).
let private emitMotifFrames (ctx: DrawContext) (variant: Composit.Shell.Theme.MotifMetalVariant)
                            (geom: DecorationGeometry) (isActive: bool) =
    if variant = Composit.Shell.Theme.Pixel then () else
    let p = metalParamsFor variant
    let ox, oy, ow, oh = geom.OuterX, geom.OuterY, geom.OuterWidth, geom.OuterHeight
    let cy = geom.ClientY
    let bw = geom.ClientX - ox
    let bottomY = oy + oh - 1
    let notchTop = bottomY - 23
    let notchBot = bottomY - 21
    let bottomStripTop = bottomY - bw + 1
    let sideBot = bottomStripTop
    let upperH = notchTop - cy
    let lowerH = sideBot - notchBot
    emitElement ctx ox cy bw upperH isActive p 1.1f variant
    emitElement ctx ox notchBot bw lowerH isActive p 1.1f variant
    let rx = ox + ow - bw
    emitElement ctx rx cy bw upperH isActive p 1.5f variant
    emitElement ctx rx notchBot bw lowerH isActive p 1.5f variant
    emitElement ctx ox bottomStripTop ow bw isActive p 1.3f variant

/// Draw the Motif/CDE crop literally: segmented 5px frame, 18px title band, three raised title buttons.
let drawMotifDecorations (ctx: DrawContext) (geom: DecorationGeometry) (titleText: string) (isActive: bool) (t: Composit.Shell.Theme.Theme) =
    let font = getMotifTitleFont()
    let ox, oy, ow, oh = geom.OuterX, geom.OuterY, geom.OuterWidth, geom.OuterHeight
    let cx, cy, cw, ch = geom.ClientX, geom.ClientY, geom.ClientWidth, geom.ClientHeight
    let controlX = cx
    let controlY = oy + 4
    let controlW = t.ButtonSize
    let sepX = controlX + controlW
    let titleX = sepX + 1
    let minButtonX = int geom.MinimizeButtonRect.Left
    let maxButtonX = int geom.MaximizeButtonRect.Left
    let minButtonRightX = minButtonX + controlW - 1
    let preButtonShadeX = minButtonX - 2
    let preButtonSepX = minButtonX - 1
    let buttonSepX = maxButtonX - 1
    let postButtonSepX = maxButtonX + controlW
    let rightFrameX = postButtonSepX + 1
    let titleTextLeft = titleX + 4
    let titleTextRight = minButtonX - 4
    let rightX = ox + ow - 1
    let bottomY = oy + oh - 1

    let cOuter = if isActive then Color.rgb 40uy 45uy 53uy else Color.rgb 157uy 157uy 157uy
    let cOuterRight = if isActive then Color.rgb 22uy 25uy 29uy else Color.rgb 90uy 90uy 90uy
    let cHiTop = if isActive then Color.rgb 137uy 165uy 203uy else Color.rgb 157uy 157uy 157uy
    let cHi0 = if isActive then Color.rgb 163uy 197uy 242uy else Color.rgb 149uy 149uy 149uy
    let cHi1 = if isActive then Color.rgb 133uy 173uy 227uy else Color.rgb 112uy 112uy 112uy
    let cHi2 = if isActive then Color.rgb 133uy 173uy 227uy else Color.rgb 112uy 112uy 112uy
    let cTitleHi2 = if isActive then Color.rgb 98uy 146uy 210uy else Color.rgb 109uy 109uy 109uy
    let cBase = if isActive then Color.rgb 85uy 136uy 204uy else Color.rgb 111uy 111uy 111uy
    let cDark = if isActive then Color.rgb 79uy 125uy 185uy else Color.rgb 90uy 90uy 90uy
    let cDark2 = if isActive then Color.rgb 75uy 115uy 170uy else Color.rgb 88uy 88uy 88uy
    let cSep = if isActive then Color.rgb 65uy 95uy 135uy else Color.rgb 89uy 89uy 89uy
    let cSepDark = if isActive then Color.rgb 63uy 90uy 128uy else Color.rgb 76uy 76uy 76uy
    let cDeep = if isActive then Color.rgb 53uy 69uy 92uy else Color.rgb 76uy 76uy 76uy
    let cMid = if isActive then Color.rgb 83uy 104uy 133uy else Color.rgb 105uy 105uy 105uy
    let cMidEdge = if isActive then Color.rgb 78uy 98uy 126uy else Color.rgb 100uy 100uy 100uy
    let cMidSep = if isActive then Color.rgb 61uy 78uy 103uy else Color.rgb 79uy 79uy 79uy
    let cLead = if isActive then Color.rgb 132uy 161uy 199uy else Color.rgb 130uy 130uy 130uy
    let cBtnTop = if isActive then Color.rgb 133uy 173uy 227uy else Color.rgb 129uy 129uy 129uy
    let cBtnTopBright = if isActive then Color.rgb 151uy 188uy 236uy else Color.rgb 143uy 143uy 143uy
    let cBtnRightHi = if isActive then Color.rgb 119uy 156uy 205uy else Color.rgb 100uy 100uy 100uy
    let cBottomHi = if isActive then Color.rgb 155uy 174uy 200uy else Color.rgb 174uy 174uy 173uy
    let cBottom = if isActive then Color.rgb 105uy 117uy 133uy else Color.rgb 149uy 149uy 148uy
    let cBottomBright = if isActive then Color.rgb 141uy 180uy 231uy else Color.rgb 149uy 149uy 148uy
    let cBottomDark = if isActive then Color.rgb 69uy 102uy 148uy else Color.rgb 112uy 112uy 112uy
    let cBottomDeep = if isActive then Color.rgb 26uy 30uy 37uy else Color.rgb 90uy 90uy 90uy
    let cTopSep = if isActive then Color.rgb 82uy 101uy 127uy else Color.rgb 106uy 106uy 106uy
    let cTopLead = if isActive then Color.rgb 112uy 136uy 168uy else Color.rgb 156uy 156uy 156uy
    let cTopButtonRight = if isActive then Color.rgb 122uy 148uy 182uy else Color.rgb 118uy 118uy 118uy
    let cTopButtonSep = if isActive then Color.rgb 71uy 88uy 112uy else Color.rgb 106uy 106uy 106uy
    let cTopRight0 = if isActive then Color.rgb 36uy 41uy 48uy else Color.rgb 157uy 157uy 157uy
    let cTopRight1 = if isActive then Color.rgb 23uy 26uy 30uy else Color.rgb 149uy 149uy 149uy
    let cLeadDark = if isActive then Color.rgb 119uy 145uy 182uy else Color.rgb 102uy 102uy 102uy
    let cGlyphHi = if isActive then Color.rgb 158uy 193uy 239uy else Color.rgb 142uy 142uy 142uy
    let cGlyphMid = if isActive then Color.rgb 89uy 139uy 206uy else Color.rgb 110uy 110uy 110uy
    let cGlyphDark = if isActive then Color.rgb 69uy 103uy 148uy else Color.rgb 88uy 88uy 88uy
    let cGlyphDeep = if isActive then Color.rgb 58uy 80uy 111uy else Color.rgb 76uy 76uy 76uy
    let cClientHi = if isActive then Color.rgb 246uy 245uy 244uy else Color.rgb 246uy 245uy 244uy
    let cClientLo = if isActive then Color.rgb 223uy 222uy 220uy else Color.rgb 223uy 222uy 220uy

    let fill x y w h color =
        if w > 0 && h > 0 then
            ctx.Emit(FillRect(rendererRect (float x) (float y) (float w) (float h), color))
    let hline x1 x2 y color =
        if x2 >= x1 then fill x1 y (x2 - x1 + 1) 1 color
    let vline x y1 y2 color =
        if y2 >= y1 then fill x y1 1 (y2 - y1 + 1) color

    let outerRect = rendererRect (float ox) (float oy) (float ow) (float oh)
    if isActive then
        // Modern: layered elevation — ambient halo + tight drop + accent glow.
        ctx.Emit(BoxShadow(outerRect, 0.0, 20.0, 56, 0.0<px>, Color.rgba 0uy 0uy 0uy 90uy, false, Some 0.0<px>))
        ctx.Emit(BoxShadow(outerRect, 0.0, 5.0, 14, 0.0<px>, Color.rgba 0uy 0uy 0uy 130uy, false, Some 0.0<px>))
        ctx.Emit(BoxShadow(outerRect, 0.0, 0.0, 26, 3.0<px>, Color.rgba 92uy 149uy 219uy 70uy, false, Some 0.0<px>))
    else
        ctx.Emit(BoxShadow(outerRect, 0.0, 9.0, 22, 0.0<px>, Color.rgba 0uy 0uy 0uy 70uy, false, Some 0.0<px>))

    fill ox oy ow oh cSep
    fill (ox + 1) (oy + 1) (ow - 2) (oh - 2) cBase

    // Top/title band copied from the fvwm reference pixel runs.
    hline ox ox oy (if isActive then Color.rgb 35uy 40uy 46uy else Color.rgb 156uy 156uy 156uy)
    hline (ox + 1) (sepX - 1) oy cHiTop
    hline sepX sepX oy cTopSep
    hline titleX titleX oy cTopLead
    hline (titleX + 1) (minButtonRightX - 1) oy cHiTop
    hline minButtonRightX minButtonRightX oy cTopButtonRight
    hline buttonSepX buttonSepX oy cTopButtonSep
    hline maxButtonX (rightX - 1) oy cHiTop
    hline rightX rightX oy cTopRight0

    hline ox ox (oy + 1) cOuter
    hline (ox + 1) (ox + 1) (oy + 1) cHi0
    hline (ox + 2) (ox + 2) (oy + 1) cHi0
    hline (ox + 3) (sepX - 1) (oy + 1) cHi0
    hline sepX sepX (oy + 1) (if isActive then Color.rgb 95uy 119uy 150uy else Color.rgb 104uy 104uy 104uy)
    hline titleX titleX (oy + 1) cLead
    hline (titleX + 1) (minButtonRightX - 1) (oy + 1) cHi0
    hline minButtonRightX minButtonRightX (oy + 1) (if isActive then Color.rgb 144uy 176uy 217uy else Color.rgb 112uy 112uy 112uy)
    hline buttonSepX buttonSepX (oy + 1) cMid
    hline maxButtonX (rightX - 2) (oy + 1) cHi0
    hline (rightX - 1) (rightX - 1) (oy + 1) (if isActive then Color.rgb 88uy 110uy 140uy else Color.rgb 149uy 149uy 149uy)
    hline rightX rightX (oy + 1) cTopRight1

    hline ox ox (oy + 2) cOuter
    hline (ox + 1) (ox + 1) (oy + 2) cHi0
    hline (ox + 2) (ox + 2) (oy + 2) cHi2
    hline (ox + 3) (sepX - 1) (oy + 2) cBase
    hline sepX sepX (oy + 2) cSep
    hline titleX titleX (oy + 2) cLead
    hline (titleX + 1) (titleX + 1) (oy + 2) cTitleHi2
    hline (titleX + 2) (minButtonRightX - 1) (oy + 2) cBase
    hline minButtonRightX minButtonRightX (oy + 2) cDark
    hline buttonSepX buttonSepX (oy + 2) cMid
    hline maxButtonX maxButtonX (oy + 2) cHi2
    hline (maxButtonX + 1) rightX (oy + 2) cBase

    hline ox ox (oy + 3) cOuter
    hline (ox + 1) (ox + 1) (oy + 3) cHi0
    hline (ox + 2) (ox + 2) (oy + 3) cHi2
    hline (ox + 3) (ox + 3) (oy + 3) cBase
    hline (ox + 4) (sepX - 1) (oy + 3) cDark
    hline sepX sepX (oy + 3) cSepDark
    hline titleX titleX (oy + 3) cLeadDark
    hline (titleX + 1) (titleX + 1) (oy + 3) (if isActive then Color.rgb 90uy 133uy 191uy else Color.rgb 94uy 94uy 94uy)
    hline (titleX + 2) (minButtonRightX - 1) (oy + 3) cDark
    hline minButtonRightX minButtonRightX (oy + 3) cDark2
    hline buttonSepX buttonSepX (oy + 3) cMidEdge
    hline maxButtonX maxButtonX (oy + 3) cBtnRightHi
    hline (maxButtonX + 1) rightX (oy + 3) cDark

    hline ox ox (oy + 4) cOuter
    hline (ox + 1) (ox + 1) (oy + 4) cHi0
    hline (ox + 2) (ox + 2) (oy + 4) cHi2
    hline (ox + 3) (ox + 3) (oy + 4) cBase
    hline (ox + 4) (ox + 4) (oy + 4) cSep
    hline controlX (sepX - 1) (oy + 4) cMid
    hline sepX sepX (oy + 4) cDeep
    hline titleX (preButtonShadeX - 1) (oy + 4) cMid
    hline preButtonShadeX preButtonShadeX (oy + 4) cMidEdge
    hline preButtonSepX preButtonSepX (oy + 4) cMidSep
    hline minButtonX (minButtonRightX - 1) (oy + 4) cMid
    hline minButtonRightX minButtonRightX (oy + 4) cMidEdge
    hline buttonSepX buttonSepX (oy + 4) cMidSep
    hline maxButtonX (postButtonSepX - 2) (oy + 4) cMid
    hline (postButtonSepX - 1) (postButtonSepX - 1) (oy + 4) cMidEdge
    hline postButtonSepX postButtonSepX (oy + 4) cMidSep
    hline rightFrameX rightFrameX (oy + 4) cDark2
    hline (rightFrameX + 1) rightX (oy + 4) cMid

    hline ox ox (oy + 5) cOuter
    hline (ox + 1) (ox + 1) (oy + 5) cHi0
    hline (ox + 2) (ox + 2) (oy + 5) cHi2
    hline (ox + 3) (ox + 3) (oy + 5) cBase
    hline (ox + 4) (ox + 4) (oy + 5) cSep
    hline controlX controlX (oy + 5) cHi1
    hline (controlX + 1) (sepX - 1) (oy + 5) cBtnTop
    hline sepX sepX (oy + 5) cSep
    hline titleX titleX (oy + 5) cLead
    hline (titleX + 1) (preButtonShadeX - 1) (oy + 5) cBtnTop
    hline preButtonShadeX preButtonShadeX (oy + 5) cBtnRightHi
    hline preButtonSepX preButtonSepX (oy + 5) cMid
    hline minButtonX minButtonX (oy + 5) cBtnTopBright
    hline (minButtonX + 1) (minButtonRightX - 1) (oy + 5) cBtnTop
    hline minButtonRightX minButtonRightX (oy + 5) cBtnRightHi
    hline buttonSepX buttonSepX (oy + 5) cMid
    hline maxButtonX maxButtonX (oy + 5) cBtnTopBright
    hline (maxButtonX + 1) (postButtonSepX - 2) (oy + 5) cBtnTop
    hline (postButtonSepX - 1) (postButtonSepX - 1) (oy + 5) cBtnRightHi
    hline postButtonSepX postButtonSepX (oy + 5) cMid
    hline rightFrameX rightFrameX (oy + 5) cBtnTop
    hline (rightFrameX + 1) rightX (oy + 5) cBtnTop

    for y in (oy + 6) .. (oy + 20) do
        hline ox ox y cOuter
        hline (ox + 1) (ox + 1) y cHi0
        hline (ox + 2) (ox + 2) y cHi2
        hline (ox + 3) (ox + 3) y cBase
        hline (ox + 4) (ox + 4) y cSep
        hline controlX controlX y cHi1
        hline (controlX + 1) (sepX - 1) y cBase
        hline sepX sepX y cSep
        hline titleX titleX y cLead
        hline (titleX + 1) (preButtonShadeX - 1) y cBase
        hline preButtonShadeX preButtonShadeX y cDark
        hline preButtonSepX preButtonSepX y cMid
        hline minButtonX minButtonX y cHi1
        hline (minButtonX + 1) (minButtonRightX - 1) y cBase
        hline minButtonRightX minButtonRightX y cDark
        hline buttonSepX buttonSepX y cMid
        hline maxButtonX maxButtonX y cHi1
        hline (maxButtonX + 1) (postButtonSepX - 2) y cBase
        hline (postButtonSepX - 1) (postButtonSepX - 1) y cDark
        hline postButtonSepX postButtonSepX y cMid
        hline rightFrameX rightFrameX y cHi1
        hline (rightFrameX + 1) rightX y cBase

    hline ox ox (cy - 2) cDark
    hline (ox + 1) (ox + 3) (cy - 2) cMid
    hline (ox + 4) (ox + 4) (cy - 2) cSep
    hline controlX controlX (cy - 2) cHi1
    hline (controlX + 1) (sepX - 1) (cy - 2) cDark
    hline sepX sepX (cy - 2) cSep
    hline titleX titleX (cy - 2) cLead
    hline (titleX + 1) (preButtonShadeX - 1) (cy - 2) cDark
    hline preButtonShadeX preButtonShadeX (cy - 2) cDark2
    hline preButtonSepX preButtonSepX (cy - 2) cMid
    hline minButtonX minButtonX (cy - 2) cDark2
    hline (minButtonX + 1) (minButtonRightX - 1) (cy - 2) cDark
    hline minButtonRightX minButtonRightX (cy - 2) cDark2
    hline buttonSepX buttonSepX (cy - 2) cMid
    hline maxButtonX maxButtonX (cy - 2) cDark2
    hline (maxButtonX + 1) (postButtonSepX - 2) (cy - 2) cDark
    hline (postButtonSepX - 1) (postButtonSepX - 1) (cy - 2) cDark2
    hline postButtonSepX postButtonSepX (cy - 2) cMid
    hline rightFrameX rightFrameX (cy - 2) cDark2
    hline (rightFrameX + 1) rightX (cy - 2) cDark

    hline ox ox (cy - 1) cDark
    hline (ox + 1) (ox + 3) (cy - 1) cMid
    hline (ox + 4) (ox + 4) (cy - 1) cSep
    hline controlX controlX (cy - 1) cBottomHi
    hline (controlX + 1) (sepX - 1) (cy - 1) cBottom
    hline sepX sepX (cy - 1) cBottom
    hline titleX titleX (cy - 1) cBottomHi
    hline (titleX + 1) (preButtonShadeX - 1) (cy - 1) cBottom
    hline preButtonShadeX preButtonShadeX (cy - 1) (if isActive then Color.rgb 127uy 142uy 163uy else Color.rgb 116uy 116uy 116uy)
    hline preButtonSepX preButtonSepX (cy - 1) cBottomHi
    hline minButtonX (minButtonRightX - 1) (cy - 1) cBottom
    hline minButtonRightX minButtonRightX (cy - 1) (if isActive then Color.rgb 127uy 142uy 163uy else Color.rgb 116uy 116uy 116uy)
    hline buttonSepX buttonSepX (cy - 1) cBottomHi
    hline maxButtonX (postButtonSepX - 2) (cy - 1) cBottom
    hline (postButtonSepX - 1) (postButtonSepX - 1) (cy - 1) (if isActive then Color.rgb 121uy 138uy 163uy else Color.rgb 116uy 116uy 116uy)
    hline postButtonSepX postButtonSepX (cy - 1) (if isActive then Color.rgb 132uy 161uy 200uy else Color.rgb 116uy 116uy 116uy)
    hline rightFrameX rightX (cy - 1) cMid

    let drawRaisedButton x y glyph =
        fill x y controlW controlW cBase
        hline x (x + controlW - 2) y cMid
        vline (x + controlW - 1) y (y + controlW - 1) cMidEdge
        vline x (y + 1) (y + controlW - 1) cLead
        hline (x + 1) (x + controlW - 2) (y + 1) cBtnTop
        hline x x (y + 1) cBtnTopBright
        hline (x + controlW - 1) (x + controlW - 1) (y + 1) cBtnRightHi
        for by in (y + 2) .. (y + controlW - 1) do
            hline x x by cHi1
            hline (x + 1) (x + controlW - 2) by cBase
            hline (x + controlW - 1) (x + controlW - 1) by cDark
        match glyph with
        | "menu" ->
            let gx = x + 3
            let gy = y + 7
            hline gx (gx + 11) gy cGlyphHi
            vline gx (gy + 1) (gy + 5) cGlyphHi
            hline (gx + 1) (gx + 10) (gy + 1) cGlyphMid
            vline (gx + 1) (gy + 2) (gy + 4) cGlyphMid
            fill (gx + 2) (gy + 2) 8 3 cBase
            hline (gx + 1) (gx + 11) (gy + 5) cGlyphDark
            vline (gx + 11) (gy + 1) (gy + 5) cGlyphDark
            hline (gx + 3) (gx + 9) (gy + 3) cGlyphDeep
        | "min" ->
            let gx = x + 6
            let gy = y + 7
            hline gx (gx + 5) gy cGlyphHi
            vline gx (gy + 1) (gy + 4) cGlyphHi
            fill (gx + 1) (gy + 1) 3 3 cBase
            vline (gx + 4) (gy + 1) (gy + 4) cGlyphDark
            vline (gx + 5) (gy + 1) (gy + 5) cGlyphDeep
            hline gx (gx + 5) (gy + 5) cGlyphDark
        | _ ->
            let gx = x + 4
            let gy = y + 5
            hline gx (gx + 10) gy cGlyphHi
            hline gx (gx + 10) (gy + 1) cGlyphHi
            vline gx (gy + 2) (gy + 9) cGlyphHi
            vline (gx + 1) (gy + 2) (gy + 9) cGlyphMid
            fill (gx + 2) (gy + 2) 7 8 cBase
            vline (gx + 9) (gy + 2) (gy + 9) cGlyphDark
            vline (gx + 10) (gy + 2) (gy + 10) cGlyphDeep
            hline gx (gx + 10) (gy + 10) cGlyphDeep

    // Modern: per-element metallic vignettes layered over the FVWM pixel art.
    // For Pixel variant, keep the original soft white sheen overlay; for the
    // other variants, emit per-segment dark vignettes at the right points so
    // they composite ON TOP of each element's pixel art rather than under it.
    let metalVariant = Composit.Shell.Theme.currentMotifMetal()
    if metalVariant = Composit.Shell.Theme.Pixel then
        if isActive then
            let sheenTop = float (oy + 1)
            let sheenH = 9.0
            let sheenL = float (ox + 2)
            let sheenR = float (ox + ow - 2)
            let sheenPath = [
                PathSeg.MoveTo(vec2 sheenL sheenTop)
                PathSeg.LineTo(vec2 sheenR sheenTop)
                PathSeg.LineTo(vec2 sheenR (sheenTop + sheenH))
                PathSeg.LineTo(vec2 sheenL (sheenTop + sheenH))
                PathSeg.Close
            ]
            let sheenStops = [
                { Offset = 0.0; StopColor = Color.rgba 255uy 255uy 255uy 75uy }
                { Offset = 0.6; StopColor = Color.rgba 255uy 255uy 255uy 20uy }
                { Offset = 1.0; StopColor = Color.rgba 255uy 255uy 255uy 0uy }
            ]
            ctx.Emit(FillPath(sheenPath,
                LinearGradient(vec2 0.0 sheenTop, vec2 0.0 (sheenTop + sheenH), sheenStops, SpreadMode.Pad),
                FillRule.NonZero))
    else
        emitMotifTitleArea ctx metalVariant geom isActive

    if isActive then
        drawMotifPixelRows ctx controlX controlY motifActiveMenuButtonRows
    else
        drawMotifPixelRows ctx ox oy motifInactiveTopLeftRows
    emitMotifButton ctx metalVariant geom.CloseButtonRect isActive
    hline preButtonShadeX preButtonShadeX controlY cMidEdge
    hline preButtonShadeX preButtonShadeX (controlY + 1) cBtnRightHi
    vline preButtonShadeX (controlY + 2) (controlY + controlW - 1) cDark
    hline preButtonSepX preButtonSepX controlY cMidSep
    vline preButtonSepX (controlY + 1) (controlY + controlW - 1) cMid
    hline buttonSepX buttonSepX controlY cMidSep
    vline buttonSepX (controlY + 1) (controlY + controlW - 1) cMid
    if isActive then
        drawMotifPixelRows ctx minButtonX controlY motifActiveMinButtonRows
        drawMotifPixelRows ctx maxButtonX controlY motifActiveMaxButtonRows
    else
        drawRaisedButton minButtonX controlY "min"
        drawRaisedButton maxButtonX controlY "max"
    emitMotifButton ctx metalVariant geom.MinimizeButtonRect isActive
    emitMotifButton ctx metalVariant geom.MaximizeButtonRect isActive
    hline postButtonSepX postButtonSepX controlY cMidSep
    vline postButtonSepX (controlY + 1) (controlY + controlW - 1) cMid

    let titleAreaW = max 0 (titleTextRight - titleTextLeft)
    if titleAreaW > 12 && not (String.IsNullOrWhiteSpace titleText) then
        if isActive && titleText = "dave@devu2: ~" then
            let bitmapW = motifDaveDevuTitleRows.[0].Length / 6
            let textX = titleTextLeft + (titleAreaW - bitmapW) / 2
            drawMotifPixelRows ctx textX (oy + 7) motifDaveDevuTitleRows
        else
            let fontSize = motifEnvFloat "COMPOSIT_MOTIF_TITLE_SIZE" 12.0
            let textWidth = Text.measureWidth font fontSize titleText
            let textX = float titleTextLeft + (float titleAreaW - textWidth) / 2.0
            let textY = float oy + motifEnvFloat "COMPOSIT_MOTIF_TITLE_Y" 17.0
            ctx.SetFill(Solid (if isActive then Color.white else Color.rgb 40uy 40uy 40uy))
            ctx.SetFont(font, fontSize)
            ctx.FillText(textX, textY, titleText)

    fill cx cy cw ch t.DocumentBg

    // Side and bottom frame segments.
    vline ox cy bottomY cOuter
    vline (ox + 1) cy (bottomY - 1) cHi0
    vline (ox + 2) cy (bottomY - 2) cHi2
    vline (ox + 3) cy (bottomY - 3) cBase
    vline (ox + 4) cy (bottomY - 4) cSep
    vline (ox + ow - 1) (oy + 2) bottomY cOuterRight
    vline (ox + ow - 2) (oy + 2) bottomY cDeep
    vline (ox + ow - 3) (oy + 2) (bottomY - 1) cSep
    vline (ox + ow - 4) (oy + 3) (bottomY - 2) cBase
    vline (ox + ow - 5) cy (bottomY - 3) cHi1

    hline ox rightX bottomY cBottomDeep
    hline (ox + 1) (rightX - 1) (bottomY - 1) cDeep
    hline (ox + 2) (rightX - 2) (bottomY - 2) cBottomDark
    hline (ox + 3) (rightX - 3) (bottomY - 3) cBase
    hline (ox + 4) (rightX - 4) (bottomY - 4) cBottomBright

    hline cx (cx + cw - 1) cy cClientHi

    if not isActive then
        drawMotifPixelRows ctx (ox + 2) cy motifInactiveLeftStripRows

    // Per-segment frame overlays — emitted AFTER the side/bottom pixel art
    // so they're actually visible on top of the FVWM bevel scanlines.
    emitMotifFrames ctx metalVariant geom isActive

    if isActive then
        let p dx dy color = fill (ox + dx) (oy + dy) 1 1 color
        let ph dx1 dx2 dy color = hline (ox + dx1) (ox + dx2) (oy + dy) color
        let pY dx y color = fill (ox + dx) y 1 1 color
        let minDx = minButtonX - ox
        let minRightDx = minButtonRightX - ox
        let buttonSepDx = buttonSepX - ox
        let maxDx = maxButtonX - ox
        let postButtonSepDx = postButtonSepX - ox
        let rightFrameDx = rightFrameX - ox
        let rightDx = rightX - ox
        let controlDx = controlX - ox
        let sepDx = sepX - ox
        let titleDx = titleX - ox
        let bottomDy = bottomY - oy
        let sideNotchY0 = bottomY - 23
        let sideNotchY1 = bottomY - 22

        // Exact FVWM corner and frame joins that don't fit a simple bevel formula.
        p sepDx 4 (Color.rgb 64uy 82uy 108uy)
        p titleDx 4 (Color.rgb 74uy 94uy 121uy)
        p sepDx 5 (Color.rgb 84uy 109uy 144uy)
        for dy in 6 .. 20 do
            p (titleDx + 1) dy cTitleHi2

        // Titlebar bottom bevel row.
        p 0 21 (Color.rgb 37uy 42uy 49uy)
        p 1 21 (Color.rgb 144uy 176uy 217uy)
        p 2 21 (Color.rgb 119uy 156uy 205uy)
        p 3 21 cDark
        p 4 21 cSepDark
        p controlDx 21 cLead
        p (controlDx + 1) 21 (Color.rgb 94uy 137uy 195uy)
        ph (controlDx + 2) (sepDx - 1) 21 cDark
        p sepDx 21 cSepDark
        p titleDx 21 cLead
        p (titleDx + 1) 21 (Color.rgb 94uy 137uy 195uy)
        p minDx 21 (Color.rgb 131uy 169uy 220uy)
        p maxDx 21 (Color.rgb 131uy 169uy 220uy)
        p rightFrameDx 21 (Color.rgb 131uy 169uy 220uy)
        p (rightFrameDx + 1) 21 cDark

        p 0 22 (Color.rgb 27uy 30uy 35uy)
        p 4 22 (Color.rgb 64uy 82uy 107uy)
        p (controlDx + 1) 22 (Color.rgb 119uy 133uy 152uy)
        p titleDx 22 (Color.rgb 163uy 183uy 212uy)
        p (titleDx + 1) 22 (Color.rgb 119uy 133uy 152uy)
        p (minDx - 2) 22 cBottom
        p (minDx - 1) 22 (Color.rgb 127uy 142uy 163uy)
        p minDx 22 cBottomHi
        p minRightDx 22 cBottom
        p buttonSepDx 22 (Color.rgb 127uy 142uy 163uy)
        p maxDx 22 cBottomHi
        p (postButtonSepDx - 1) 22 cBottom
        p postButtonSepDx 22 (Color.rgb 121uy 138uy 163uy)
        p rightFrameDx 22 (Color.rgb 132uy 161uy 200uy)
        p (rightFrameDx + 1) 22 cMid
        p (rightFrameDx + 2) 22 cMid
        p (rightFrameDx + 3) 22 cMid

        p 2 23 cBtnTopBright
        p 3 23 cBtnTop
        p 4 23 (Color.rgb 84uy 110uy 144uy)
        p rightFrameDx 23 cBtnTopBright
        p (rightFrameDx + 1) 23 cBtnTop
        p (rightFrameDx + 2) 23 (Color.rgb 125uy 158uy 201uy)
        p (rightFrameDx + 3) 23 (Color.rgb 120uy 148uy 184uy)
        p rightDx 23 (Color.rgb 34uy 38uy 44uy)

        // Mid-side segmented notches.
        pY 0 sideNotchY0 (Color.rgb 25uy 28uy 32uy)
        pY 1 sideNotchY0 (Color.rgb 71uy 90uy 116uy)
        pY 2 sideNotchY0 (Color.rgb 71uy 90uy 116uy)
        pY 3 sideNotchY0 (Color.rgb 71uy 90uy 116uy)
        pY 4 sideNotchY0 (Color.rgb 60uy 77uy 101uy)
        pY rightFrameDx sideNotchY0 (Color.rgb 127uy 156uy 193uy)
        pY (rightFrameDx + 1) sideNotchY0 (Color.rgb 71uy 90uy 116uy)
        pY (rightFrameDx + 2) sideNotchY0 (Color.rgb 71uy 90uy 116uy)
        pY (rightFrameDx + 3) sideNotchY0 (Color.rgb 71uy 90uy 116uy)

        pY 2 sideNotchY1 (Color.rgb 154uy 190uy 238uy)
        pY 3 sideNotchY1 cBottomBright
        pY 4 sideNotchY1 (Color.rgb 87uy 112uy 146uy)
        pY rightFrameDx sideNotchY1 (Color.rgb 154uy 190uy 238uy)
        pY (rightFrameDx + 1) sideNotchY1 cBottomBright
        pY (rightFrameDx + 2) sideNotchY1 (Color.rgb 136uy 169uy 212uy)
        pY (rightFrameDx + 3) sideNotchY1 (Color.rgb 132uy 162uy 200uy)
        pY rightDx sideNotchY1 (Color.rgb 36uy 41uy 47uy)

        // Bottom frame joins around button-width segment breaks.
        p 4 (bottomDy - 5) (Color.rgb 76uy 107uy 150uy)
        p 4 (bottomDy - 4) (Color.rgb 119uy 163uy 220uy)
        p sepDx (bottomDy - 4) (Color.rgb 136uy 169uy 212uy)
        p titleDx (bottomDy - 4) (Color.rgb 154uy 187uy 230uy)
        p buttonSepDx (bottomDy - 4) (Color.rgb 141uy 171uy 212uy)
        p maxDx (bottomDy - 4) (Color.rgb 154uy 190uy 238uy)
        p rightFrameDx (bottomDy - 4) (Color.rgb 119uy 163uy 221uy)
        p sepDx (bottomDy - 3) cSep
        p titleDx (bottomDy - 3) cLead
        p (titleDx + 1) (bottomDy - 3) cTitleHi2
        p minRightDx (bottomDy - 3) cDark
        p buttonSepDx (bottomDy - 3) cMid
        p maxDx (bottomDy - 3) cHi2
        p 1 (bottomDy - 2) (Color.rgb 147uy 179uy 221uy)
        p 2 (bottomDy - 2) (Color.rgb 93uy 121uy 159uy)
        p sepDx (bottomDy - 2) (Color.rgb 59uy 82uy 113uy)
        p titleDx (bottomDy - 2) cLead
        p (titleDx + 1) (bottomDy - 2) (Color.rgb 85uy 118uy 164uy)
        p buttonSepDx (bottomDy - 2) cMid
        p maxDx (bottomDy - 2) (Color.rgb 127uy 160uy 206uy)
        p (rightX - ox - 2) (bottomDy - 2) (Color.rgb 59uy 82uy 113uy)
        p 0 (bottomDy - 1) (Color.rgb 29uy 32uy 38uy)
        p 1 (bottomDy - 1) (Color.rgb 84uy 105uy 134uy)
        p titleDx (bottomDy - 1) cLead
        p (titleDx + 1) (bottomDy - 1) (Color.rgb 71uy 91uy 117uy)
        p buttonSepDx (bottomDy - 1) cMid
        p maxDx (bottomDy - 1) (Color.rgb 120uy 148uy 184uy)
        p 0 bottomDy (Color.rgb 17uy 18uy 19uy)
        p titleDx bottomDy (Color.rgb 48uy 56uy 67uy)
        p buttonSepDx bottomDy (Color.rgb 34uy 40uy 48uy)
        p maxDx bottomDy (Color.rgb 45uy 53uy 63uy)
        p rightDx bottomDy (Color.rgb 17uy 18uy 19uy)

type private DecorationRect = {
    X: int
    Y: int
    W: int
    H: int
}

type private DecorationRegion = DecorationRect list

/// Local decoration layer. Coordinates, shape, clip, commands, and children are
/// all local to this layer, matching wm2's parent/tab/button/resize X windows.
type private DecorationSceneNode = {
    Name: string
    X: int
    Y: int
    Shape: DecorationRegion
    Clip: DecorationRegion option
    Border: Color option
    Background: Color option
    Commands: Cmd list
    Children: DecorationSceneNode list
}

let private decorationRect x y w h =
    { X = x; Y = y; W = w; H = h }

let private decorationRegionPath (region: DecorationRegion) =
    [ for r in region do
        if r.W > 0 && r.H > 0 then
            yield PathSeg.MoveTo(vec2 (float r.X) (float r.Y))
            yield PathSeg.LineTo(vec2 (float (r.X + r.W)) (float r.Y))
            yield PathSeg.LineTo(vec2 (float (r.X + r.W)) (float (r.Y + r.H)))
            yield PathSeg.LineTo(vec2 (float r.X) (float (r.Y + r.H)))
            yield PathSeg.Close ]

let private decorationFillRegion (region: DecorationRegion) color =
    let path = decorationRegionPath region
    if path.IsEmpty then []
    else [ FillPath(path, Solid color, FillRule.NonZero) ]

type private Wm2FixedGlyph = {
    Ascent: int
    RBearing: int
    BitWidth: int
    Rows: uint16 array
}

// wm2 falls back to the X11 "fixed" 6x13 bitmap font here. These are the
// 90-degree stipple glyphs produced by wm2-4/Rotated.C for printable ASCII.
let private wm2FixedGlyphs : Wm2FixedGlyph array = [|
    { Ascent = 1; RBearing = 1; BitWidth = 1; Rows = [| 0x0us |] } // 32
    { Ascent = 9; RBearing = 3; BitWidth = 9; Rows = [| 0x1fdus |] }
    { Ascent = 9; RBearing = 4; BitWidth = 3; Rows = [| 0x7us; 0x0us; 0x7us |] }
    { Ascent = 8; RBearing = 5; BitWidth = 7; Rows = [| 0x14us; 0x7fus; 0x14us; 0x7fus; 0x14us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x08cus; 0x092us; 0x1ffus; 0x092us; 0x062us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x182us; 0x065us; 0x092us; 0x14cus; 0x083us |] }
    { Ascent = 8; RBearing = 5; BitWidth = 8; Rows = [| 0x05us; 0x06us; 0x69us; 0x91us; 0x6eus |] }
    { Ascent = 9; RBearing = 3; BitWidth = 3; Rows = [| 0x7us |] }
    { Ascent = 10; RBearing = 4; BitWidth = 11; Rows = [| 0x401us; 0x306us; 0x0f8us |] }
    { Ascent = 10; RBearing = 4; BitWidth = 11; Rows = [| 0x0f8us; 0x306us; 0x401us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 5; Rows = [| 0x0aus; 0x04us; 0x1fus; 0x04us; 0x0aus |] }
    { Ascent = 7; RBearing = 5; BitWidth = 5; Rows = [| 0x04us; 0x04us; 0x1fus; 0x04us; 0x04us |] }
    { Ascent = 2; RBearing = 4; BitWidth = 3; Rows = [| 0x4us; 0x6us; 0x1us |] }
    { Ascent = 5; RBearing = 5; BitWidth = 1; Rows = [| 0x1us; 0x1us; 0x1us; 0x1us; 0x1us |] }
    { Ascent = 2; RBearing = 4; BitWidth = 3; Rows = [| 0x2us; 0x7us; 0x2us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x180us; 0x060us; 0x010us; 0x00cus; 0x003us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x07cus; 0x082us; 0x101us; 0x082us; 0x07cus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x001us; 0x001us; 0x1ffus; 0x081us; 0x041us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x0e1us; 0x111us; 0x109us; 0x105us; 0x0c3us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x18eus; 0x151us; 0x131us; 0x111us; 0x102us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x004us; 0x1ffus; 0x044us; 0x034us; 0x00cus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x11eus; 0x121us; 0x121us; 0x111us; 0x1f2us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x08eus; 0x111us; 0x111us; 0x111us; 0x0feus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x180us; 0x160us; 0x118us; 0x107us; 0x100us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x0eeus; 0x111us; 0x111us; 0x111us; 0x0eeus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x0feus; 0x111us; 0x111us; 0x111us; 0x0e2us |] }
    { Ascent = 7; RBearing = 4; BitWidth = 8; Rows = [| 0x42us; 0xe7us; 0x42us |] }
    { Ascent = 7; RBearing = 4; BitWidth = 8; Rows = [| 0x44us; 0xe6us; 0x41us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x101us; 0x082us; 0x044us; 0x028us; 0x010us |] }
    { Ascent = 6; RBearing = 5; BitWidth = 4; Rows = [| 0x9us; 0x9us; 0x9us; 0x9us; 0x9us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x010us; 0x028us; 0x044us; 0x082us; 0x101us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x0e0us; 0x110us; 0x10dus; 0x100us; 0x0c0us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x0f9us; 0x125us; 0x11dus; 0x101us; 0x0feus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x07fus; 0x088us; 0x108us; 0x088us; 0x07fus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x0eeus; 0x111us; 0x111us; 0x1ffus; 0x101us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x082us; 0x101us; 0x101us; 0x101us; 0x0feus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x0feus; 0x101us; 0x101us; 0x1ffus; 0x101us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x101us; 0x111us; 0x111us; 0x111us; 0x1ffus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x100us; 0x110us; 0x110us; 0x110us; 0x1ffus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x08eus; 0x109us; 0x101us; 0x101us; 0x0feus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x1ffus; 0x010us; 0x010us; 0x010us; 0x1ffus |] }
    { Ascent = 9; RBearing = 4; BitWidth = 9; Rows = [| 0x101us; 0x1ffus; 0x101us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x100us; 0x1feus; 0x101us; 0x001us; 0x002us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x183us; 0x044us; 0x028us; 0x010us; 0x1ffus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x001us; 0x001us; 0x001us; 0x001us; 0x1ffus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x1ffus; 0x040us; 0x030us; 0x040us; 0x1ffus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x1ffus; 0x00cus; 0x030us; 0x0c0us; 0x1ffus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x0feus; 0x101us; 0x101us; 0x101us; 0x0feus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x0e0us; 0x110us; 0x110us; 0x110us; 0x1ffus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 10; Rows = [| 0x1fdus; 0x202us; 0x206us; 0x202us; 0x1fcus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x0e3us; 0x114us; 0x118us; 0x110us; 0x1ffus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x08eus; 0x111us; 0x111us; 0x111us; 0x0e2us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x100us; 0x100us; 0x1ffus; 0x100us; 0x100us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x1feus; 0x001us; 0x001us; 0x001us; 0x1feus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x1e0us; 0x01cus; 0x003us; 0x01cus; 0x1e0us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x1feus; 0x001us; 0x01eus; 0x001us; 0x1feus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x183us; 0x06cus; 0x010us; 0x06cus; 0x183us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x180us; 0x060us; 0x01fus; 0x060us; 0x180us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x181us; 0x161us; 0x111us; 0x10dus; 0x103us |] }
    { Ascent = 10; RBearing = 4; BitWidth = 11; Rows = [| 0x401us; 0x401us; 0x7ffus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x003us; 0x00cus; 0x010us; 0x060us; 0x180us |] }
    { Ascent = 10; RBearing = 4; BitWidth = 11; Rows = [| 0x7ffus; 0x401us; 0x401us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 3; Rows = [| 0x1us; 0x2us; 0x4us; 0x2us; 0x1us |] }
    { Ascent = 0; RBearing = 5; BitWidth = 1; Rows = [| 0x1us; 0x1us; 0x1us; 0x1us; 0x1us |] }
    { Ascent = 10; RBearing = 4; BitWidth = 2; Rows = [| 0x1us; 0x2us |] }
    { Ascent = 6; RBearing = 5; BitWidth = 6; Rows = [| 0x1fus; 0x2aus; 0x29us; 0x29us; 0x06us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x01eus; 0x021us; 0x021us; 0x021us; 0x1ffus |] }
    { Ascent = 6; RBearing = 5; BitWidth = 6; Rows = [| 0x12us; 0x21us; 0x21us; 0x21us; 0x1eus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x1ffus; 0x021us; 0x021us; 0x021us; 0x01eus |] }
    { Ascent = 6; RBearing = 5; BitWidth = 6; Rows = [| 0x1aus; 0x29us; 0x29us; 0x29us; 0x1eus |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x080us; 0x110us; 0x110us; 0x0ffus; 0x010us |] }
    { Ascent = 6; RBearing = 5; BitWidth = 8; Rows = [| 0x7eus; 0x89us; 0x89us; 0x89us; 0x72us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x01fus; 0x020us; 0x020us; 0x010us; 0x1ffus |] }
    { Ascent = 8; RBearing = 4; BitWidth = 8; Rows = [| 0x01us; 0xbfus; 0x21us |] }
    { Ascent = 8; RBearing = 4; BitWidth = 10; Rows = [| 0x2feus; 0x081us; 0x001us; 0x006us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 9; Rows = [| 0x001us; 0x022us; 0x014us; 0x008us; 0x1ffus |] }
    { Ascent = 9; RBearing = 4; BitWidth = 9; Rows = [| 0x001us; 0x1ffus; 0x101us |] }
    { Ascent = 6; RBearing = 5; BitWidth = 6; Rows = [| 0x1fus; 0x20us; 0x1eus; 0x20us; 0x3fus |] }
    { Ascent = 6; RBearing = 5; BitWidth = 6; Rows = [| 0x1fus; 0x20us; 0x20us; 0x10us; 0x3fus |] }
    { Ascent = 6; RBearing = 5; BitWidth = 6; Rows = [| 0x1eus; 0x21us; 0x21us; 0x21us; 0x1eus |] }
    { Ascent = 6; RBearing = 5; BitWidth = 8; Rows = [| 0x70us; 0x88us; 0x88us; 0x88us; 0xffus |] }
    { Ascent = 6; RBearing = 5; BitWidth = 8; Rows = [| 0xffus; 0x88us; 0x88us; 0x88us; 0x70us |] }
    { Ascent = 6; RBearing = 5; BitWidth = 6; Rows = [| 0x10us; 0x20us; 0x20us; 0x10us; 0x3fus |] }
    { Ascent = 6; RBearing = 5; BitWidth = 6; Rows = [| 0x12us; 0x25us; 0x29us; 0x29us; 0x12us |] }
    { Ascent = 8; RBearing = 5; BitWidth = 8; Rows = [| 0x02us; 0x21us; 0x21us; 0xfeus; 0x20us |] }
    { Ascent = 6; RBearing = 5; BitWidth = 6; Rows = [| 0x3fus; 0x02us; 0x01us; 0x01us; 0x3eus |] }
    { Ascent = 6; RBearing = 5; BitWidth = 6; Rows = [| 0x38us; 0x06us; 0x01us; 0x06us; 0x38us |] }
    { Ascent = 6; RBearing = 5; BitWidth = 6; Rows = [| 0x3eus; 0x01us; 0x0eus; 0x01us; 0x3eus |] }
    { Ascent = 6; RBearing = 5; BitWidth = 6; Rows = [| 0x21us; 0x12us; 0x0cus; 0x12us; 0x21us |] }
    { Ascent = 6; RBearing = 5; BitWidth = 8; Rows = [| 0xfeus; 0x11us; 0x09us; 0x09us; 0xf2us |] }
    { Ascent = 6; RBearing = 5; BitWidth = 6; Rows = [| 0x21us; 0x31us; 0x29us; 0x25us; 0x23us |] }
    { Ascent = 10; RBearing = 5; BitWidth = 11; Rows = [| 0x401us; 0x401us; 0x3deus; 0x020us; 0x020us |] }
    { Ascent = 9; RBearing = 3; BitWidth = 9; Rows = [| 0x1ffus |] }
    { Ascent = 10; RBearing = 5; BitWidth = 11; Rows = [| 0x020us; 0x020us; 0x3deus; 0x401us; 0x401us |] }
    { Ascent = 9; RBearing = 5; BitWidth = 3; Rows = [| 0x6us; 0x1us; 0x2us; 0x4us; 0x3us |] }
|]
let private wm2FixedTextWidth (text: string) =
    if String.IsNullOrEmpty text then 0
    else
        text
        |> Seq.sumBy (fun ch -> if ch >= ' ' && ch <= '~' then 6 else 0)

type private Wm2RendererTitleFont = {
    Fonts: Text.FontData list
    FontSize: float
}

let mutable private wm2RendererTitleFontCache : (string * Wm2RendererTitleFont option) option = None

let private splitFontPathList (value: string) =
    if String.IsNullOrWhiteSpace value then
        []
    else
        value.Split([| IO.Path.PathSeparator; ';' |], StringSplitOptions.RemoveEmptyEntries)
        |> Array.toList

let private tryLoadFontPath (path: string) =
    if String.IsNullOrWhiteSpace path || not (IO.File.Exists path) then
        None
    else
        try Some (Text.loadFontFile path)
        with ex ->
            eprintfn "[wm2] failed to load title font %s: %s" path ex.Message
            None

let private wm2RendererTitleFont () =
    // Hot path: called for every wm2 titlebar measurement/draw. The env lookups
    // and File.Exists probes below are only worth doing once, so the cache check
    // comes first (the font selection can't change within a process).
    match wm2RendererTitleFontCache with
    | Some (_, cached) -> cached
    | None ->

    let primary =
        match Environment.GetEnvironmentVariable("COMPOSIT_WM2_TITLE_FONT") with
        | null | "" ->
            // Original wm2's frame font is "-*-lucida-bold-r-*-*-14-*-75-75-*"
            // — Lucida Bold 14px. Loaded at its native pixel size below, so it
            // renders crisp (no scaling). Falls back to the built-in glyph
            // bitmaps if the X11 fonts aren't installed.
            [ "/usr/share/fonts/X11/75dpi/luBS14.pcf.gz"
              "/usr/share/fonts/X11/100dpi/luBS14.pcf.gz" ]
            |> List.tryFind IO.File.Exists
            |> Option.defaultValue null
        | v -> v
    let fallbacks = Environment.GetEnvironmentVariable("COMPOSIT_WM2_TITLE_FALLBACK_FONTS")
    let sizeValue = Environment.GetEnvironmentVariable("COMPOSIT_WM2_TITLE_FONT_SIZE")
    let key = sprintf "%s|%s|%s" (defaultArg (Option.ofObj primary) "") (defaultArg (Option.ofObj fallbacks) "") (defaultArg (Option.ofObj sizeValue) "")
    let loaded =
        match tryLoadFontPath primary with
        | None -> None
        | Some primaryFont ->
            let fallbackFonts =
                splitFontPathList fallbacks
                |> List.choose tryLoadFontPath
            let fontSize =
                if String.IsNullOrWhiteSpace sizeValue then
                    Text.unitsPerEm primaryFont
                else
                    match Double.TryParse(sizeValue, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
                    | true, parsed when parsed > 0.0 -> parsed
                    | _ -> Text.unitsPerEm primaryFont
            Some { Fonts = primaryFont :: fallbackFonts; FontSize = fontSize }
    wm2RendererTitleFontCache <- Some (key, loaded)
    loaded

let private wm2TitleTextWidth (text: string) =
    match wm2RendererTitleFont () with
    | Some titleFont -> int (Math.Ceiling(Text.measureWidthWithFallback titleFont.Fonts titleFont.FontSize text))
    | None -> wm2FixedTextWidth text

let private wm2TitleMetricMax (titleFont: Wm2RendererTitleFont) metric fallback =
    match titleFont.Fonts |> List.map (fun font -> metric font titleFont.FontSize) with
    | [] -> fallback
    | values -> values |> List.max

let rec private renderDecorationNode (node: DecorationSceneNode) =
    let childCommands =
        [ for child in node.Children do
              let commands: Cmd list = renderDecorationNode child
              if not (List.isEmpty commands) then
                  yield Group(Matrix3x2.translate (float child.X) (float child.Y), 1.0, commands) ]

    let clippedRegion =
        node.Clip |> Option.defaultValue node.Shape

    let border =
        [ match node.Border with
          | Some color -> yield! decorationFillRegion node.Shape color
          | None -> () ]

    let clipped =
        [ match node.Background with
          | Some color -> yield! decorationFillRegion clippedRegion color
          | None -> ()
          yield! node.Commands
          yield! childCommands ]

    let body =
        match node.Clip with
        | Some region ->
            let path = decorationRegionPath region
            if path.IsEmpty then [] else [ Clip(path, FillRule.NonZero, clipped) ]
        | None -> clipped

    border @ body

let private emitDecorationNode (ctx: DrawContext) (node: DecorationSceneNode) =
    let commands = renderDecorationNode node
    if not commands.IsEmpty then
        ctx.Emit(Group(Matrix3x2.translate (float node.X) (float node.Y), 1.0, commands))

let private translateButtonRect dx dy (r: WindowDecorations.ButtonRect) =
    { r with
        Left = r.Left - float32 dx
        Top = r.Top - float32 dy }

let private translateDecorationGeometry dx dy (geom: DecorationGeometry) =
    { geom with
        OuterX = geom.OuterX - dx
        OuterY = geom.OuterY - dy
        TitleBarX = geom.TitleBarX - dx
        TitleBarY = geom.TitleBarY - dy
        ClientX = geom.ClientX - dx
        ClientY = geom.ClientY - dy
        CloseButtonRect = translateButtonRect dx dy geom.CloseButtonRect
        MaximizeButtonRect = translateButtonRect dx dy geom.MaximizeButtonRect
        MinimizeButtonRect = translateButtonRect dx dy geom.MinimizeButtonRect }

let private emitSceneSubtree (ctx: DrawContext) x y (commands: Cmd list) =
    if not commands.IsEmpty then
        // Flatten the whole window subtree before compositing it into the
        // scene. wm2's frame, title text, resize child, and client must behave
        // like one X window stack item when another window overlaps it.
        ctx.Emit(SaveRestore [ Group(Matrix3x2.translate (float x) (float y), 1.0, commands) ])

let private wm2TabBoundingRegion cw tabW tabTopH tabHeight =
    [ decorationRect 0 0 (cw + tabW + 1) (tabTopH + 2)
      decorationRect 0 (tabTopH + 1) (tabTopH + 2) (tabW - tabTopH * 2 - 1)
      decorationRect (tabW - tabTopH) (tabTopH + 1) (tabTopH + 2) (tabW - tabTopH * 2 - 1)
      decorationRect 0 (tabW - tabTopH) (tabW + 2) (tabHeight - tabW + tabTopH)
      for i in 1 .. tabW - 2 do
          decorationRect i (tabHeight + i - 1) (tabW - i + 2) 1 ]

let private wm2TabClipRegion cw tabW tabTopH tabHeight =
    [ decorationRect 1 1 (cw + tabW - 1) tabTopH
      decorationRect 1 (tabTopH + 1) tabTopH (tabW + tabTopH * 2 - 1)
      decorationRect (tabW - tabTopH + 1) (tabTopH + 1) tabTopH (tabW + tabTopH * 2 - 1)
      decorationRect 1 (tabW - tabTopH + 1) tabW (tabHeight - tabW + tabTopH - 1)
      for i in 1 .. tabW - 3 do
          decorationRect (i + 1) (tabHeight + i - 1) (tabW - i) 1 ]

let private wm2ParentShapeRegion cw ch tabW tabTopH frameW tabHeight =
    let xIndent = tabW + frameW + 1
    let yIndent = frameW + 1
    (wm2TabBoundingRegion cw tabW tabTopH tabHeight) @
    [ decorationRect (xIndent - 1) (yIndent - 1) (cw + 2) (ch + 2) ]

let private wm2ParentClipRegion cw ch tabW tabTopH frameW tabHeight =
    let xIndent = tabW + frameW + 1
    let yIndent = frameW + 1
    (wm2TabBoundingRegion cw tabW tabTopH tabHeight) @
    [ decorationRect xIndent yIndent cw ch ]

let private wm2ButtonBoundingRegion tabW tabTopH =
    let ww = tabW - tabTopH * 2 - 4
    let xy = (tabW + 2 - ww) / 2
    [ decorationRect xy xy ww ww ]

let private wm2ButtonClipRegion tabW tabTopH =
    let ww = tabW - tabTopH * 2 - 6
    let xy = (tabW + 2 - ww) / 2
    [ decorationRect xy xy ww ww ]

let private wm2ActiveFrameBoundingRegion cw ch tabW tabTopH frameW tabHeight =
    let sideH = tabHeight + tabW - frameW - 2
    [ decorationRect (tabW + cw + 1) 0 (frameW + 1) frameW
      decorationRect (tabW + 2) (tabTopH + 2) cw (frameW - tabTopH - 2)
      yield! wm2ButtonBoundingRegion tabW tabTopH
      decorationRect (tabW + 2) frameW (frameW - 2) sideH
      decorationRect (tabW + 1) (frameW + sideH) (frameW - 1) (ch - sideH + 2) ]

let private wm2ActiveFrameClipRegion cw ch tabW tabTopH frameW =
    let topFrameH = frameW - tabTopH - 2
    [ decorationRect (tabW + cw + 1) 1 frameW (frameW - 1)
      decorationRect (tabW + 2) (tabTopH + 2) cw topFrameH
      yield! wm2ButtonClipRegion tabW tabTopH
      decorationRect (tabW + 2) frameW (frameW - 2) (ch - frameW)
      decorationRect (tabW + 2) ch (frameW - 2) (frameW + 1) ]

let private wm2TitleCommandsAt tabW tabHeight fittedTitle =
    if String.IsNullOrEmpty fittedTitle then []
    else
        match wm2RendererTitleFont () with
        | Some titleFont ->
            let runs = Text.layoutWithFallback titleFont.Fonts titleFont.FontSize fittedTitle
            let rotation = Matrix3x2.rotate (-Math.PI / 2.0)
            let baselineX =
                wm2TitleMetricMax titleFont Text.winAscent (float (tabW - 3))
                |> Math.Ceiling
                |> int
                |> min (tabW - 1)
                |> max 1
            let transform = { rotation with DX = float baselineX; DY = float (tabHeight - 1) }
            [ Group(transform, 1.0, [ DrawGlyphs(vec2 0.0 0.0, runs, Solid Color.black) ]) ]
        | None ->
            let baselineX = 13
            let mutable baselineY = tabHeight - 1
            [ for ch in fittedTitle do
                if ch >= ' ' && ch <= '~' then
                    let glyph = wm2FixedGlyphs.[int ch - 32]
                    let x = baselineX - glyph.Ascent
                    let y = baselineY - glyph.RBearing
                    for rowIndex in 0 .. glyph.Rows.Length - 1 do
                        let mask = int glyph.Rows.[rowIndex]
                        let mutable col = 0
                        while col < glyph.BitWidth do
                            let bit = 1 <<< (glyph.BitWidth - col - 1)
                            if (mask &&& bit) = 0 then
                                col <- col + 1
                            else
                                let start = col
                                while col < glyph.BitWidth && (mask &&& (1 <<< (glyph.BitWidth - col - 1))) <> 0 do
                                    col <- col + 1
                                yield FillRect(rendererRect (float (x + start)) (float (y + rowIndex)) (float (col - start)) 1.0, Color.black)
                    baselineY <- baselineY - 6 ]

let private wm2ResizeRegion frameW =
    let size = frameW * 2
    [ for i in 0 .. size - 1 do
          decorationRect (size - i - 1) i 1 1
      for i in 0 .. size - 4 do
          decorationRect (size - i - 1) (i + 3) 1 1 ]

/// Build wm2 from source-like shaped child-window nodes: parent frame, tab,
/// hide button, and resize child. This keeps ShapeBounding/ShapeClip separate
/// so invisible shape holes are not accidentally painted as pixels.
let private buildWm2DecorationScene (geom: DecorationGeometry) (title: string) (isActive: bool) (t: Composit.Shell.Theme.Theme) =
    let frameW = t.BorderWidth
    let tabTopH = 2
    let tabW =
        let themeTabW = max (tabTopH * 2 + 8) (t.TitleBarHeight - frameW - 1)
        match wm2RendererTitleFont () with
        | Some titleFont ->
            titleFont.Fonts
            |> List.map (fun font -> Text.winLineHeight font titleFont.FontSize)
            |> function
                | [] -> themeTabW
                | values -> values |> List.max |> Math.Ceiling |> int
            |> max themeTabW
        | None -> themeTabW
    let xIndent = tabW + frameW + 1
    let yIndent = frameW + 1

    let ox = geom.ClientX - xIndent
    let oy = geom.ClientY - yIndent
    let cw, ch = geom.ClientWidth, geom.ClientHeight
    let gray95 = Color.rgb 242uy 242uy 242uy
    let gray80 = Color.rgb 204uy 204uy 204uy

    let sourceTitle = if isNull title then "" else title
    let maxTitleWidth = max 0 (ch - tabW * 2 - 6)
    let fittedTitle =
        if String.IsNullOrEmpty sourceTitle || maxTitleWidth <= 0 then ""
        elif wm2TitleTextWidth sourceTitle <= maxTitleWidth then sourceTitle
        else
            let ellipsis = "..."
            let mutable len = sourceTitle.Length
            while len > 0 && wm2TitleTextWidth (sourceTitle.Substring(0, len) + ellipsis) > maxTitleWidth do
                len <- len - 1
            if len <= 0 then
                if wm2TitleTextWidth ellipsis <= maxTitleWidth then ellipsis else ""
            else
                sourceTitle.Substring(0, len) + ellipsis

    let titleW =
        if String.IsNullOrEmpty fittedTitle then 0
        else wm2TitleTextWidth fittedTitle

    let tabHeight =
        let wanted = if titleW = 0 then tabW + 10 else titleW + 6 + tabW
        min wanted (max (tabW + 1) (ch - tabW))

    let parentShape =
        let baseShape = wm2ParentShapeRegion cw ch tabW tabTopH frameW tabHeight
        if isActive then baseShape @ wm2ActiveFrameBoundingRegion cw ch tabW tabTopH frameW tabHeight
        else baseShape
    let parentClip =
        let baseClip = wm2ParentClipRegion cw ch tabW tabTopH frameW tabHeight
        if isActive then baseClip @ wm2ActiveFrameClipRegion cw ch tabW tabTopH frameW
        else baseClip
    let tabShape = wm2TabBoundingRegion cw tabW tabTopH tabHeight
    let tabClip = wm2TabClipRegion cw tabW tabTopH tabHeight

    let activeButton =
        if isActive then
            [ { Name = "wm2-hide-button"
                X = 0; Y = 0
                Shape = wm2ButtonBoundingRegion tabW tabTopH
                Clip = Some (wm2ButtonClipRegion tabW tabTopH)
                Border = None
                Background = Some gray95
                Commands = []
                Children = [] } ]
        else []

    let titleNode =
        { Name = "wm2-tab-title"
          X = 0; Y = 0
          Shape = []
          Clip = None
          Border = None
          Background = None
          Commands = wm2TitleCommandsAt tabW tabHeight fittedTitle
          Children = [] }

    let tabNode =
        { Name = "wm2-tab-window"
          X = 0; Y = 0
          Shape = tabShape
          Clip = Some tabClip
          Border = Some Color.black
          Background = Some gray80
          Commands = []
          Children = [ titleNode ] }

    let parentNode =
        { Name = "wm2-parent-window"
          X = ox; Y = oy
          Shape = parentShape
          Clip = Some parentClip
          Border = Some Color.black
          Background = Some gray95
          Commands = []
          Children = activeButton @ [ tabNode ] }

    { Name = "wm2-window-decoration"
      X = 0; Y = 0
      Shape = []
      Clip = None
      Border = None
      Background = None
      Commands = []
      Children = [ parentNode ] }

/// Draw wm2-style decorations from the wm2-4 source constants: gray80 tab,
/// gray95 frame, TAB_TOP_HEIGHT=2, FRAME_WIDTH=7, and a single hide button.
let drawWm2Decorations (ctx: DrawContext) (geom: DecorationGeometry) (title: string) (isActive: bool) (t: Composit.Shell.Theme.Theme) =
    buildWm2DecorationScene geom title isActive t
    |> emitDecorationNode ctx

let drawWm2ResizeHandle (ctx: DrawContext) (geom: DecorationGeometry) (isActive: bool) (t: Composit.Shell.Theme.Theme) =
    if isActive && t.TabStyle = Composit.Shell.Theme.Wm2 then
        let size = t.BorderWidth * 2
        { Name = "wm2-resize-child"
          X = geom.ClientX + geom.ClientWidth - size
          Y = geom.ClientY + geom.ClientHeight - size
          Shape = wm2ResizeRegion t.BorderWidth
          Clip = None
          Border = None
          Background = Some Color.black
          Commands = []
          Children = [] }
        |> emitDecorationNode ctx

/// Draw window decorations to a DrawContext, with optional per-window theme override
let drawDecorationsToContext (ctx: DrawContext) (geom: DecorationGeometry) (title: string) (isActive: bool) (themeOverride: Composit.Shell.Theme.Theme option) =
    let t = themeOverride |> Option.defaultValue (Composit.Shell.Theme.currentUiTheme())
    match t.TabStyle with
    | Composit.Shell.Theme.Tab ->
        // BeOS style: beveled border frame + gradient tab
        drawBeosBorder ctx geom isActive t
        drawBeosTab ctx geom title isActive t
    | Composit.Shell.Theme.FullWidth ->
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
                            (float geom.TitleBarX)
                            (float geom.TitleBarY)
                            (float geom.TitleBarWidth)
                            (float tbh)
        ctx.Emit(FillRoundedRect(titleRect, 2.0<px>, titleBarColor))

        // Title text
        let font = getCompositorFont()
        let fontSize = 13.0
        let titleX = float (geom.TitleBarX + 10)
        let titleY = float (geom.TitleBarY + tbh / 2 + 4)
        ctx.SetFill(Solid titleColor)
        ctx.SetFont(font, fontSize)
        ctx.FillText(titleX, titleY, title)

        // Buttons
        let btnRect (br: WindowDecorations.ButtonRect) =
            rendererRect (float br.Left) (float br.Top) (float br.Width) (float br.Height)
        ctx.Emit(FillRoundedRect(btnRect geom.CloseButtonRect, float t.ButtonRadius * 1.0<px>, t.ErrorColor))
        ctx.Emit(FillRoundedRect(btnRect geom.MaximizeButtonRect, float t.ButtonRadius * 1.0<px>, t.SuccessColor))
        ctx.Emit(FillRoundedRect(btnRect geom.MinimizeButtonRect, float t.ButtonRadius * 1.0<px>, t.WarningColor))
    | Composit.Shell.Theme.Amber -> drawAmberDecorations ctx geom title isActive t
    | Composit.Shell.Theme.Slate -> drawSlateDecorations ctx geom title isActive t
    | Composit.Shell.Theme.Neon -> drawNeonDecorations ctx geom title isActive t
    | Composit.Shell.Theme.Motif -> drawMotifDecorations ctx geom title isActive t
    | Composit.Shell.Theme.Wm2 -> drawWm2Decorations ctx geom title isActive t

let private argValue (argv: string[]) name =
    argv
    |> Array.tryFindIndex ((=) name)
    |> Option.bind (fun i -> if i + 1 < argv.Length then Some argv.[i + 1] else None)

let private argInt (argv: string[]) name fallback =
    argValue argv name
    |> Option.bind (fun value ->
        match Int32.TryParse(value) with
        | true, parsed -> Some parsed
        | _ -> None)
    |> Option.defaultValue fallback

let private argFlag (argv: string[]) name =
    argv |> Array.exists ((=) name)

let private argColor (argv: string[]) name fallback =
    let parseByte (text: string) =
        match Int32.TryParse(text.Trim()) with
        | true, value -> Some (byte (max 0 (min 255 value)))
        | _ -> None

    argValue argv name
    |> Option.bind (fun value ->
        let parts = value.Split(',', StringSplitOptions.TrimEntries)
        if parts.Length = 3 then
            match parseByte parts.[0], parseByte parts.[1], parseByte parts.[2] with
            | Some r, Some g, Some b -> Some (Color.rgb r g b)
            | _ -> None
        else
            None)
    |> Option.defaultValue fallback

let private renderDecorationFixture (argv: string[]) =
    let outputPath =
        argValue argv "--render-decoration-fixture"
        |> Option.defaultValue "test-results/motif/actual.ppm"
    let width = argInt argv "--fixture-width" 460
    let height = argInt argv "--fixture-height" 273
    let marginX = argInt argv "--fixture-margin-x" 52
    let marginY = argInt argv "--fixture-margin-y" 40
    let clientWidth = argInt argv "--fixture-client-width" 339
    let clientHeight = argInt argv "--fixture-client-height" 170
    let title = argValue argv "--fixture-title" |> Option.defaultValue "dave@devu2: ~"
    let clearColor = argColor argv "--fixture-clear-color" (Color.rgb 16uy 16uy 16uy)
    let clientColor = argColor argv "--fixture-client-color" Color.white
    let fillClient = argFlag argv "--fixture-fill-client"
    let isActive =
        match argValue argv "--fixture-state" with
        | Some state when String.Equals(state, "inactive", StringComparison.OrdinalIgnoreCase) -> false
        | _ -> true

    let themeName = argValue argv "--fixture-theme" |> Option.defaultValue "Motif"
    let theme =
        Composit.Shell.Theme.themeByName themeName
        |> Option.defaultValue Composit.Shell.Theme.motifTheme
    let leftPad, topPad = WindowDecorations.clientOffsetForTheme theme
    let contentX = marginX + leftPad
    let contentY = marginY + topPad
    let geom = WindowDecorations.calculateGeometryForTheme theme contentX contentY clientWidth clientHeight
    let ctx = DrawContext()
    ctx.Clear(clearColor)
    drawDecorationsToContext ctx geom title isActive (Some theme)
    if fillClient then
        ctx.Emit(FillRect(rendererRect (float geom.ClientX) (float geom.ClientY) (float geom.ClientWidth) (float geom.ClientHeight), clientColor))
        drawWm2ResizeHandle ctx geom isActive theme

    let backend = Renderer.Raster.create()
    let fb = ctx.Render(backend, width, height)
    let dir = System.IO.Path.GetDirectoryName(outputPath)
    if not (String.IsNullOrEmpty dir) then
        System.IO.Directory.CreateDirectory(dir) |> ignore
    saveRendererFramebufferAsPpm outputPath fb

/// Track last cursor shape sent to web clients (avoids redundant messages)
let mutable private lastSentCursorShape = 255uy
/// Signature of the last cursor IMAGE sent (buffer id + size + hotspot); "" when shape-mode.
let mutable private lastCursorSig = ""
/// Unix-ms of the last video frame encoded+sent — caps the stream to ~60fps. The render
/// loop runs much faster (>150Hz); sending every iteration floods the browser's WebCodecs
/// decoder (1080p H.264 can't keep up) and backs it up to ~1fps.
let mutable private lastVideoSendMs = 0L

/// Extract a cursor surface's pixels as tightly-packed RGBA (from wl_shm BGRA/premult).
let private cursorRgba (buf: WlBuffer) : byte[] option =
    let w, h = buf.Width, buf.Height
    if w <= 0 || h <= 0 || w > 256 || h > 256 then None
    else
        let out = Array.zeroCreate<byte> (w * h * 4)
        match buf.Data with
        | Some (ShmData(memory, stride)) ->
            let src = memory.Span
            for y in 0 .. h - 1 do
                for x in 0 .. w - 1 do
                    let s = y * stride + x * 4
                    let o = (y * w + x) * 4
                    if s + 3 < src.Length then
                        out.[o] <- src.[s+2]; out.[o+1] <- src.[s+1]; out.[o+2] <- src.[s]; out.[o+3] <- src.[s+3]
            Some out
        | _ when buf.RawData <> 0n ->
            let src = System.Span<byte>(NativePtr.toVoidPtr (NativePtr.ofNativeInt<byte> buf.RawData), h * w * 4)
            for y in 0 .. h - 1 do
                for x in 0 .. w - 1 do
                    let s = (y * w + x) * 4
                    out.[s] <- src.[s+2]; out.[s+1] <- src.[s+1]; out.[s+2] <- src.[s]; out.[s+3] <- src.[s+3]
            Some out
        | _ -> None

/// Classic left-pointer arrow drawn when no client cursor surface is set
/// (local DRM scanout has no client-side cursor like the web viewer does).
/// 'X' = black outline, '.' = white fill, ' ' = transparent. Hotspot (0,0).
let private fallbackCursorFb =
    lazy (
        let rows = [|
            "X           "
            "XX          "
            "X.X         "
            "X..X        "
            "X...X       "
            "X....X      "
            "X.....X     "
            "X......X    "
            "X.......X   "
            "X........X  "
            "X.........X "
            "X..........X"
            "X......XXXXX"
            "X...X..X    "
            "X..X X..X   "
            "X.X  X..X   "
            "XX    X..X  "
            "      X..X  "
            "       XX   "
        |]
        let h = rows.Length
        let w = rows.[0].Length
        let fb = Framebuffer.create w h (Color.rgba 0uy 0uy 0uy 0uy)
        let px = fb.Px.Span
        for y in 0 .. h - 1 do
            for x in 0 .. w - 1 do
                match rows.[y].[x] with
                | 'X' -> px.[y * w + x] <- 0xFF000000u
                | '.' -> px.[y * w + x] <- 0xFFFFFFFFu
                | _ -> ()
        fb)


let private drawWm2MenuOverlayNode (ctx: DrawContext) (menu: Wm2MenuState) pointerX pointerY =
    if not menu.Items.IsEmpty then
        let height = wm2MenuHeight menu
        let x = menu.X
        let y = menu.Y
        let gray80 = Color.rgb 204uy 204uy 204uy
        let selected = wm2MenuSelectedIndex menu pointerX pointerY
        let font = getMenuFont()
        let fontSize = 14.0
        let ascent = Text.winAscent font fontSize

        ctx.Emit(FillRect(rendererRect (float x) (float y) (float menu.Width) (float height), Color.black))
        ctx.Emit(FillRect(rendererRect (float (x + 1)) (float (y + 1)) (float (menu.Width - 2)) (float (height - 2)), gray80))
        ctx.Emit(Line(vec2 (float (x + 2)) (float (y + 7)), vec2 (float (x + menu.Width - 3)) (float (y + 7)), Color.black, 1.0<px>))
        ctx.Emit(Line(vec2 (float (x + 2)) (float (y + height - 3)), vec2 (float (x + menu.Width - 3)) (float (y + height - 3)), Color.black, 1.0<px>))
        ctx.Emit(Line(vec2 (float (x + 2)) (float (y + 7)), vec2 (float (x + 2)) (float (y + height - 3)), Color.black, 1.0<px>))
        ctx.Emit(Line(vec2 (float (x + menu.Width - 3)) (float (y + 7)), vec2 (float (x + menu.Width - 3)) (float (y + height - 3)), Color.black, 1.0<px>))

        for i, item in menu.Items |> List.indexed do
            let rowY = y + 9 + i * menu.EntryHeight
            let textWidth = Text.measureWidth font fontSize item.Label |> Math.Ceiling |> int
            let textX = if item.AlignRight then x + menu.Width - 8 - textWidth else x + 8
            let textY = float rowY + ascent + 1.0
            let paint =
                if selected = Some i then
                    ctx.Emit(FillRect(rendererRect (float (x + 4)) (float rowY) (float (menu.Width - 8)) (float menu.EntryHeight), Color.black))
                    Solid gray80
                else
                    Solid Color.black
            ctx.Emit(DrawGlyphs(vec2 (float textX) textY, Text.layout font fontSize item.Label, paint))

let private drawWm2ButtonGrabOverlay (ctx: DrawContext) (geom: DecorationGeometry) (server: Server) (sw: SceneWindow) =
    match server.Grab with
    | Wm2ButtonGrab(grabbed, _, _) when SceneWindow.id grabbed = SceneWindow.id sw ->
        let r = geom.MinimizeButtonRect
        if r.Width > 0.0f && r.Height > 0.0f then
            ctx.Emit(FillRect(rendererRect (float r.Left) (float r.Top) (float r.Width) (float r.Height), Color.black))
    | _ -> ()

type private SceneRect = {
    X: int
    Y: int
    Width: int
    Height: int
}

type private LayerSurfaceSceneNode = {
    Surface: WlLayerSurface
    X: int
    Y: int
}

type private SceneWindowSceneNode = {
    Window: SceneWindow
    Title: string
    Theme: Composit.Shell.Theme.Theme option
    Decoration: DecorationGeometry option
    ClientBounds: SceneRect
    SurfaceX: int
    SurfaceY: int
    GeometryX: int
    GeometryY: int
    SurfaceWidth: int
    SurfaceHeight: int
    IsActive: bool
}

type private Wm2MenuSceneNode = {
    Menu: Wm2MenuState
    PointerX: int
    PointerY: int
}

type private SceneGraphNode =
    | SceneLayerSurface of LayerSurfaceSceneNode
    | SceneWindowNode of SceneWindowSceneNode
    | ScenePopup of XdgPopup
    | ScenePanel of AppWindow
    | SceneLauncher of AppWindow
    | SceneWm2Menu of Wm2MenuSceneNode
    | SceneDragIcon of WlSurface * x: int * y: int
    | SceneCursorSurface of WlSurface * x: int * y: int
    | SceneCursorFallback of x: float * y: float

type private DesktopSceneGraph = {
    ClearColor: Color
    NodesBackToFront: SceneGraphNode list
    WindowsFrontToBack: SceneWindowSceneNode list
}

let private sceneRectContains (r: SceneRect) px py =
    px >= r.X && px < r.X + r.Width && py >= r.Y && py < r.Y + r.Height

let private surfaceSizeOr (fallbackW: int) (fallbackH: int) (surface: WlSurface) =
    match surface.Current.Buffer with
    | Some buffer when buffer.Width > 0 && buffer.Height > 0 -> buffer.Width, buffer.Height
    | _ -> fallbackW, fallbackH

let private sceneWindowNode (focusedId: int option) (sw: SceneWindow) =
    let isActive = focusedId = Some (SceneWindow.id sw)
    match sw with
    | WaylandWindow toplevel ->
        let surface = toplevel.XdgSurface.Surface
        if not surface.Mapped then
            None
        else
            let isFullscreen = toplevel.States.Contains(XdgToplevelState.Fullscreen)
            let useSSD = not isFullscreen && not toplevel.UseClientDecorations
            let geomX = toplevel.XdgSurface.GeometryX
            let geomY = toplevel.XdgSurface.GeometryY
            let bufferW, bufferH = surfaceSizeOr toplevel.Width toplevel.Height surface
            let gw =
                if toplevel.XdgSurface.GeometryWidth > 0 then toplevel.XdgSurface.GeometryWidth
                elif bufferW > 0 then bufferW
                else toplevel.Width
            let gh =
                if toplevel.XdgSurface.GeometryHeight > 0 then toplevel.XdgSurface.GeometryHeight
                elif bufferH > 0 then bufferH
                else toplevel.Height

            if useSSD then
                let winTheme = toplevelDecorationTheme toplevel
                let leftPad, topPad = WindowDecorations.clientOffsetForTheme winTheme
                let contentX = toplevel.X + leftPad
                let contentY = toplevel.Y + topPad
                let geom = calculateDecorationGeometry winTheme toplevel.Title contentX contentY gw gh
                Some {
                    Window = sw
                    Title = toplevel.Title
                    Theme = Some winTheme
                    Decoration = Some geom
                    ClientBounds = { X = contentX; Y = contentY; Width = gw; Height = gh }
                    SurfaceX = contentX - geomX
                    SurfaceY = contentY - geomY
                    GeometryX = geomX
                    GeometryY = geomY
                    SurfaceWidth = gw
                    SurfaceHeight = gh
                    IsActive = isActive
                }
            else
                Some {
                    Window = sw
                    Title = toplevel.Title
                    Theme = None
                    Decoration = None
                    ClientBounds = { X = toplevel.X; Y = toplevel.Y; Width = gw; Height = gh }
                    SurfaceX = toplevel.X - geomX
                    SurfaceY = toplevel.Y - geomY
                    GeometryX = geomX
                    GeometryY = geomY
                    SurfaceWidth = gw
                    SurfaceHeight = gh
                    IsActive = isActive
                }
    | BuiltinWindow window ->
        if not window.Visible then
            None
        else
            let winTheme = builtinDecorationTheme window
            let leftPad, topPad = WindowDecorations.clientOffsetForTheme winTheme
            let contentX = window.X + leftPad
            let contentY = window.Y + topPad
            let geom = calculateDecorationGeometry winTheme window.Title contentX contentY window.Width window.Height
            Some {
                Window = sw
                Title = window.Title
                Theme = Some winTheme
                Decoration = Some geom
                ClientBounds = { X = contentX; Y = contentY; Width = window.Width; Height = window.Height }
                SurfaceX = contentX
                SurfaceY = contentY
                GeometryX = 0
                GeometryY = 0
                SurfaceWidth = window.Width
                SurfaceHeight = window.Height
                IsActive = isActive
            }

let private layerSurfaceNodes server width height layer =
    server.CompositorState.LayerSurfaces
    |> List.choose (fun ls ->
        if ls.Layer = layer && ls.Configured && ls.Surface.Mapped then
            let x, y = calculateLayerSurfacePosition ls width height
            Some (SceneLayerSurface { Surface = ls; X = x; Y = y })
        else
            None)

let private popupNodes server =
    server.CompositorState.Popups
    |> List.rev
    |> List.choose (fun popup ->
        if popup.XdgSurface.Surface.Mapped then Some (ScenePopup popup) else None)

// ── Virtual desktops / workspaces ──────────────────────────────────────────
let workspaceCount = 4

/// The workspace a window lives on (unassigned → 0).
let workspaceOf (server: Server) (sw: SceneWindow) : int =
    match server.WindowWorkspace.TryGetValue(SceneWindow.id sw) with
    | true, ws -> ws
    | _ -> 0

/// Visible AND on the workspace currently shown.
let isOnCurrentWorkspace (server: Server) (sw: SceneWindow) : bool =
    SceneWindow.isVisible sw && workspaceOf server sw = server.CurrentWorkspace

/// Reactive mirror + action hook so the panel pager can show/switch workspaces.
let mutable onWorkspaceChanged : int -> unit = ignore

/// Does any built-in window the scene actually draws need repainting?
/// AppWindow.NeedsRedraw is set from a lot of places (applet state, menus, portal
/// dialogs, theme swaps), so scanning is far more robust than hooking every setter.
/// Only drawn windows are considered - `hideSceneWindow` leaves NeedsRedraw set on
/// windows it takes out of the scene, and those would otherwise spin the loop
/// forever because nothing ever clears the flag.
let builtinNeedsRepaint (server: Server) =
    let dirty (w: AppWindow) = w.NeedsRedraw
    let popupDirty (win: AppWindow option) =
        match win with
        | Some w -> w.Height > 0 && dirty w
        | None -> false
    (match server.PanelWindow with Some p -> dirty p | None -> false)
    || popupDirty server.LauncherWindow
    || popupDirty server.NotifWindow
    || popupDirty server.QuickWindow
    || (server.SceneStack
        |> List.exists (fun sw ->
            match sw with
            | BuiltinWindow w -> w.Visible && dirty w && workspaceOf server sw = server.CurrentWorkspace
            | WaylandWindow _ -> false))

let private buildDesktopSceneGraph (server: Server) (width: int) (height: int) =
    let focusedId = server.FocusedWindow |> Option.map SceneWindow.id
    // Only the current workspace's windows are drawn / hit-tested (hitTestScene
    // shares this same graph), so off-workspace windows are fully inert.
    let windowNodes =
        server.SceneStack
        |> List.filter (fun sw -> workspaceOf server sw = server.CurrentWorkspace)
        |> List.choose (sceneWindowNode focusedId)

    let panelNodes =
        match server.PanelWindow with
        | Some panel -> [ ScenePanel panel ]
        | None -> []

    let launcherNodes =
        match server.LauncherWindow with
        | Some launcher when launcher.Height > 0 -> [ SceneLauncher launcher ]
        | _ -> []

    let notifNodes =
        match server.NotifWindow with
        | Some notif when notif.Height > 0 -> [ SceneLauncher notif ]
        | _ -> []

    let quickNodes =
        match server.QuickWindow with
        | Some quick when quick.Height > 0 -> [ SceneLauncher quick ]
        | _ -> []

    let menuNodes =
        match server.Wm2Menu with
        | Some menu when not menu.Items.IsEmpty ->
            [ SceneWm2Menu { Menu = menu; PointerX = int server.PointerX; PointerY = int server.PointerY } ]
        | _ -> []

    let dragNodes =
        match server.CompositorState.ActiveDrag with
        | Some drag when not drag.Dropped ->
            match drag.Icon with
            | Some iconSurface when iconSurface.Current.Buffer.IsSome ->
                [ SceneDragIcon(iconSurface, int server.PointerX, int server.PointerY) ]
            | _ -> []
        | _ -> []

    let cursorNodes =
        // Web viewers draw the cursor client-side, so composite it only when
        // pixels go to a real display (DRM) or nothing streams at all.
        match server.WsServer with
        | Some _ when server.DrmBackend.IsNone -> []
        | _ ->
            match server.CompositorState.Cursor.Surface with
            | Some cursorSurface when cursorSurface.Current.Buffer.IsSome ->
                let cursorX = int server.PointerX - server.CompositorState.Cursor.HotspotX
                let cursorY = int server.PointerY - server.CompositorState.Cursor.HotspotY
                [ SceneCursorSurface(cursorSurface, cursorX, cursorY) ]
            | _ ->
                [ SceneCursorFallback(server.PointerX, server.PointerY) ]

    let nodes = [
        yield! layerSurfaceNodes server width height LayerShellLayer.Background
        yield! layerSurfaceNodes server width height LayerShellLayer.Bottom
        yield! (windowNodes |> List.rev |> List.map SceneWindowNode)
        yield! popupNodes server
        yield! layerSurfaceNodes server width height LayerShellLayer.Top
        yield! panelNodes
        yield! launcherNodes
        yield! notifNodes
        yield! quickNodes
        yield! layerSurfaceNodes server width height LayerShellLayer.Overlay
        yield! menuNodes
        yield! dragNodes
        yield! cursorNodes
    ]

    {
        ClearColor = (Composit.Shell.Theme.currentUiTheme()).DesktopColor
        NodesBackToFront = nodes
        WindowsFrontToBack = windowNodes
    }

let private renderSubsurfaces (ctx: DrawContext) (server: Server) (parent: WlSurface) surfaceX surfaceY offsetX offsetY =
    for subsurface in server.CompositorState.Subsurfaces do
        if subsurface.Parent.Id = parent.Id then
            match subsurface.Surface.Current.Buffer with
            | Some buffer ->
                let subX = surfaceX + subsurface.X
                let subY = surfaceY + subsurface.Y
                drawSurfaceToContext ctx buffer (float32 (subX - offsetX)) (float32 (subY - offsetY))
            | None -> ()

let private renderSceneWindowNode (ctx: DrawContext) (server: Server) (node: SceneWindowSceneNode) =
    match node.Window with
    | WaylandWindow toplevel ->
        let surface = toplevel.XdgSurface.Surface
        match node.Decoration, node.Theme with
        | Some geom, Some winTheme ->
            match surface.Current.Buffer with
            | Some buffer ->
                let outerX, outerY = geom.OuterX, geom.OuterY
                let localGeom = translateDecorationGeometry outerX outerY geom
                let localCtx = DrawContext()
                drawDecorationsToContext localCtx localGeom node.Title node.IsActive (Some winTheme)
                drawWm2ButtonGrabOverlay localCtx localGeom server node.Window
                drawSurfaceToContext localCtx buffer (float32 (node.SurfaceX - outerX)) (float32 (node.SurfaceY - outerY))
                renderSubsurfaces localCtx server surface node.SurfaceX node.SurfaceY outerX outerY
                drawWm2ResizeHandle localCtx localGeom node.IsActive winTheme
                emitSceneSubtree ctx outerX outerY (localCtx.ToCmds())
            | None -> ()
        | _ ->
            match surface.Current.Buffer with
            | Some buffer -> drawSurfaceToContext ctx buffer (float32 node.SurfaceX) (float32 node.SurfaceY)
            | None -> ()
            renderSubsurfaces ctx server surface node.SurfaceX node.SurfaceY 0 0

    | BuiltinWindow window ->
        match node.Decoration, node.Theme with
        | Some geom, Some winTheme ->
            let appFb = renderAppWindowToFramebuffer window
            let outerX, outerY = geom.OuterX, geom.OuterY
            let localGeom = translateDecorationGeometry outerX outerY geom
            let localCtx = DrawContext()
            drawDecorationsToContext localCtx localGeom node.Title node.IsActive (Some winTheme)
            drawWm2ButtonGrabOverlay localCtx localGeom server node.Window
            localCtx.Emit(Blit(appFb, vec2 (float localGeom.ClientX) (float localGeom.ClientY), 1.0))
            drawWm2ResizeHandle localCtx localGeom node.IsActive winTheme
            emitSceneSubtree ctx outerX outerY (localCtx.ToCmds())
        | _ -> ()

let private renderSceneGraphNode (ctx: DrawContext) (server: Server) node =
    match node with
    | SceneLayerSurface layer ->
        match layer.Surface.Surface.Current.Buffer with
        | Some buffer -> drawSurfaceToContext ctx buffer (float32 layer.X) (float32 layer.Y)
        | None -> ()
    | SceneWindowNode window -> renderSceneWindowNode ctx server window
    | ScenePopup popup ->
        match popup.XdgSurface.Surface.Current.Buffer with
        | Some buffer -> drawSurfaceToContext ctx buffer (float32 popup.X) (float32 popup.Y)
        | None -> ()
    | ScenePanel panel ->
        let appFb = renderAppWindowToFramebuffer panel
        ctx.Emit(Blit(appFb, vec2 (float panel.X) (float panel.Y), 1.0))
    | SceneLauncher launcher ->
        let appFb = renderAppWindowToFramebuffer launcher
        ctx.Emit(Blit(appFb, vec2 (float launcher.X) (float launcher.Y), 1.0))
    | SceneWm2Menu menu -> drawWm2MenuOverlayNode ctx menu.Menu menu.PointerX menu.PointerY
    | SceneDragIcon(surface, x, y) ->
        match surface.Current.Buffer with
        | Some buffer -> drawSurfaceToContext ctx buffer (float32 x) (float32 y)
        | None -> ()
    | SceneCursorSurface(surface, x, y) ->
        match surface.Current.Buffer with
        | Some buffer -> drawSurfaceToContext ctx buffer (float32 x) (float32 y)
        | None -> ()
    | SceneCursorFallback(x, y) ->
        ctx.Emit(Blit(fallbackCursorFb.Value, vec2 x y, 1.0))

/// Draw notification toasts stacked at the top-right, above the scene.
let private drawToasts (ctx: DrawContext) (server: Server) =
    if not (Composit.Applets.Toasts.isEmpty ()) then
        let w = Composit.Applets.Toasts.width
        let margin = 12
        let x = server.ScreenWidth - w - margin
        let mutable y = margin
        for t in Composit.Applets.Toasts.activeToasts () do
            let widget = Composit.Applets.Toasts.view t
            let sz = Composit.Ui.Layout.measure widget (Composit.Ui.Layout.Constraints.loose (float w) infinity)
            let h = int (ceil sz.Height)
            let cmds = Composit.Ui.Render.buildCmds widget (float w) (float h)
            ctx.Emit(Group(Matrix3x2.translate (float x) (float y), 1.0, cmds))
            y <- y + h + 8

let private renderDesktopSceneGraph (ctx: DrawContext) (server: Server) (graph: DesktopSceneGraph) =
    ctx.Clear(graph.ClearColor)
    for node in graph.NodesBackToFront do
        renderSceneGraphNode ctx server node
    drawToasts ctx server

let private syncRemoteCursorPresentation (server: Server) =
    match server.WsServer with
    | Some ws ->
        let st = server.CompositorState
        let wrtc = server.WebRtcSender
        let wrtcResend = match wrtc with Some s -> s.ConsumeCursorResend() | None -> false
        if ws.ConsumeCursorResend() || wrtcResend then lastSentCursorShape <- 254uy; lastCursorSig <- ""
        let sendShape (b: byte) =
            if b <> lastSentCursorShape then
                ws.SendCursorShape(b)
                wrtc |> Option.iter (fun s -> s.SendCursorShape(b))
                lastSentCursorShape <- b; lastCursorSig <- ""
        match server.Wm2CursorOverride with
        | Some shape -> sendShape shape
        | None ->
            if st.CursorHidden then sendShape 0uy
            else
                match st.Cursor.Surface with
                | Some surf when surf.Current.Buffer.IsSome ->
                    let buf = surf.Current.Buffer.Value
                    match cursorRgba buf with
                    | Some rgba ->
                        // Dedup on the actual pixels, not buf.Id: object ids are per-client (so
                        // they collide when moving between windows) and get reused for in-place
                        // cursor redraws - a content-blind key silently drops those changes.
                        let mutable h = 2166136261u
                        for b in rgba do h <- (h ^^^ uint32 b) * 16777619u
                        let sg = sprintf "%dx%d:%d,%d:%08x" buf.Width buf.Height st.Cursor.HotspotX st.Cursor.HotspotY h
                        if sg <> lastCursorSig then
                            ws.SendCursorImage(buf.Width, buf.Height, st.Cursor.HotspotX, st.Cursor.HotspotY, rgba)
                            wrtc |> Option.iter (fun s -> s.SendCursorImage(buf.Width, buf.Height, st.Cursor.HotspotX, st.Cursor.HotspotY, rgba))
                            lastCursorSig <- sg
                            lastSentCursorShape <- 254uy
                    | None -> sendShape 1uy
                | _ ->
                    sendShape (match st.CurrentCursorShape with Some s -> byte s | None -> 1uy)
    | None -> ()

/// Render entire scene to a DrawContext
let renderDesktopScene (ctx: DrawContext) (server: Server) (width: int) (height: int) =
    let graph = buildDesktopSceneGraph server width height
    renderDesktopSceneGraph ctx server graph
    syncRemoteCursorPresentation server

/// Presentation selector: when the session is locked (ext-session-lock), show only the
/// lock surface fullscreen over black, hiding the desktop; otherwise the normal scene.
let renderScene (ctx: DrawContext) (server: Server) (width: int) (height: int) =
    match server.CompositorState.SessionLock with
    | Some lock ->
        ctx.Clear(Color.black)  // black while locked (also covers a not-yet-drawn lock surface)
        match lock.LockSurface with
        | Some surf ->
            match surf.Current.Buffer with
            | Some buffer -> drawSurfaceToContext ctx buffer 0.0f 0.0f
            | None -> ()
        | None -> ()
    | None ->
        if Composit.Applets.LockScreen.Locked then
            // Builtin lock curtain: themed dark fill + the centered lock widget,
            // hiding the desktop entirely (input is withheld in dispatchKey).
            ctx.Clear(Color.rgb 18uy 20uy 26uy)
            let widget = Composit.Applets.LockScreen.view ()
            let cmds = Composit.Ui.Render.buildCmds widget (float width) (float height)
            ctx.Emit(Group(Matrix3x2.translate 0.0 0.0, 1.0, cmds))
        else
            renderDesktopScene ctx server width height
            // Keyboard cheat sheet, floated over the desktop (Super+/).
            if Composit.Applets.HelpOverlay.Visible then
                let widget = Composit.Applets.HelpOverlay.view ()
                let cmds = Composit.Ui.Render.buildCmds widget (float width) (float height)
                ctx.Emit(Group(Matrix3x2.translate 0.0 0.0, 1.0, cmds))
            // Polkit password prompt, floated over the desktop.
            if Composit.Applets.AuthPrompt.Visible then
                let widget = Composit.Applets.AuthPrompt.view ()
                let cmds = Composit.Ui.Render.buildCmds widget (float width) (float height)
                ctx.Emit(Group(Matrix3x2.translate 0.0 0.0, 1.0, cmds))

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

/// The DRM render-node dev_t backing the GPU context (dmabuf-feedback main_device).
let mutable private dmabufMainDevice : uint64 option = None

/// Linux dev_t encoding (glibc makedev).
let private makedev (major: uint32) (minor: uint32) : uint64 =
    (uint64 (minor &&& 0xffu)) ||| ((uint64 (major &&& 0xfffu)) <<< 8)
    ||| ((uint64 (minor &&& ~~~0xffu)) <<< 12) ||| ((uint64 (major &&& ~~~0xfffu)) <<< 32)

/// dev_t (st_rdev) of a DRM device path; stat first, else parse /dev/dri/renderD<n>
/// (DRM char devices are major 226).
let private deviceIdOfPath (path: string) : uint64 option =
    let viaStat =
        try
            let buf = Array.zeroCreate<byte> 144
            if Native.stat(path, buf) = 0 then Some(System.BitConverter.ToUInt64(buf, 40)) else None  // st_rdev @ 40 (x86-64)
        with _ -> None
    match viaStat with
    | Some _ -> viaStat
    | None ->
        let digits = path |> Seq.rev |> Seq.takeWhile System.Char.IsDigit |> Seq.rev |> System.String.Concat
        match System.Int32.TryParse digits with
        | true, minor -> Some(makedev 226u (uint32 minor))
        | _ -> None

/// Populate state.GpuContext from the live GL backend so client dmabufs can be
/// imported (EGLImage), and discover the render node for dmabuf-feedback main_device.
let setupGpuContext (server: Server) =
    match gpuBackend with
    | Some gpu ->
        let display = gpu.EglDisplay()
        let createImg = Composit.Egl.procAddress "eglCreateImageKHR"
        let imgTarget = Composit.Egl.procAddress "glEGLImageTargetTexture2DOES"
        if display <> 0n && createImg <> 0n && imgTarget <> 0n then
            server.CompositorState.GpuContext <-
                Some { EglDisplay = display; CreateImageKHR = createImg; ImageTargetTexture2D = imgTarget }
            match Composit.Egl.drmDevicePath display with
            | Some path ->
                dmabufMainDevice <- deviceIdOfPath path
                server.CompositorState.DmabufMainDevice <- dmabufMainDevice
                printfn "[dmabuf] GPU import ready; render node %s (main_device=%A)" path dmabufMainDevice
            | None ->
                printfn "[dmabuf] GPU import ready, but no DRM render node (software EGL); dmabuf-feedback stays off"
        else
            printfn "[dmabuf] GPU import unavailable (eglCreateImageKHR=%b OES=%b)" (createImg <> 0n) (imgTarget <> 0n)
    | None -> ()

/// Create the GPU compositing backend on the DRM backend's GBM-bound EGL context.
/// The scene is composited into the usual FBO texture (so NVENC/readback paths keep
/// working) and Present() pushes it to the GBM surface for direct scanout.
let tryInitGpuBackendOnEgl (egl: Composit.Egl.EglState) (w: int) (h: int) =
    try
        let rEgl : Renderer.Egl.EglContext =
            { Display = egl.Display; Surface = egl.Surface; Context = egl.Context }
        let gb = GlBackend.createPersistentOn rEgl w h
        gpuBackend <- Some gb
        printfn "[renderer] GPU compositing backend on DRM/GBM surface (%dx%d)" w h
        true
    with ex ->
        eprintfn "[renderer] GPU backend on DRM EGL failed: %s" ex.Message
        false

/// Track whether the FBO was rendered but not read back to HeadlessFramebuffer
let mutable private fbNeedsReadback = false
/// One-shot guard for COMPOSIT_DUMP_GPU (debug GPU-framebuffer dump).
let mutable private gpuDumped = false

/// Render to headless framebuffer using renderer.
/// When skipReadback=true (GPU encode path), renders to FBO but skips glReadPixels.
/// Import any not-yet-imported client dmabuf buffers into GL textures (EGLImage →
/// GL_TEXTURE_EXTERNAL_OES). MUST run with the GL/EGL context current (i.e. right
/// after gpu.Backend.Init). The texture is cached on the WlBuffer; the same dmabuf
/// fd backs the EGLImage, so the client's later frames update it without re-import.
let private importDmabufTextures (server: Server) =
    match server.CompositorState.GpuContext with
    | None -> ()
    | Some gpu ->
        let mutable createImage = Unchecked.defaultof<Composit.Egl.EglCreateImageKHRDelegate>
        let mutable imageTarget = Unchecked.defaultof<Composit.Egl.GlEGLImageTargetTexture2DOESDelegate>
        let mutable haveDelegates = false
        for KeyValue(_, buffer) in server.CompositorState.Buffers do
            match buffer.Data with
            | Some (DmaBufGpu(planes, None)) when buffer.Width > 0 && buffer.Height > 0 ->
                if not haveDelegates then
                    createImage <- System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<Composit.Egl.EglCreateImageKHRDelegate>(gpu.CreateImageKHR)
                    imageTarget <- System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<Composit.Egl.GlEGLImageTargetTexture2DOESDelegate>(gpu.ImageTargetTexture2D)
                    haveDelegates <- true
                let planeInfos =
                    planes |> List.map (fun p ->
                        ({ Fd = p.Fd; Offset = p.Offset; Stride = p.Stride; Modifier = p.Modifier } : Composit.Egl.DmaBufPlaneInfo))
                match Composit.Egl.createImageFromDmaBuf createImage gpu.EglDisplay buffer.Width buffer.Height buffer.Format planeInfos with
                | Some image ->
                    match Composit.Egl.createTextureFromImage imageTarget image with
                    | Some texId ->
                        buffer.Data <- Some (DmaBufGpu(planes, Some { GpuTextureInfo.EglImage = image; GlTextureId = texId; EglDisplay = gpu.EglDisplay }))
                        printfn "[dmabuf] imported buffer %d -> GL texture %u (%dx%d)" buffer.Id texId buffer.Width buffer.Height
                    | None -> printfn "[dmabuf] texture import failed for buffer %d" buffer.Id
                | None -> printfn "[dmabuf] EGLImage import failed for buffer %d" buffer.Id
            | _ -> ()

/// Upload an SHM client buffer into its persistent GL_TEXTURE_2D. shm is BGRA, so we
/// upload with format GL_BGRA directly from the mapped pool memory — no CPU copy when
/// the stride is tight (the common case). MUST run with the GL context current.
let private uploadShmToTexture (buffer: WlBuffer) (memory: System.Memory<byte>) (stride: int) =
    let w = buffer.Width
    let h = buffer.Height
    let rowBytes = w * 4
    if buffer.GlTex2D = 0u then
        let tex = Array.zeroCreate<uint32> 1
        Composit.Egl.Gles.glGenTextures(1, tex)
        buffer.GlTex2D <- tex.[0]
    Composit.Egl.Gles.glBindTexture(Composit.Egl.GL_TEXTURE_2D, buffer.GlTex2D)
    Composit.Egl.Gles.glTexParameteri(Composit.Egl.GL_TEXTURE_2D, Composit.Egl.GL_TEXTURE_MIN_FILTER, Composit.Egl.GL_LINEAR)
    Composit.Egl.Gles.glTexParameteri(Composit.Egl.GL_TEXTURE_2D, Composit.Egl.GL_TEXTURE_MAG_FILTER, Composit.Egl.GL_LINEAR)
    Composit.Egl.Gles.glTexParameteri(Composit.Egl.GL_TEXTURE_2D, Composit.Egl.GL_TEXTURE_WRAP_S, Composit.Egl.GL_CLAMP_TO_EDGE)
    Composit.Egl.Gles.glTexParameteri(Composit.Egl.GL_TEXTURE_2D, Composit.Egl.GL_TEXTURE_WRAP_T, Composit.Egl.GL_CLAMP_TO_EDGE)
    if stride = rowBytes then
        use mh = memory.Pin()
        Composit.Egl.Gles.glTexImage2D(Composit.Egl.GL_TEXTURE_2D, 0, int Composit.Egl.GL_RGBA, w, h, 0,
                                       Composit.Egl.GL_BGRA, Composit.Egl.GL_UNSIGNED_BYTE,
                                       NativePtr.toNativeInt (NativePtr.ofVoidPtr<byte> mh.Pointer))
    else
        let packed = Array.zeroCreate<byte> (rowBytes * h)
        let src = memory.Span
        for row in 0 .. h - 1 do src.Slice(row * stride, rowBytes).CopyTo(System.Span<byte>(packed, row * rowBytes, rowBytes))
        use ph = fixed packed
        Composit.Egl.Gles.glTexImage2D(Composit.Egl.GL_TEXTURE_2D, 0, int Composit.Egl.GL_RGBA, w, h, 0,
                                       Composit.Egl.GL_BGRA, Composit.Egl.GL_UNSIGNED_BYTE, NativePtr.toNativeInt ph)
    buffer.GlTexDirty <- false

/// GPU-path pre-pass (context current): delete textures from destroyed buffers, then
/// (re)upload SHM client buffers that changed since last frame. Reused across frames —
/// unchanged surfaces cost zero copies (vs the per-frame re-upload of the Blit path).
let private uploadClientTextures (server: Server) =
    let dead = Composit.Compositor.BufferCleanup.deadGlTextures
    if dead.Count > 0 then
        for t in dead do Composit.Egl.Gles.glDeleteTextures(1, [| t |])
        dead.Clear()
    for surface in server.CompositorState.Surfaces do
        match surface.Current.Buffer with
        | Some buffer ->
            match buffer.Data with
            | Some (ShmData(memory, stride))
                when buffer.Width > 0 && buffer.Height > 0
                     && (buffer.GlTexDirty || buffer.GlTex2D = 0u)
                     && memory.Length >= stride * (buffer.Height - 1) + buffer.Width * 4 ->
                uploadShmToTexture buffer memory stride
            | _ -> ()
        | None -> ()

let renderToHeadless (server: Server) (skipReadback: bool) =
    match server.HeadlessFramebuffer with
    | Some fb ->
        let width = server.ScreenWidth
        let height = server.ScreenHeight

        match gpuBackend with
        | Some gpu ->
            // GPU path: context current, import client dmabufs + upload SHM textures,
            // then build + submit.
            gpu.Backend.Init width height
            importDmabufTextures server
            uploadClientTextures server
            renderingForGpu <- true
            let ctx = DrawContext()
            renderScene ctx server width height
            renderingForGpu <- false
            gpu.Backend.Submit (ctx.ToCmds())
            gpu.Backend.Finish() |> ignore
            // Debug: one-shot dump of the GPU-composited FBO (validates the zero-copy
            // BlitTexture/dmabuf paths, which the software screenshot can't show). Reads
            // the FBO back explicitly so it works even on the GL-direct NVENC path.
            (match System.Environment.GetEnvironmentVariable "COMPOSIT_DUMP_GPU" with
             | null | "" -> ()
             | path when not gpuDumped
                         && (server.CompositorState.Toplevels |> List.exists (fun tl -> tl.XdgSurface.Surface.Mapped)) ->
                 gpuDumped <- true
                 let r = gpu.Readback()
                 let bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(r.Px.Span).ToArray()
                 saveFramebufferAsPng path bytes width height
                 printfn "[gpu-dump] saved GPU framebuffer to %s" path
             | _ -> ())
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
            renderingForGpu <- false
            let ctx = DrawContext()
            renderScene ctx server width height
            let backend = getRasterBackend()
            use fbHandle = fixed fb
            let fbPtr = NativePtr.toNativeInt fbHandle
            let targetFb = Framebuffer.fromNative fbPtr width height
            backend.InitInto targetFb
            backend.Submit (ctx.ToCmds())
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
    match gpuBackend with
    | Some gpu ->
        // GPU path: make the EGL context current, import any new client dmabufs into
        // GL textures, THEN build the scene (so drawSurfaceToContext can emit their
        // BlitExternalTexture), then submit.
        gpu.Backend.Init fbWidth fbHeight
        importDmabufTextures server
        uploadClientTextures server
        renderingForGpu <- true
        let ctx = DrawContext()
        renderScene ctx server fbWidth fbHeight
        renderingForGpu <- false
        gpu.Backend.Submit (ctx.ToCmds())
        gpu.Backend.Finish() |> ignore
        let resultFb = gpu.Readback()
        let srcSpan = resultFb.Px.Span
        let dstFb = Framebuffer.fromNative fb fbWidth fbHeight
        let dstSpan = dstFb.Px.Span
        srcSpan.CopyTo(dstSpan)
    | None ->
        // Software path
        renderingForGpu <- false
        let ctx = DrawContext()
        renderScene ctx server fbWidth fbHeight
        let backend = getRasterBackend()
        let targetFb = Framebuffer.fromNative fb fbWidth fbHeight
        backend.InitInto targetFb
        backend.Submit (ctx.ToCmds())
        backend.Finish() |> ignore

/// Render the current scene to a CPU framebuffer via the software raster backend
/// (independent of the GPU compositing / NVENC encode path) and write it as a PNG.
/// This is the headless e2e screenshot path: no video encoder is involved, so it
/// works in any mode including GL-direct NVENC where the headless framebuffer is
/// otherwise never read back.
/// Screenshots requested from other threads (test-control runs its handlers on
/// the thread pool, where there is no GL context). The main loop serves them
/// right after a composite, from the real GPU readback, so zero-copy dmabuf
/// client windows (GTK4, GL apps) are in the picture - a software re-render
/// cannot draw those (BlitExternalTexture is GPU-only).
let private screenshotRequests =
    System.Collections.Concurrent.ConcurrentQueue<string * System.Threading.Tasks.TaskCompletionSource<Result<unit, string>>>()

let serveScreenshotRequests (server: Server) =
    let mutable item = Unchecked.defaultof<_>
    while screenshotRequests.TryDequeue(&item) do
        let path, tcs = item
        try
            match server.HeadlessFramebuffer, gpuBackend with
            | Some gpuFb, Some _ ->
                readbackIfNeeded server
                saveFramebufferAsPng path gpuFb server.ScreenWidth server.ScreenHeight
            | Some fb, None ->
                saveFramebufferAsPng path fb server.ScreenWidth server.ScreenHeight
            | None, _ -> failwith "no framebuffer"
            tcs.TrySetResult(Ok ()) |> ignore
        with ex -> tcs.TrySetResult(Error ex.Message) |> ignore

let screenshotToPngSoftware (server: Server) (path: string) =
    let width = server.ScreenWidth
    let height = server.ScreenHeight
    let fb = Array.zeroCreate<byte> (width * height * 4)
    renderingForGpu <- false  // software backend: SHM surfaces must emit Blit, not BlitTexture
    let ctx = DrawContext()
    renderScene ctx server width height
    let cmds = ctx.ToCmds()
    let backend = getRasterBackend()
    use fbHandle = fixed fb
    let targetFb = Framebuffer.fromNative (NativePtr.toNativeInt fbHandle) width height
    backend.InitInto targetFb
    backend.Submit cmds
    backend.Finish() |> ignore
    saveFramebufferAsPng path fb width height

/// Save a PNG of the screen. Safe from any thread: queues a request the main
/// loop serves after its next composite (GPU readback); falls back to a software
/// re-render only if the loop does not answer (e.g. during shutdown).
let screenshotToPng (server: Server) (path: string) =
    let tcs = System.Threading.Tasks.TaskCompletionSource<Result<unit, string>>()
    screenshotRequests.Enqueue((path, tcs))
    server.NeedsFrame <- true
    if tcs.Task.Wait(3000) then
        match tcs.Task.Result with
        | Ok () -> ()
        | Error e -> failwith e
    else
        printfn "[screenshot] main loop did not answer in 3s; software re-render"
        screenshotToPngSoftware server path

/// Send xdg_toplevel configure with Activated state added or removed
let sendActivatedState (server: Server) (toplevel: XdgToplevel) (activated: bool) =
    let surface = toplevel.XdgSurface.Surface
    match findClientForSurface server.CompositorState.Clients surface with
    | Some client ->
        if activated then
            toplevel.States <- toplevel.States.Add(XdgToplevelState.Activated)
        else
            toplevel.States <- toplevel.States.Remove(XdgToplevelState.Activated)
        let serial = CompositorState.nextSerial server.CompositorState
        toplevel.XdgSurface.ConfigureSerial <- serial
        let statesArray = toplevel.States |> Set.toArray
        let mutable off = 0
        off <- Events.xdgToplevelConfigure client.SendBuffer off toplevel.Id 0 0 statesArray
        off <- Events.xdgSurfaceConfigure client.SendBuffer off toplevel.XdgSurface.Id serial
        client.SendOffset <- off
        flushClient client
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

/// Extract the SceneWindow under the pointer from a hit result, if any.
let sceneWindowFromHit (hit: SceneHitResult) : SceneWindow option =
    match hit with
    | NoSceneHit -> None
    | SceneToplevelClientHit(toplevel, _, _) -> Some (WaylandWindow toplevel)
    | SceneBuiltinClientHit appWin -> Some (BuiltinWindow appWin)
    | SceneDecorationHit(sw, _) -> Some sw

let private wm2ResizeHandleHit (theme: Composit.Shell.Theme.Theme) (geom: DecorationGeometry) (px: int) (py: int) =
    if theme.TabStyle <> Composit.Shell.Theme.Wm2 then
        false
    else
        let size = max 1 (theme.BorderWidth * 2)
        px >= geom.ClientX + geom.ClientWidth - size &&
        px < geom.ClientX + geom.ClientWidth &&
        py >= geom.ClientY + geom.ClientHeight - size &&
        py < geom.ClientY + geom.ClientHeight

let private wm2DecorationHit (theme: Composit.Shell.Theme.Theme) (geom: DecorationGeometry) (px: int) (py: int) =
    let fx = px - geom.OuterX
    let fy = py - geom.OuterY
    let xIndent = geom.ClientX - geom.OuterX
    let yIndent = geom.ClientY - geom.OuterY

    if WindowDecorations.ButtonRect.contains geom.MinimizeButtonRect (float32 px) (float32 py) then
        WindowDecorations.MinimizeButton
    elif wm2ResizeHandleHit theme geom px py then
        WindowDecorations.Border WindowDecorations.BottomRight
    elif px >= geom.ClientX && px < geom.ClientX + geom.ClientWidth &&
         py >= geom.ClientY && py < geom.ClientY + geom.ClientHeight then
        WindowDecorations.NoHit
    elif px >= geom.OuterX && px < geom.OuterX + geom.OuterWidth &&
         py >= geom.OuterY && py < geom.OuterY + geom.OuterHeight then
        // wm2's parent frame is mostly a move target. The source only routes
        // the lower-left frame strip to vertical resize and the upper-right
        // frame strip to horizontal resize; the triangular child resizes both.
        if fx < xIndent && fy > geom.ClientHeight then
            WindowDecorations.Border WindowDecorations.Bottom
        elif fy < yIndent && fx > geom.ClientWidth + xIndent - yIndent then
            WindowDecorations.Border WindowDecorations.Right
        else
            WindowDecorations.TitleBar
    else
        WindowDecorations.NoHit

let private decorationHitForTheme (theme: Composit.Shell.Theme.Theme) (geom: DecorationGeometry) (px: int) (py: int) (x: float) (y: float) =
    if theme.TabStyle = Composit.Shell.Theme.Wm2 then
        wm2DecorationHit theme geom px py
    else
        WindowDecorations.hitTestWithBorderWidth theme.BorderWidth geom x y

let private hitTestSceneWindowNode (node: SceneWindowSceneNode) (x: float) (y: float) : SceneHitResult option =
    let px = int x
    let py = int y

    match node.Window with
    | WaylandWindow toplevel ->
        match node.Decoration, node.Theme with
        | Some geom, Some winTheme ->
            if px >= geom.OuterX && px < geom.OuterX + geom.OuterWidth &&
               py >= geom.OuterY && py < geom.OuterY + geom.OuterHeight then
                match decorationHitForTheme winTheme geom px py x y with
                | WindowDecorations.NoHit ->
                    if sceneRectContains node.ClientBounds px py then
                        Some (SceneToplevelClientHit(
                            toplevel,
                            px - node.ClientBounds.X + node.GeometryX,
                            py - node.ClientBounds.Y + node.GeometryY))
                    else
                        None
                | hit -> Some (SceneDecorationHit(node.Window, hit))
            else
                None
        | _ ->
            if sceneRectContains node.ClientBounds px py then
                Some (SceneToplevelClientHit(
                    toplevel,
                    px - node.ClientBounds.X + node.GeometryX,
                    py - node.ClientBounds.Y + node.GeometryY))
            else
                None

    | BuiltinWindow window ->
        match node.Decoration, node.Theme with
        | Some geom, Some winTheme ->
            if px >= geom.OuterX && px < geom.OuterX + geom.OuterWidth &&
               py >= geom.OuterY && py < geom.OuterY + geom.OuterHeight then
                match decorationHitForTheme winTheme geom px py x y with
                | WindowDecorations.NoHit ->
                    if sceneRectContains node.ClientBounds px py then
                        Some (SceneBuiltinClientHit window)
                    else
                        None
                | hit -> Some (SceneDecorationHit(node.Window, hit))
            else
                None
        | _ ->
            if sceneRectContains node.ClientBounds px py then Some (SceneBuiltinClientHit window) else None

let private hitTestSceneGraph (graph: DesktopSceneGraph) (x: float) (y: float) : SceneHitResult =
    graph.WindowsFrontToBack
    |> List.tryPick (fun node -> hitTestSceneWindowNode node x y)
    |> Option.defaultValue NoSceneHit

/// Hit test the compositor scene graph's window nodes in front-to-back order.
let hitTestScene (server: Server) (x: float) (y: float) : SceneHitResult =
    buildDesktopSceneGraph server server.ScreenWidth server.ScreenHeight
    |> fun graph -> hitTestSceneGraph graph x y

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
    requestFrame server   // focus ring / titlebar activation changed

    // The newly-focused client uses its own (compositor) keymap by default.
    server.FocusKeymapIsVirtual <- false

    // Leave old Wayland window
    match oldFocus with
    | Some (WaylandWindow oldTl) ->
        let oldSurface = oldTl.XdgSurface.Surface
        match findClientForSurface server.CompositorState.Clients oldSurface with
        | Some oldClient ->
            sendKeyboardLeave oldClient server.CompositorState oldSurface
            flushClient oldClient
        | None -> ()
        sendActivatedState server oldTl false
    | _ -> ()

    // Enter new Wayland window
    match newFocus with
    | Some (WaylandWindow newTl) ->
        let newSurface = newTl.XdgSurface.Surface
        server.CompositorState.FocusedSurface <- Some newSurface
        match findClientForSurface server.CompositorState.Clients newSurface with
        | Some newClient ->
            sendKeyboardEnter newClient server.CompositorState newSurface
            flushClient newClient
            // Send current modifier state after enter (required by many clients)
            sendKeyboardModifiers newClient server.CompositorState server.ModifiersDepressed 0u 0u 0u
            flushClient newClient
            DataExchange.sendSelectionOffer newClient server.CompositorState
            flushClient newClient
            DataExchange.sendPrimarySelectionOffer newClient server.CompositorState
            flushClient newClient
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
    requestFrame server   // z-order changed
    let swId = SceneWindow.id sw
    server.SceneStack <- sw :: (server.SceneStack |> List.filter (fun s -> SceneWindow.id s <> swId))
    match sw with
    | WaylandWindow tl ->
        // Reference equality, not t.Id: object ids collide across clients, so
        // filtering by Id would drop another client's same-id toplevel.
        server.CompositorState.Toplevels <-
            tl :: (server.CompositorState.Toplevels |> List.filter (fun t -> not (obj.ReferenceEquals(t, tl))))
    | BuiltinWindow _ -> ()

/// Send a configure asking a toplevel to adopt (w,h) and place it at (x,y).
/// `maximize` adds the Maximized state (clients drop their drop-shadow/SSD margins).
let private configureToplevelGeometry (server: Server) (toplevel: XdgToplevel) (x: int) (y: int) (w: int) (h: int) (maximize: bool) =
    toplevel.X <- x
    toplevel.Y <- y
    match findClientForSurface server.CompositorState.Clients toplevel.XdgSurface.Surface with
    | Some client ->
        let serial = CompositorState.nextSerial server.CompositorState
        toplevel.XdgSurface.ConfigureSerial <- serial
        toplevel.States <-
            if maximize then toplevel.States.Add(XdgToplevelState.Maximized)
            else toplevel.States.Remove(XdgToplevelState.Maximized)
        let statesArray = toplevel.States |> Set.toArray
        let mutable off = 0
        off <- Events.xdgToplevelConfigure client.SendBuffer off toplevel.Id w h statesArray
        off <- Events.xdgSurfaceConfigure client.SendBuffer off toplevel.XdgSurface.Id serial
        client.SendOffset <- off
        if client.SendOffset > 0 then flushClient client
    | None -> ()

/// Tile/snap a specific Wayland toplevel within the work area (below the panel).
/// dir: "left" | "right" | "top" | "bottom" | "max" | "restore".
let snapToplevel (server: Server) (toplevel: XdgToplevel) (dir: string) =
    let top = if server.PanelWindow.IsSome then 36 else 0
    let sw = server.ScreenWidth
    let sh = server.ScreenHeight - top
    let halfW = sw / 2
    let halfH = sh / 2
    if dir = "restore" then
        match server.WindowTileMemory.TryGetValue toplevel.Uid with
        | true, (rx, ry, rw, rh) ->
            server.WindowTileMemory.Remove toplevel.Uid |> ignore
            configureToplevelGeometry server toplevel rx ry rw rh false
        | _ -> ()
    else
        // Remember pre-tile geometry once, so restore returns the original frame.
        if not (server.WindowTileMemory.ContainsKey toplevel.Uid) then
            server.WindowTileMemory.[toplevel.Uid] <- (toplevel.X, toplevel.Y, toplevel.Width, toplevel.Height)
        let (x, y, w, h, isMax) =
            match dir with
            | "left"   -> 0, top, halfW, sh, false
            | "right"  -> halfW, top, sw - halfW, sh, false
            | "top"    -> 0, top, sw, halfH, false
            | "bottom" -> 0, top + halfH, sw, sh - halfH, false
            | _        -> 0, top, sw, sh, true
        configureToplevelGeometry server toplevel x y w h isMax

/// Tile/snap the focused Wayland toplevel (keyboard path).
let snapFocusedWindow (server: Server) (dir: string) =
    match server.FocusedWindow with
    | Some (WaylandWindow toplevel) -> snapToplevel server toplevel dir
    | _ -> ()

/// Grab the whole screen to a timestamped PNG under ~/Pictures (falling back to
/// $HOME), and toast where it landed. Wired to PrintScreen and the quick menu.
let captureScreenshot (server: Server) =
    try
        let home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile)
        let pics = System.IO.Path.Combine(home, "Pictures")
        let dir = if System.IO.Directory.Exists pics then pics else home
        let stamp = System.DateTime.Now.ToString("yyyyMMdd-HHmmss")
        let path = System.IO.Path.Combine(dir, sprintf "Screenshot-%s.png" stamp)
        screenshotToPng server path
        printfn "[screenshot] Saved %s" path
        Composit.Applets.Toasts.push "Screenshot" "Saved to disk" path
    with ex ->
        printfn "[screenshot] failed: %s" ex.Message
        Composit.Applets.Toasts.push "Screenshot" "Failed" ex.Message

/// Switch the shown workspace and refocus the topmost window now visible.
let switchWorkspace (server: Server) (ws: int) =
    if ws >= 0 && ws < workspaceCount && ws <> server.CurrentWorkspace then
        requestFrame server
        server.CurrentWorkspace <- ws
        let top = server.SceneStack |> List.tryFind (isOnCurrentWorkspace server)
        setFocus server top
        match top with Some sw -> raiseSceneWindow server sw | None -> ()
        onWorkspaceChanged ws

/// Send the focused window to another workspace and follow it there.
let moveFocusedToWorkspace (server: Server) (ws: int) =
    if ws >= 0 && ws < workspaceCount then
        match server.FocusedWindow with
        | Some sw ->
            server.WindowWorkspace.[SceneWindow.id sw] <- ws
            switchWorkspace server ws
        | None -> switchWorkspace server ws

/// Sync SceneStack with newly-mapped / unmapped Wayland toplevels.
/// Call once per frame before rendering.
let syncSceneStack (server: Server) =
    // Add newly-mapped toplevels not yet in SceneStack.
    // Key on Uid (process-unique); tl.Id collides across clients, which would
    // make a second client's window look "already present" and never render it.
    let existingTlIds =
        server.SceneStack |> List.choose (function WaylandWindow tl -> Some tl.Uid | _ -> None) |> Set.ofList
    let hiddenTlIds =
        server.HiddenWindows |> List.choose (function WaylandWindow tl -> Some tl.Uid | _ -> None) |> Set.ofList
    let mutable newlyMapped : SceneWindow option = None
    for tl in server.CompositorState.Toplevels do
        if tl.XdgSurface.Surface.Mapped && not (existingTlIds.Contains tl.Uid) && not (hiddenTlIds.Contains tl.Uid) then
            // Auto-place new windows if still at default position (0,0)
            if tl.X = 0 && tl.Y = 0 then
                tl.X <- server.NextPlacementX
                tl.Y <- server.NextPlacementY
                server.NextPlacementX <- server.NextPlacementX + 30
                server.NextPlacementY <- server.NextPlacementY + 30
                // Wrap around if we get too far
                if server.NextPlacementX > server.ScreenWidth - 200 then
                    server.NextPlacementX <- 100
                if server.NextPlacementY > server.ScreenHeight - 200 then
                    server.NextPlacementY <- 100
            server.SceneStack <- WaylandWindow tl :: server.SceneStack
            // A freshly-mapped window belongs to the workspace in view.
            server.WindowWorkspace.[tl.Uid] <- server.CurrentWorkspace
            newlyMapped <- Some (WaylandWindow tl)

    // Focus-on-map: give keyboard focus to a freshly-mapped toplevel. Without this a
    // newly-launched window never receives keyboard input until clicked, and clients
    // that need an input-event serial to function (e.g. wl_data_device.set_selection
    // for clipboard owners) hang waiting for a wl_keyboard.enter that never comes.
    match newlyMapped with
    | Some sw -> setFocus server (Some sw); raiseSceneWindow server sw
    | None -> ()

    // Remove unmapped/gone toplevels from SceneStack (key on Uid)
    let activeTlIds =
        server.CompositorState.Toplevels
        |> List.filter (fun tl -> tl.XdgSurface.Surface.Mapped)
        |> List.map (fun tl -> tl.Uid) |> Set.ofList
    server.SceneStack <-
        server.SceneStack |> List.filter (function
            | WaylandWindow tl -> activeTlIds.Contains tl.Uid
            | BuiltinWindow w -> w.Visible)

    server.HiddenWindows <-
        server.HiddenWindows |> List.filter (function
            | WaylandWindow tl -> server.CompositorState.Toplevels |> List.exists (fun existing -> existing.Uid = tl.Uid)
            | BuiltinWindow _ -> true)

    // If focused window was removed, pick next visible window or None
    match server.FocusedWindow with
    | Some (WaylandWindow tl) when not (activeTlIds.Contains tl.Uid) ->
        let next = server.SceneStack |> List.tryFind (isOnCurrentWorkspace server)
        setFocus server next
    | _ -> ()

/// Auto-focus first mapped surface if nothing is focused at scene level
let updateFocus (server: Server) =
    // Only auto-focus if no window is focused at all (scene level)
    if server.FocusedWindow.IsNone && server.CompositorState.FocusedSurface.IsNone then
        // Find first mapped toplevel on the current workspace and focus it
        match server.SceneStack |> List.tryFind (fun sw -> (match sw with WaylandWindow tl -> tl.XdgSurface.Surface.Mapped | _ -> false) && isOnCurrentWorkspace server sw) with
        | Some sw ->
            setFocus server (Some sw)
            raiseSceneWindow server sw
        | None -> ()

/// Honour an xdg-activation request: focus+raise the surface the activation handler
/// queued (it can't call setFocus itself — it's compiled before this file).
let consumePendingActivation (server: Server) =
    match server.CompositorState.PendingActivation with
    | None -> ()
    | Some surf ->
        server.CompositorState.PendingActivation <- None
        let sw =
            server.SceneStack |> List.tryPick (function
                | WaylandWindow tl when obj.ReferenceEquals(tl.XdgSurface.Surface, surf) -> Some (WaylandWindow tl)
                | _ -> None)
        match sw with
        | Some w -> setFocus server (Some w); raiseSceneWindow server w
        | None -> ()

/// If an IME has grabbed the keyboard and a text input is active, deliver the key to the
/// IME's grab (it intercepts keystrokes) and return true so the caller skips the surface.
let routeKeyToIme (server: Server) (time: uint32) (keycode: uint32) (pressed: bool) : bool =
    let st = server.CompositorState
    match st.ActiveInputMethod with
    | Some im when im.GrabId.IsSome && (match st.ActiveTextInput with Some ti -> ti.Enabled | None -> false) ->
        match st.Clients |> List.tryFind (fun c -> c.Fd = im.OwnerClientFd) with
        | Some imc ->
            let serial = CompositorState.nextSerial st
            imc.SendOffset <- imc.SendOffset + Composit.WlProtocol.encodeZwpInputMethodKeyboardGrabV2Key (System.Span<byte>(imc.SendBuffer, imc.SendOffset, imc.SendBuffer.Length - imc.SendOffset)) im.GrabId.Value serial time keycode (if pressed then 1u else 0u)
            flushClient imc
            true
        | None -> false
    | _ -> false

/// THE keyboard routing chokepoint: send a key (and, if changed, modifiers) to the active
/// target. Routing ladder lives here once — a global mode like a session lock slots in as
/// one branch. (IME modifiers via the grab are a future refinement.)
/// Send a keymap (fd via SCM_RIGHTS — ownership transferred) to the focused client's
/// wl_keyboard. Used to forward a virtual keyboard's keymap and to restore the compositor's.
let sendKeymapToFocused (server: Server) (fd: int) (size: uint32) =
    match server.CompositorState.FocusedSurface with
    | Some surface ->
        match findClientForSurface server.CompositorState.Clients surface with
        | Some client ->
            match findKeyboardForClient client with
            | Some kb ->
                flushClient client  // flush any pending events first (plain, no fd)
                let len = Seat.KeyboardEvents.keymap client.SendBuffer 0 kb.Id 1u size
                sendToClientWithFd client.Fd client.SendBuffer len fd  // SCM_RIGHTS; closes our fd copy
                client.SendOffset <- 0
            | None -> Native.close fd |> ignore
        | None -> Native.close fd |> ignore
    | None -> Native.close fd |> ignore

let deliverKey (server: Server) (time: uint32) (keycode: uint32) (pressed: bool) (modsChanged: bool) =
    let st = server.CompositorState
    if st.SessionLock.IsSome then ()  // session locked: withhold keys from apps (ext-session-lock)
    else
    // A real key arrived: if the focused surface was switched to a virtual keyboard's
    // keymap, restore the compositor keymap first so this key maps correctly.
    if server.FocusKeymapIsVirtual then
        let fd, size = createKeymapFd ()
        if fd >= 0 then sendKeymapToFocused server fd size
        server.FocusKeymapIsVirtual <- false
    if routeKeyToIme server time keycode pressed then ()
    // future: elif locked then -> lock surface
    else
        match st.FocusedSurface with
        | Some surface ->
            match findClientForSurface st.Clients surface with
            | Some client ->
                sendKeyboardKey client st time keycode pressed
                if modsChanged then sendKeyboardModifiers client st server.ModifiersDepressed 0u 0u 0u
                if client.SendOffset > 0 then flushClient client
            | None -> ()
        | None -> ()

/// THE keyboard input chokepoint for raw key events from any source (libinput, remote,
/// TestControl): tracks Super/modifier state, handles compositor keybinds + repeat, then
/// routes via deliverKey. Replaces the per-source copies of this logic.
/// Record keyboard/pointer activity for idle detection (ext-idle-notify).
let markInput (server: Server) =
    server.CompositorState.LastInputTime <- System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
    // Every input event (libinput, remote/WS, test-control) funnels through here,
    // so this single call keeps the cursor/hover/drag feedback frame-accurate.
    requestFrame server

/// Drop every key we are holding on the clients' behalf. Used when input is about
/// to be taken away from us (VT switch): the focused client never sees the release
/// events for keys still down, so send them ourselves, clear the modifier state and
/// stop key repeat.
let releaseHeldKeys (server: Server) (time: uint32) =
    // Modifier keycodes we track in ModifiersDepressed, plus the Fn key that
    // triggered the switch (delivered as a release below by its own bit-less path).
    let held =
        [ 42u, 1u; 54u, 1u          // shift
          29u, 4u; 97u, 4u          // ctrl
          56u, 8u; 100u, 8u         // alt
          125u, 64u; 126u, 64u ]    // super
        |> List.filter (fun (_, bit) -> server.ModifiersDepressed &&& bit <> 0u)
        |> List.map fst
    server.RepeatKeycode <- None
    server.SuperPressed <- false
    server.ModifiersDepressed <- 0u
    for kc in held do
        deliverKey server time kc false false
    // One modifiers event with everything cleared, so clients agree with us.
    match server.CompositorState.FocusedSurface with
    | Some surface ->
        match findClientForSurface server.CompositorState.Clients surface with
        | Some client ->
            sendKeyboardModifiers client server.CompositorState 0u 0u 0u 0u
            if client.SendOffset > 0 then flushClient client
        | None -> ()
    | None -> ()

let dispatchKey (server: Server) (time: uint32) (keycode: uint32) (pressed: bool) =
    let st = server.CompositorState
    markInput server
    if keycode = 125u || keycode = 126u then server.SuperPressed <- pressed
    let modsBefore = server.ModifiersDepressed
    let bit = match keycode with 42u | 54u -> 1u | 29u | 97u -> 4u | 56u | 100u -> 8u | 125u | 126u -> 64u | _ -> 0u
    if bit <> 0u then
        server.ModifiersDepressed <- (if pressed then server.ModifiersDepressed ||| bit else server.ModifiersDepressed &&& ~~~bit)
    // compositor keybind: Super+Q closes the focused window
    let mutable consumed = false
    // keyboard-shortcuts-inhibit: when the focused surface holds an active
    // zwp_keyboard_shortcuts_inhibitor_v1, ALL keys (incl. Super/Alt-Tab combos)
    // flow to the client — we skip our keybinds but still deliverKey. Safety
    // keys (Ctrl+Alt+Fn, lock, auth prompt) stay unguarded below.
    let kbInhibited =
        match st.FocusedSurface with
        | Some surface -> st.ShortcutsInhibitors |> List.exists (fun i -> i.Active && i.Surface.Id = surface.Id)
        | None -> false
    if pressed && server.SuperPressed && not kbInhibited && keycode = 16u then
        match st.FocusedSurface with
        | Some surface ->
            match st.Toplevels |> List.tryFind (fun tl -> tl.XdgSurface.Surface.Id = surface.Id) with
            | Some tl ->
                match findClientForSurface st.Clients surface with
                | Some c -> sendToplevelClose c tl; (if c.SendOffset > 0 then flushClient c); consumed <- true
                | None -> ()
            | None -> ()
        | None -> ()
    // Super+Arrows: tile the focused window (left/right half, maximize, restore).
    if not consumed && pressed && server.SuperPressed && not kbInhibited then
        let dir =
            match keycode with
            | 105u -> Some "left"
            | 106u -> Some "right"
            | 103u -> Some "max"
            | 108u -> Some "restore"
            | _ -> None
        match dir with
        | Some d -> snapFocusedWindow server d; consumed <- true
        | None -> ()
    // Super+1..4 switch workspace; Super+Shift+1..4 send the focused window there.
    if not consumed && pressed && server.SuperPressed && not kbInhibited && keycode >= 2u && keycode <= 5u then
        let ws = int keycode - 2
        if server.ModifiersDepressed &&& 1u <> 0u then moveFocusedToWorkspace server ws
        else switchWorkspace server ws
        consumed <- true
    // Super+/ help sheet, Super+L lock, Super+E app launcher.
    if not consumed && pressed && server.SuperPressed && not kbInhibited then
        match keycode with
        | 53u -> Composit.Applets.HelpOverlay.toggle (); consumed <- true
        | 38u -> Composit.Shell.Apps.DesktopPanel.onLock (); consumed <- true
        | 18u -> Composit.Shell.Apps.DesktopPanel.toggleLauncher (); consumed <- true
        | _ -> ()
    // Esc dismisses the help sheet (before it would reach a client).
    if not consumed && pressed && keycode = 1u && Composit.Applets.HelpOverlay.Visible then
        Composit.Applets.HelpOverlay.hide (); consumed <- true
    // PrintScreen: grab the whole screen to ~/Pictures.
    if not consumed && pressed && (keycode = 99u || keycode = 210u) then
        captureScreenshot server
        consumed <- true
    // Media keys: volume on the default sink; transport keys → MPRIS players.
    if not consumed && pressed then
        match keycode with
        | 115u -> Composit.Applets.Volume.up (); consumed <- true       // XF86AudioRaiseVolume
        | 114u -> Composit.Applets.Volume.down (); consumed <- true     // XF86AudioLowerVolume
        | 113u -> Composit.Applets.Volume.toggleMute (); consumed <- true // XF86AudioMute
        | 164u -> Composit.Desktop.Ports.current.MediaKey "playpause"; consumed <- true  // XF86AudioPlay
        | 163u -> Composit.Desktop.Ports.current.MediaKey "next"; consumed <- true        // XF86AudioNext
        | 165u -> Composit.Desktop.Ports.current.MediaKey "previous"; consumed <- true    // XF86AudioPrev
        | 166u -> Composit.Desktop.Ports.current.MediaKey "stop"; consumed <- true        // XF86AudioStop
        | _ -> ()
    // Ctrl+Alt+F1..F12: switch VT. With a logind session that is a real switch —
    // logind revokes our devices, activates the target VT, and hands everything
    // back when we are foreground again. Without one (VM, no logind, direct device
    // access) the kernel can't switch consoles out from under a DRM master that
    // does no VT_PROCESS handling, so the old escape hatch stands: exit, which
    // drops master and lets fbcon restore the console.
    if not consumed && pressed && server.DrmBackend.IsSome
       && server.ModifiersDepressed &&& 4u <> 0u && server.ModifiersDepressed &&& 8u <> 0u
       && ((keycode >= 59u && keycode <= 68u) || keycode = 87u || keycode = 88u) then
        let vt =
            if keycode = 87u then 11u
            elif keycode = 88u then 12u
            else uint32 (keycode - 58u)
        match Composit.Logind.current with
        | Some session when vt <> session.VtNr ->
            printfn "[input] Ctrl+Alt+F%d — switching to VT %d" vt vt
            // Release everything the clients think is held: we are about to stop
            // delivering input, and a Ctrl/Alt left "down" would stick until the
            // next press when we come back.
            releaseHeldKeys server time
            session.SwitchTo vt
        | Some _ -> ()   // already on that VT
        | None ->
            printfn "[input] Ctrl+Alt+Fn pressed — no logind session, shutting down to release the VT"
            server.Running <- false
        consumed <- true
    // Builtin lock screen: while up, every key feeds the lock (PIN / unlock) and
    // never reaches apps. Ctrl+Alt+Fn above still escapes on the local DRM seat.
    if not consumed && Composit.Applets.LockScreen.Locked then
        if pressed then Composit.Applets.LockScreen.feedKey keycode
        consumed <- true
    // Auth prompt (polkit): while up, every key feeds the password field.
    if not consumed && Composit.Applets.AuthPrompt.Visible then
        if pressed then Composit.Applets.AuthPrompt.feedKey keycode
        consumed <- true
    // App launcher type-to-search: while the launcher is open, plain keys (no
    // Super/Ctrl/Alt — those keep their keybinds) feed its search box.
    if not consumed && Composit.Shell.Apps.DesktopPanel.isLauncherOpen ()
       && server.ModifiersDepressed &&& (4u ||| 8u ||| 64u) = 0u then
        if pressed then Composit.Shell.Apps.DesktopPanel.feedLauncherKey keycode
        consumed <- true
    // Alt+Tab: cycle focus+raise through visible windows (Shift reverses). Cycle by
    // a stable order (window id) so raising the target doesn't scramble the sequence.
    if not consumed && pressed && not kbInhibited && keycode = 15u && server.ModifiersDepressed &&& 8u <> 0u then
        let wins = server.SceneStack |> List.filter (isOnCurrentWorkspace server) |> List.sortBy SceneWindow.id
        match wins with
        | [] | [_] -> ()
        | _ ->
            let n = wins.Length
            let cur =
                match server.FocusedWindow with
                | Some f -> wins |> List.tryFindIndex (fun w -> SceneWindow.id w = SceneWindow.id f) |> Option.defaultValue -1
                | None -> -1
            let reverse = server.ModifiersDepressed &&& 1u <> 0u
            let nextIdx = (((if reverse then cur - 1 else cur + 1) % n) + n) % n
            let target = wins.[nextIdx]
            setFocus server (Some target)
            raiseSceneWindow server target
        consumed <- true
    // key repeat (repeat ticks call deliverKey directly so they don't reset this)
    if not consumed && pressed then
        let now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        server.RepeatKeycode <- Some keycode
        server.RepeatNextTime <- now + 600L
        server.RepeatInDelay <- true
    elif not pressed then
        match server.RepeatKeycode with Some kc when kc = keycode -> server.RepeatKeycode <- None | _ -> ()
    if not consumed then
        deliverKey server time keycode pressed (modsBefore <> server.ModifiersDepressed)

/// Deliver queued virtual-keyboard key/modifier events to the focused surface (delivered
/// directly, bypassing the IME grab so an IME's pass-through keys reach the app).
let drainVirtualInput (server: Server) =
    let st = server.CompositorState
    if st.PendingVirtualInput.Count > 0 then
        // Forward the virtual keyboard's keymap to the focused surface (once) so its
        // injected keycodes map correctly; deliverKey restores ours on the next real key.
        match st.VirtualKeymap with
        | Some (vfd, vsize) when not server.FocusKeymapIsVirtual ->
            let dupFd = Native.dup vfd
            if dupFd >= 0 then sendKeymapToFocused server dupFd vsize
            server.FocusKeymapIsVirtual <- true
        | _ -> ()
    while st.PendingVirtualInput.Count > 0 do
        let ev = st.PendingVirtualInput.Dequeue()
        match st.FocusedSurface with
        | Some surface ->
            match findClientForSurface st.Clients surface with
            | Some client ->
                (match ev with
                 | VKey(time, key, pressed) -> sendKeyboardKey client st time key pressed
                 | VMods(dep, lat, lck, grp) -> sendKeyboardModifiers client st dep lat lck grp)
                flushClient client
            | None -> ()
        | None -> ()

let private isWm2Theme () =
    (Composit.Shell.Theme.currentUiTheme()).TabStyle = Composit.Shell.Theme.Wm2

let private sceneWindowSame a b =
    SceneWindow.id a = SceneWindow.id b

let private clampPointer (server: Server) x y =
    server.PointerX <- max 0.0 (min (float (server.ScreenWidth - 1)) x)
    server.PointerY <- max 0.0 (min (float (server.ScreenHeight - 1)) y)

let private warpPointer (server: Server) x y =
    clampPointer server x y
    match server.WsServer with
    | Some ws -> ws.SendPointerWarp(int server.PointerX, int server.PointerY)
    | None -> ()

let private sceneWindowGeometry (sw: SceneWindow) =
    match sceneWindowNode None sw with
    | Some node ->
        match node.Theme, node.Decoration with
        | Some theme, Some geom -> Some (theme, geom)
        | _ -> None
    | None -> None

let private dispatchAppWindowClick (window: AppWindow) originX originY px py =
    let localX = float (px - originX)
    let localY = float (py - originY)
    let widget = window.Builder()
    let bounds : Composit.Ui.Widget.Rect = { X = 0.0; Y = 0.0; Width = float window.Width; Height = float window.Height }
    let layoutNode = Composit.Ui.Layout.layout widget bounds
    let onClick, _ = Composit.Ui.Layout.hitTest layoutNode localX localY
    match onClick with
    | Some handler ->
        handler()
        window.NeedsRedraw <- true
        true
    | None -> false

let private dispatchDecoratedAppWindowClick (window: AppWindow) px py =
    match sceneWindowNode None (BuiltinWindow window) with
    | Some node -> dispatchAppWindowClick window node.ClientBounds.X node.ClientBounds.Y px py
    | None -> false

/// Hit-test and dispatch a press against the always-on-top panel and its popups
/// (launcher, notification center), which sit above the scene stack. Returns true
/// if the press landed on the panel or an open popup, so the caller skips normal
/// scene hit-testing (otherwise wm2 would open its root menu on a "miss"). A press
/// outside everything closes any open popups but is NOT consumed. Shared by the
/// local/hardware (PointerButton) and remote/streaming (MouseButton) input paths.
let private tryHandlePanelClick (server: Server) (px: int) (py: int) (pressed: bool) : bool =
    let inBounds (w: AppWindow) = px >= w.X && px < w.X + w.Width && py >= w.Y && py < w.Y + w.Height
    let launcherHit = match server.LauncherWindow with Some lw when lw.Height > 0 -> inBounds lw | _ -> false
    let notifHit = match server.NotifWindow with Some nw when nw.Height > 0 -> inBounds nw | _ -> false
    let quickHit = match server.QuickWindow with Some qw when qw.Height > 0 -> inBounds qw | _ -> false
    let panelHit = match server.PanelWindow with Some p -> inBounds p | None -> false
    let popupHit = launcherHit || notifHit || quickHit
    if launcherHit && pressed then
        match server.LauncherWindow with Some lw -> dispatchAppWindowClick lw lw.X lw.Y px py |> ignore | None -> ()
    if notifHit && pressed then
        match server.NotifWindow with Some nw -> dispatchAppWindowClick nw nw.X nw.Y px py |> ignore | None -> ()
    if quickHit && pressed then
        match server.QuickWindow with Some qw -> dispatchAppWindowClick qw qw.X qw.Y px py |> ignore | None -> ()
    if panelHit && pressed && not popupHit then
        match server.PanelWindow with
        | Some panel ->
            if dispatchAppWindowClick panel panel.X panel.Y px py then
                // A panel button may have opened/closed a popup; force a redraw.
                match server.LauncherWindow with Some lw -> lw.NeedsRedraw <- true | None -> ()
                match server.NotifWindow with Some nw -> nw.NeedsRedraw <- true | None -> ()
                match server.QuickWindow with Some qw -> qw.NeedsRedraw <- true | None -> ()
        | None -> ()
    if pressed && not panelHit && not popupHit then
        Composit.Shell.Apps.DesktopPanel.closeLauncher()
        Composit.Shell.Apps.DesktopPanel.closeNotif()
        Composit.Shell.Apps.DesktopPanel.closeQuick()
    panelHit || popupHit

let private wm2WarpToWindow (server: Server) (sw: SceneWindow) =
    match sceneWindowGeometry sw with
    | Some (theme, geom) when theme.TabStyle = Composit.Shell.Theme.Wm2 ->
        let x = float (geom.OuterX + max 1 (theme.TitleBarHeight / 2))
        let y = float (geom.OuterY + theme.TitleBarHeight + 8)
        warpPointer server x y
    | Some (_, geom) ->
        warpPointer server (float (geom.TitleBarX + 8)) (float (geom.TitleBarY + 8))
    | None ->
        match sw with
        | WaylandWindow tl -> warpPointer server (float (tl.X + 8)) (float (tl.Y + 8))
        | BuiltinWindow w -> warpPointer server (float (w.X + 8)) (float (w.Y + 8))

let private wm2ActivateAndWarp (server: Server) (sw: SceneWindow) =
    match sw with
    | BuiltinWindow w -> w.Visible <- true; w.NeedsRedraw <- true
    | WaylandWindow tl -> tl.XdgSurface.Surface.Mapped <- true
    if not (server.SceneStack |> List.exists (sceneWindowSame sw)) then
        server.SceneStack <- sw :: server.SceneStack
    setFocus server (Some sw)
    raiseSceneWindow server sw
    wm2WarpToWindow server sw

let private wm2Circulate (server: Server) (activeFirst: bool) =
    let visible =
        server.SceneStack
        |> List.filter SceneWindow.isVisible
        |> List.rev
    match visible with
    | [] -> ()
    | _ ->
        let target =
            if activeFirst then
                match server.FocusedWindow with
                | Some focused when visible |> List.exists (sceneWindowSame focused) -> focused
                | _ -> visible.Head
            else
                let focusedIndex =
                    server.FocusedWindow
                    |> Option.bind (fun focused -> visible |> List.tryFindIndex (sceneWindowSame focused))
                match focusedIndex with
                | Some i -> visible.[(i + 1) % visible.Length]
                | None -> visible.Head
        wm2ActivateAndWarp server target

let private addHiddenWindow (server: Server) (sw: SceneWindow) =
    if not (server.HiddenWindows |> List.exists (sceneWindowSame sw)) then
        server.HiddenWindows <- server.HiddenWindows @ [ sw ]

let private hideSceneWindow (server: Server) (sw: SceneWindow) =
    requestFrame server
    addHiddenWindow server sw
    match sw with
    | WaylandWindow tl -> tl.XdgSurface.Surface.Mapped <- false
    | BuiltinWindow w -> w.Visible <- false; w.NeedsRedraw <- true
    server.SceneStack <- server.SceneStack |> List.filter (fun existing -> not (sceneWindowSame existing sw))
    match server.FocusedWindow with
    | Some focused when sceneWindowSame focused sw ->
        setFocus server None
        server.SceneStack |> List.tryFind SceneWindow.isVisible |> setFocus server
    | _ -> ()

let private restoreHiddenWindow (server: Server) id =
    requestFrame server
    match server.HiddenWindows |> List.tryFind (fun sw -> SceneWindow.id sw = id) with
    | None -> ()
    | Some sw ->
        server.HiddenWindows <- server.HiddenWindows |> List.filter (fun existing -> SceneWindow.id existing <> id)
        wm2ActivateAndWarp server sw

// Launch a client app through the DesktopPorts seam. The default port is the
// docker-exec launcher (see Composit.Desktop.Ports); the Session layer can
// override Ports.current to redirect spawning (e.g. a real app launcher).
let private launchAppCommand (cmd: string) =
    Composit.Desktop.Ports.current.SpawnClient cmd

let private wm2OpenRootMenu (server: Server) x y =
    let hiddenItems =
        server.HiddenWindows
        |> List.map (fun sw -> { Label = SceneWindow.title sw; Action = Wm2MenuRestoreWindow (SceneWindow.id sw); AlignRight = false })
    let allowExit = x > server.ScreenWidth - 4 && y > server.ScreenHeight - 4
    let items =
        [ yield { Label = "New"; Action = Wm2MenuNew; AlignRight = false }
          yield! hiddenItems
          if allowExit then yield { Label = "[Exit wm2]"; Action = Wm2MenuExit; AlignRight = true } ]
    let font = getMenuFont()
    let fontSize = 14.0
    let maxLabelWidth =
        items
        |> List.map (fun item -> Text.measureWidth font fontSize item.Label |> Math.Ceiling |> int)
        |> List.fold max 10
    let entryHeight = max 16 (int (Math.Ceiling(Text.winLineHeight font fontSize)) + 4)
    let width = maxLabelWidth + 32
    let height = entryHeight * items.Length + 13
    let maxX = server.ScreenWidth - 1
    let maxY = server.ScreenHeight - 1
    let mutable pointerX = x
    let mutable pointerY = y
    let rawX = x - width / 2
    let rawY = y - 2
    let menuX =
        if rawX < 0 then
            pointerX <- x - rawX
            0
        elif rawX + width >= maxX then
            let delta = rawX + width - maxX
            pointerX <- x - delta
            maxX - width
        else
            rawX
    let menuY =
        if rawY < 0 then
            pointerY <- y - rawY
            0
        elif rawY + height >= maxY then
            let delta = rawY + height - maxY
            pointerY <- y - delta
            maxY - height
        else
            rawY
    if pointerX <> x || pointerY <> y then
        warpPointer server (float pointerX) (float pointerY)
    server.Wm2Menu <- Some { X = menuX; Y = menuY; Width = width; EntryHeight = entryHeight; Items = items }

let private wm2RunMenuAction (server: Server) action =
    match action with
    | Wm2MenuNew ->
        let cmd = Environment.GetEnvironmentVariable("COMPOSIT_WM2_NEW_COMMAND")
        launchAppCommand (if String.IsNullOrWhiteSpace cmd then "foot" else cmd)
    | Wm2MenuRestoreWindow id ->
        restoreHiddenWindow server id
    | Wm2MenuExit ->
        server.Running <- false

let private wm2HandleOpenMenuButton (server: Server) evdevButton pressed =
    match server.Wm2Menu with
    | None -> false
    | Some menu ->
        if evdevButton = 0x110u && not pressed then
            match wm2MenuSelectedIndex menu (int server.PointerX) (int server.PointerY) with
            | Some index when index >= 0 && index < menu.Items.Length ->
                wm2RunMenuAction server menu.Items.[index].Action
            | _ -> ()
            server.Wm2Menu <- None
            true
        else
            if pressed && evdevButton <> 0x110u then
                server.Wm2Menu <- None
            true

let private wm2HandleRightButton (server: Server) pressed =
    if isWm2Theme() && pressed then
        let activeFirst =
            match hitTestScene server server.PointerX server.PointerY with
            | NoSceneHit -> true
            | _ -> false
        wm2Circulate server activeFirst
        true
    else
        false

let private wm2DestroyWindowDelayMs = 1500L
let private wm2ButtonGiveUpMs = 5000L
let private wm2DeleteCursorShape = 8uy

let private currentTimeMs () =
    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()

let private wm2PointerInsideButton (server: Server) (sw: SceneWindow) =
    match sceneWindowGeometry sw with
    | Some (theme, geom) when theme.TabStyle = Composit.Shell.Theme.Wm2 ->
        WindowDecorations.ButtonRect.contains geom.MinimizeButtonRect (float32 server.PointerX) (float32 server.PointerY)
    | _ -> false

let private updateWm2ButtonGrab (server: Server) =
    match server.Grab with
    | Wm2ButtonGrab(sw, startMs, deleteArmed) ->
        let elapsed = currentTimeMs() - startMs
        let armed = elapsed > wm2DestroyWindowDelayMs && elapsed <= wm2ButtonGiveUpMs && wm2PointerInsideButton server sw
        if armed <> deleteArmed then
            server.Grab <- Wm2ButtonGrab(sw, startMs, armed)
        server.Wm2CursorOverride <- if armed then Some wm2DeleteCursorShape else None
    | _ ->
        if server.Wm2CursorOverride.IsSome then
            server.Wm2CursorOverride <- None

let private requestCloseSceneWindow (server: Server) (sw: SceneWindow) =
    server.HiddenWindows <- server.HiddenWindows |> List.filter (fun existing -> not (sceneWindowSame existing sw))
    match sw with
    | WaylandWindow toplevel ->
        match findClientForSurface server.CompositorState.Clients toplevel.XdgSurface.Surface with
        | Some client ->
            sendToplevelClose client toplevel
            if client.SendOffset > 0 then
                flushClient client
        | None -> ()
    | BuiltinWindow _ ->
        hideSceneWindow server sw

let private startWm2ButtonGrab (server: Server) (sw: SceneWindow) =
    server.Wm2CursorOverride <- None
    server.Grab <- Wm2ButtonGrab(sw, currentTimeMs(), false)

let private finishWm2ButtonGrab (server: Server) =
    match server.Grab with
    | Wm2ButtonGrab(sw, startMs, deleteArmed) ->
        updateWm2ButtonGrab server
        let elapsed = currentTimeMs() - startMs
        let inside = wm2PointerInsideButton server sw
        let shouldDelete = deleteArmed || (elapsed > wm2DestroyWindowDelayMs && elapsed <= wm2ButtonGiveUpMs && inside)
        server.Wm2CursorOverride <- None
        server.Grab <- NoGrab
        if inside && elapsed <= wm2ButtonGiveUpMs then
            if shouldDelete then requestCloseSceneWindow server sw
            else hideSceneWindow server sw
        true
    | _ -> false

let private wm2HandleButtonGrabButton (server: Server) evdevButton pressed =
    match server.Grab with
    | Wm2ButtonGrab _ ->
        if evdevButton = 0x110u && not pressed then
            finishWm2ButtonGrab server
        else
            true
    | _ -> false

let private resizeEdgeFlags edge =
    match edge with
    | WindowDecorations.Top -> 1u
    | WindowDecorations.Bottom -> 2u
    | WindowDecorations.Left -> 4u
    | WindowDecorations.Right -> 8u
    | WindowDecorations.TopLeft -> 5u
    | WindowDecorations.TopRight -> 9u
    | WindowDecorations.BottomLeft -> 6u
    | WindowDecorations.BottomRight -> 10u

/// Next time the CPU dumb-buffer DRM path may mode-set (Unix ms). setModeSync is
/// blocking and has no completion event, so it is paced by hand.
let mutable private dumbModesetNextMs = 0L

/// True while the display is busy and a repaint would be wasted: a DRM page flip
/// is in flight, or we are inside the dumb-buffer/flip-fallback pacing window.
let presentBusy (server: Server) (nowMs: int64) =
    (nowMs < dumbModesetNextMs)
    || (match server.DrmBackend with
        // Paused = logind took the card away for another VT. Nothing may be drawn
        // or flipped until ResumeDevice; the resume wakes the loop and asks for a
        // frame, so "busy" here parks the compositor without spinning.
        | Some drm -> drm.Paused || (drm.Outputs |> Seq.exists (fun o -> DrmBackend.flipPending o nowMs))
        | None -> false)

/// True when the busy state will end on a wall-clock deadline rather than on a DRM
/// fd event (dumb-buffer modeset pacing, page-flip fallback), so the loop must poll
/// instead of sleeping until an fd wakes it.
let presentBusyTimed (server: Server) (nowMs: int64) =
    (nowMs < dumbModesetNextMs)
    || (match server.DrmBackend with
        | Some drm -> drm.Outputs |> Seq.exists (fun o -> o.WaitingForFlip && o.FlipFallbackUntilMs <> 0L)
        | None -> false)

/// Main render loop iteration
let renderFrame (server: Server) =
    server.FrameCount <- server.FrameCount + 1UL

    // NOTE: the wall-clock housekeeping that used to live here (clock/system-monitor
    // ticks, toast expiry, auto-lock, idle-notify, clipboard capture pumping) now
    // runs off event-loop timers registered in `main`, so it keeps ticking at a
    // fixed rate whether or not we composite - and an idle desktop composites
    // nothing at all.
    updateWm2ButtonGrab server

    // Sync scene stack with Wayland toplevel lifecycle
    syncSceneStack server

    // Check for surfaces that need focus
    updateFocus server
    // Honour any pending xdg-activation focus request
    consumePendingActivation server
    // Push foreign-toplevel (taskbar) handle updates to any manager clients
    ForeignToplevel.reconcile server.CompositorState |> List.iter flushClient
    // Deliver any virtual-keyboard input to the focused surface
    drainVirtualInput server
    // Send ext-session-lock `locked` once the lock surface is up
    SessionLock.reconcile server.CompositorState |> List.iter flushClient

    match server.DrmBackend with
    | Some drm when drm.Paused ->
        // Another VT owns the display: skip the DRM path entirely rather than
        // falling through to the headless one (presentBusy normally keeps us out of
        // renderFrame altogether while paused).
        ()
    | Some drm ->
        match drm.Egl, gpuBackend with
        | Some _, Some gpu ->
            // GLES-direct scanout: composite on the GPU into the FBO, copy to the
            // GBM surface, swap, and page-flip the resulting buffer. No CPU readback.
            let nowFlipMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            for output in drm.Outputs do
                if DrmBackend.flipPending output nowFlipMs then
                    // Scanout is busy - keep the request pending; the flip completion
                    // (or the fallback pacing window expiring) will bring us back.
                    requestFrame server
                else
                    // Renders the scene into the GL FBO (skipReadback=true); screencopy
                    // and CPU encoders pull pixels later via readbackIfNeeded.
                    renderToHeadless server true
                    // Blit FBO -> GBM window surface and eglSwapBuffers
                    gpu.Present() |> ignore
                    // Lock the new front buffer and mode-set/page-flip it
                    if not (DrmBackend.presentGlFrame drm output) && server.FrameCount % 600UL = 1UL then
                        printfn "[drm] presentGlFrame failed (frame %d)" server.FrameCount

                    let time = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
                    for (client, _, _) in server.Clients do
                        sendFrameCallbacks client server.CompositorState time
                        sendPresentationFeedback client server.CompositorState server.FrameCount
                        flushClient client
        | _ ->
            // CPU fallback: render to the dumb buffer and mode-set it.
            // setModeSync is blocking and gives no completion event, so pace it to
            // ~60Hz instead of mode-setting as fast as the loop can spin.
            let nowDumbMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            if nowDumbMs < dumbModesetNextMs then requestFrame server else
            dumbModesetNextMs <- nowDumbMs + int64 DrmBackend.flipFallbackIntervalMs
            for output in drm.Outputs do
                if output.DumbPtr <> 0n && output.DumbFb <> 0u then
                    if server.FrameCount = 1UL then
                        printfn "[drm-debug] Using dumb buffer: ptr=%x pitch=%d FB=%d" (int64 output.DumbPtr) output.DumbPitch output.DumbFb

                    compositeSurfacesRenderer server output.DumbPtr output.DumbPitch output.Mode.HDisplay output.Mode.VDisplay

                    // Set CRTC to display the dumb buffer
                    let ret = DrmBackend.DrmBackendImpl.setModeSync drm.DrmFd output.Crtc.Id output.DumbFb output.Connector.Id output.Mode
                    if server.FrameCount = 1UL then
                        printfn "[drm-debug] setModeSync (dumb) returned: %d" ret

                    let time = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
                    for (client, _, _) in server.Clients do
                        sendFrameCallbacks client server.CompositorState time
                        sendPresentationFeedback client server.CompositorState server.FrameCount
                        flushClient client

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
            sendPresentationFeedback client server.CompositorState server.FrameCount
            flushClient client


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
                    client.SendOffset <- 0

                // A handler may have written events to *other* clients (clipboard
                // and dnd forward wl_data_source events / fds to the source
                // client, which is not the one being dispatched). Flush them now,
                // before the per-frame sendFrameCallbacks resets their buffers.
                for other in server.CompositorState.Clients do
                    if not (obj.ReferenceEquals(other, client)) && other.SendOffset > 0 then
                        if other.FdsToSend.Count > 0 then
                            let sendFd = other.FdsToSend.Dequeue()
                            sendToClientWithFd other.Fd other.SendBuffer other.SendOffset sendFd
                        else
                            sendToClient other.Fd other.SendBuffer other.SendOffset
                        other.SendOffset <- 0

            off <- off + size
        true

/// Resolve the (client, surface, relX, relY) under the current pointer position,
/// used to route drag-and-drop enter/motion. Mirrors the normal pointer
/// hit-testing (popups first, then the scene stack).
let private dragTargetUnderPointer (server: Server) : (Client * WlSurface * int * int) option =
    let px = int server.PointerX
    let py = int server.PointerY
    let popupHit =
        server.CompositorState.Popups
        |> List.tryPick (fun popup ->
            let s = popup.XdgSurface.Surface
            if s.Mapped then
                let w, h =
                    match s.Current.Buffer with
                    | Some buf -> buf.Width, buf.Height
                    | None -> popup.Positioner.Width, popup.Positioner.Height
                if px >= popup.X && px < popup.X + w && py >= popup.Y && py < popup.Y + h then
                    Some (s, px - popup.X, py - popup.Y)
                else None
            else None)
    let surfaceHit =
        match popupHit with
        | Some hit -> Some hit
        | None ->
            match hitTestScene server server.PointerX server.PointerY with
            | SceneToplevelClientHit(toplevel, rx, ry) -> Some (toplevel.XdgSurface.Surface, rx, ry)
            | _ -> None
    match surfaceHit with
    | Some (surface, rx, ry) ->
        match findClientForSurface server.CompositorState.Clients surface with
        | Some client -> Some (client, surface, rx, ry)
        | None -> None
    | None -> None

/// Flush every client a drag-and-drop step wrote events to.
let private flushClients (clients: Client list) =
    for c in clients do flushClient c

/// Handle libinput events
let rec handleInputEvent (server: Server) (evt: InputEvent) =
    markInput server
    if server.CompositorState.SessionLock.IsSome then ()  // locked: withhold input from apps
    else
    match evt with
    // Builtin lock curtain: swallow pointer/touch so clicks can't reach the
    // desktop underneath. Keyboard still flows to dispatchKey (PIN / unlock).
    | (PointerMotion _ | PointerButton _ | PointerScroll _ | TouchDown _ | TouchUp _ | TouchMotion _ | TouchFrame)
        when Composit.Applets.LockScreen.Locked -> ()
    | DeviceAdded(name, hasKb, hasPtr) ->
        printfn "[input] Device added: %s (keyboard=%b, pointer=%b)" name hasKb hasPtr

    | DeviceRemoved name ->
        printfn "[input] Device removed: %s" name

    | KeyboardKey evt ->
        dispatchKey server evt.TimeMs evt.Keycode (evt.State = KeyState.Pressed)

    | PointerMotionAbsolute evt ->
        // Absolute pointer (tablet/touchscreen/VM SPICE tablet): convert to a
        // delta from the current cursor and reuse the full relative-motion path
        // (grab, menu, refocus, client motion). The clamp leaves PointerX/Y at
        // the absolute target.
        let dx = evt.X - server.PointerX
        let dy = evt.Y - server.PointerY
        handleInputEvent server (PointerMotion { TimeMs = evt.TimeMs; Dx = dx; Dy = dy })

    | PointerMotion evt when DataExchange.isDragGrabbing server.CompositorState ->
        // During a drag the source holds an implicit pointer grab: move the
        // pointer and route enter/leave/motion to the data device, not surfaces.
        let isLocked = server.CompositorState.ActiveLockedPointer.IsSome
        if not isLocked then
            server.PointerX <- max 0.0 (min (float (server.ScreenWidth - 1)) (server.PointerX + evt.Dx))
            server.PointerY <- max 0.0 (min (float (server.ScreenHeight - 1)) (server.PointerY + evt.Dy))
        DataExchange.dragMotion server.CompositorState (dragTargetUnderPointer server) evt.TimeMs |> flushClients

    | PointerMotion evt when server.CompositorState.PointerGrab.IsSome
                             && (match server.Grab with NoGrab -> true | _ -> false) ->
        // Implicit pointer grab (button held, no move/resize grab, not yet a DnD):
        // lock motion to the grabbed surface. Do NOT send enter/leave — a client
        // that receives leave treats it as a button release, which cancels the
        // drag-threshold tracking that makes it call start_drag.
        let isLocked = server.CompositorState.ActiveLockedPointer.IsSome
        if not isLocked then
            server.PointerX <- max 0.0 (min (float (server.ScreenWidth - 1)) (server.PointerX + evt.Dx))
            server.PointerY <- max 0.0 (min (float (server.ScreenHeight - 1)) (server.PointerY + evt.Dy))
        match server.CompositorState.PointerGrab with
        | Some (surface, ox, oy) ->
            match findClientForSurface server.CompositorState.Clients surface with
            | Some client ->
                sendPointerMotion client evt.TimeMs (int server.PointerX - ox) (int server.PointerY - oy)
                sendPointerFrame client
                flushClient client
            | None -> ()
        | None -> ()

    | PointerMotion evt when server.Wm2Menu.IsSome ->
        let isLocked = server.CompositorState.ActiveLockedPointer.IsSome
        if not isLocked then
            server.PointerX <- max 0.0 (min (float (server.ScreenWidth - 1)) (server.PointerX + evt.Dx))
            server.PointerY <- max 0.0 (min (float (server.ScreenHeight - 1)) (server.PointerY + evt.Dy))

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
            match findClientForSurface server.CompositorState.Clients toplevel.XdgSurface.Surface with
            | Some client ->
                let serial = CompositorState.nextSerial server.CompositorState
                toplevel.XdgSurface.ConfigureSerial <- serial
                let statesArray = toplevel.States |> Set.toArray
                let mutable off = 0
                off <- Events.xdgToplevelConfigure client.SendBuffer off toplevel.Id newW newH statesArray
                off <- Events.xdgSurfaceConfigure client.SendBuffer off toplevel.XdgSurface.Id serial
                client.SendOffset <- off
                flushClient client
            | None -> ()
        | AppWindowMoveGrab(appWin, startX, startY, origX, origY) ->
            appWin.X <- origX + int (server.PointerX - startX)
            appWin.Y <- origY + int (server.PointerY - startY)
        | AppWindowResizeGrab(appWin, startX, startY, origW, origH, edges) ->
            let dx = int (server.PointerX - startX)
            let dy = int (server.PointerY - startY)
            if edges &&& 8u <> 0u then appWin.Width <- max 80 (origW + dx)
            if edges &&& 2u <> 0u then appWin.Height <- max 60 (origH + dy)
            appWin.NeedsRedraw <- true
        | Wm2ButtonGrab _ ->
            updateWm2ButtonGrab server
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
                    flushClient client

        // If locked, don't send regular motion events
        if isLocked then ()
        else
            let px = int server.PointerX
            let py = int server.PointerY

            // Focus-follows-mouse — wm2 specifically depends on this for its
            // hover-fill effect, but we enable it whenever the default UI
            // theme is wm2 (other themes don't expect FFM semantics).
            let ffmActive =
                (Composit.Shell.Theme.currentUiTheme()).TabStyle = Composit.Shell.Theme.Wm2
                && (match server.Grab with NoGrab -> true | _ -> false)
            if ffmActive then
                let sceneHit = hitTestScene server server.PointerX server.PointerY
                let hovered = sceneWindowFromHit sceneHit
                let sameAsFocus =
                    match hovered, server.FocusedWindow with
                    | Some a, Some b -> SceneWindow.id a = SceneWindow.id b
                    | None, None -> true
                    | _ -> false
                if not sameAsFocus then setFocus server hovered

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
                    let hitResult = hitTestScene server server.PointerX server.PointerY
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
                    match findClientForSurface server.CompositorState.Clients oldSurface with
                    | Some oldClient ->
                        sendPointerLeave oldClient server.CompositorState oldSurface
                        sendPointerFrame oldClient
                        flushClient oldClient
                    | None -> ()
                | None -> ()

                // Send enter event to new surface
                match surfaceUnderCursor with
                | Some newSurface ->
                    match findClientForSurface server.CompositorState.Clients newSurface with
                    | Some newClient ->
                        sendPointerEnter newClient server.CompositorState newSurface relX relY
                        sendPointerFrame newClient
                        flushClient newClient
                    | None -> ()
                | None -> ()

                // Update pointer focus
                server.CompositorState.PointerFocusedSurface <- surfaceUnderCursor

            // Send motion event to current surface
            match surfaceUnderCursor with
            | Some surface ->
                match findClientForSurface server.CompositorState.Clients surface with
                | Some client ->
                    sendPointerMotion client evt.TimeMs relX relY
                    sendPointerFrame client
                    flushClient client
                | None -> ()
            | None -> ()

    | PointerButton evt when DataExchange.isDragGrabbing server.CompositorState
                             && evt.State <> ButtonState.Pressed
                             && evt.Button = 0x110u ->
        // Left button released during a drag → perform the drop, end the grab.
        DataExchange.dragDrop server.CompositorState evt.TimeMs |> flushClients
        server.CompositorState.PointerButtonCount <- 0
        server.CompositorState.PointerGrab <- None

    | PointerButton evt when wm2HandleButtonGrabButton server evt.Button (evt.State = ButtonState.Pressed) ->
        ()

    | PointerButton evt when wm2HandleOpenMenuButton server evt.Button (evt.State = ButtonState.Pressed) ->
        ()

    | PointerButton evt when evt.Button = 0x111u && isWm2Theme() ->
        wm2HandleRightButton server (evt.State = ButtonState.Pressed) |> ignore

    | PointerButton evt ->
        let pressed = (evt.State = ButtonState.Pressed)
        printfn "[input] Button %d %s at (%.0f, %.0f)" evt.Button (if pressed then "pressed" else "released") server.PointerX server.PointerY

        // Track implicit-grab button count; release the grab when no buttons remain.
        if pressed then
            server.CompositorState.PointerButtonCount <- server.CompositorState.PointerButtonCount + 1
        else
            server.CompositorState.PointerButtonCount <- max 0 (server.CompositorState.PointerButtonCount - 1)
            if server.CompositorState.PointerButtonCount = 0 then
                server.CompositorState.PointerGrab <- None

        // Release grab on button release (left button = 0x110 = BTN_LEFT)
        if not pressed && evt.Button = 0x110u then
            match server.Grab with
            | MoveGrab(toplevel, _, _, _, _) ->
                printfn "[grab] Ended move grab for toplevel %d" toplevel.Id
                server.Grab <- NoGrab
                // Aero-style edge snap: dropped against a screen edge tiles there.
                let m = 8.0
                if server.PointerX <= m then snapToplevel server toplevel "left"
                elif server.PointerX >= float server.ScreenWidth - m then snapToplevel server toplevel "right"
                elif server.PointerY <= float 36 + m then snapToplevel server toplevel "max"
            | ResizeGrab(toplevel, _, _, _, _, _) ->
                printfn "[grab] Ended resize grab for toplevel %d" toplevel.Id
                server.Grab <- NoGrab
            | AppWindowMoveGrab _ ->
                server.Grab <- NoGrab
            | AppWindowResizeGrab _ ->
                server.Grab <- NoGrab
            | Wm2ButtonGrab _ ->
                ()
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
            let relX = px - popup.X
            let relY = py - popup.Y
            if pressed && server.CompositorState.PointerGrab.IsNone then
                server.CompositorState.PointerGrab <- Some (surface, px - relX, py - relY)
            ensurePointerFocus server.CompositorState surface relX relY
            match findClientForSurface server.CompositorState.Clients surface with
            | Some client ->
                sendPointerButton client server.CompositorState evt.TimeMs evt.Button pressed
                sendPointerFrame client
                flushClient client
            | None -> ()
        | None ->

        // Click outside all popups — dismiss them
        if pressed && not server.CompositorState.Popups.IsEmpty then
            for popup in server.CompositorState.Popups do
                match findClientForSurface server.CompositorState.Clients popup.XdgSurface.Surface with
                | Some client ->
                    client.SendOffset <- Events.xdgPopupDone client.SendBuffer client.SendOffset popup.Id
                    flushClient client
                | None -> ()

        // The panel and its popups (launcher / notification center) sit above the
        // scene stack and aren't in the scene hit-test; handle them first.
        if tryHandlePanelClick server px py pressed then () else

        // Hit test unified scene stack
        let sceneHit = hitTestScene server server.PointerX server.PointerY

        match sceneHit with
        | SceneToplevelClientHit(toplevel, relX, relY) ->
            let surface = toplevel.XdgSurface.Surface
            let sw = WaylandWindow toplevel

            if pressed && not (isWm2Theme()) then
                setFocus server (Some sw)
                raiseSceneWindow server sw

            // Establish the implicit pointer grab on the first button-down so that
            // subsequent motion stays locked to this surface (see PointerGrab).
            if pressed && server.CompositorState.PointerGrab.IsNone then
                server.CompositorState.PointerGrab <- Some (surface, px - relX, py - relY)

            // Send button event to client
            ensurePointerFocus server.CompositorState surface relX relY
            match findClientForSurface server.CompositorState.Clients surface with
            | Some client ->
                sendPointerButton client server.CompositorState evt.TimeMs evt.Button pressed
                sendPointerFrame client
                flushClient client
            | None -> ()

        | SceneBuiltinClientHit appWin ->
            if pressed then
                let sw = BuiltinWindow appWin
                if not (isWm2Theme()) then
                    setFocus server (Some sw)
                    raiseSceneWindow server sw
                dispatchDecoratedAppWindowClick appWin px py |> ignore

        | SceneDecorationHit(sw, decorationHit) ->
            if pressed then
                setFocus server (Some sw)
                raiseSceneWindow server sw

                match decorationHit with
                | WindowDecorations.CloseButton ->
                    match sw with
                    | WaylandWindow toplevel ->
                        printfn "[decoration] Close button clicked for '%s'" toplevel.Title
                        match findClientForSurface server.CompositorState.Clients toplevel.XdgSurface.Surface with
                        | Some client ->
                            sendToplevelClose client toplevel
                            if client.SendOffset > 0 then
                                flushClient client
                        | None -> ()
                    | BuiltinWindow _ -> ()

                | WindowDecorations.MaximizeButton ->
                    match sw with
                    | WaylandWindow toplevel ->
                        printfn "[decoration] Maximize button clicked for '%s'" toplevel.Title
                        if toplevel.States.Contains(XdgToplevelState.Maximized) then
                            // Restore to the remembered pre-maximize frame (or just drop the state).
                            match server.WindowTileMemory.TryGetValue toplevel.Uid with
                            | true, (rx, ry, rw, rh) ->
                                server.WindowTileMemory.Remove toplevel.Uid |> ignore
                                configureToplevelGeometry server toplevel rx ry rw rh false
                            | _ ->
                                configureToplevelGeometry server toplevel toplevel.X toplevel.Y toplevel.Width toplevel.Height false
                        else
                            let top = if server.PanelWindow.IsSome then 36 else 0
                            if not (server.WindowTileMemory.ContainsKey toplevel.Uid) then
                                server.WindowTileMemory.[toplevel.Uid] <- (toplevel.X, toplevel.Y, toplevel.Width, toplevel.Height)
                            configureToplevelGeometry server toplevel 0 top server.ScreenWidth (server.ScreenHeight - top) true
                    | BuiltinWindow _ -> ()

                | WindowDecorations.MinimizeButton ->
                    printfn "[decoration] Hide button clicked for '%s'" (SceneWindow.title sw)
                    if isWm2Theme() && evt.Button = 0x110u then
                        startWm2ButtonGrab server sw
                    else
                        hideSceneWindow server sw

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
                            let edges = resizeEdgeFlags edge
                            server.Grab <- ResizeGrab(toplevel, server.PointerX, server.PointerY, toplevel.Width, toplevel.Height, edges)
                            printfn "[grab] Started resize grab for '%s' via border (edges=%d)" toplevel.Title edges
                    | BuiltinWindow appWin ->
                        if evt.Button = 0x110u then
                            let edges = resizeEdgeFlags edge
                            server.Grab <- AppWindowResizeGrab(appWin, server.PointerX, server.PointerY, appWin.Width, appWin.Height, edges)

                | WindowDecorations.NoHit -> ()

        | NoSceneHit ->
            if pressed && isWm2Theme() && evt.Button = 0x110u then
                wm2OpenRootMenu server px py

    | PointerScroll evt ->
        // Find surface under cursor for scroll events
        match server.CompositorState.PointerFocusedSurface with
        | Some surface ->
            match findClientForSurface server.CompositorState.Clients surface with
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
                flushClient client
            | None -> ()
        | None -> ()

    | TouchDown evt ->
        printfn "[input] Touch down slot=%d at (%.0f, %.0f)" evt.Slot evt.X evt.Y

        // Scale coordinates to screen dimensions
        let x = int (evt.X * float server.ScreenWidth / 1920.0)
        let y = int (evt.Y * float server.ScreenHeight / 1080.0)

        // Find window under touch point
        let sceneHit = hitTestScene server (float x) (float y)
        match sceneHit with
        | SceneToplevelClientHit(toplevel, relX, relY) ->
            let surface = toplevel.XdgSurface.Surface
            match findClientForSurface server.CompositorState.Clients surface with
            | Some client ->
                sendTouchDown client server.CompositorState surface evt.TimeMs evt.Slot relX relY
                sendTouchFrame client
                flushClient client
            | None -> ()
        | _ -> ()

    | TouchUp evt ->
        printfn "[input] Touch up slot=%d" evt.Slot

        // Send touch up to focused surface
        match server.CompositorState.FocusedSurface with
        | Some surface ->
            match findClientForSurface server.CompositorState.Clients surface with
            | Some client ->
                sendTouchUp client server.CompositorState evt.TimeMs evt.Slot
                sendTouchFrame client
                flushClient client
            | None -> ()
        | None -> ()

    | TouchMotion evt ->
        // Scale coordinates
        let x = int (evt.X * float server.ScreenWidth / 1920.0)
        let y = int (evt.Y * float server.ScreenHeight / 1080.0)

        // Find window and send motion
        let sceneHit = hitTestScene server (float x) (float y)
        match sceneHit with
        | SceneToplevelClientHit(toplevel, relX, relY) ->
            let surface = toplevel.XdgSurface.Surface
            match findClientForSurface server.CompositorState.Clients surface with
            | Some client ->
                sendTouchMotion client evt.TimeMs evt.Slot relX relY
                sendTouchFrame client
                flushClient client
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
            flushClient client

/// Process remote input messages from web or native remote desktop clients.
/// Dispose the current encoder and recreate it at (w, h) — same backend type —
/// then re-wire WebRTC bitrate/keyframe control to the new instance. Best-effort.
let private recreateEncoder (server: Server) (w: int) (h: int) =
    let kind = server.Encoder
    (match kind with
     | Some (GpuNvenc p) -> (try Composit.NvencEncoder.destroyGpuPipeline p with _ -> ())
     | Some (IntelVaapi e) -> (try (e :> System.IDisposable).Dispose() with _ -> ())
     | Some (CpuFfmpeg e) -> (try (e :> System.IDisposable).Dispose() with _ -> ())
     | Some (GlNvenc _) | None -> ())   // GlNvenc reads the GL FBO texture; recreate below
    let newEnc =
        match kind with
        | Some (GlNvenc _) ->
            (match gpuBackend with
             | Some gpu -> (try Some (GlNvenc(Composit.NvencEncoder.createGlNvencPipeline w h 10_000_000 (gpu.GetFlippedTexture()))) with ex -> printfn "[resize] GL-NVENC recreate failed: %s" ex.Message; None)
             | None -> None)
        | Some (GpuNvenc _) -> (try Some (GpuNvenc(Composit.NvencEncoder.createGpuPipeline w h 10_000_000)) with _ -> None)
        | Some (IntelVaapi _) -> Composit.VaapiEncoder.tryCreate w h 10_000_000L |> Option.map IntelVaapi
        | Some (CpuFfmpeg _) -> (try Some (CpuFfmpeg(new Composit.Encoder.VideoEncoder(w, h, 10_000_000L, false))) with _ -> None)
        | None -> None
    server.Encoder <- newEnc
    match server.WebRtcSender, newEnc with
    | Some sender, Some enc ->
        let setBitrate, reqKeyframe =
            match enc with
            | GlNvenc p -> (fun bps -> p.Encoder.SetBitrate bps), (fun () -> p.Encoder.RequestKeyframe())
            | GpuNvenc p -> (fun bps -> p.Encoder.SetBitrate bps), (fun () -> p.Encoder.RequestKeyframe())
            | IntelVaapi e -> (fun bps -> e.SetBitrate bps), (fun () -> e.RequestKeyframe())
            | CpuFfmpeg e -> (fun (_: int) -> ()), (fun () -> e.RequestKeyframe())
        sender.SetBitrate <- setBitrate
        sender.RequestKeyframe <- reqKeyframe
    | _ -> ()

/// Resize the virtual output to (w, h): render target, GL backend, encoder, and
/// re-emit the advertised wl_output mode so clients relayout. Drives "dynamic
/// resolution" (client picks its viewport size).
let resizeOutput (server: Server) (newW: int) (newH: int) =
    let w = max 320 (min 7680 (newW &&& ~~~1))   // clamp + even dims (encoders prefer it)
    let h = max 240 (min 4320 (newH &&& ~~~1))
    if w <> server.ScreenWidth || h <> server.ScreenHeight then
        printfn "[resize] output %dx%d -> %dx%d" server.ScreenWidth server.ScreenHeight w h
        server.ScreenWidth <- w
        server.ScreenHeight <- h
        server.CompositorState.ScreenWidth <- w
        server.CompositorState.ScreenHeight <- h
        server.HeadlessFramebuffer <- Some(Array.zeroCreate<byte> (w * h * 4))
        (match gpuBackend with
         | Some _ -> gpuBackend <- None; tryInitGpuBackend w h |> ignore   // recreate the GL pbuffer
         | None -> ())
        recreateEncoder server w h
        // Re-emit wl_output.mode to every client's wl_output so apps relayout.
        for (client, _, _) in server.Clients do
            let outputs =
                client.Objects |> Map.toSeq
                |> Seq.choose (fun (id, o) -> match o with OutputObj _ -> Some id | _ -> None) |> Seq.toList
            if not outputs.IsEmpty then
                let mutable off = client.SendOffset
                for oid in outputs do
                    off <- Seat.OutputEvents.mode client.SendBuffer off oid 3u w h 60000
                    off <- Seat.OutputEvents.donev client.SendBuffer off oid
                client.SendOffset <- off
                flushClient client
        // Panel spans the new width.
        match server.PanelWindow with Some p -> p.Width <- w; p.NeedsRedraw <- true | None -> ()

let processRemoteInput (server: Server) (messages: Composit.Streaming.InputMessage list) =
    if messages.IsEmpty then ()
    elif server.CompositorState.SessionLock.IsSome then markInput server  // locked: withhold remote input
    else
        markInput server
        for msg in messages do
            let time = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
            match msg with
            // Builtin lock curtain: swallow every remote message except keystrokes
            // (which flow to dispatchKey so the PIN/unlock can be entered).
            | m when Composit.Applets.LockScreen.Locked
                     && (match m with Composit.Streaming.KeyDown _ | Composit.Streaming.KeyUp _ -> false | _ -> true) -> ()
            | Composit.Streaming.SetClipboard text ->
                // browser→desktop: make browser-copied text the Wayland selection
                DataExchange.setExternalClipboard server.CompositorState text
            | Composit.Streaming.SetResolution(w, h) ->
                // dynamic resolution: the client's viewport drives the output size
                resizeOutput server w h
            | Composit.Streaming.FileBegin(id, name, size) -> Composit.FileDrop.fileBegin id name size
            | Composit.Streaming.FileChunk(id, bytes) -> Composit.FileDrop.fileChunk id bytes
            | Composit.Streaming.FileEnd id -> Composit.FileDrop.fileEnd id
            | Composit.Streaming.MouseMove(x, y) when DataExchange.isDragGrabbing server.CompositorState ->
                // Drag in progress: move the pointer and route to the data device.
                server.PointerX <- max 0.0 (min (float (server.ScreenWidth - 1)) (float x))
                server.PointerY <- max 0.0 (min (float (server.ScreenHeight - 1)) (float y))
                DataExchange.dragMotion server.CompositorState (dragTargetUnderPointer server) time |> flushClients

            | Composit.Streaming.MouseButton(button, pressed) when DataExchange.isDragGrabbing server.CompositorState
                                                                   && not pressed
                                                                   && uint32 (0x10F + button) = 0x110u ->
                // Left button released during a drag → perform the drop.
                DataExchange.dragDrop server.CompositorState time |> flushClients

            | Composit.Streaming.MouseMove(x, y) when server.Wm2Menu.IsSome ->
                server.PointerX <- max 0.0 (min (float (server.ScreenWidth - 1)) (float x))
                server.PointerY <- max 0.0 (min (float (server.ScreenHeight - 1)) (float y))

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
                    match findClientForSurface server.CompositorState.Clients toplevel.XdgSurface.Surface with
                    | Some client ->
                        let serial = CompositorState.nextSerial server.CompositorState
                        toplevel.XdgSurface.ConfigureSerial <- serial
                        let statesArray = toplevel.States |> Set.toArray
                        let mutable off = 0
                        off <- Events.xdgToplevelConfigure client.SendBuffer off toplevel.Id newW newH statesArray
                        off <- Events.xdgSurfaceConfigure client.SendBuffer off toplevel.XdgSurface.Id serial
                        client.SendOffset <- off
                        flushClient client
                    | None -> ()
                | AppWindowMoveGrab(appWin, startX, startY, origX, origY) ->
                    appWin.X <- origX + int (server.PointerX - startX)
                    appWin.Y <- origY + int (server.PointerY - startY)
                | AppWindowResizeGrab(appWin, startX, startY, origW, origH, edges) ->
                    let dx = int (server.PointerX - startX)
                    let dy = int (server.PointerY - startY)
                    if edges &&& 8u <> 0u then appWin.Width <- max 80 (origW + dx)
                    if edges &&& 2u <> 0u then appWin.Height <- max 60 (origH + dy)
                    appWin.NeedsRedraw <- true
                | Wm2ButtonGrab _ ->
                    updateWm2ButtonGrab server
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
                    | Some (popup, rx, ry) ->
                        Some popup.XdgSurface.Surface, rx, ry
                    | None ->
                        let sceneHit = hitTestScene server server.PointerX server.PointerY
                        match sceneHit with
                        | SceneToplevelClientHit(toplevel, rx, ry) -> Some toplevel.XdgSurface.Surface, rx, ry
                        | _ -> None, 0, 0

                // Focus-follows-mouse for wm2 (web-client motion path)
                let ffmActive =
                    (Composit.Shell.Theme.currentUiTheme()).TabStyle = Composit.Shell.Theme.Wm2
                    && (match server.Grab with NoGrab -> true | _ -> false)
                if ffmActive then
                    let sceneHit = hitTestScene server server.PointerX server.PointerY
                    let hovered = sceneWindowFromHit sceneHit
                    let sameAsFocus =
                        match hovered, server.FocusedWindow with
                        | Some a, Some b -> SceneWindow.id a = SceneWindow.id b
                        | None, None -> true
                        | _ -> false
                    if not sameAsFocus then setFocus server hovered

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
                        match findClientForSurface server.CompositorState.Clients oldSurface with
                        | Some oldClient ->
                            sendPointerLeave oldClient server.CompositorState oldSurface
                            sendPointerFrame oldClient
                            flushClient oldClient
                        | None -> ()
                    | None -> ()

                    // Send enter to new surface
                    match surfaceUnderCursor with
                    | Some newSurface ->
                        match findClientForSurface server.CompositorState.Clients newSurface with
                        | Some newClient ->
                            sendPointerEnter newClient server.CompositorState newSurface relX relY
                            sendPointerFrame newClient
                            flushClient newClient
                        | None -> ()
                    | None -> ()

                    server.CompositorState.PointerFocusedSurface <- surfaceUnderCursor

                // Send motion event
                match surfaceUnderCursor with
                | Some surface ->
                    match findClientForSurface server.CompositorState.Clients surface with
                    | Some client ->
                        sendPointerMotion client time relX relY
                        sendPointerFrame client
                        flushClient client
                    | None -> ()
                | None -> ()

            | Composit.Streaming.MouseButton(button, pressed) when wm2HandleButtonGrabButton server (uint32 (0x10F + button)) pressed ->
                ()

            | Composit.Streaming.MouseButton(button, pressed) when wm2HandleOpenMenuButton server (uint32 (0x10F + button)) pressed ->
                ()

            | Composit.Streaming.MouseButton(button, pressed) when uint32 (0x10F + button) = 0x111u && isWm2Theme() ->
                wm2HandleRightButton server pressed |> ignore

            | Composit.Streaming.MouseButton(button, pressed) ->
                // Map web client button codes to evdev: 1→BTN_LEFT(0x110), 2→BTN_RIGHT(0x111), 3→BTN_MIDDLE(0x112)
                let evdevButton = uint32 (0x10F + button)

                // Release grab on button release
                if not pressed && evdevButton = 0x110u then
                    match server.Grab with
                    | MoveGrab _ | ResizeGrab _ | AppWindowMoveGrab _ | AppWindowResizeGrab _ -> server.Grab <- NoGrab
                    | Wm2ButtonGrab _ -> ()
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
                    let relX = px - popup.X
                    let relY = py - popup.Y
                    ensurePointerFocus server.CompositorState surface relX relY
                    match findClientForSurface server.CompositorState.Clients surface with
                    | Some client ->
                        sendPointerButton client server.CompositorState time evdevButton pressed
                        sendPointerFrame client
                        flushClient client
                    | None -> ()
                | None ->

                // Dismiss popups on click outside
                if pressed && not server.CompositorState.Popups.IsEmpty then
                    for popup in server.CompositorState.Popups do
                        match findClientForSurface server.CompositorState.Clients popup.XdgSurface.Surface with
                        | Some client ->
                            client.SendOffset <- Events.xdgPopupDone client.SendBuffer client.SendOffset popup.Id
                            flushClient client
                        | None -> ()

                // The panel and its popups (launcher / notification center) sit
                // above the scene stack; handle them before window hit-testing.
                if not (tryHandlePanelClick server px py pressed) then
                    // Hit test unified scene stack
                    let sceneHit = hitTestScene server server.PointerX server.PointerY

                    match sceneHit with
                    | SceneToplevelClientHit(toplevel, relX, relY) ->
                        let surface = toplevel.XdgSurface.Surface
                        let sw = WaylandWindow toplevel

                        if pressed && not (isWm2Theme()) then
                            setFocus server (Some sw)
                            raiseSceneWindow server sw

                        ensurePointerFocus server.CompositorState surface relX relY
                        match findClientForSurface server.CompositorState.Clients surface with
                        | Some client ->
                            sendPointerButton client server.CompositorState time evdevButton pressed
                            sendPointerFrame client
                            if client.SendOffset > 0 then
                                flushClient client
                        | None -> ()

                    | SceneBuiltinClientHit appWin ->
                        if pressed then
                            let sw = BuiltinWindow appWin
                            if not (isWm2Theme()) then
                                setFocus server (Some sw)
                                raiseSceneWindow server sw
                            dispatchDecoratedAppWindowClick appWin px py |> ignore

                    | SceneDecorationHit(sw, decorationHit) ->
                        if pressed then
                            setFocus server (Some sw)
                            raiseSceneWindow server sw

                            match decorationHit with
                            | WindowDecorations.CloseButton ->
                                match sw with
                                | WaylandWindow toplevel ->
                                    match findClientForSurface server.CompositorState.Clients toplevel.XdgSurface.Surface with
                                    | Some client ->
                                        sendToplevelClose client toplevel
                                        if client.SendOffset > 0 then
                                            flushClient client
                                    | None -> ()
                                | BuiltinWindow _ -> ()
                            | WindowDecorations.MinimizeButton ->
                                if isWm2Theme() && evdevButton = 0x110u then
                                    startWm2ButtonGrab server sw
                                else
                                    hideSceneWindow server sw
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
                                        let edges = resizeEdgeFlags edge
                                        server.Grab <- ResizeGrab(toplevel, server.PointerX, server.PointerY, toplevel.Width, toplevel.Height, edges)
                                | BuiltinWindow appWin ->
                                    if evdevButton = 0x110u then
                                        let edges = resizeEdgeFlags edge
                                        server.Grab <- AppWindowResizeGrab(appWin, server.PointerX, server.PointerY, appWin.Width, appWin.Height, edges)
                            | _ -> ()
                    | NoSceneHit ->
                        if pressed && isWm2Theme() && evdevButton = 0x110u then
                            wm2OpenRootMenu server px py

            | Composit.Streaming.KeyDown scancode ->
                dispatchKey server time scancode true

            | Composit.Streaming.KeyUp scancode ->
                dispatchKey server time scancode false

            | Composit.Streaming.Scroll(dx, dy) ->
                match server.CompositorState.PointerFocusedSurface with
                | Some surface ->
                    match findClientForSurface server.CompositorState.Clients surface with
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
                        flushClient client
                    | None -> ()
                | None -> ()

let processWsInput (server: Server) =
    match server.WsServer with
    | Some ws -> processRemoteInput server (ws.PollInput())
    | None -> ()

let processStreamInput (server: Server) =
    match server.StreamServer with
    | Some stream ->
        processRemoteInput server (stream.PollInput())
        stream.PruneClients()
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

        // Tear down an active drag if this client was the source, the current
        // target, or owned the origin surface. Don't flush the departing client.
        match state.ActiveDrag with
        | Some drag ->
            let involvesClient =
                drag.CurrentTargetFd = fd
                || (match drag.Source with Some s -> s.OwnerClientFd = fd | None -> false)
                || isClientSurface drag.Origin
            if involvesClient then
                DataExchange.cancelDrag state |> List.iter (fun c -> if c.Fd <> fd then flushClient c)
        | None -> ()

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

    // Tag the Xwayland client so WL_SURFACE_ID can be resolved to its surfaces.
    match Composit.Xwayland.Proc with
    | Some p when (try Native.peerPid clientFd = p.Id with _ -> false) ->
        server.XwaylandClient <- Some client
        printfn "[server] client fd=%d is Xwayland (pid %d)" clientFd p.Id
    | _ -> ()

/// Compositor entry. `sessionInit` is invoked once the io_uring event loop
/// exists, letting the (D-Bus-aware) Session layer hook in without the core
/// ever referencing D-Bus. Standalone callers pass `ignore`.
module private Caps =
    [<System.Runtime.InteropServices.DllImport("libc", SetLastError = true)>]
    extern int prctl(int option, unativeint arg2, unativeint arg3, unativeint arg4, unativeint arg5)
    let PR_CAP_AMBIENT = 47
    let PR_CAP_AMBIENT_CLEAR_ALL = 4un

    /// pam_systemd (systemd >= 254) grants user sessions CAP_WAKE_ALARM as an
    /// *ambient* capability, which every exec'd child inherits. bubblewrap -
    /// i.e. every Flatpak app - refuses to start a process that has capabilities
    /// without being setuid ("Unexpected capabilities but not setuid"). We need
    /// none of them, so drop the ambient set before spawning anything.
    let dropAmbient () =
        try
            if prctl(PR_CAP_AMBIENT, PR_CAP_AMBIENT_CLEAR_ALL, 0un, 0un, 0un) <> 0 then
                printfn "[init] prctl(PR_CAP_AMBIENT_CLEAR_ALL) failed (errno %d)" (System.Runtime.InteropServices.Marshal.GetLastWin32Error())
        with ex -> printfn "[init] could not clear ambient capabilities: %s" ex.Message

let run (argv: string[]) (sessionInit: Composit.EventLoop.IoUringEventLoop -> unit) =
    Caps.dropAmbient ()
    printfn "==================================="
    printfn "  Composit - F# Wayland Compositor"
    printfn "==================================="
    printfn ""

    if argv |> Array.contains "--render-decoration-fixture" then
        renderDecorationFixture argv
        System.Environment.Exit(0)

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
    elif argv |> Array.contains "--qemu-drm-test" then
        printfn "Running QEMU DRM scanout test..."
        let compositorPath =
            argv |> Array.tryFindIndex ((=) "--compositor")
            |> Option.bind (fun i -> if i + 1 < argv.Length then Some argv.[i + 1] else None)
            |> Option.orElseWith (fun () ->
                let muslDir = System.IO.Path.Combine(System.Environment.CurrentDirectory, "publish-musl")
                if System.IO.Directory.Exists(muslDir) &&
                   System.IO.File.Exists(System.IO.Path.Combine(muslDir, "Composit")) then
                    printfn "Auto-detected musl publish directory: %s" muslDir
                    Some muslDir
                else
                    printfn "No publish-musl directory. Run 'dotnet publish -c Release -r linux-musl-x64 --self-contained -o publish-musl' first."
                    None)
        Composit.QemuTest.Runner.runDrmTest compositorPath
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
    // Restore persisted preferences only once the user has saved some (so a fresh
    // install keeps its default theme). Future changes persist via onChanged hooks;
    // a --theme arg below still overrides (and persists).
    if Composit.Applets.Config.load () then
        match Composit.Shell.Theme.themeByName Composit.Applets.Config.Current.Theme with
        | Some t -> Composit.Shell.Theme.setTheme t; WindowDecorations.syncFromTheme ()
        | None -> ()
        Composit.Applets.Toasts.setDnd Composit.Applets.Config.Current.Dnd
    Composit.Shell.Theme.onChanged <- fun t -> Composit.Applets.Config.setTheme t.Name
    Composit.Applets.Toasts.onDndChanged <- fun v -> Composit.Applets.Config.setDnd v

    // --theme <name> picks the startup theme (BeOS, Modern, Amber, Slate, Neon,
    // Motif, wm2). Falls through silently if the name doesn't match a registered
    // theme.
    argValue argv "--theme"
    |> Option.iter (fun name ->
        match Composit.Shell.Theme.themeByName name with
        | Some theme ->
            Composit.Shell.Theme.setTheme theme
            WindowDecorations.syncFromTheme()
            printfn "[init] Theme set to %s" theme.Name
        | None ->
            printfn "[init] Unknown theme '%s'; keeping default" name)
    let softwareEncode = argv |> Array.contains "--software-encode"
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
        let socketPath = wlDisplay.AddSocketAuto()
        // Export the socket NAME (wayland-N), not its path: libwayland accepts
        // either, but Flatpak forwards the socket named by WAYLAND_DISPLAY into
        // the sandbox and silently falls back to wayland-0 (another compositor's)
        // when given an absolute path. Exported early so anything the session
        // spawns (autostart, portal handlers) inherits it; re-set later too.
        let socketName = System.IO.Path.GetFileName socketPath
        Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", socketName)
        // We ARE the Wayland session for everything we spawn. A login on a VT
        // exports XDG_SESSION_TYPE=tty, which makes GTK/Qt/Electron/Chromium
        // conclude there is no Wayland and go looking for an X server.
        Environment.SetEnvironmentVariable("XDG_SESSION_TYPE", "wayland")
        if String.IsNullOrEmpty(Environment.GetEnvironmentVariable "XDG_CURRENT_DESKTOP") then
            Environment.SetEnvironmentVariable("XDG_CURRENT_DESKTOP", "composit")
        // Electron honours this env var; Chromium/Brave need --ozone-platform-hint=auto
        // in their flags file (~/.var/app/<id>/config/<browser>-flags.conf for flatpaks).
        if String.IsNullOrEmpty(Environment.GetEnvironmentVariable "ELECTRON_OZONE_PLATFORM_HINT") then
            Environment.SetEnvironmentVariable("ELECTRON_OZONE_PLATFORM_HINT", "auto")
        printfn "[init] Listening on WAYLAND_DISPLAY=%s (%s)" socketName socketPath

        // Take control of the logind session before opening anything on the seat.
        // With it, logind opens /dev/dri + /dev/input for us (no setfacl, no video/
        // input group membership) and VT switching becomes a real switch instead of
        // an exit. Headless never touches it - there is no seat to own.
        let logindSession =
            if headless then None
            else Composit.Logind.Session.tryOpen loop
        match logindSession with
        | Some _ ->
            // libinput's open_restricted/close_restricted now go through
            // Session.TakeDevice/ReleaseDevice. Install before CreateUdev, which
            // opens every device on the seat as it assigns it.
            Composit.Libinput.openHook <- Some (fun path ->
                match Composit.Logind.current with
                | Some s -> s.OpenForLibinput path
                | None -> -1)
            Composit.Libinput.closeHook <- Some (fun fd ->
                match Composit.Logind.current with
                | Some s -> s.CloseDevice fd
                | None -> false)
        | None ->
            if not headless then
                printfn "[init] No logind session: opening /dev/dri and /dev/input directly (needs ACLs), and Ctrl+Alt+Fn exits instead of switching VT"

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

        // App launcher: a real seat runs apps as our own children; the headless
        // AI-server deployment docker-execs into its apps container. Explicit
        // COMPOSIT_SPAWN_NATIVE=1/0 wins either way.
        (match Environment.GetEnvironmentVariable "COMPOSIT_SPAWN_NATIVE", drmBackend with
         | "0", _ -> ()
         | "1", _ | _, Some _ ->
             Composit.Desktop.Ports.current <-
                 { Composit.Desktop.Ports.current with SpawnClient = Composit.Desktop.Ports.nativeSpawnLauncher }
             printfn "[init] app launcher: native (sh -c), apps inherit WAYLAND_DISPLAY=%s" (Environment.GetEnvironmentVariable "WAYLAND_DISPLAY")
         | _ -> printfn "[init] app launcher: docker exec into wayland-client-apps-1 (set COMPOSIT_SPAWN_NATIVE=1 for native)")

        // Try to create libinput context for input devices
        printfn "[init] Trying libinput..."
        let libinputCtx =
            if headless then
                printfn "[init] Skipping libinput in headless mode"
                None
            else
                // Started on a background VT: logind hands the evdev fds over revoked,
                // libinput rejects them, and close_restricted would ReleaseDevice
                // them. Keep them taken instead so logind pushes fresh fds
                // (ResumeDevice) when our VT comes forward and libinput_resume can
                // pick them up.
                let startedInactive =
                    match logindSession with Some s -> not s.Active | None -> false
                if startedInactive then
                    printfn "[init] session is not on the foreground VT — input devices arrive when it is"
                    logindSession.Value.BeginSuspend()
                let ctx = LibinputContext.CreateUdev("seat0")
                if startedInactive then
                    // Put libinput into its suspended state now: libinput_resume is
                    // a no-op on a context that was never suspended, and resume is
                    // how the devices get (re)enumerated once our VT comes forward.
                    (match ctx with Some c -> c.Suspend() | None -> ())
                    logindSession.Value.EndSuspend()
                match ctx with
                | Some ctx ->
                    printfn "[init] Libinput initialized (fd=%d)" ctx.Fd
                    // Drain the initial DeviceAdded burst now so we can detect the
                    // zero-devices case (evdev nodes unreadable, e.g. missing ACLs).
                    ctx.Dispatch() |> ignore
                    let mutable draining = true
                    while draining do
                        match ctx.GetEvent() with
                        | Some (DeviceAdded(name, hasKb, hasPtr)) ->
                            printfn "[input] Device added: %s (keyboard=%b, pointer=%b)" name hasKb hasPtr
                        | Some _ -> ()
                        | None -> draining <- false
                    let startedInactive =
                        match logindSession with Some s -> not s.Active | None -> false
                    if ctx.DeviceCount = 0 && drmBackend.IsSome && not startedInactive then
                        // A local display with no input devices is an unrecoverable
                        // lockout (no way to type, click, or Ctrl+Alt+Fn out) — bail
                        // out before taking over the screen.
                        eprintfn "[init] FATAL: libinput found no input devices (check /dev/input ACLs) — refusing to run on a local display without input"
                        DrmBackend.destroy drmBackend.Value
                        exit 1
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
        // --resolution WxH overrides the initial output size (headless/streaming).
        let screenW, screenH =
            match argValue argv "--resolution" with
            | Some r ->
                match r.ToLowerInvariant().Split('x') with
                | [| ws; hs |] ->
                    match System.Int32.TryParse ws, System.Int32.TryParse hs with
                    | (true, w), (true, h) when w >= 320 && h >= 240 -> w, h
                    | _ -> screenW, screenH
                | _ -> screenW, screenH
            | None -> screenW, screenH

        // Let libinput map absolute (tablet/touch/VM) pointer events to pixels.
        Composit.Libinput.screenW <- screenW
        Composit.Libinput.screenH <- screenH

        // Point the widgets library (panel, builtin windows) at the same DE font
        // as the compositor's own text — otherwise it loads its own NotoSans
        // fallback and only the decorations would be Lucida.
        Composit.Ui.Layout.initFont (regularFontPath ())
        printfn "[init] DE font: %s" (regularFontPath ())

        // CPU-side framebuffer: the render target in headless raster mode, and the
        // readback destination for screencopy/screenshots/CPU encoders in GL modes.
        let headlessFb =
            printfn "[init] Allocating screen framebuffer (%dx%d)" screenW screenH
            Some (Array.zeroCreate<byte> (screenW * screenH * 4))

        // fbdev support (not implemented yet - virtio-gpu GBM path has issues)
        let fbdevFd, fbdevPtr = -1, None

        // Server state
        let compState = CompositorState.create()
        compState.ScreenWidth <- screenW
        compState.ScreenHeight <- screenH
        // Register desktop data-exchange (clipboard / selection / DnD) request handling.
        DataExchange.register compState
        Activation.register compState
        ForeignToplevel.register compState
        InputMethod.register compState
        IdleNotify.register compState
        SessionLock.register compState
        OutputManagement.register compState
        let server = {
            Loop = loop
            WlDisplay = wlDisplay
            DrmBackend = drmBackend
            CompositorState = compState
            Clients = []
            Running = true
            FrameCount = 0UL
            NeedsFrame = true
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
            RepeatKeycode = None
            RepeatNextTime = 0L
            RepeatInDelay = true
            SuperPressed = false
            ModifiersDepressed = 0u
            FocusKeymapIsVirtual = false
            AppWindows = AppWindowManager()
            SceneStack = []
            HiddenWindows = []
            Wm2Menu = None
            Wm2CursorOverride = None
            PanelWindow = None
            LauncherWindow = None
            NotifWindow = None
            QuickWindow = None
            XwaylandClient = None
            XwaylandToplevels = System.Collections.Generic.Dictionary<int, Composit.XwaylandWm.X11Window>()
            WindowTileMemory = System.Collections.Generic.Dictionary<int, int * int * int * int>()
            CurrentWorkspace = 0
            WindowWorkspace = System.Collections.Generic.Dictionary<int, int>()
            FocusedWindow = None
            NextPlacementX = 100
            NextPlacementY = 100
            Encoder = None
            WsServer = None
            StreamServer = None
            WebRtcSender = None
        }

        // logind device handover. From here a VT switch is a pause/resume cycle
        // instead of a shutdown: logind revokes the card and the evdev nodes, waits
        // for our PauseDeviceComplete, switches, and pushes fresh fds back. The
        // signals land on the event loop, so all of this runs on the compositor
        // thread with no locking.
        // Started inactive = input is effectively suspended until the first activation.
        let mutable inputSuspended =
            match logindSession with Some s -> not s.Active | None -> false
        match logindSession with
        | Some session ->
            let isCard (major: uint32) (minor: uint32) =
                match server.DrmBackend with
                | Some drm -> drm.ViaLogind && drm.DevMajor = major && drm.DevMinor = minor
                | None -> false
            // logind does not order ResumeDevice against the Active property change,
            // so never resume libinput straight from either signal: debounce it to a
            // one-shot timer that fires once the burst has settled, by which time
            // every pushed fd is in the stash for open_restricted to pick up.
            let mutable resumeGen = 0
            let scheduleInputResume (delayMs: int) =
                resumeGen <- resumeGen + 1
                let gen = resumeGen
                loop.AddTimer(delayMs, fun () ->
                    if gen = resumeGen then
                        match server.LibinputCtx with
                        | Some ctx when inputSuspended ->
                            inputSuspended <- false
                            ctx.Resume()
                            // libinput_resume is synchronous, so anything still
                            // parked is a device it did not reopen: give it back
                            // rather than leak an fd (and logind's claim) per switch.
                            session.ReleaseUnclaimedResumed()
                            printfn "[logind] input resumed"
                        | _ -> ()
                        requestFrame server
                    false) |> ignore
            let suspendInput () =
                match server.LibinputCtx with
                | Some ctx when not inputSuspended ->
                    inputSuspended <- true
                    printfn "[logind] input suspended"
                    session.BeginSuspend()
                    ctx.Suspend()
                    session.EndSuspend()
                | _ -> ()
            session.OnPause <- (fun major minor kind ->
                if isCard major minor then
                    match server.DrmBackend with
                    | Some drm -> DrmBackend.pause drm
                    | None -> ()
                elif kind <> "gone" then
                    // Input device, VT switching away ("pause"/"force"): libinput_suspend
                    // drops all of them in one go (their fds are revoked anyway).
                    // BeginSuspend keeps them taken, so logind pushes fresh fds
                    // (ResumeDevice) when the VT returns. "gone" is logind echoing a
                    // ReleaseDevice of ours (or an unplug) for ONE device and says
                    // nothing about the seat - never suspend the rest for it.
                    suspendInput ()
                // "pause" holds the VT switch until we ack; "force"/"gone" are
                // after-the-fact notifications and must not be acked.
                if kind = "pause" then session.PauseDeviceComplete(major, minor))
            session.OnResume <- (fun major minor fd ->
                if isCard major minor then
                    // logind re-set DRM master on the open file description we
                    // already hold, so this second fd for the same device is
                    // redundant - close it and keep rendering on the original.
                    Composit.Logind.closeFd fd
                    match server.DrmBackend with
                    | Some drm -> DrmBackend.resume drm
                    | None -> ()
                    requestFrame server
                else
                    // evdev fds are freshly opened replacements; park them for the
                    // debounced libinput_resume.
                    session.StashResumedFd(major, minor, fd)
                    // logind pushes one ResumeDevice per device, spread over a
                    // while; resume once the burst has gone quiet.
                    scheduleInputResume 250)
            // Backstop for anything logind did not hand us (a device TakeDevice
            // refused and we opened ourselves): the Active property is authoritative
            // about who owns the seat, and both pause/resume are idempotent.
            session.OnActiveChanged <- (fun active ->
                printfn "[logind] session %s" (if active then "active (VT ours again)" else "inactive (VT switched away)")
                if active then
                    // Fallback in case logind pushes no fds at all (devices we
                    // opened ourselves); a ResumeDevice burst re-arms it sooner.
                    scheduleInputResume 1500
                    match server.DrmBackend with
                    | Some drm -> DrmBackend.resume drm
                    | None -> ()
                    requestFrame server
                else
                    suspendInput ()
                    match server.DrmBackend with
                    | Some drm -> DrmBackend.pause drm
                    | None -> ())
            session.Start()
            printfn "[init] logind handover armed: VT %d on %s, Ctrl+Alt+Fn switches VTs" session.VtNr session.SeatId
        | None -> ()

        Composit.Shell.Theme.applyToWidgets (Composit.Shell.Theme.currentUiTheme())
        WindowDecorations.syncFromTheme()
        printfn "[init] Theme: %s" ((Composit.Shell.Theme.currentUiTheme()).Name)

        // Try to initialize GPU compositing backend.
        // - DRM with EGL: GL backend lives on the GBM-bound context (direct scanout)
        // - no DRM (headless or DRM failed): GL backend on its own pbuffer context
        match drmBackend with
        | Some drm when drm.Egl.IsSome ->
            if not (tryInitGpuBackendOnEgl drm.Egl.Value screenW screenH) then
                printfn "[init] WARNING: DRM EGL present but GL backend failed; display will be blank"
        | Some _ -> ()  // DRM dumb-buffer fallback renders on the CPU
        | None ->
            tryInitGpuBackend screenW screenH |> ignore

        // Wire dmabuf import (GpuContext) + discover the render node for dmabuf-feedback.
        setupGpuContext server

        // Add built-in app windows
        let panelH = if noPanel then 0 else 36
        if not noPanel then
            let panel = createDesktopPanel screenW
            server.AppWindows.AddWindow(panel)
            server.PanelWindow <- Some panel
            let launcher = createLauncherPopup()
            server.AppWindows.AddWindow(launcher)
            server.LauncherWindow <- Some launcher
            let notif = createNotifPopup screenW
            server.AppWindows.AddWindow(notif)
            server.NotifWindow <- Some notif
            let quick = createQuickPopup screenW
            server.AppWindows.AddWindow(quick)
            server.QuickWindow <- Some quick
        // Positions are outer-frame origin (same convention as Wayland toplevels)
        let clockWin = createClockWindow 50 (panelH + 10)
        let sysMonWin = createSystemMonitorWindow 50 (panelH + 180)
        let aboutWin = createAboutWindow 300 (panelH + 10)
        let prefsWin = createPreferencesWindow 550 (panelH + 10)
        let beosWin =
            let win = createBeOSDemoWindow 900 (panelH + 10)
            let demoTitle = Environment.GetEnvironmentVariable("COMPOSIT_WM2_DEMO_TITLE")
            if String.IsNullOrWhiteSpace demoTitle then
                win
            else
                { win with Title = demoTitle }
        let settingsWin = createSystemSettingsWindow 560 (panelH + 250)
        server.AppWindows.AddWindow(clockWin)
        server.AppWindows.AddWindow(sysMonWin)
        server.AppWindows.AddWindow(aboutWin)
        server.AppWindows.AddWindow(prefsWin)
        server.AppWindows.AddWindow(beosWin)
        server.AppWindows.AddWindow(settingsWin)

        // File-chooser dialog: a hidden builtin window shown on demand by the
        // portal FileChooser backend (added to the scene only while visible).
        let fileChooserWin : AppWindow =
            { Title = "File Chooser"; X = 0; Y = 0; Width = 480; Height = 420
              Visible = false; Builder = (fun () -> Composit.Applets.FileChooser.view ())
              NeedsRedraw = true; DecorationTheme = None }
        server.AppWindows.AddWindow(fileChooserWin)
        Composit.Applets.FileChooser.setDirtyHook (fun () -> fileChooserWin.NeedsRedraw <- true)
        Composit.Desktop.Ports.requestFileChooser <- fun title save name cont ->
            Composit.Applets.FileChooser.openDialog title save name cont
            fileChooserWin.Visible <- true
            fileChooserWin.X <- server.ScreenWidth / 2 - 240
            fileChooserWin.Y <- 70
            if not (server.SceneStack |> List.exists (function BuiltinWindow w -> obj.ReferenceEquals(w, fileChooserWin) | _ -> false)) then
                server.SceneStack <- BuiltinWindow fileChooserWin :: server.SceneStack
            server.WindowWorkspace.[SceneWindow.id (BuiltinWindow fileChooserWin)] <- server.CurrentWorkspace
            setFocus server (Some(BuiltinWindow fileChooserWin))
            fileChooserWin.NeedsRedraw <- true

        // Build initial SceneStack (first = front/top, excluding Panel)
        server.SceneStack <- [
            BuiltinWindow settingsWin
            BuiltinWindow beosWin
            BuiltinWindow prefsWin
            BuiltinWindow aboutWin
            BuiltinWindow sysMonWin
            BuiltinWindow clockWin
        ]
        // Default focus to BeOS Widget Demo
        server.FocusedWindow <- Some (BuiltinWindow beosWin)

        // Wire up panel callbacks
        Composit.Shell.Apps.DesktopPanel.onLaunchApp <- fun cmd ->
            printfn "[panel] Launching: %s" cmd
            launchAppCommand cmd

        Composit.Shell.Apps.DesktopPanel.onFocusWindow <- fun id ->
            printfn "[panel] Focus window %d" id
            match server.SceneStack |> List.tryFind (fun sw -> SceneWindow.id sw = id) with
            | Some sw ->
                setFocus server (Some sw)
                raiseSceneWindow server sw
            | None ->
                // Not in the live stack → a minimized window clicked in the taskbar.
                if server.HiddenWindows |> List.exists (fun sw -> SceneWindow.id sw = id) then
                    restoreHiddenWindow server id

        Composit.Shell.Apps.DesktopPanel.onCloseWindow <- fun id ->
            printfn "[panel] Close window %d" id
            match server.SceneStack |> List.tryFind (fun sw -> SceneWindow.id sw = id) with
            | Some (WaylandWindow toplevel) ->
                match findClientForSurface server.CompositorState.Clients toplevel.XdgSurface.Surface with
                | Some client ->
                    sendToplevelClose client toplevel
                    flushClient client
                | None -> ()
            | _ -> ()

        Composit.Shell.Apps.DesktopPanel.onExit <- fun () ->
            printfn "[session] exit requested from menu"
            server.Running <- false

        Composit.Shell.Apps.DesktopPanel.onLock <- fun () ->
            printfn "[session] lock requested from menu"
            // Raise the builtin lock curtain immediately, and also tell logind so
            // the session is marked locked (and `loginctl unlock-session` works).
            Composit.Applets.LockScreen.lock ()
            try System.Diagnostics.Process.Start("loginctl", "lock-session") |> ignore with _ -> ()

        Composit.Shell.Apps.DesktopPanel.onScreenshot <- fun () -> captureScreenshot server

        // Workspace pager ↔ compositor: clicks switch, switches mirror to the pager.
        Composit.Shell.Apps.DesktopPanel.onSwitchWorkspace <- fun ws -> switchWorkspace server ws
        onWorkspaceChanged <- fun ws -> Composit.Shell.Apps.DesktopPanel.currentWorkspace.Value <- ws

        // Push captured selection text to web clients (desktop→browser clipboard).
        DataExchange.onClipboardText <- fun text ->
            printfn "[clipboard] → browser (%d chars): %s" text.Length (text.Substring(0, min 60 text.Length))
            match server.WsServer with
            | Some ws -> ws.SendClipboard text
            | None -> ()

        // Let the session's portal Screenshot backend capture our framebuffer.
        Composit.Desktop.Ports.captureScreenshot <- fun path ->
            try screenshotToPng server path; true
            with ex -> printfn "[screenshot] capture failed: %s" ex.Message; false

        // File-drop relay: browser-dropped files are forwarded over a unix socket
        // to a session-user agent that writes them to disk (keeps the compositor
        // out of the apps' filesystem).
        Composit.FileDrop.start ()

        // Hand the event loop to the session layer (injected by the entry
        // point). The core stays free of any D-Bus reference; standalone runs
        // pass `ignore`.
        sessionInit loop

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

                // WebRTC sender: media on UDP (COMPOSIT_WEBRTC_PORT, default 29951),
                // signaling over this same WS. Encoder hooks are wired below once the
                // pipeline exists. COMPOSIT_PUBLIC_IP is advertised for off-LAN viewers.
                try
                    let webrtcPort =
                        match System.Environment.GetEnvironmentVariable("COMPOSIT_WEBRTC_PORT") with
                        | null | "" -> 29951
                        | s -> match System.Int32.TryParse s with | true, v -> v | _ -> 29951
                    let publicIp =
                        match System.Environment.GetEnvironmentVariable("COMPOSIT_PUBLIC_IP") with
                        | null | "" -> None
                        | s -> Some s
                    let sender =
                        match System.Environment.GetEnvironmentVariable("COMPOSIT_WEBRTC_IP") with
                        | null | "" -> Composit.WebRtcSender(webrtcPort, publicIp)
                        | ip -> Composit.WebRtcSender(webrtcPort, publicIp, ip)
                    sender.Start()
                    ws.OnSignal <- sender.HandleSignal          // WS signaling (legacy/fallback)
                    ws.OnWhep <- sender.HandleOfferSdp           // WHEP signaling (no-WS path)
                    sender.OnInput <- ws.InjectInput             // viewer input via DataChannel
                    server.WebRtcSender <- Some sender
                    printfn "[init] WebRTC sender on UDP port %d" webrtcPort
                    // Desktop audio → Opus → WebRTC audio track (opt-in). Capture+
                    // encode is validated; delivery needs the SDP audio m-line.
                    if argv |> Array.contains "--audio" then
                        Composit.AudioCapture.start (fun opus -> sender.SendAudioFrame opus) |> ignore
                with ex ->
                    printfn "[init] Failed to start WebRTC sender: %s" ex.Message
            with ex ->
                printfn "[init] Failed to start WebSocket server: %s" ex.Message
        | None -> ()

        match streamPort with
        | Some port ->
            try
                let stream = Composit.Streaming.StreamingServer(port)
                stream.Start()
                server.StreamServer <- Some stream
                printfn "[init] Direct UDP stream server on port %d" port
            with ex ->
                printfn "[init] Failed to start direct UDP stream server: %s" ex.Message
        | None -> ()

        if wsPort.IsSome || streamPort.IsSome then
            if softwareEncode then
                // Force CPU FFmpeg encoder (--software-encode flag)
                try
                    let encoder = new Composit.Encoder.VideoEncoder(screenW, screenH, 10_000_000L, true)
                    server.Encoder <- Some (CpuFfmpeg encoder)
                    printfn "[init] CPU encoder (FFmpeg, software-only) initialized (%dx%d)" screenW screenH
                with ex ->
                    printfn "[init] Failed to initialize encoder: %s (streaming will be disabled)" ex.Message
            else
                // Try encoders in order: GL-direct NVENC (zero-copy) → CUDA NVENC → VAAPI → CPU FFmpeg.
                // COMPOSIT_ENCODER=nvenc|vaapi|cpu skips the others (testing/override).
                let preferredEncoder =
                    match System.Environment.GetEnvironmentVariable("COMPOSIT_ENCODER") with
                    | null -> ""
                    | s -> s.ToLowerInvariant()
                let allowed name = preferredEncoder = "" || preferredEncoder = name
                let mutable encoderSet = false
                // 1. Try GL-direct NVENC (zero-copy, no CUDA)
                match (if allowed "nvenc" then gpuBackend else None) with
                | Some gpu ->
                    try
                        // Register the Y-flipped texture (GL FBO is bottom-up, NVENC reads top-down)
                        let texId = gpu.GetFlippedTexture()
                        let pipeline = Composit.NvencEncoder.createGlNvencPipeline screenW screenH 10_000_000 texId
                        server.Encoder <- Some (GlNvenc pipeline)
                        encoderSet <- true
                        printfn "[init] GL-direct NVENC encoder initialized (zero-copy, %dx%d)" screenW screenH
                    with ex ->
                        printfn "[init] GL-direct NVENC unavailable: %s, trying CUDA path..." ex.Message
                | None -> ()
                // 2. Fall back to CUDA NVENC
                if not encoderSet && allowed "nvenc" then
                    try
                        let pipeline = Composit.NvencEncoder.createGpuPipeline screenW screenH 10_000_000
                        server.Encoder <- Some (GpuNvenc pipeline)
                        encoderSet <- true
                        printfn "[init] GPU encoder (NVENC/CUDA) initialized (%dx%d)" screenW screenH
                    with ex ->
                        printfn "[init] NVENC unavailable: %s, trying FFmpeg..." ex.Message
                // 3. Try Intel VAAPI (hardware H.264 on the iGPU)
                if not encoderSet && allowed "vaapi" then
                    match Composit.VaapiEncoder.tryCreate screenW screenH 10_000_000L with
                    | Some encoder ->
                        server.Encoder <- Some (IntelVaapi encoder)
                        encoderSet <- true
                        printfn "[init] Intel VAAPI encoder initialized (%dx%d)" screenW screenH
                    | None ->
                        printfn "[init] VAAPI unavailable, trying CPU FFmpeg..."
                // 4. Fall back to CPU FFmpeg
                if not encoderSet then
                    try
                        let encoder = new Composit.Encoder.VideoEncoder(screenW, screenH, 10_000_000L, false)
                        server.Encoder <- Some (CpuFfmpeg encoder)
                        printfn "[init] CPU encoder (FFmpeg) initialized (%dx%d)" screenW screenH
                    with ex ->
                        printfn "[init] Failed to initialize encoder: %s (streaming will be disabled)" ex.Message

        // Wire WebRTC congestion control + keyframe requests to the live encoder.
        match server.WebRtcSender, server.Encoder with
        | Some sender, Some enc ->
            let setBitrate, reqKeyframe =
                match enc with
                | GlNvenc p -> (fun bps -> p.Encoder.SetBitrate bps), (fun () -> p.Encoder.RequestKeyframe())
                | GpuNvenc p -> (fun bps -> p.Encoder.SetBitrate bps), (fun () -> p.Encoder.RequestKeyframe())
                | IntelVaapi e -> (fun bps -> e.SetBitrate bps), (fun () -> e.RequestKeyframe())
                | CpuFfmpeg e -> (fun (_: int) -> ()), (fun () -> e.RequestKeyframe())
            sender.SetBitrate <- setBitrate
            sender.RequestKeyframe <- reqKeyframe
        | _ -> ()

        // Start test control server if requested
        let testControlServer =
            match testControlPort with
            | Some port ->
                let handlers: Composit.TestControl.CommandHandlers = {
                    Screenshot = fun path ->
                        // PNG path: served by the main loop from the GPU readback (so dmabuf
                        // client windows are included); software re-render if no GPU.
                        if path.EndsWith(".png", System.StringComparison.OrdinalIgnoreCase) then
                            screenshotToPng server path
                            Ok { Path = path; Width = server.ScreenWidth; Height = server.ScreenHeight }
                        else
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
                        let sceneHit = hitTestScene server server.PointerX server.PointerY
                        match sceneHit with
                        | SceneToplevelClientHit(toplevel, relX, relY) ->
                            let surface = toplevel.XdgSurface.Surface
                            printfn "[click] (%d,%d) -> toplevel uid=%d title=%s surfaceId=%d rel=(%d,%d)" x y toplevel.Uid toplevel.Title surface.Id relX relY
                            match findClientForSurface server.CompositorState.Clients surface with
                            | Some client ->
                                printfn "[click] delivering to clientFd=%d (focusedSurface=%A)" client.Fd (server.CompositorState.PointerFocusedSurface |> Option.map (fun s -> s.Id))
                                // pointer enter + motion + button down + up + frame
                                sendPointerEnter client server.CompositorState surface relX relY
                                if client.SendOffset > 0 then
                                    flushClient client
                                sendPointerButton client server.CompositorState time 0x110u true  // BTN_LEFT
                                if client.SendOffset > 0 then
                                    flushClient client
                                sendPointerButton client server.CompositorState time 0x110u false
                                if client.SendOffset > 0 then
                                    flushClient client
                                sendPointerFrame client
                                if client.SendOffset > 0 then
                                    flushClient client
                                Ok ()
                            | None -> Error "No client for surface"
                        | _ -> Ok ()  // Click on empty area, no error

                    MoveMouse = fun (x, y) ->
                        // Drive a synthetic absolute motion through the real input
                        // path so pointer enter/leave/motion AND drag routing apply.
                        server.PointerX <- float x
                        server.PointerY <- float y
                        let time = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
                        handleInputEvent server (PointerMotion { TimeMs = time; Dx = 0.0; Dy = 0.0 })
                        Ok ()

                    MouseDown = fun (x, y) ->
                        server.PointerX <- float x
                        server.PointerY <- float y
                        let time = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
                        handleInputEvent server (PointerMotion { TimeMs = time; Dx = 0.0; Dy = 0.0 })
                        handleInputEvent server (PointerButton { TimeMs = time; Button = 0x110u; State = ButtonState.Pressed })
                        Ok ()

                    MouseUp = fun (x, y) ->
                        server.PointerX <- float x
                        server.PointerY <- float y
                        let time = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
                        handleInputEvent server (PointerMotion { TimeMs = time; Dx = 0.0; Dy = 0.0 })
                        handleInputEvent server (PointerButton { TimeMs = time; Button = 0x110u; State = ButtonState.Released })
                        Ok ()

                    KeyPress = fun keycode ->
                        let time = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
                        dispatchKey server time keycode true
                        Ok ()

                    KeyRelease = fun keycode ->
                        let time = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
                        dispatchKey server time keycode false
                        Ok ()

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
                            match findClientForSurface server.CompositorState.Clients toplevel.XdgSurface.Surface with
                            | Some client ->
                                let serial = CompositorState.nextSerial server.CompositorState
                                let mutable off = 0
                                off <- Compositor.Events.xdgToplevelConfigure client.SendBuffer off toplevel.Id w h [||]
                                off <- Compositor.Events.xdgSurfaceConfigure client.SendBuffer off toplevel.XdgSurface.Id serial
                                client.SendOffset <- off
                                if client.SendOffset > 0 then
                                    flushClient client
                            | None -> ()
                            Ok ()
                        else Error (sprintf "Window %d not found (have %d windows)" id toplevels.Length)

                    CloseWindow = fun id ->
                        let idx = id - 1
                        let toplevels = server.CompositorState.Toplevels
                        if idx >= 0 && idx < toplevels.Length then
                            let toplevel = toplevels.[idx]
                            match findClientForSurface server.CompositorState.Clients toplevel.XdgSurface.Surface with
                            | Some client ->
                                sendToplevelClose client toplevel
                                if client.SendOffset > 0 then
                                    flushClient client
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
                            match findClientForSurface server.CompositorState.Clients surface with
                            | Some client ->
                                sendKeyboardEnter client server.CompositorState surface
                                if client.SendOffset > 0 then
                                    flushClient client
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

        // XWayland: launch the server, and wire the X11 WM half so managed X
        // windows become ordinary scene toplevels around their wl_surfaces.
        if argv |> Array.contains "--xwayland" then
            Composit.Xwayland.start () |> ignore

            // Resolve an X window's wl_surface: by xwayland_shell_v1 serial (preferred),
            // else by the legacy WL_SURFACE_ID object id in the Xwayland client.
            let resolveXSurface (xw: Composit.XwaylandWm.X11Window) : WlSurface option =
                match (if xw.Serial <> 0UL then
                         match server.CompositorState.XwaylandSurfaceSerials.TryGetValue xw.Serial with
                         | true, s -> Some s | _ -> None
                       else None) with
                | Some s -> Some s
                | None ->
                    if xw.SurfaceId <> 0u then
                        match server.XwaylandClient with
                        | Some c -> match c.Objects.TryFind xw.SurfaceId with Some (Surface s) -> Some s | _ -> None
                        | None -> None
                    else None

            // Turn a resolved X window into a scene toplevel. Idempotent (skips if already
            // mapped) and order-independent: called from onAssociated (X side ready) and
            // OnXwaylandSerial (Wayland side just delivered the serial).
            let tryMapX11 (xw: Composit.XwaylandWm.X11Window) =
                let already = server.XwaylandToplevels.Values |> Seq.exists (fun v -> obj.ReferenceEquals(v, xw))
                if not already then
                    match resolveXSurface xw with
                    | Some s ->
                        let tl = Composit.Compositor.Handlers.createX11Toplevel
                                    server.CompositorState s xw.X xw.Y xw.Width xw.Height xw.Title
                        server.XwaylandToplevels.[tl.Uid] <- xw
                        printfn "[xwm] mapped X11 window 0x%x as toplevel uid=%d (%dx%d)" xw.Window tl.Uid tl.Width tl.Height
                    | None -> ()  // surface not resolvable yet; OnXwaylandSerial will retry

            Composit.XwaylandWm.onAssociated <- tryMapX11
            // When set_serial arrives on the Wayland side, complete any pending X-side match.
            server.CompositorState.OnXwaylandSerial <- fun serial ->
                match Composit.XwaylandWm.bySerial serial with
                | Some xw when xw.Mapped -> tryMapX11 xw
                | _ -> ()

            Composit.XwaylandWm.onUnmap <- fun xw ->
                let uids = [ for kv in server.XwaylandToplevels do if obj.ReferenceEquals(kv.Value, xw) then yield kv.Key ]
                for uid in uids do server.XwaylandToplevels.Remove uid |> ignore
                match resolveXSurface xw with Some s -> s.Mapped <- false | None -> ()
                server.CompositorState.Toplevels <-
                    server.CompositorState.Toplevels |> List.filter (fun t -> not (List.contains t.Uid uids))

            Composit.XwaylandWm.onTitle <- fun xw ->
                for kv in server.XwaylandToplevels do
                    if obj.ReferenceEquals(kv.Value, xw) then
                        match server.CompositorState.Toplevels |> List.tryFind (fun t -> t.Uid = kv.Key) with
                        | Some t -> t.Title <- xw.Title
                        | None -> ()

        printfn ""
        printfn "[compositor] Running!"
        printfn "[compositor] WAYLAND_DISPLAY=%s" socketName
        if server.UseDrm then
            match server.DrmBackend with
            | Some drm when drm.Egl.IsSome ->
                printfn "[compositor] Mode: DRM (real display, GLES-direct scanout)"
            | _ ->
                printfn "[compositor] Mode: DRM (real display, CPU dumb buffer)"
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
            | Some (IntelVaapi enc) -> printfn "[compositor] Video encoder: h264_vaapi (Intel, %s)" enc.Device
            | Some (CpuFfmpeg enc) -> printfn "[compositor] Video encoder: %s (CPU)" enc.CodecName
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

        // SIGTERM (systemd stop): exit the main loop so cleanup runs - in DRM mode
        // that restores the VT to text mode and releases the display.
        let sigterm =
            PosixSignalRegistration.Create(PosixSignal.SIGTERM, fun ctx ->
                ctx.Cancel <- true
                printfn "[compositor] SIGTERM received, shutting down..."
                server.Running <- false)
        ignore sigterm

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

        // Add DRM fd to event loop for page-flip completion events (GL scanout path)
        match server.DrmBackend with
        | Some drm when drm.Egl.IsSome ->
            server.Loop.AddFd(drm.DrmFd, EventLoop.PollFlags.In, fun (_, flags, _) ->
                if flags.HasFlag(EventLoop.PollFlags.In) then
                    Composit.Drm.DrmEvents.handleEvents drm.DrmFd (fun _seq _tvSec _tvUsec _userData ->
                        for output in drm.Outputs do
                            if output.WaitingForFlip then
                                DrmBackend.handlePageFlipComplete output)
                    // Waking on the flip is enough: NeedsFrame is only cleared when we
                    // actually composite, so a repaint requested while scanout was busy
                    // is still pending and the loop below will draw it now.
            ) |> ignore
            printfn "[init] DRM page-flip events added to event loop"
        | _ -> ()

        // Start accepting connections
        wlDisplay.Start()

        // ── Event-loop timers ────────────────────────────────────────────────
        // Rendering is event-driven (see `requestFrame`), so everything that used
        // to ride on the 60Hz repaint gets its own timer. Each one only asks for a
        // frame when it actually changed something.

        // 1Hz: clock face / panel clock / system-monitor gauges, folded together with
        // the safety repaint that guards against a dirty path we failed to hook up.
        // Merging them matters: an idle wm2 desktop shows a seconds clock, so it has
        // to composite once a second anyway - two separate 1Hz timers would have
        // doubled that for nothing.
        loop.AddTimer(1000, fun () ->
            server.AppWindows.Tick() |> ignore
            requestFrame server
            true) |> ignore

        // 4Hz housekeeping: toast expiry, auto-lock, idle-notify, clipboard capture.
        let mutable lastLocked = Composit.Applets.LockScreen.Locked
        loop.AddTimer(250, fun () ->
            let nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            if Composit.Applets.Toasts.tick () then requestFrame server
            Composit.Applets.LockScreen.tickAutoLock nowMs server.CompositorState.LastInputTime
            // The curtain can also go up from logind/D-Bus, which never touches input.
            if Composit.Applets.LockScreen.Locked <> lastLocked then
                lastLocked <- Composit.Applets.LockScreen.Locked
                requestFrame server
            match IdleNotify.reconcile server.CompositorState nowMs with
            | [] -> ()
            | clients -> clients |> List.iter flushClient
            DataExchange.pumpCaptures ()        // drain desktop→browser clipboard captures
            // wm2's press-and-hold delete affordance re-arms from wall-clock time.
            match server.Grab with
            | Wm2ButtonGrab _ -> requestFrame server
            | _ -> ()
            true) |> ignore

        // Streaming needs a steady cadence rather than a dirty-driven one: while a
        // viewer is attached, tick a synthetic vblank so the encoder keeps feeding.
        if server.WsServer.IsSome || server.StreamServer.IsSome || server.WebRtcSender.IsSome then
            loop.AddTimer(16, fun () ->
                let hasConsumer =
                    (server.WebRtcSender |> Option.exists (fun s -> s.HasConnectedViewer)) ||
                    (server.StreamServer |> Option.exists (fun s -> s.ClientCount > 0)) ||
                    (server.WsServer |> Option.exists (fun w -> w.HasClients))
                if hasConsumer then requestFrame server
                true) |> ignore

        // Main loop
        let mutable screenshotSaved = false
        let mutable xwmAttempted = false
        // Fingerprint of what the taskbar shows, so the panel window list is only
        // rebuilt when the toplevel set / titles / focus / workspace actually move.
        let mutable panelFingerprint = ""
        while server.Running do
            let nowLoopMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            let busy = presentBusy server nowLoopMs
            // Fold in repaints requested by protocol handlers this iteration.
            if server.CompositorState.FrameRequested then
                server.CompositorState.FrameRequested <- false
                server.NeedsFrame <- true
            // A builtin window that dirtied itself (menus, applets, portal dialogs)
            // needs a composite too. Only windows the scene actually draws count -
            // an off-screen one keeps NeedsRedraw set and would spin the loop.
            if not server.NeedsFrame && builtinNeedsRepaint server then server.NeedsFrame <- true
            // Keep the --screenshot harness advancing until it has captured its frame.
            let screenshotWarmup = not screenshotSaved && screenshotPath.IsSome
            if screenshotWarmup then server.NeedsFrame <- true

            // Block until something happens. 0 = we owe a frame right now; a short
            // poll while scanout is busy; otherwise sleep until the next timer
            // (Dispatch clamps to the nearest deadline, so this is ~250ms max).
            // Key repeat is driven from this loop, so it needs its own cadence.
            let timeout =
                if server.NeedsFrame && not busy && not screenshotWarmup then 0
                elif server.RepeatKeycode.IsSome || screenshotWarmup then 8
                elif server.NeedsFrame && busy then
                    // A real page flip wakes us via the DRM fd; only deadline-based
                    // pacing (no completion event) needs a short poll.
                    if presentBusyTimed server nowLoopMs then 8 else 1000
                else 1000
            // Poll for events - this handles client connections and data via io_uring callbacks
            loop.Dispatch(timeout) |> ignore

            // Bring up the X11 WM half once Xwayland is ready (one-shot; connecting
            // earlier would block on the X setup before Xwayland has sent it).
            if not xwmAttempted && Composit.Xwayland.Ready then
                xwmAttempted <- true
                Composit.XwaylandWm.Trace <- (System.Environment.GetEnvironmentVariable "COMPOSIT_XWM_TRACE" = "1")
                Composit.XwaylandWm.start loop Composit.Xwayland.WmFd |> ignore
            Composit.XwaylandWm.pump ()

            // Process display events (new clients)
            wlDisplay.FlushClients()

            // Process remote desktop input
            processWsInput server
            processStreamInput server

            // Process keyboard repeat
            match server.RepeatKeycode with
            | Some keycode ->
                let now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                if now >= server.RepeatNextTime then
                    // Re-deliver via the routing chokepoint (no repeat-timer reset).
                    let time = uint32 (now &&& 0xFFFFFFFFL)
                    deliverKey server time keycode true false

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

            // Update desktop panel window list from unified scene stack. Rebuilding
            // this allocates a list per call, so it is gated on a cheap fingerprint
            // of everything the taskbar actually shows.
            if not noPanel then
                let focusedId = server.FocusedWindow |> Option.map SceneWindow.id
                let fingerprint =
                    let sb = System.Text.StringBuilder()
                    sb.Append(server.CurrentWorkspace).Append('|')
                      .Append(defaultArg (focusedId |> Option.map string) "-").Append('|') |> ignore
                    for sw in server.SceneStack do
                        if isOnCurrentWorkspace server sw then
                            sb.Append(SceneWindow.id sw).Append(':').Append(SceneWindow.title sw).Append(';') |> ignore
                    sb.Append('#') |> ignore
                    for sw in server.HiddenWindows do
                        if workspaceOf server sw = server.CurrentWorkspace then
                            sb.Append(SceneWindow.id sw).Append(':').Append(SceneWindow.title sw).Append(';') |> ignore
                    sb.ToString()
                if fingerprint <> panelFingerprint then
                  panelFingerprint <- fingerprint
                  requestFrame server
                  let windowInfos =
                    // Live windows on this workspace, then this workspace's minimized
                    // ones (clicking a minimized taskbar entry restores it).
                    let visible = server.SceneStack |> List.filter (isOnCurrentWorkspace server)
                    let minimized =
                        server.HiddenWindows
                        |> List.filter (fun sw -> workspaceOf server sw = server.CurrentWorkspace)
                    (visible @ minimized)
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
                  Composit.Shell.Apps.DesktopPanel.updateWindows windowInfos
                  Composit.Applets.SystemState.WindowCount <- windowInfos.Length
                // Keep System Settings' Display pane current. These are plain
                // mutables read at draw time, so they stay outside the fingerprint
                // gate - a resolution change doesn't move any taskbar entry.
                Composit.Applets.SystemState.Resolution <- (server.ScreenWidth, server.ScreenHeight)
                Composit.Applets.SystemState.DisplayMode <-
                    if server.UseDrm then "DRM display"
                    elif server.WsServer.IsSome then "Streaming"
                    else "Headless"

            // Render frame - only when something asked for one and scanout is free.
            let renderedThisIteration =
                if server.NeedsFrame && not (presentBusy server (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())) then
                    server.NeedsFrame <- false
                    renderFrame server
                    true
                else false

            // Screenshots asked for from other threads are served here, on the GL thread.
            if renderedThisIteration || server.NeedsFrame = false then serveScreenshotRequests server

            // Process screencopy frames after rendering (copies framebuffer to client buffers)
            // Only readback from GPU if there are pending screencopy requests
            let hasPendingScreencopy = server.CompositorState.PendingScreencopyFrames |> List.exists (fun f -> f.CopyRequested && not f.Ready)
            if hasPendingScreencopy then readbackIfNeeded server
            match server.HeadlessFramebuffer with
            | Some fb ->
                processScreencopyFrames server.Clients server.CompositorState fb server.ScreenWidth server.ScreenHeight
                // Send screencopy responses to clients
                for (client, _, _) in server.Clients do
                    flushClient client
            | None -> ()

            // Encode and stream video frame
            match server.Encoder with
            | Some encoderBackend ->
                let videoNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                // Only run the encoder when something is actually watching (the loop
                // now ticks at 60Hz, so without this it would encode for nobody).
                let hasConsumer =
                    (server.WebRtcSender |> Option.exists (fun s -> s.HasConnectedViewer)) ||
                    (server.StreamServer |> Option.exists (fun s -> s.ClientCount > 0)) ||
                    (server.WsServer |> Option.exists (fun w -> w.HasClients))
                // Nothing new was composited this iteration, so there is nothing new
                // to encode - the FBO still holds the frame we already sent.
                if not renderedThisIteration || not hasConsumer || videoNowMs - lastVideoSendMs < 16L then () else  // cap to ~60fps
                lastVideoSendMs <- videoNowMs
                let ts = uint32 (videoNowMs &&& 0xFFFFFFFFL)
                let wsOpt = server.WsServer
                let streamOpt = server.StreamServer
                let sendVideo (nalData: byte[]) (isKey: bool) =
                    match wsOpt with
                    | Some ws -> ws.SendFrame(nalData, isKey, ts)
                    | None -> ()
                    match streamOpt with
                    | Some stream when stream.ClientCount > 0 -> stream.SendFrame(nalData, isKey, ts)
                    | _ -> ()
                    match server.WebRtcSender with
                    | Some sender -> sender.SendVideoFrame(nalData, isKey)
                    | None -> ()
                match encoderBackend with
                | GlNvenc pipeline ->
                    let requestedKeyframe = wsOpt |> Option.exists (fun ws -> ws.ConsumeKeyframeRequest())
                    let allKeyframes = wsOpt |> Option.exists (fun ws -> ws.NeedsAllKeyframes)
                    if requestedKeyframe then
                        printfn "[encode] Keyframe requested for new client"
                    if requestedKeyframe || allKeyframes then
                        pipeline.Encoder.RequestKeyframe()
                    // Blit main FBO → flipped texture (Y-flip for NVENC)
                    match gpuBackend with
                    | Some gpu -> gpu.GetFlippedTexture() |> ignore
                    | None -> ()
                    let nalData = Composit.NvencEncoder.encodeGlDirect pipeline
                    if nalData.Length > 0 then
                        let isKey = pipeline.Encoder.LastFrameWasKeyframe
                        if isKey && (requestedKeyframe || not allKeyframes) then
                            printfn "[encode] IDR frame sent (%d bytes)" nalData.Length
                        sendVideo nalData isKey
                | GpuNvenc pipeline ->
                    let requestedKeyframe = wsOpt |> Option.exists (fun ws -> ws.ConsumeKeyframeRequest())
                    let allKeyframes = wsOpt |> Option.exists (fun ws -> ws.NeedsAllKeyframes)
                    if requestedKeyframe || allKeyframes then
                        pipeline.Encoder.RequestKeyframe()
                    match pipeline.GlResource with
                    | Some _ ->
                        // Zero-copy GL interop path: encode directly from FBO texture
                        let nalData = Composit.NvencEncoder.encodeFromGlTexture pipeline
                        if nalData.Length > 0 then
                            sendVideo nalData pipeline.Encoder.LastFrameWasKeyframe
                    | None ->
                        // Fallback: CPU readback → CUDA kernel → NVENC
                        readbackIfNeeded server  // GL render modes leave the frame in the FBO
                        match server.HeadlessFramebuffer with
                        | Some fb ->
                            let nalData = Composit.NvencEncoder.encodeWithCuda pipeline fb
                            if nalData.Length > 0 then
                                sendVideo nalData pipeline.Encoder.LastFrameWasKeyframe
                        | None -> ()
                | IntelVaapi encoder ->
                    // Intel hardware path: BGRA from framebuffer → VA surface → H.264
                    readbackIfNeeded server  // GL render modes leave the frame in the FBO
                    match server.HeadlessFramebuffer with
                    | Some fb ->
                        let requestedKeyframe = wsOpt |> Option.exists (fun ws -> ws.ConsumeKeyframeRequest())
                        let allKeyframes = wsOpt |> Option.exists (fun ws -> ws.NeedsAllKeyframes)
                        if requestedKeyframe || allKeyframes then
                            encoder.RequestKeyframe()
                        let nalData = encoder.Encode(fb)
                        if nalData.Length > 0 then
                            sendVideo nalData encoder.LastFrameWasKeyframe
                    | None -> ()
                | CpuFfmpeg encoder ->
                    // CPU path: encode from headless framebuffer
                    readbackIfNeeded server  // GL render modes leave the frame in the FBO
                    match server.HeadlessFramebuffer with
                    | Some fb ->
                        let requestedKeyframe = wsOpt |> Option.exists (fun ws -> ws.ConsumeKeyframeRequest())
                        let allKeyframes = wsOpt |> Option.exists (fun ws -> ws.NeedsAllKeyframes)
                        if requestedKeyframe || allKeyframes then
                            encoder.RequestKeyframe()
                        let nalData = encoder.Encode(fb)
                        if nalData.Length > 0 then
                            sendVideo nalData encoder.LastFrameWasKeyframe
                    | None -> ()
            | None -> ()

            match server.WsServer with
            | Some ws when renderedThisIteration && ws.NeedsBitmapFallback && server.FrameCount % 6UL = 0UL ->
                let ts = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
                readbackIfNeeded server
                match server.HeadlessFramebuffer with
                | Some fb -> ws.SendBitmapFrame(fb, server.ScreenWidth, server.ScreenHeight, ts)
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
        match server.StreamServer with
        | Some stream -> (stream :> IDisposable).Dispose()
        | None -> ()
        match server.Encoder with
        | Some (GlNvenc pipeline) -> Composit.NvencEncoder.destroyGlNvencPipeline pipeline
        | Some (GpuNvenc pipeline) -> Composit.NvencEncoder.destroyGpuPipeline pipeline
        | Some (IntelVaapi enc) -> (enc :> IDisposable).Dispose()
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

        // Hand the session back: logind releases every device we still hold and
        // stops treating us as the session controller. The VT itself is restored to
        // text mode by DrmBackend.destroy above.
        match logindSession with
        | Some session -> session.ReleaseControl()
        | None -> ()

        printfn "[cleanup] Done!"
        0

    with ex ->
        printfn "[error] %s" ex.Message
        printfn "[error] %s" ex.StackTrace
        1
