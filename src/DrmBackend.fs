/// DRM Backend - Real display output using KMS
///
/// This implements the actual DRM backend that can drive real displays.
module Composit.DrmBackend

open System
open System.Runtime.InteropServices
open FSharp.NativeInterop
open Composit.Drm
open Composit.Gbm
open Rbt.EventLoop.WlCore
open Composit.Output

#nowarn "9"

/// Copy the packed compositor image to a possibly padded dumb-buffer mapping.
let copyPackedToDumb (pixels: byte[]) (destination: nativeint) pitch width height =
    let rowBytes = width * 4
    let dst = Span<byte>(NativePtr.toVoidPtr (NativePtr.ofNativeInt<byte> destination), pitch * (height - 1) + rowBytes)
    for row in 0 .. height - 1 do
        pixels.AsSpan(row * rowBytes, rowBytes).CopyTo(dst.Slice(row * pitch, rowBytes))

// ============================================================================
// Native Helpers
// ============================================================================

module private Native =
    [<DllImport("libc", SetLastError = true)>]
    extern int read(int fd, nativeint buf, unativeint count)

    [<DllImport("libc", SetLastError = true)>]
    extern int write(int fd, nativeint buf, unativeint count)

    [<DllImport("libc")>]
    extern int isatty(int fd)

    [<DllImport("libc", EntryPoint = "ioctl")>]
    extern int ioctl_int(int fd, uint64 request, int arg)

    [<DllImport("libc", EntryPoint = "ioctl")>]
    extern int ioctl_ptr(int fd, uint64 request, nativeint arg)

    // VT ioctls
    let VT_OPENQRY = 0x5600UL
    let VT_GETSTATE = 0x5603UL
    let VT_ACTIVATE = 0x5606UL
    let VT_WAITACTIVE = 0x5607UL
    let VT_SETMODE = 0x5602UL
    let VT_RELDISP = 0x5605UL
    let KDSETMODE = 0x4B3AUL
    let KDGETMODE = 0x4B3BUL
    let KD_TEXT = 0
    let KD_GRAPHICS = 1
    // Keyboard mode: put the VT keyboard in K_OFF while we own the seat so
    // keystrokes don't also reach the console line discipline (where Ctrl+C
    // would SIGINT us, Ctrl+Z suspend us, etc). We read input from evdev via
    // libinput, which is unaffected. Restore K_UNICODE on exit.
    let KDSKBMODE = 0x4B45UL
    let K_UNICODE = 3
    let K_OFF = 4

    // DRM device paths
    let DRM_DIR = "/dev/dri"

// ============================================================================
// DRM Resource Structures (for marshaling)
// ============================================================================

// drmModeRes struct layout from libdrm (64-bit):
// typedef struct _drmModeRes {
//     int count_fbs;        // offset 0
//     uint32_t *fbs;        // offset 8 (aligned to 8)
//     int count_crtcs;      // offset 16
//     uint32_t *crtcs;      // offset 24
//     int count_connectors; // offset 32
//     uint32_t *connectors; // offset 40
//     int count_encoders;   // offset 48
//     uint32_t *encoders;   // offset 56
//     uint32_t min_width, max_width;   // offset 64, 68
//     uint32_t min_height, max_height; // offset 72, 76
// }
[<Struct; StructLayout(LayoutKind.Explicit)>]
type private DrmModeRes =
    [<FieldOffset(0)>]  val mutable count_fbs: int
    [<FieldOffset(8)>]  val mutable fb_id_ptr: nativeint
    [<FieldOffset(16)>] val mutable count_crtcs: int
    [<FieldOffset(24)>] val mutable crtc_id_ptr: nativeint
    [<FieldOffset(32)>] val mutable count_connectors: int
    [<FieldOffset(40)>] val mutable connector_id_ptr: nativeint
    [<FieldOffset(48)>] val mutable count_encoders: int
    [<FieldOffset(56)>] val mutable encoder_id_ptr: nativeint
    [<FieldOffset(64)>] val mutable min_width: int
    [<FieldOffset(68)>] val mutable max_width: int
    [<FieldOffset(72)>] val mutable min_height: int
    [<FieldOffset(76)>] val mutable max_height: int

