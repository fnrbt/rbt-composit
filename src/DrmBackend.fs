/// DRM Backend - Real display output using KMS
///
/// This implements the actual DRM backend that can drive real displays.
module Composit.DrmBackend

open System
open System.Runtime.InteropServices
open FSharp.NativeInterop
open Composit.Drm
open Composit.Gbm
open Composit.WlCore
open Composit.Output

#nowarn "9"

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
    // Dumb buffer for CPU rendering (alternative to GBM)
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
    mutable Running: bool
    FrameSignal: WlSignal<DrmOutputState>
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
        drmModePageFlip(drmFd, crtcId, fbId, uint32 PageFlipFlags.Event, 0n)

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

    /// Initialize a DRM output
    let initOutput (drmFd: int) (gbm: GbmDevice) (connId: uint32) (crtcId: uint32) (mode: DrmMode) =
        printfn "[drm] Initializing output: %dx%d@%dHz on connector %d, crtc %d"
            mode.HDisplay mode.VDisplay (mode.VRefresh / 1000) connId crtcId

        // Create GBM surface for double buffering
        match GbmSurface.create gbm mode.HDisplay mode.VDisplay DrmFormat.XRGB8888 (int (GbmUsage.Scanout ||| GbmUsage.Rendering)) with
        | None ->
            printfn "[drm] Failed to create GBM surface"
            None
        | Some surface ->
            // Get first buffer
            match GbmBo.create gbm mode.HDisplay mode.VDisplay DrmFormat.XRGB8888 (int (GbmUsage.Scanout ||| GbmUsage.Write)) with
            | None ->
                printfn "[drm] Failed to create GBM buffer"
                GbmSurface.destroy surface
                None
            | Some bo ->
                // Create framebuffer
                match createFbFromBo drmFd bo with
                | None ->
                    printfn "[drm] Failed to create framebuffer"
                    GbmBo.destroy bo
                    GbmSurface.destroy surface
                    None
                | Some fbId ->
                    // Set mode
                    let ret = setCrtcMode drmFd crtcId fbId connId mode
                    if ret <> 0 then
                        printfn "[drm] Failed to set mode: %d" ret
                        drmModeRmFB(drmFd, fbId) |> ignore
                        GbmBo.destroy bo
                        GbmSurface.destroy surface
                        None
                    else
                        printfn "[drm] Mode set successfully"
                        // Also create a dumb buffer for CPU rendering (more compatible)
                        let dumbHandle, dumbPitch, dumbSize, dumbPtr, dumbFb =
                            match createDumbBuffer drmFd mode.HDisplay mode.VDisplay with
                            | Some (h, p, s, ptr, fb) -> h, p, s, ptr, fb
                            | None -> 0u, 0, 0UL, 0n, 0u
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
                            CurrentBo = Some bo
                            NextBo = None
                            CurrentFb = fbId
                            NextFb = 0u
                            WaitingForFlip = false
                            DumbHandle = dumbHandle
                            DumbPitch = dumbPitch
                            DumbSize = dumbSize
                            DumbPtr = dumbPtr
                            DumbFb = dumbFb
                        }

