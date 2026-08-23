/// DRM/KMS Backend - Linux Direct Rendering Manager
///
/// This module implements display output using the Linux DRM/KMS subsystem.
///
/// ## Key Concepts
///
/// **DRM (Direct Rendering Manager)**: Kernel subsystem managing GPUs
/// **KMS (Kernel Mode Setting)**: Part of DRM that handles display configuration
/// **GBM (Generic Buffer Management)**: Abstraction for GPU buffer allocation
///
/// ## Display Pipeline
///
/// ```
/// Framebuffer → Plane → CRTC → Encoder → Connector → Monitor
///     │           │       │        │          │
///   pixels    scaling  timing   signal    physical
///   in RAM    position  gen    convert      port
/// ```
///
/// ## Object Hierarchy
///
/// - **Connector**: Physical port (HDMI, DP, etc.) - has EDID, modes
/// - **Encoder**: Signal converter (not directly usable, kernel picks)
/// - **CRTC**: Display timing generator - one per independent display
/// - **Plane**: Image layer - primary (main), cursor, overlay
/// - **Framebuffer**: Pixel buffer registered with KMS
///
module Composit.Drm

open System
open System.Runtime.InteropServices
open FSharp.NativeInterop

#nowarn "9"  // Unverifiable IL (native interop)

// ============================================================================
// DRM Constants and Enums
// ============================================================================

/// DRM device capabilities (DRM_CAP_*)
[<RequireQualifiedAccess>]
module DrmCap =
    let DUMB_BUFFER = 0x1UL
    let VBLANK_HIGH_CRTC = 0x2UL
    let DUMB_PREFERRED_DEPTH = 0x3UL
    let DUMB_PREFER_SHADOW = 0x4UL
    let PRIME = 0x5UL
    let TIMESTAMP_MONOTONIC = 0x6UL
    let ASYNC_PAGE_FLIP = 0x7UL
    let CURSOR_WIDTH = 0x8UL
    let CURSOR_HEIGHT = 0x9UL
    let ADDFB2_MODIFIERS = 0x10UL
    let PAGE_FLIP_TARGET = 0x11UL
    let CRTC_IN_VBLANK_EVENT = 0x12UL
    let SYNCOBJ = 0x13UL
    let SYNCOBJ_TIMELINE = 0x14UL
    let ATOMIC_ASYNC_PAGE_FLIP = 0x15UL

/// DRM client capabilities (DRM_CLIENT_CAP_*)
[<RequireQualifiedAccess>]
module DrmClientCap =
    let STEREO_3D = 1UL
    let UNIVERSAL_PLANES = 2UL
    let ATOMIC = 3UL
    let ASPECT_RATIO = 4UL
    let WRITEBACK_CONNECTORS = 5UL
    let CURSOR_PLANE_HOTSPOT = 6UL

/// Plane types (DRM_PLANE_TYPE_*)
type PlaneType =
    | Overlay = 0
    | Primary = 1
    | Cursor = 2

/// Connector status (drm_mode_connection)
type ConnectorStatus =
    | Connected = 1
    | Disconnected = 2
    | Unknown = 3

/// Connector types (DRM_MODE_CONNECTOR_*)
type ConnectorType =
    | Unknown = 0
    | VGA = 1
    | DVII = 2
    | DVID = 3
    | DVIA = 4
    | Composite = 5
    | SVIDEO = 6
    | LVDS = 7
    | Component = 8
    | NinePinDIN = 9
    | DisplayPort = 10
    | HDMIA = 11
    | HDMIB = 12
    | TV = 13
    | EDP = 14
    | VIRTUAL = 15
    | DSI = 16
    | DPI = 17
    | WRITEBACK = 18
    | SPI = 19
    | USB = 20

/// Page flip flags (DRM_MODE_PAGE_FLIP_*)
[<Flags>]
type PageFlipFlags =
    | Event = 0x01
    | Async = 0x02
    | TargetAbsolute = 0x04
    | TargetRelative = 0x08

/// Atomic commit flags (DRM_MODE_ATOMIC_*)
[<Flags>]
type AtomicFlags =
    | TestOnly = 0x0100
    | Nonblock = 0x0200
    | AllowModeset = 0x0400

// ============================================================================
// Common Pixel Formats (DRM_FORMAT_*)
// ============================================================================