// drmModeConnector struct layout from libdrm (64-bit):
// connector_id, encoder_id, connector_type, connector_type_id: 0,4,8,12
// connection: 16, mmWidth: 20, mmHeight: 24, subpixel: 28
// count_modes: 32, modes: 40, count_props: 48, props: 56
// prop_values: 64, count_encoders: 72, encoders: 80
[<Struct; StructLayout(LayoutKind.Explicit)>]
type private DrmModeConnector =
    [<FieldOffset(0)>]  val mutable connector_id: uint32
    [<FieldOffset(4)>]  val mutable encoder_id: uint32
    [<FieldOffset(8)>]  val mutable connector_type: uint32
    [<FieldOffset(12)>] val mutable connector_type_id: uint32
    [<FieldOffset(16)>] val mutable connection: uint32
    [<FieldOffset(20)>] val mutable mm_width: uint32
    [<FieldOffset(24)>] val mutable mm_height: uint32
    [<FieldOffset(28)>] val mutable subpixel: uint32
    [<FieldOffset(32)>] val mutable count_modes: int
    [<FieldOffset(40)>] val mutable modes_ptr: nativeint
    [<FieldOffset(48)>] val mutable count_props: int
    [<FieldOffset(56)>] val mutable props_ptr: nativeint
    [<FieldOffset(64)>] val mutable prop_values_ptr: nativeint
    [<FieldOffset(72)>] val mutable count_encoders: int
    [<FieldOffset(80)>] val mutable encoders_ptr: nativeint

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private DrmModeModeInfo =
    val mutable clock: uint32
    val mutable hdisplay: uint16
    val mutable hsync_start: uint16
    val mutable hsync_end: uint16
    val mutable htotal: uint16
    val mutable hskew: uint16
    val mutable vdisplay: uint16
    val mutable vsync_start: uint16
    val mutable vsync_end: uint16
    val mutable vtotal: uint16
    val mutable vscan: uint16
    val mutable vrefresh: uint32
    val mutable flags: uint32
    val mutable type_: uint32
    [<MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)>]
    val mutable name: string

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private DrmModeEncoder =
    val mutable encoder_id: uint32
    val mutable encoder_type: uint32
    val mutable crtc_id: uint32
    val mutable possible_crtcs: uint32
    val mutable possible_clones: uint32

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private DrmModeCrtc =
    val mutable crtc_id: uint32
    val mutable fb_id: uint32
    val mutable x: uint32
    val mutable y: uint32
    val mutable width: uint32
    val mutable height: uint32
    val mutable mode_valid: int
    val mutable mode: DrmModeModeInfo
    val mutable gamma_size: int

// ============================================================================
// DRM Output State
// ============================================================================

type DrmOutputState = {
    Connector: DrmConnector
    Crtc: DrmCrtc
    Mode: DrmMode
    GbmSurface: GbmSurface
    mutable CurrentBo: GbmBo option
    mutable NextBo: GbmBo option
    mutable CurrentFb: uint32
    mutable NextFb: uint32
    mutable WaitingForFlip: bool
    /// When the driver rejects drmModePageFlip we fall back to a blocking mode set,
    /// which gives us no completion event. We still want vblank-ish pacing, so the
    /// output is parked as "waiting" until this Unix-ms deadline (see `flipPending`).
    mutable FlipFallbackUntilMs: int64
    /// First successful frame does a full mode set; later frames page flip
    mutable ModeSet: bool
    /// DRM framebuffer ID per GBM BO (the surface's swapchain BOs cycle, so
    /// AddFB2 once per BO instead of add/remove every frame)
    FbCache: System.Collections.Generic.Dictionary<nativeint, uint32>
    // Dumb buffer for CPU rendering (fallback when EGL is unavailable)
    mutable DumbHandle: uint32
    mutable DumbPitch: int
    mutable DumbSize: uint64
    mutable DumbPtr: nativeint
    mutable DumbFb: uint32
}

// ============================================================================
// DRM Backend
// ============================================================================

type DrmBackendState = {
    DrmFd: int
    GbmDevice: GbmDevice
    Outputs: DrmOutputState list
    /// EGL context on the GBM surface (Some = GLES-direct scanout, None = dumb-buffer CPU path)
    mutable Egl: Composit.Egl.EglState option
    /// Controlling-terminal fd kept open to restore KD_TEXT on shutdown (-1 if not a VT)
    mutable TtyFd: int
    mutable Running: bool
    FrameSignal: WlSignal<DrmOutputState>
    /// Device number of the card, so logind's PauseDevice/ResumeDevice signals
    /// (which identify devices by major:minor) can be matched to this backend.
    DevMajor: uint32
    DevMinor: uint32
    /// True when logind opened the card for us (Session.TakeDevice) and therefore
    /// owns DRM master on our behalf.
    ViaLogind: bool
    /// Set between PauseDevice and ResumeDevice: another VT has the display, we
    /// hold no DRM master, and every ioctl on the card would fail. Nothing may be
    /// rendered or flipped while this is true.
    mutable Paused: bool
}