/// Open DRM backend
let tryCreate () : DrmBackendState option =
    let devices = DrmBackendImpl.findDrmDevices()
    if devices.IsEmpty then
        printfn "[drm] No DRM devices found"
        None
    else
        let devicePath = devices.Head
        printfn "[drm] Opening %s" devicePath

        match DrmDevice.tryOpen devicePath with
        | None ->
            printfn "[drm] Failed to open DRM device"
            None
        | Some dev ->
            printfn "[drm] Opened DRM device: %s (atomic=%b)" dev.Name dev.UseAtomic

            // Create GBM device
            match GbmDevice.create dev.Fd with
            | None ->
                printfn "[drm] Failed to create GBM device"
                DrmDevice.close dev
                None
            | Some gbm ->
                printfn "[drm] Created GBM device"

                // Scan for connected outputs
                let connectors = DrmBackendImpl.scanConnectors dev.Fd
                let crtcs = DrmBackendImpl.getCrtcIds dev.Fd

                printfn "[drm] Found %d connectors, %d CRTCs" connectors.Length crtcs.Length

                // Find connected connectors with modes
                let connected =
                    connectors
                    |> List.filter (fun (_, _, _, status, modes, _) ->
                        status = ConnectorStatus.Connected && not modes.IsEmpty)

                if connected.IsEmpty then
                    printfn "[drm] No connected outputs with modes"
                    GbmDevice.destroy gbm
                    DrmDevice.close dev
                    None
                else
                    // Initialize first connected output
                    let (connId, connType, typeId, _, modes, possibleCrtcs) = connected.Head
                    let preferredMode =
                        modes
                        |> List.tryFind (fun m -> m.Type &&& DrmMode.Type.PREFERRED <> 0u)
                        |> Option.defaultValue modes.Head

                    printfn "[drm] Using connector %d (%A-%d) with mode %s"
                        connId connType typeId preferredMode.Name

                    // Find available CRTC
                    let crtcId =
                        crtcs
                        |> List.tryHead
                        |> Option.defaultValue 0u

                    if crtcId = 0u then
                        printfn "[drm] No CRTC available"
                        GbmDevice.destroy gbm
                        DrmDevice.close dev
                        None
                    else
                        match DrmBackendImpl.initOutput dev.Fd gbm connId crtcId preferredMode with
                        | None ->
                            GbmDevice.destroy gbm
                            DrmDevice.close dev
                            None
                        | Some output ->
                            Some {
                                DrmFd = dev.Fd
                                GbmDevice = gbm
                                Outputs = [output]
                                Running = true
                                FrameSignal = WlSignal()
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

/// Swap buffers and present to display (synchronous using mode set)
/// Call this AFTER eglSwapBuffers to present the rendered frame
let swapBuffers (state: DrmBackendState) (output: DrmOutputState) =
    // Lock the front buffer from GBM surface (EGL already rendered to it)
    match GbmSurface.lockFrontBuffer output.GbmSurface with
    | None ->
        printfn "[drm] Failed to lock front buffer"
        false
    | Some newBo ->
        match DrmBackendImpl.createFbFromBo state.DrmFd newBo with
        | None ->
            printfn "[drm] Failed to create FB from locked buffer"
            GbmSurface.releaseBuffer output.GbmSurface newBo
            false
        | Some newFbId ->
            // Use synchronous mode set instead of async page flip for reliable display
            let ret = DrmBackendImpl.setModeSync state.DrmFd output.Crtc.Id newFbId
                        output.Connector.Id output.Mode
            if ret = 0 then
                // Clean up old buffer
                match output.CurrentBo with
                | Some oldBo ->
                    if output.CurrentFb <> 0u then
                        Drm.Native.drmModeRmFB(state.DrmFd, output.CurrentFb) |> ignore
                    GbmSurface.releaseBuffer output.GbmSurface oldBo
                | None -> ()
                // Set new as current
                output.CurrentBo <- Some newBo
                output.CurrentFb <- newFbId
                true
            else
                printfn "[drm] Mode set failed: %d" ret
                Drm.Native.drmModeRmFB(state.DrmFd, newFbId) |> ignore
                GbmSurface.releaseBuffer output.GbmSurface newBo
                false

/// Handle page flip completion
let onPageFlipComplete (drmFd: int) (output: DrmOutputState) =
    // Release old buffer back to GBM surface
    match output.CurrentBo with
    | Some oldBo ->
        if output.CurrentFb <> 0u then
            Drm.Native.drmModeRmFB(drmFd, output.CurrentFb) |> ignore
        GbmSurface.releaseBuffer output.GbmSurface oldBo
    | None -> ()

    // Promote next to current
    output.CurrentBo <- output.NextBo
    output.CurrentFb <- output.NextFb
    output.NextBo <- None
    output.NextFb <- 0u
    output.WaitingForFlip <- false

/// Destroy backend
let destroy (state: DrmBackendState) =
    for output in state.Outputs do
        // Release any locked buffers back to surface before destroying
        match output.CurrentBo with
        | Some bo ->
            if output.CurrentFb <> 0u then
                Drm.Native.drmModeRmFB(state.DrmFd, output.CurrentFb) |> ignore
            GbmSurface.releaseBuffer output.GbmSurface bo
        | None -> ()
        match output.NextBo with
        | Some bo ->
            if output.NextFb <> 0u then
                Drm.Native.drmModeRmFB(state.DrmFd, output.NextFb) |> ignore
            GbmSurface.releaseBuffer output.GbmSurface bo
        | None -> ()
        GbmSurface.destroy output.GbmSurface

    GbmDevice.destroy state.GbmDevice
    Drm.Native.close(state.DrmFd) |> ignore