/// DRM fourcc pixel formats
[<RequireQualifiedAccess>]
module DrmFormat =
    // Utility to create fourcc from string
    let fourcc (s: string) =
        uint32 s.[0] ||| (uint32 s.[1] <<< 8) ||| (uint32 s.[2] <<< 16) ||| (uint32 s.[3] <<< 24)

    // 8-bit RGB
    let RGB332 = fourcc "RG8 "
    let BGR233 = fourcc "BG8 "

    // 16-bit RGB
    let XRGB4444 = fourcc "XR12"
    let XBGR4444 = fourcc "XB12"
    let ARGB4444 = fourcc "AR12"
    let ABGR4444 = fourcc "AB12"
    let XRGB1555 = fourcc "XR15"
    let XBGR1555 = fourcc "XB15"
    let ARGB1555 = fourcc "AR15"
    let ABGR1555 = fourcc "AB15"
    let RGB565 = fourcc "RG16"
    let BGR565 = fourcc "BG16"

    // 24-bit RGB
    let RGB888 = fourcc "RG24"
    let BGR888 = fourcc "BG24"

    // 32-bit RGB (most common)
    let XRGB8888 = fourcc "XR24"  // 24-bit color, 8-bit padding
    let XBGR8888 = fourcc "XB24"
    let RGBX8888 = fourcc "RX24"
    let BGRX8888 = fourcc "BX24"
    let ARGB8888 = fourcc "AR24"  // 24-bit color + 8-bit alpha
    let ABGR8888 = fourcc "AB24"
    let RGBA8888 = fourcc "RA24"
    let BGRA8888 = fourcc "BA24"

    // 10-bit RGB
    let XRGB2101010 = fourcc "XR30"
    let XBGR2101010 = fourcc "XB30"
    let ARGB2101010 = fourcc "AR30"
    let ABGR2101010 = fourcc "AB30"

    /// Format name for debugging
    let name fmt =
        let c i = char ((fmt >>> (i * 8)) &&& 0xFFu)
        sprintf "%c%c%c%c" (c 0) (c 1) (c 2) (c 3)

/// Buffer format modifiers (tiling, compression, etc.)
[<RequireQualifiedAccess>]
module DrmModifier =
    let INVALID = 0xFFFFFFFFFFFFFFFFUL
    let LINEAR = 0UL
    // Vendor-specific modifiers would go here (Intel, AMD, etc.)

// ============================================================================
// Display Mode
// ============================================================================

/// Display mode timing parameters
///
/// Horizontal timing: |<- hdisplay ->|<- hsync_start - hdisplay ->|<- hsync_end - hsync_start ->|<- htotal - hsync_end ->|
///                    |   visible    |      front porch          |         sync pulse          |      back porch        |
///
/// Same pattern for vertical timing (vdisplay, vsync_start, etc.)
[<Struct>]
type DrmMode = {
    /// Pixel clock in kHz
    Clock: int
    /// Horizontal visible pixels
    HDisplay: int
    /// Horizontal sync start
    HSyncStart: int
    /// Horizontal sync end
    HSyncEnd: int
    /// Total horizontal pixels (including blanking)
    HTotal: int
    /// Horizontal skew (rare, usually 0)
    HSkew: int
    /// Vertical visible lines
    VDisplay: int
    /// Vertical sync start
    VSyncStart: int
    /// Vertical sync end
    VSyncEnd: int
    /// Total vertical lines (including blanking)
    VTotal: int
    /// Vertical scan (rare, usually 0)
    VScan: int
    /// Vertical refresh rate in mHz (millihertz)
    VRefresh: int
    /// Mode flags (interlace, doublescan, etc.)
    Flags: uint32
    /// Mode type (preferred, driver, userdef)
    Type: uint32
    /// Mode name (e.g., "1920x1080")
    Name: string
}

module DrmMode =
    /// Mode flags
    [<RequireQualifiedAccess>]
    module Flags =
        let PHSYNC = 1u <<< 0      // + horizontal sync
        let NHSYNC = 1u <<< 1      // - horizontal sync
        let PVSYNC = 1u <<< 2      // + vertical sync
        let NVSYNC = 1u <<< 3      // - vertical sync
        let INTERLACE = 1u <<< 4
        let DBLSCAN = 1u <<< 5
        let CSYNC = 1u <<< 6
        let PCSYNC = 1u <<< 7
        let NCSYNC = 1u <<< 8
        let HSKEW = 1u <<< 9
        let DBLCLK = 1u <<< 12
        let CLKDIV2 = 1u <<< 13

    /// Mode types
    [<RequireQualifiedAccess>]
    module Type =
        let PREFERRED = 1u <<< 3
        let USERDEF = 1u <<< 5
        let DRIVER = 1u <<< 6

    /// Calculate refresh rate from mode timings
    let refreshHz (mode: DrmMode) =
        if mode.HTotal > 0 && mode.VTotal > 0 then
            float mode.Clock * 1000.0 / float (mode.HTotal * mode.VTotal)
        else 0.0

    /// Create a standard mode
    let create width height refreshMhz =
        let htotal = width + width / 10   // ~10% blanking
        let vtotal = height + height / 20 // ~5% blanking
        let clock = htotal * vtotal * refreshMhz / 1000
        {
            Clock = clock
            HDisplay = width; HSyncStart = width + 48; HSyncEnd = width + 112; HTotal = htotal; HSkew = 0
            VDisplay = height; VSyncStart = height + 3; VSyncEnd = height + 6; VTotal = vtotal; VScan = 0
            VRefresh = refreshMhz
            Flags = Flags.NHSYNC ||| Flags.NVSYNC
            Type = Type.DRIVER
            Name = sprintf "%dx%d" width height
        }