module DrmBackendImpl =
    open Drm.Native

    /// Find available DRM devices
    let findDrmDevices () =
        [0..15]
        |> List.map (fun i -> sprintf "/dev/dri/card%d" i)
        |> List.filter System.IO.File.Exists

    /// Create a dumb buffer for CPU rendering
    let createDumbBuffer (drmFd: int) (width: int) (height: int) : (uint32 * int * uint64 * nativeint * uint32) option =
        let mutable create = Unchecked.defaultof<DrmModeCreateDumb>
        create.width <- uint32 width
        create.height <- uint32 height
        create.bpp <- 32u
        create.flags <- 0u

        if ioctl_create_dumb(drmFd, DRM_IOCTL_MODE_CREATE_DUMB, &create) <> 0 then
            printfn "[drm] Failed to create dumb buffer"
            None
        else
            printfn "[drm] Created dumb buffer: handle=%d pitch=%d size=%d" create.handle create.pitch create.size

            // Create framebuffer from the dumb buffer
            let mutable fbId = 0u
            if drmModeAddFB(drmFd, uint32 width, uint32 height, 24u, 32u, create.pitch, create.handle, &fbId) <> 0 then
                printfn "[drm] Failed to add dumb FB"
                let mutable destroy = Unchecked.defaultof<DrmModeDestroyDumb>
                destroy.handle <- create.handle
                ioctl_destroy_dumb(drmFd, DRM_IOCTL_MODE_DESTROY_DUMB, &destroy) |> ignore
                None
            else
                // Map the buffer for CPU access
                let mutable map = Unchecked.defaultof<DrmModeMapDumb>
                map.handle <- create.handle

                if ioctl_map_dumb(drmFd, DRM_IOCTL_MODE_MAP_DUMB, &map) <> 0 then
                    printfn "[drm] Failed to map dumb buffer"
                    drmModeRmFB(drmFd, fbId) |> ignore
                    let mutable destroy = Unchecked.defaultof<DrmModeDestroyDumb>
                    destroy.handle <- create.handle
                    ioctl_destroy_dumb(drmFd, DRM_IOCTL_MODE_DESTROY_DUMB, &destroy) |> ignore
                    None
                else
                    let ptr = mmap(0n, create.size, PROT_READ ||| PROT_WRITE, MAP_SHARED, drmFd, int64 map.offset)
                    if ptr = -1n then
                        printfn "[drm] Failed to mmap dumb buffer"
                        drmModeRmFB(drmFd, fbId) |> ignore
                        let mutable destroy = Unchecked.defaultof<DrmModeDestroyDumb>
                        destroy.handle <- create.handle
                        ioctl_destroy_dumb(drmFd, DRM_IOCTL_MODE_DESTROY_DUMB, &destroy) |> ignore
                        None
                    else
                        printfn "[drm] Dumb buffer mapped at %x, FB=%d" (int64 ptr) fbId
                        Some (create.handle, int create.pitch, create.size, ptr, fbId)

    /// Convert kernel mode to our mode type
    let private convertMode (m: DrmModeModeInfo) : DrmMode =
        {
            Clock = int m.clock
            HDisplay = int m.hdisplay
            HSyncStart = int m.hsync_start
            HSyncEnd = int m.hsync_end
            HTotal = int m.htotal
            HSkew = int m.hskew
            VDisplay = int m.vdisplay
            VSyncStart = int m.vsync_start
            VSyncEnd = int m.vsync_end
            VTotal = int m.vtotal
            VScan = int m.vscan
            VRefresh = int m.vrefresh
            Flags = m.flags
            Type = m.type_
            Name = if isNull m.name then "" else m.name.TrimEnd('\000')
        }

    /// Read modes from connector
    let private readModes (modesPtr: nativeint) count : DrmMode list =
        if modesPtr = 0n || count = 0 then []
        else
            let modeSize = Marshal.SizeOf<DrmModeModeInfo>()
            [0..count-1]
            |> List.map (fun i ->
                let ptr = modesPtr + nativeint (i * modeSize)
                let m = Marshal.PtrToStructure<DrmModeModeInfo>(ptr)
                convertMode m)

    /// Scan for connected outputs
    let scanConnectors (drmFd: int) : (uint32 * ConnectorType * int * ConnectorStatus * DrmMode list * uint32) list =
        let resPtr = drmModeGetResources(drmFd)
        if resPtr = 0n then []
        else
            try
                let res = Marshal.PtrToStructure<DrmModeRes>(resPtr)
                let connectorIds =
                    if res.connector_id_ptr = 0n || res.count_connectors = 0 then []
                    else
                        [0..res.count_connectors-1]
                        |> List.map (fun i ->
                            Marshal.ReadInt32(res.connector_id_ptr, i * 4) |> uint32)

                connectorIds |> List.choose (fun connId ->
                    let connPtr = drmModeGetConnector(drmFd, connId)
                    if connPtr = 0n then None
                    else
                        try
                            let conn = Marshal.PtrToStructure<DrmModeConnector>(connPtr)
                            let status =
                                match conn.connection with
                                | 1u -> ConnectorStatus.Connected
                                | 2u -> ConnectorStatus.Disconnected
                                | _ -> ConnectorStatus.Unknown
                            let modes = readModes conn.modes_ptr conn.count_modes
                            let connType = enum<ConnectorType>(int conn.connector_type)

                            // Get encoder to find possible CRTCs
                            let possibleCrtcs =
                                if conn.encoder_id > 0u then
                                    let encPtr = drmModeGetEncoder(drmFd, conn.encoder_id)
                                    if encPtr = 0n then 0xFFFFFFFFu
                                    else
                                        try
                                            let enc = Marshal.PtrToStructure<DrmModeEncoder>(encPtr)
                                            enc.possible_crtcs
                                        finally
                                            drmModeFreeEncoder(encPtr)
                                else 0xFFFFFFFFu

                            Some (connId, connType, int conn.connector_type_id, status, modes, possibleCrtcs)
                        finally
                            drmModeFreeConnector(connPtr))
            finally
                drmModeFreeResources(resPtr)

    /// Get CRTC IDs
    let getCrtcIds (drmFd: int) : uint32 list =
        let resPtr = drmModeGetResources(drmFd)
        if resPtr = 0n then []
        else
            try
                let res = Marshal.PtrToStructure<DrmModeRes>(resPtr)
                if res.crtc_id_ptr = 0n || res.count_crtcs = 0 then []
                else
                    [0..res.count_crtcs-1]
                    |> List.map (fun i ->
                        Marshal.ReadInt32(res.crtc_id_ptr, i * 4) |> uint32)
            finally
                drmModeFreeResources(resPtr)

    /// Create a framebuffer from GBM buffer
    let createFbFromBo (drmFd: int) (bo: GbmBo) : uint32 option =
        let info = GbmBo.getInfo bo
        let mutable fbId = 0u

        let handles = Array.zeroCreate<uint32> 4
        let strides = Array.zeroCreate<uint32> 4
        let offsets = Array.zeroCreate<uint32> 4

        for i in 0..info.PlaneCount-1 do
            handles.[i] <- info.Handles.[i]
            strides.[i] <- uint32 info.Strides.[i]
            offsets.[i] <- uint32 info.Offsets.[i]

        let ret = drmModeAddFB2(drmFd, uint32 info.Width, uint32 info.Height, info.Format,
                                handles, strides, offsets, &fbId, 0u)
        if ret = 0 then Some fbId else None

    /// Set mode on a CRTC (legacy API)
    let setCrtcMode (drmFd: int) (crtcId: uint32) (fbId: uint32) (connId: uint32) (mode: DrmMode) =
        // Encode mode to native struct
        let mutable nativeMode = DrmModeModeInfo()
        nativeMode.clock <- uint32 mode.Clock
        nativeMode.hdisplay <- uint16 mode.HDisplay
        nativeMode.hsync_start <- uint16 mode.HSyncStart
        nativeMode.hsync_end <- uint16 mode.HSyncEnd
        nativeMode.htotal <- uint16 mode.HTotal
        nativeMode.hskew <- uint16 mode.HSkew
        nativeMode.vdisplay <- uint16 mode.VDisplay
        nativeMode.vsync_start <- uint16 mode.VSyncStart
        nativeMode.vsync_end <- uint16 mode.VSyncEnd
        nativeMode.vtotal <- uint16 mode.VTotal
        nativeMode.vscan <- uint16 mode.VScan
        nativeMode.vrefresh <- uint32 mode.VRefresh
        nativeMode.flags <- mode.Flags
        nativeMode.type_ <- mode.Type
        nativeMode.name <- mode.Name

        let connectors = [| connId |]
        let modePtr = Marshal.AllocHGlobal(Marshal.SizeOf<DrmModeModeInfo>())
        try
            Marshal.StructureToPtr(nativeMode, modePtr, false)
            drmModeSetCrtc(drmFd, crtcId, fbId, 0u, 0u, connectors, 1, modePtr)
        finally
            Marshal.FreeHGlobal(modePtr)

    /// Request page flip
    let pageFlip (drmFd: int) (crtcId: uint32) (fbId: uint32) =
        drmModePageFlip(drmFd, crtcId, fbId, uint32 PageFlipFlags.Event, nativeint crtcId)

    /// Set mode synchronously (useful for reliable display updates)
    let setModeSync (drmFd: int) (crtcId: uint32) (fbId: uint32) (connId: uint32) (mode: DrmMode) =
        let mutable nativeMode = Unchecked.defaultof<DrmModeModeInfo>
        nativeMode.clock <- uint32 mode.Clock
        nativeMode.hdisplay <- uint16 mode.HDisplay
        nativeMode.hsync_start <- uint16 mode.HSyncStart
        nativeMode.hsync_end <- uint16 mode.HSyncEnd
        nativeMode.htotal <- uint16 mode.HTotal
        nativeMode.hskew <- uint16 mode.HSkew
        nativeMode.vdisplay <- uint16 mode.VDisplay
        nativeMode.vsync_start <- uint16 mode.VSyncStart
        nativeMode.vsync_end <- uint16 mode.VSyncEnd
        nativeMode.vtotal <- uint16 mode.VTotal
        nativeMode.vscan <- uint16 mode.VScan
        nativeMode.vrefresh <- uint32 mode.VRefresh
        nativeMode.flags <- mode.Flags
        nativeMode.type_ <- mode.Type
        nativeMode.name <- mode.Name

        let connectors = [| connId |]
        let modePtr = Marshal.AllocHGlobal(Marshal.SizeOf<DrmModeModeInfo>())
        try
            Marshal.StructureToPtr(nativeMode, modePtr, false)
            drmModeSetCrtc(drmFd, crtcId, fbId, 0u, 0u, connectors, 1, modePtr)
        finally
            Marshal.FreeHGlobal(modePtr)

    /// Initialize a DRM output: create the GBM swapchain surface. The first frame
    /// (GL path via presentGlFrame, or the dumb-buffer fallback set up in tryCreate)
    /// performs the initial mode set.
    let initOutput (drmFd: int) (gbm: GbmDevice) (connId: uint32) (crtcId: uint32) (mode: DrmMode) =
        printfn "[drm] Initializing output: %dx%d@%dHz on connector %d, crtc %d"
            mode.HDisplay mode.VDisplay (mode.VRefresh / 1000) connId crtcId

        // Create GBM surface for double buffering
        match GbmSurface.create gbm mode.HDisplay mode.VDisplay DrmFormat.XRGB8888 (int (GbmUsage.Scanout ||| GbmUsage.Rendering)) with
        | None ->
            printfn "[drm] Failed to create GBM surface"
            None
        | Some surface ->
            Some {
                Connector = {
                    Id = connId
                    ConnectorType = ConnectorType.Unknown
                    TypeId = 0
                    Status = ConnectorStatus.Connected
                    PossibleCrtcs = 0xFFFFFFFFu
                    Modes = [mode]
                    PhyWidth = 0
                    PhyHeight = 0
                    Edid = None
                    Props = Props.connectorProps
                    Crtc = None
                }
                Crtc = {
                    Id = crtcId
                    Index = 0
                    Props = Props.crtcProps
                    Primary = None
                    Cursor = None
                    ModeId = 0u
                    GammaLut = 0u
                    Active = true
                }
                Mode = mode
                GbmSurface = surface
                CurrentBo = None
                NextBo = None
                CurrentFb = 0u
                NextFb = 0u
                WaitingForFlip = false
                FlipFallbackUntilMs = 0L
                ModeSet = false
                FbCache = System.Collections.Generic.Dictionary<nativeint, uint32>()
                DumbHandle = 0u
                DumbPitch = 0
                DumbSize = 0UL
                DumbPtr = 0n
                DumbFb = 0u
            }

/// Put the controlling terminal into graphics mode so the console (text,
/// cursor blink, kernel messages) stops drawing over our scanout buffer.
/// Returns the tty fd to restore on shutdown, or -1 when not on a VT.
let private setupVt () : int =
    let fd = Drm.Native.openFile("/dev/tty", 2 (* O_RDWR *))
    if fd < 0 then -1
    else
        if Native.ioctl_int(fd, Native.KDSETMODE, Native.KD_GRAPHICS) = 0 then
            printfn "[drm] VT switched to graphics mode"
            // Mute the console keyboard so keystrokes don't leak to the line
            // discipline (Ctrl+C/Z/\\ would otherwise signal us). libinput/evdev
            // is unaffected. Best-effort; restored in restoreVt.
            if Native.ioctl_int(fd, Native.KDSKBMODE, Native.K_OFF) = 0 then
                printfn "[drm] VT keyboard muted (K_OFF)"
            fd
        else
            // Not a virtual console (e.g. launched over ssh) - that's fine
            Drm.Native.close(fd) |> ignore
            -1

let private restoreVt (ttyFd: int) =
    if ttyFd >= 0 then
        Native.ioctl_int(ttyFd, Native.KDSKBMODE, Native.K_UNICODE) |> ignore
        Native.ioctl_int(ttyFd, Native.KDSETMODE, Native.KD_TEXT) |> ignore
        Drm.Native.close(ttyFd) |> ignore