// ============================================================================
// KMS Object Properties
// ============================================================================

/// Property value types
type PropType =
    | Range of min: uint64 * max: uint64
    | Enum of values: (string * uint64) list
    | Blob
    | Bitmask of bits: (string * uint64) list
    | Object of objType: uint32
    | SignedRange of min: int64 * max: int64

/// A KMS property definition
type DrmProperty = {
    Id: uint32
    Name: string
    Type: PropType
    Flags: uint32
    Immutable: bool
}

/// Standard connector properties
type ConnectorProps = {
    CrtcId: uint32 option          // Which CRTC drives this connector
    Dpms: uint32 option            // Display Power Management
    LinkStatus: uint32 option      // Link training status
    ContentType: uint32 option     // Content type hint
    MaxBpc: uint32 option          // Max bits per channel
    Colorspace: uint32 option      // Color primaries
    HdrOutputMetadata: uint32 option
    Edid: uint32 option            // EDID blob property (read-only)
}

/// Standard CRTC properties
type CrtcProps = {
    Active: uint32 option          // Enable/disable (atomic)
    ModeId: uint32 option          // Mode blob (atomic)
    GammaLut: uint32 option        // Gamma table blob
    GammaLutSize: uint32 option    // Gamma table size (read-only)
    DegammaLut: uint32 option      // Degamma (pre-gamma)
    CtmId: uint32 option           // Color transformation matrix
    VrrEnabled: uint32 option      // Variable refresh rate
    OutFencePtr: uint32 option     // Sync file output
}

/// Standard plane properties
type PlaneProps = {
    Type: uint32 option            // PRIMARY, CURSOR, OVERLAY
    FbId: uint32 option            // Framebuffer object
    CrtcId: uint32 option          // Which CRTC
    SrcX: uint32 option            // Source rect (16.16 fixed)
    SrcY: uint32 option
    SrcW: uint32 option
    SrcH: uint32 option
    CrtcX: uint32 option           // Dest rect (integer)
    CrtcY: uint32 option
    CrtcW: uint32 option
    CrtcH: uint32 option
    InFenceFd: uint32 option       // GPU sync input
    FbDamageClips: uint32 option   // Partial update regions
    Rotation: uint32 option        // Transform (0, 90, 180, 270, flip)
    InFormats: uint32 option       // Supported formats blob (read-only)
    HotspotX: uint32 option        // Cursor hotspot
    HotspotY: uint32 option
}

module Props =
    let empty<'T> : 'T = Unchecked.defaultof<'T>

    let connectorProps = {
        CrtcId = None; Dpms = None; LinkStatus = None; ContentType = None
        MaxBpc = None; Colorspace = None; HdrOutputMetadata = None; Edid = None
    }

    let crtcProps = {
        Active = None; ModeId = None; GammaLut = None; GammaLutSize = None
        DegammaLut = None; CtmId = None; VrrEnabled = None; OutFencePtr = None
    }

    let planeProps = {
        Type = None; FbId = None; CrtcId = None
        SrcX = None; SrcY = None; SrcW = None; SrcH = None
        CrtcX = None; CrtcY = None; CrtcW = None; CrtcH = None
        InFenceFd = None; FbDamageClips = None; Rotation = None
        InFormats = None; HotspotX = None; HotspotY = None
    }

// ============================================================================
// KMS Objects
// ============================================================================

/// A hardware plane (image layer)
type DrmPlane = {
    /// KMS object ID
    Id: uint32
    /// Plane type (primary, cursor, overlay)
    PlaneType: PlaneType
    /// Bitmask of CRTCs this plane can be used with
    PossibleCrtcs: uint32
    /// Supported pixel formats with modifiers
    Formats: (uint32 * uint64 list) list
    /// Property IDs
    Props: PlaneProps
    /// Currently attached framebuffer
    mutable CurrentFb: uint32 option
    /// Queued framebuffer (awaiting flip)
    mutable QueuedFb: uint32 option
}

/// A CRTC (display timing generator)
type DrmCrtc = {
    /// KMS object ID
    Id: uint32
    /// Index in CRTC array (for possible_crtcs bitmask)
    Index: int
    /// Property IDs
    Props: CrtcProps
    /// Assigned primary plane
    mutable Primary: DrmPlane option
    /// Assigned cursor plane
    mutable Cursor: DrmPlane option
    /// Current mode blob ID (atomic)
    mutable ModeId: uint32
    /// Current gamma LUT blob ID
    mutable GammaLut: uint32
    /// Active state
    mutable Active: bool
}