/// Open DRM backend: picks the first card with a connected output we can master,
/// sets up the GBM swapchain and tries to bring up EGL/GLES on it. Falls back to
/// a CPU-rendered dumb buffer when EGL is unavailable.
let tryCreate () : DrmBackendState option =
    let devices = DrmBackendImpl.findDrmDevices()
    if devices.IsEmpty then
        printfn "[drm] No DRM devices found"
        None
    else
        // Give a card back the way we got it: logind's devices go through
        // ReleaseDevice so it stops accounting for them, everything else is a plain
        // close.
        let closeDevice (dev: DrmDevice) (viaLogind: bool) =
            if viaLogind then
                match Composit.Logind.current with
                | Some s when s.CloseDevice dev.Fd -> ()
                | _ -> DrmDevice.close dev
            else DrmDevice.close dev

        // Try each card until one has a connected output and grants us DRM master.
        // With logind the card arrives already open and already mastered (it drops
        // and restores master for us around VT switches), so drmSetMaster - which
        // only works while our VT is in the foreground - is skipped entirely.
        let tryDevice (devicePath: string) =
            let opened =
                match Composit.Logind.current with
                | Some session ->
                    match session.TakeDevicePath devicePath with
                    | Ok (fd, inactive) ->
                        match DrmDevice.fromFd fd devicePath with
                        | Some dev -> Some(dev, true, inactive)
                        | None -> session.CloseDevice fd |> ignore; None
                    | Error e ->
                        printfn "[drm] %s: logind TakeDevice failed (%s) — opening it directly" devicePath e
                        DrmDevice.tryOpen devicePath |> Option.map (fun dev -> dev, false, false)
                | None -> DrmDevice.tryOpen devicePath |> Option.map (fun dev -> dev, false, false)
            match opened with
            | None -> None
            | Some (dev, viaLogind, inactive) ->
                if not viaLogind && Drm.Native.drmIsMaster(dev.Fd) = 0 && Drm.Native.drmSetMaster(dev.Fd) <> 0 then
                    printfn "[drm] %s: another process is DRM master, skipping" devicePath
                    closeDevice dev viaLogind
                    None
                else
                    if inactive then
                        printfn "[drm] %s: logind handed it over paused — the session is not on the foreground VT" devicePath
                    let connected =
                        DrmBackendImpl.scanConnectors dev.Fd
                        |> List.filter (fun (_, _, _, status, modes, _) ->
                            status = ConnectorStatus.Connected && not modes.IsEmpty)
                    if connected.IsEmpty then
                        printfn "[drm] %s: no connected outputs" devicePath
                        closeDevice dev viaLogind
                        None
                    else
                        printfn "[drm] Using %s: %s (atomic=%b, logind=%b)" devicePath dev.Name dev.UseAtomic viaLogind
                        Some (dev, connected, viaLogind, inactive)

        match devices |> List.tryPick tryDevice with
        | None ->
            printfn "[drm] No usable DRM device (no connected outputs or no master)"
            None
        | Some (dev, connected, viaLogind, inactive) ->
            // Create GBM device
            match GbmDevice.create dev.Fd with
            | None ->
                printfn "[drm] Failed to create GBM device"
                closeDevice dev viaLogind
                None
            | Some gbm ->
                let crtcs = DrmBackendImpl.getCrtcIds dev.Fd

                // Initialize first connected output
                let (connId, connType, typeId, _, modes, _possibleCrtcs) = connected.Head
                let preferredMode =
                    modes
                    |> List.tryFind (fun m -> m.Type &&& DrmMode.Type.PREFERRED <> 0u)
                    |> Option.defaultValue modes.Head

                printfn "[drm] Using connector %d (%A-%d) with mode %s"
                    connId connType typeId preferredMode.Name

                let crtcId = crtcs |> List.tryHead |> Option.defaultValue 0u

                if crtcId = 0u then
                    printfn "[drm] No CRTC available"
                    GbmDevice.destroy gbm
                    closeDevice dev viaLogind
                    None
                else
                    match DrmBackendImpl.initOutput dev.Fd gbm connId crtcId preferredMode with
                    | None ->
                        GbmDevice.destroy gbm
                        closeDevice dev viaLogind
                        None
                    | Some output ->
                        // Try GLES on the GBM surface (direct GPU scanout).
                        // COMPOSIT_NO_EGL=1 skips EGL to force the native CPU
                        // dumb-buffer compositing path (renderer rasterizes the
                        // whole scene on the CPU, no GL) — for testing that path
                        // and for systems where GL is broken/absent.
                        let egl =
                            if System.Environment.GetEnvironmentVariable "COMPOSIT_NO_EGL" = "1" then
                                printfn "[drm] COMPOSIT_NO_EGL=1 — skipping EGL, using CPU dumb-buffer compositing"
                                None
                            else
                                Composit.Egl.initFromGbm gbm.Handle output.GbmSurface.Handle
                                    preferredMode.HDisplay preferredMode.VDisplay
                        match egl with
                        | Some _ ->
                            printfn "[drm] GLES-direct scanout enabled (GBM + EGL)"
                        | None ->
                            // CPU fallback: dumb buffer, mode set immediately
                            printfn "[drm] EGL unavailable, falling back to CPU dumb-buffer rendering"
                            match DrmBackendImpl.createDumbBuffer dev.Fd preferredMode.HDisplay preferredMode.VDisplay with
                            | Some (h, p, s, ptr, fb) ->
                                output.DumbHandle <- h
                                output.DumbPitch <- p
                                output.DumbSize <- s
                                output.DumbPtr <- ptr
                                output.DumbFb <- fb
                                let ret = DrmBackendImpl.setCrtcMode dev.Fd crtcId fb connId preferredMode
                                if ret <> 0 then printfn "[drm] Initial mode set (dumb) failed: %d" ret
                                else output.ModeSet <- true
                            | None ->
                                printfn "[drm] Dumb buffer creation failed too; no way to display"

                        if egl.IsNone && output.DumbPtr = 0n then
                            GbmSurface.destroy output.GbmSurface
                            GbmDevice.destroy gbm
                            closeDevice dev viaLogind
                            None
                        else
                            let major, minor =
                                Composit.Logind.deviceNumber dev.Path |> Option.defaultValue (0u, 0u)
                            Some {
                                DrmFd = dev.Fd
                                GbmDevice = gbm
                                Outputs = [output]
                                Egl = egl
                                TtyFd = setupVt ()
                                Running = true
                                FrameSignal = WlSignal()
                                DevMajor = major
                                DevMinor = minor
                                ViaLogind = viaLogind
                                Paused = inactive
                            }