/// A physical connector (port)
type DrmConnector = {
    /// KMS object ID
    Id: uint32
    /// Connector type (HDMI, DP, etc.)
    ConnectorType: ConnectorType
    /// Type index (e.g., "HDMI-1" = HDMI type, index 1)
    TypeId: int
    /// Current connection status
    mutable Status: ConnectorStatus
    /// Bitmask of possible CRTCs (from encoders)
    PossibleCrtcs: uint32
    /// Available display modes
    mutable Modes: DrmMode list
    /// Physical size in mm (from EDID)
    mutable PhyWidth: int
    mutable PhyHeight: int
    /// EDID data
    mutable Edid: byte[] option
    /// Property IDs
    Props: ConnectorProps
    /// Assigned CRTC
    mutable Crtc: DrmCrtc option
}

module DrmConnector =
    /// Generate connector name (e.g., "HDMI-A-1", "DP-2")
    let name (conn: DrmConnector) =
        let typeName =
            match conn.ConnectorType with
            | ConnectorType.Unknown -> "Unknown"
            | ConnectorType.VGA -> "VGA"
            | ConnectorType.DVII -> "DVI-I"
            | ConnectorType.DVID -> "DVI-D"
            | ConnectorType.DVIA -> "DVI-A"
            | ConnectorType.Composite -> "Composite"
            | ConnectorType.SVIDEO -> "S-Video"
            | ConnectorType.LVDS -> "LVDS"
            | ConnectorType.Component -> "Component"
            | ConnectorType.NinePinDIN -> "DIN"
            | ConnectorType.DisplayPort -> "DP"
            | ConnectorType.HDMIA -> "HDMI-A"
            | ConnectorType.HDMIB -> "HDMI-B"
            | ConnectorType.TV -> "TV"
            | ConnectorType.EDP -> "eDP"
            | ConnectorType.VIRTUAL -> "Virtual"
            | ConnectorType.DSI -> "DSI"
            | ConnectorType.DPI -> "DPI"
            | ConnectorType.WRITEBACK -> "Writeback"
            | ConnectorType.SPI -> "SPI"
            | ConnectorType.USB -> "USB"
            | _ -> "Unknown"
        sprintf "%s-%d" typeName conn.TypeId

/// A KMS framebuffer object
type DrmFramebuffer = {
    /// KMS framebuffer ID
    Id: uint32
    /// Width in pixels
    Width: int
    /// Height in pixels
    Height: int
    /// Pixel format
    Format: uint32
    /// Format modifier (tiling, compression)
    Modifier: uint64
    /// DMA-BUF handles (up to 4 planes)
    Handles: uint32[]
    /// Byte strides per plane
    Strides: uint32[]
    /// Byte offsets per plane
    Offsets: uint32[]
}

// ============================================================================
// DRM Device State
// ============================================================================

/// DRM device capabilities
type DrmCapabilities = {
    HasDumbBuffer: bool
    HasPrime: bool
    HasAsyncPageFlip: bool
    HasAtomicAsyncPageFlip: bool
    HasAddfb2Modifiers: bool
    HasSyncobj: bool
    HasSyncobjTimeline: bool
    CursorWidth: int
    CursorHeight: int
    TimestampMonotonic: bool
}

/// DRM device state
type DrmDevice = {
    /// Device file descriptor
    Fd: int
    /// Device name (e.g., "i915", "amdgpu")
    Name: string
    /// Device path (e.g., "/dev/dri/card0")
    Path: string
    /// Capabilities
    Caps: DrmCapabilities
    /// Use atomic modesetting?
    UseAtomic: bool
    /// All CRTCs
    Crtcs: DrmCrtc[]
    /// All planes
    Planes: DrmPlane[]
    /// All connectors
    mutable Connectors: DrmConnector list
    /// Registered framebuffers
    mutable Framebuffers: Map<uint32, DrmFramebuffer>
}

// ============================================================================
// Atomic Modesetting Request
// ============================================================================

/// An atomic property change
type AtomicProperty = {
    ObjectId: uint32
    PropertyId: uint32
    Value: uint64
}

/// An atomic modesetting request (batch of property changes)
type AtomicRequest = {
    mutable Properties: AtomicProperty list
    mutable Blobs: (uint32 * byte[]) list  // (blob_id, data)
}

module AtomicRequest =
    let create () = { Properties = []; Blobs = [] }

    /// Add a property to the request
    let add objectId propId value (req: AtomicRequest) =
        req.Properties <- { ObjectId = objectId; PropertyId = propId; Value = value } :: req.Properties
        req

    /// Add property if property ID is Some
    let addOpt objectId propIdOpt value (req: AtomicRequest) =
        match propIdOpt with
        | Some propId -> add objectId propId value req
        | None -> req

    /// Set connector -> CRTC binding
    let setConnectorCrtc (conn: DrmConnector) (crtc: DrmCrtc option) (req: AtomicRequest) =
        let crtcId = crtc |> Option.map (fun c -> uint64 c.Id) |> Option.defaultValue 0UL
        addOpt conn.Id conn.Props.CrtcId crtcId req

    /// Set CRTC active state
    let setCrtcActive (crtc: DrmCrtc) active (req: AtomicRequest) =
        addOpt crtc.Id crtc.Props.Active (if active then 1UL else 0UL) req

    /// Set CRTC mode blob
    let setCrtcMode (crtc: DrmCrtc) modeId (req: AtomicRequest) =
        addOpt crtc.Id crtc.Props.ModeId (uint64 modeId) req

    /// Set plane framebuffer
    let setPlaneFb (plane: DrmPlane) (fb: DrmFramebuffer option) (req: AtomicRequest) =
        let fbId = fb |> Option.map (fun f -> uint64 f.Id) |> Option.defaultValue 0UL
        addOpt plane.Id plane.Props.FbId fbId req

    /// Set plane CRTC binding
    let setPlaneCrtc (plane: DrmPlane) (crtc: DrmCrtc option) (req: AtomicRequest) =
        let crtcId = crtc |> Option.map (fun c -> uint64 c.Id) |> Option.defaultValue 0UL
        addOpt plane.Id plane.Props.CrtcId crtcId req

    /// Set plane source rectangle (16.16 fixed point)
    let setPlaneSrc (plane: DrmPlane) x y w h (req: AtomicRequest) =
        req
        |> addOpt plane.Id plane.Props.SrcX (uint64 x <<< 16)
        |> addOpt plane.Id plane.Props.SrcY (uint64 y <<< 16)
        |> addOpt plane.Id plane.Props.SrcW (uint64 w <<< 16)
        |> addOpt plane.Id plane.Props.SrcH (uint64 h <<< 16)

    /// Set plane destination rectangle
    let setPlaneDst (plane: DrmPlane) x y w h (req: AtomicRequest) =
        req
        |> addOpt plane.Id plane.Props.CrtcX (uint64 x)
        |> addOpt plane.Id plane.Props.CrtcY (uint64 y)
        |> addOpt plane.Id plane.Props.CrtcW (uint64 w)
        |> addOpt plane.Id plane.Props.CrtcH (uint64 h)

// ============================================================================
// Native DRM Interop
// ============================================================================