/// Render a solid color to framebuffer
let renderSolidColor (state: DrmBackendState) (output: DrmOutputState) (r: byte) (g: byte) (b: byte) =
    match output.CurrentBo with
    | None -> ()
    | Some bo ->
        // Map the buffer
        match GbmBo.map bo 0 0 output.Mode.HDisplay output.Mode.VDisplay (int GbmTransfer.Write) with
        | None -> printfn "[drm] Failed to map buffer"
        | Some (ptr, stride, mapData) ->
            // Fill with color (XRGB8888 format)
            let pixel = uint32 b ||| (uint32 g <<< 8) ||| (uint32 r <<< 16) ||| 0xFF000000u
            for y in 0..output.Mode.VDisplay-1 do
                let rowPtr = ptr + nativeint (y * stride)
                for x in 0..output.Mode.HDisplay-1 do
                    NativePtr.set (NativePtr.ofNativeInt<uint32> rowPtr) x pixel
            GbmBo.unmap bo mapData

/// Get (or create and cache) the DRM framebuffer for a GBM BO.
let private fbForBo (state: DrmBackendState) (output: DrmOutputState) (bo: GbmBo) : uint32 option =
    match output.FbCache.TryGetValue bo.Handle with
    | true, fb -> Some fb
    | _ ->
        match DrmBackendImpl.createFbFromBo state.DrmFd bo with
        | Some fb ->
            output.FbCache.[bo.Handle] <- fb
            Some fb
        | None -> None