module Native =
    [<DllImport("libc", SetLastError = true)>]
    extern int ioctl(int fd, uint64 request, nativeint arg)

    [<DllImport("libc", SetLastError = true)>]
    extern int close(int fd)

    [<DllImport("libc", SetLastError = true, EntryPoint = "open")>]
    extern int openFile([<MarshalAs(UnmanagedType.LPStr)>] string path, int flags)

    [<DllImport("libdrm.so.2", EntryPoint = "drmGetVersion")>]
    extern nativeint drmGetVersion(int fd)

    [<DllImport("libdrm.so.2", EntryPoint = "drmFreeVersion")>]
    extern void drmFreeVersion(nativeint version)

    [<DllImport("libdrm.so.2", EntryPoint = "drmGetCap")>]
    extern int drmGetCap(int fd, uint64 capability, uint64& value)

    [<DllImport("libdrm.so.2", EntryPoint = "drmSetClientCap")>]
    extern int drmSetClientCap(int fd, uint64 capability, uint64 value)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeGetResources")>]
    extern nativeint drmModeGetResources(int fd)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeFreeResources")>]
    extern void drmModeFreeResources(nativeint resources)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeGetPlaneResources")>]
    extern nativeint drmModeGetPlaneResources(int fd)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeFreePlaneResources")>]
    extern void drmModeFreePlaneResources(nativeint resources)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeGetConnector")>]
    extern nativeint drmModeGetConnector(int fd, uint32 connectorId)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeFreeConnector")>]
    extern void drmModeFreeConnector(nativeint connector)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeGetCrtc")>]
    extern nativeint drmModeGetCrtc(int fd, uint32 crtcId)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeFreeCrtc")>]
    extern void drmModeFreeCrtc(nativeint crtc)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeGetPlane")>]
    extern nativeint drmModeGetPlane(int fd, uint32 planeId)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeFreePlane")>]
    extern void drmModeFreePlane(nativeint plane)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeGetEncoder")>]
    extern nativeint drmModeGetEncoder(int fd, uint32 encoderId)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeFreeEncoder")>]
    extern void drmModeFreeEncoder(nativeint encoder)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeObjectGetProperties")>]
    extern nativeint drmModeObjectGetProperties(int fd, uint32 objectId, uint32 objectType)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeFreeObjectProperties")>]
    extern void drmModeFreeObjectProperties(nativeint props)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeGetProperty")>]
    extern nativeint drmModeGetProperty(int fd, uint32 propertyId)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeFreeProperty")>]
    extern void drmModeFreeProperty(nativeint prop)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeAtomicAlloc")>]
    extern nativeint drmModeAtomicAlloc()

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeAtomicFree")>]
    extern void drmModeAtomicFree(nativeint req)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeAtomicAddProperty")>]
    extern int drmModeAtomicAddProperty(nativeint req, uint32 objectId, uint32 propertyId, uint64 value)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeAtomicCommit")>]
    extern int drmModeAtomicCommit(int fd, nativeint req, uint32 flags, nativeint userData)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeCreatePropertyBlob")>]
    extern int drmModeCreatePropertyBlob(int fd, nativeint data, int length, uint32& id)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeDestroyPropertyBlob")>]
    extern int drmModeDestroyPropertyBlob(int fd, uint32 id)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeAddFB2WithModifiers")>]
    extern int drmModeAddFB2WithModifiers(int fd, uint32 width, uint32 height, uint32 format,
        uint32[] handles, uint32[] strides, uint32[] offsets, uint64[] modifiers, uint32& fbId, uint32 flags)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeAddFB2")>]
    extern int drmModeAddFB2(int fd, uint32 width, uint32 height, uint32 format,
        uint32[] handles, uint32[] strides, uint32[] offsets, uint32& fbId, uint32 flags)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeAddFB")>]
    extern int drmModeAddFB(int fd, uint32 width, uint32 height, uint32 depth, uint32 bpp, uint32 pitch, uint32 handle, uint32& fbId)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeRmFB")>]
    extern int drmModeRmFB(int fd, uint32 fbId)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeDirtyFB")>]
    extern int drmModeDirtyFB(int fd, uint32 fbId, nativeint clips, uint32 numClips)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModePageFlip")>]
    extern int drmModePageFlip(int fd, uint32 crtcId, uint32 fbId, uint32 flags, nativeint userData)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeSetCrtc")>]
    extern int drmModeSetCrtc(int fd, uint32 crtcId, uint32 fbId, uint32 x, uint32 y,
        uint32[] connectors, int count, nativeint mode)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeSetCursor2")>]
    extern int drmModeSetCursor2(int fd, uint32 crtcId, uint32 handle, uint32 width, uint32 height,
        int32 hotX, int32 hotY)

    [<DllImport("libdrm.so.2", EntryPoint = "drmModeMoveCursor")>]
    extern int drmModeMoveCursor(int fd, uint32 crtcId, int32 x, int32 y)

    [<DllImport("libdrm.so.2", EntryPoint = "drmHandleEvent")>]
    extern int drmHandleEvent(int fd, nativeint evctx)

    [<DllImport("libdrm.so.2", EntryPoint = "drmIsMaster")>]
    extern int drmIsMaster(int fd)

    [<DllImport("libdrm.so.2", EntryPoint = "drmSetMaster")>]
    extern int drmSetMaster(int fd)

    [<DllImport("libdrm.so.2", EntryPoint = "drmDropMaster")>]
    extern int drmDropMaster(int fd)

    [<DllImport("libdrm.so.2", EntryPoint = "drmPrimeFDToHandle")>]
    extern int drmPrimeFDToHandle(int fd, int primeFd, uint32& handle)

    [<DllImport("libdrm.so.2", EntryPoint = "drmPrimeHandleToFD")>]
    extern int drmPrimeHandleToFD(int fd, uint32 handle, uint32 flags, int& primeFd)

    [<DllImport("libdrm.so.2", EntryPoint = "drmCloseBufferHandle")>]
    extern int drmCloseBufferHandle(int fd, uint32 handle)

    // Dumb buffer structures
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type DrmModeCreateDumb =
        val mutable height: uint32
        val mutable width: uint32
        val mutable bpp: uint32
        val mutable flags: uint32
        val mutable handle: uint32
        val mutable pitch: uint32
        val mutable size: uint64

    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type DrmModeMapDumb =
        val mutable handle: uint32
        val mutable pad: uint32
        val mutable offset: uint64

    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type DrmModeDestroyDumb =
        val mutable handle: uint32

    // ioctl for dumb buffers
    [<DllImport("libc", EntryPoint = "ioctl", SetLastError = true)>]
    extern int ioctl_create_dumb(int fd, uint64 request, DrmModeCreateDumb& arg)

    [<DllImport("libc", EntryPoint = "ioctl", SetLastError = true)>]
    extern int ioctl_map_dumb(int fd, uint64 request, DrmModeMapDumb& arg)

    [<DllImport("libc", EntryPoint = "ioctl", SetLastError = true)>]
    extern int ioctl_destroy_dumb(int fd, uint64 request, DrmModeDestroyDumb& arg)

    // DRM ioctl numbers (from drm.h)
    // _IOWR('d', 0xB2, struct drm_mode_create_dumb) = 0xC02064B2
    let DRM_IOCTL_MODE_CREATE_DUMB = 0xC02064B2UL
    // _IOWR('d', 0xB3, struct drm_mode_map_dumb) = 0xC01064B3
    let DRM_IOCTL_MODE_MAP_DUMB = 0xC01064B3UL
    // _IOWR('d', 0xB4, struct drm_mode_destroy_dumb) = 0xC00464B4
    let DRM_IOCTL_MODE_DESTROY_DUMB = 0xC00464B4UL

    [<DllImport("libc")>]
    extern nativeint mmap(nativeint addr, uint64 length, int prot, int flags, int fd, int64 offset)

    [<DllImport("libc")>]
    extern int munmap(nativeint addr, uint64 length)

    let PROT_READ = 1
    let PROT_WRITE = 2
    let MAP_SHARED = 1

    // Object type constants for drmModeObjectGetProperties
    let DRM_MODE_OBJECT_CRTC = 0xcccccccc
    let DRM_MODE_OBJECT_CONNECTOR = 0xc0c0c0c0
    let DRM_MODE_OBJECT_ENCODER = 0xe0e0e0e0
    let DRM_MODE_OBJECT_MODE = 0xdededede
    let DRM_MODE_OBJECT_PROPERTY = 0xb0b0b0b0
    let DRM_MODE_OBJECT_FB = 0xfbfbfbfb
    let DRM_MODE_OBJECT_BLOB = 0xbbbbbbbb
    let DRM_MODE_OBJECT_PLANE = 0xeeeeeeee

// ============================================================================
// DRM Device Operations
// ============================================================================

module DrmDevice =
    open Native

    let private O_RDWR = 2
    let private O_CLOEXEC = 0x80000

    /// Query a capability value
    let getCap fd cap =
        let mutable value = 0UL
        if drmGetCap(fd, cap, &value) = 0 then Some value else None

    /// Set a client capability
    let setClientCap fd cap value =
        drmSetClientCap(fd, cap, value) = 0

    /// Query device capabilities
    let queryCapabilities fd =
        let cap c = getCap fd c |> Option.map ((<>) 0UL) |> Option.defaultValue false
        let capInt c def = getCap fd c |> Option.map int |> Option.defaultValue def
        {
            HasDumbBuffer = cap DrmCap.DUMB_BUFFER
            HasPrime = cap DrmCap.PRIME
            HasAsyncPageFlip = cap DrmCap.ASYNC_PAGE_FLIP
            HasAtomicAsyncPageFlip = cap DrmCap.ATOMIC_ASYNC_PAGE_FLIP
            HasAddfb2Modifiers = cap DrmCap.ADDFB2_MODIFIERS
            HasSyncobj = cap DrmCap.SYNCOBJ
            HasSyncobjTimeline = cap DrmCap.SYNCOBJ_TIMELINE
            CursorWidth = capInt DrmCap.CURSOR_WIDTH 64
            CursorHeight = capInt DrmCap.CURSOR_HEIGHT 64
            TimestampMonotonic = cap DrmCap.TIMESTAMP_MONOTONIC
        }

    /// Try to enable atomic modesetting
    let enableAtomic fd =
        // First enable universal planes (required for atomic)
        if setClientCap fd DrmClientCap.UNIVERSAL_PLANES 1UL then
            setClientCap fd DrmClientCap.ATOMIC 1UL
        else false

    /// Wrap an already-open DRM fd (logind's Session.TakeDevice hands us one, so
    /// the compositor never has to open /dev/dri itself).
    let fromFd (fd: int) (path: string) =
        if fd < 0 then
            None
        else
            // Get device name from version
            // drmVersion struct layout on 64-bit:
            //   int version_major      @ 0
            //   int version_minor      @ 4
            //   int version_patchlevel @ 8
            //   int name_len           @ 12
            //   (padding)              @ 14-15
            //   char* name             @ 16
            let version = drmGetVersion(fd)
            let name =
                if version <> 0n then
                    let nameLen = Marshal.ReadInt32(version, 12)   // name_len offset
                    let namePtr = Marshal.ReadIntPtr(version, 16)  // name field offset (after padding)
                    let n =
                        if namePtr <> 0n && nameLen > 0 then
                            try Marshal.PtrToStringAnsi(namePtr, nameLen)
                            with _ -> "unknown"
                        else "unknown"
                    drmFreeVersion(version)
                    n
                else "unknown"

            let caps = queryCapabilities fd
            let useAtomic = enableAtomic fd

            Some {
                Fd = fd
                Name = name
                Path = path
                Caps = caps
                UseAtomic = useAtomic
                Crtcs = [||]
                Planes = [||]
                Connectors = []
                Framebuffers = Map.empty
            }

    /// Open a DRM device
    let tryOpen path =
        fromFd (openFile(path, O_RDWR ||| O_CLOEXEC)) path

    /// Close a DRM device
    let close (dev: DrmDevice) =
        Native.close(dev.Fd) |> ignore