/// Pacing interval used when the driver refuses async page flips.
let flipFallbackIntervalMs = 16

let mutable private pageFlipFallbackWarned = false

/// True while this output must not be repainted yet: either a real page flip is in
/// flight (completion arrives on the DRM fd), or we are inside the synthetic
/// post-`setModeSync` pacing window. Self-clears once that window expires.
let flipPending (output: DrmOutputState) (nowMs: int64) : bool =
    if not output.WaitingForFlip then false
    elif output.FlipFallbackUntilMs = 0L then true
    elif nowMs >= output.FlipFallbackUntilMs then
        output.WaitingForFlip <- false
        output.FlipFallbackUntilMs <- 0L
        false
    else true

/// logind revoked the card (a VT switch is starting): stop scanning out. Any page
/// flip still in flight will never complete - we hold no master - so the pending
/// buffer goes straight back to the swapchain and the output stops counting as
/// busy. Call PauseDeviceComplete once this returns; the switch waits on it.
let pause (state: DrmBackendState) =
    if not state.Paused then
        state.Paused <- true
        for output in state.Outputs do
            match output.NextBo with
            | Some bo -> GbmSurface.releaseBuffer output.GbmSurface bo
            | None -> ()
            output.NextBo <- None
            output.NextFb <- 0u
            output.WaitingForFlip <- false
            output.FlipFallbackUntilMs <- 0L
        printfn "[drm] paused (VT switched away)"

/// logind handed the card back: master is ours again, but the CRTC now holds
/// whatever the other session left there, so the next frame has to do a full mode
/// set rather than a page flip. DRM framebuffers and the EGL/GBM surface survive a
/// master drop, so nothing else needs rebuilding.
let resume (state: DrmBackendState) =
    if state.Paused then
        state.Paused <- false
        for output in state.Outputs do
            output.ModeSet <- false
            output.WaitingForFlip <- false
            output.FlipFallbackUntilMs <- 0L
        printfn "[drm] resumed (VT switched back)"