// ============================================================================
// Mode Blob Encoding
// ============================================================================

/// Encode a DrmMode to the kernel's drmModeModeInfo layout (68 bytes)
let encodeModeBlob (mode: DrmMode) : byte[] =
    let buf = Array.zeroCreate<byte> 68
    let write32 (off: int) (v: int) = BitConverter.GetBytes(v).CopyTo(buf, off)
    let write16 (off: int) (v: int) = BitConverter.GetBytes(uint16 v).CopyTo(buf, off)

    write32 0 mode.Clock
    write16 4 mode.HDisplay
    write16 6 mode.HSyncStart
    write16 8 mode.HSyncEnd
    write16 10 mode.HTotal
    write16 12 mode.HSkew
    write16 14 mode.VDisplay
    write16 16 mode.VSyncStart
    write16 18 mode.VSyncEnd
    write16 20 mode.VTotal
    write16 22 mode.VScan
    write32 24 mode.VRefresh
    write32 28 (int mode.Flags)
    write32 32 (int mode.Type)
    // Name at offset 36, 32 bytes
    let nameBytes = Text.Encoding.ASCII.GetBytes(mode.Name)
    Array.blit nameBytes 0 buf 36 (min nameBytes.Length 31)
    buf

// ============================================================================
// Page Flip Event Handling
// ============================================================================

/// Page flip completion callback signature
type PageFlipHandler = uint32 -> uint32 -> uint32 -> uint64 -> unit
//                      sequence   tv_sec    tv_usec   user_data

/// Set up page flip event handler and process events
module DrmEvents =
    open Native
    open System.Runtime.InteropServices

    // Delegate type for page flip handler
    type PageFlipHandler2Delegate = delegate of int * uint32 * uint32 * uint32 * uint32 * uint64 -> unit

    // drmEventContext structure (simplified, version 4)
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type DrmEventContext =
        val mutable version: int
        val mutable vblank_handler: nativeint
        val mutable page_flip_handler: nativeint
        val mutable page_flip_handler2: nativeint
        val mutable sequence_handler: nativeint

    /// Process pending DRM events
    let handleEvents fd (onPageFlip: PageFlipHandler) =
        // Allocate event context on stack
        let mutable ctx = DrmEventContext()
        ctx.version <- 4

        // Set up page flip handler (version 2 gives us full timing)
        let handler =
            PageFlipHandler2Delegate(fun fd seq tv_sec tv_usec crtcId userData ->
                onPageFlip seq tv_sec tv_usec userData)
        ctx.page_flip_handler2 <- Marshal.GetFunctionPointerForDelegate(handler)

        use pin = fixed &ctx
        drmHandleEvent(fd, NativePtr.toNativeInt pin) |> ignore
        GC.KeepAlive(handler)

// ============================================================================
// Summary Documentation
// ============================================================================

/// # DRM/KMS Architecture Summary
///
/// ## The Display Pipeline
///
/// 1. **Application** creates pixel data in a buffer
/// 2. **Buffer** is imported to DRM as a **Framebuffer** (drmModeAddFB2)
/// 3. **Framebuffer** is assigned to a **Plane** (via atomic request)
/// 4. **Plane** feeds pixels to a **CRTC** which generates timing signals
/// 5. **CRTC** output goes through **Encoder** (automatic) to **Connector**
/// 6. **Connector** drives the physical display
///
/// ## Atomic Modesetting
///
/// Modern way to configure displays - all changes batched in one request:
/// ```
/// let req = AtomicRequest.create()
/// req |> AtomicRequest.setCrtcActive crtc true
///     |> AtomicRequest.setCrtcMode crtc modeBlob
///     |> AtomicRequest.setConnectorCrtc conn (Some crtc)
///     |> AtomicRequest.setPlaneFb plane (Some fb)
///     |> AtomicRequest.setPlaneSrc plane 0 0 width height
///     |> AtomicRequest.setPlaneDst plane 0 0 width height
/// // Then submit atomically
/// ```
///
/// Benefits:
/// - No tearing during mode changes
/// - Test changes before applying (TEST_ONLY flag)
/// - Coordinated multi-display updates
/// - VRR (variable refresh rate) support
///
/// ## Page Flipping
///
/// Swap framebuffers without tearing:
/// 1. Submit page flip request with new framebuffer
/// 2. Kernel waits for vertical blank
/// 3. Atomically switches to new framebuffer
/// 4. Sends PAGE_FLIP event back to userspace
/// 5. Application can now reuse the old framebuffer
///
/// ## Buffer Sharing (PRIME)
///
/// Share GPU buffers between processes/devices:
/// - **Export**: GPU handle → DMA-BUF file descriptor
/// - **Import**: DMA-BUF fd → GPU handle
/// - Enables multi-GPU and zero-copy between compositor and clients
module _Documentation = ()