/// Present the frame just rendered into the GBM surface. Call AFTER eglSwapBuffers.
/// First frame does a blocking mode set; later frames request an async page flip
/// (completion arrives on the DRM fd; call handlePageFlipComplete from the event loop).
let presentGlFrame (state: DrmBackendState) (output: DrmOutputState) : bool =
    // Paused = another VT owns the display. Every mode set / page flip would fail
    // with EACCES, and the blocking-setModeSync fallback below would hammer it.
    if state.Paused then false else
    match GbmSurface.lockFrontBuffer output.GbmSurface with
    | None ->
        printfn "[drm] Failed to lock front buffer"
        false
    | Some newBo ->
        match fbForBo state output newBo with
        | None ->
            printfn "[drm] Failed to create FB from locked buffer"
            GbmSurface.releaseBuffer output.GbmSurface newBo
            false
        | Some newFbId ->
            if not output.ModeSet then
                let ret = DrmBackendImpl.setCrtcMode state.DrmFd output.Crtc.Id newFbId
                            output.Connector.Id output.Mode
                if ret = 0 then
                    printfn "[drm] Mode set on first GL frame (FB %d)" newFbId
                    output.ModeSet <- true
                    output.CurrentBo <- Some newBo
                    output.CurrentFb <- newFbId
                    true
                else
                    printfn "[drm] Initial mode set failed: %d" ret
                    GbmSurface.releaseBuffer output.GbmSurface newBo
                    false
            else
                let ret = DrmBackendImpl.pageFlip state.DrmFd output.Crtc.Id newFbId
                if ret = 0 then
                    output.NextBo <- Some newBo
                    output.NextFb <- newFbId
                    output.WaitingForFlip <- true
                    true
                else
                    // Page flip rejected (driver quirk) - blocking mode set keeps us
                    // going, but gives no flip completion event. Warn once, then pace
                    // ourselves off a ~16ms deadline so we don't mode-set in a spin.
                    if not pageFlipFallbackWarned then
                        pageFlipFallbackWarned <- true
                        printfn "[drm] drmModePageFlip rejected (ret=%d errno=%d) - falling back to blocking setModeSync, paced at ~%dms"
                            ret (System.Runtime.InteropServices.Marshal.GetLastWin32Error()) flipFallbackIntervalMs
                    let ret = DrmBackendImpl.setModeSync state.DrmFd output.Crtc.Id newFbId output.Connector.Id output.Mode
                    if ret <> 0 then
                        GbmSurface.releaseBuffer output.GbmSurface newBo
                        false
                    else
                        match output.CurrentBo with
                        | Some oldBo -> GbmSurface.releaseBuffer output.GbmSurface oldBo
                        | None -> ()
                        output.CurrentBo <- Some newBo
                        output.CurrentFb <- newFbId
                        output.WaitingForFlip <- true
                        output.FlipFallbackUntilMs <-
                            System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + int64 flipFallbackIntervalMs
                        true

/// Handle page flip completion: the new buffer is now scanned out, so the old
/// one can go back into the GBM surface's swapchain. FBs stay cached per-BO.
let handlePageFlipComplete (output: DrmOutputState) =
    match output.CurrentBo with
    | Some oldBo -> GbmSurface.releaseBuffer output.GbmSurface oldBo
    | None -> ()

    // Promote next to current
    output.CurrentBo <- output.NextBo
    output.CurrentFb <- output.NextFb
    output.NextBo <- None
    output.NextFb <- 0u
    output.WaitingForFlip <- false
    output.FlipFallbackUntilMs <- 0L

/// Destroy backend
let destroy (state: DrmBackendState) =
    // Tear down EGL before releasing the GBM surface it was created on
    match state.Egl with
    | Some egl -> Composit.Egl.cleanup egl
    | None -> ()
    state.Egl <- None

    for output in state.Outputs do
        // Release any locked buffers back to surface before destroying
        match output.CurrentBo with
        | Some bo -> GbmSurface.releaseBuffer output.GbmSurface bo
        | None -> ()
        match output.NextBo with
        | Some bo -> GbmSurface.releaseBuffer output.GbmSurface bo
        | None -> ()
        for KeyValue(_, fb) in output.FbCache do
            Drm.Native.drmModeRmFB(state.DrmFd, fb) |> ignore
        output.FbCache.Clear()
        if output.DumbFb <> 0u then
            Drm.Native.drmModeRmFB(state.DrmFd, output.DumbFb) |> ignore
        GbmSurface.destroy output.GbmSurface

    GbmDevice.destroy state.GbmDevice
    restoreVt state.TtyFd
    // A logind-owned card is handed back with ReleaseDevice (which also closes our
    // fd); anything we opened ourselves is just closed.
    match (if state.ViaLogind then Composit.Logind.current else None) with
    | Some session when session.CloseDevice state.DrmFd -> ()
    | _ -> Drm.Native.close(state.DrmFd) |> ignore
