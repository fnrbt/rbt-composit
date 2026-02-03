/// GBM - Generic Buffer Management
///
/// GBM provides an abstraction for allocating GPU buffers that can be:
/// - Used for rendering (via EGL/OpenGL or Vulkan)
/// - Displayed via KMS/DRM (as scanout buffers)
/// - Shared between processes (via DMA-BUF)
///
/// ## Buffer Types
///
/// **GBM BO (Buffer Object)**: A GPU buffer with specific format/size
/// **GBM Surface**: A swapchain of buffer objects for double/triple buffering
///
/// ## Typical Flow
///
/// ```
/// 1. Create GBM device from DRM fd
/// 2. Create GBM surface for rendering
/// 3. Get EGL surface from GBM surface
/// 4. Render frame with OpenGL
/// 5. Lock front buffer → get GBM BO
/// 6. Get DMA-BUF fd from BO → import to KMS as framebuffer
/// 7. Page flip with framebuffer
/// 8. On flip complete → release buffer back to surface
/// ```
///
module Composit.Gbm

open System
open System.Runtime.InteropServices
open FSharp.NativeInterop

#nowarn "9"  // Unverifiable IL (native interop)

// ============================================================================
// GBM Format and Usage Flags
// ============================================================================

/// Buffer usage flags (combinable)
[<Flags>]
type GbmUsage =
    | None = 0
    /// Buffer will be scanned out (displayed via KMS)
    | Scanout = 0x0001
    /// Buffer will be used as cursor
    | Cursor = 0x0002
    /// Buffer will be used for rendering
    | Rendering = 0x0004
    /// Buffer can be memory-mapped
    | Write = 0x0008
    /// Buffer is linear (not tiled)
    | Linear = 0x0010
    /// Buffer is protected content
    | Protected = 0x0020
    /// Front buffer rendering (no double-buffer)
    | FrontRendering = 0x0040

/// Transfer flags for map/unmap
[<Flags>]
type GbmTransfer =
    | Read = 0x0001
    | Write = 0x0002
    | ReadWrite = 0x0003

// ============================================================================
// Interop Types (must be defined before Native module)
// ============================================================================

/// GBM handle union (as struct for marshaling)
[<Struct; StructLayout(LayoutKind.Explicit)>]
type GbmBoHandle =
    [<FieldOffset(0)>] val mutable ptr: nativeint
    [<FieldOffset(0)>] val mutable s32: int32
    [<FieldOffset(0)>] val mutable u32: uint32
    [<FieldOffset(0)>] val mutable s64: int64
    [<FieldOffset(0)>] val mutable u64: uint64

/// Import data for fd import
[<Struct; StructLayout(LayoutKind.Sequential)>]
type GbmImportFdData =
    val mutable fd: int
    val mutable width: uint32
    val mutable height: uint32
    val mutable stride: uint32
    val mutable format: uint32

// ============================================================================
// Native GBM Bindings
// ============================================================================

module Native =
    [<DllImport("libgbm.so.1", EntryPoint = "gbm_create_device")>]
    extern nativeint gbm_create_device(int fd)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_device_destroy")>]
    extern void gbm_device_destroy(nativeint gbm)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_device_get_fd")>]
    extern int gbm_device_get_fd(nativeint gbm)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_device_get_backend_name")>]
    extern nativeint gbm_device_get_backend_name(nativeint gbm)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_device_is_format_supported")>]
    extern int gbm_device_is_format_supported(nativeint gbm, uint32 format, uint32 usage)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_create")>]
    extern nativeint gbm_bo_create(nativeint gbm, uint32 width, uint32 height, uint32 format, uint32 flags)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_create_with_modifiers2")>]
    extern nativeint gbm_bo_create_with_modifiers2(nativeint gbm, uint32 width, uint32 height, uint32 format, uint64[] modifiers, uint32 count, uint32 flags)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_import")>]
    extern nativeint gbm_bo_import(nativeint gbm, uint32 type_, nativeint buffer, uint32 usage)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_destroy")>]
    extern void gbm_bo_destroy(nativeint bo)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_get_width")>]
    extern uint32 gbm_bo_get_width(nativeint bo)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_get_height")>]
    extern uint32 gbm_bo_get_height(nativeint bo)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_get_stride")>]
    extern uint32 gbm_bo_get_stride(nativeint bo)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_get_stride_for_plane")>]
    extern uint32 gbm_bo_get_stride_for_plane(nativeint bo, int plane)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_get_format")>]
    extern uint32 gbm_bo_get_format(nativeint bo)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_get_modifier")>]
    extern uint64 gbm_bo_get_modifier(nativeint bo)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_get_device")>]
    extern nativeint gbm_bo_get_device(nativeint bo)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_get_handle")>]
    extern GbmBoHandle gbm_bo_get_handle(nativeint bo)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_get_handle_for_plane")>]
    extern GbmBoHandle gbm_bo_get_handle_for_plane(nativeint bo, int plane)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_get_fd")>]
    extern int gbm_bo_get_fd(nativeint bo)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_get_fd_for_plane")>]
    extern int gbm_bo_get_fd_for_plane(nativeint bo, int plane)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_get_plane_count")>]
    extern int gbm_bo_get_plane_count(nativeint bo)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_get_offset")>]
    extern uint32 gbm_bo_get_offset(nativeint bo, int plane)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_map")>]
    extern nativeint gbm_bo_map(nativeint bo, uint32 x, uint32 y, uint32 width, uint32 height, uint32 flags, uint32& stride, nativeint& mapData)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_unmap")>]
    extern void gbm_bo_unmap(nativeint bo, nativeint mapData)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_set_user_data")>]
    extern void gbm_bo_set_user_data(nativeint bo, nativeint data, nativeint destroy_user_data)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_bo_get_user_data")>]
    extern nativeint gbm_bo_get_user_data(nativeint bo)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_surface_create")>]
    extern nativeint gbm_surface_create(nativeint gbm, uint32 width, uint32 height, uint32 format, uint32 flags)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_surface_create_with_modifiers2")>]
    extern nativeint gbm_surface_create_with_modifiers2(nativeint gbm, uint32 width, uint32 height, uint32 format, uint64[] modifiers, uint32 count, uint32 flags)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_surface_destroy")>]
    extern void gbm_surface_destroy(nativeint surface)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_surface_lock_front_buffer")>]
    extern nativeint gbm_surface_lock_front_buffer(nativeint surface)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_surface_release_buffer")>]
    extern void gbm_surface_release_buffer(nativeint surface, nativeint bo)

    [<DllImport("libgbm.so.1", EntryPoint = "gbm_surface_has_free_buffers")>]
    extern int gbm_surface_has_free_buffers(nativeint surface)

    // Import types
    let GBM_BO_IMPORT_WL_BUFFER = 0x5501u
    let GBM_BO_IMPORT_FD = 0x5503u
    let GBM_BO_IMPORT_FD_MODIFIER = 0x5504u

// ============================================================================
// GBM Device
// ============================================================================

/// GBM device handle (wraps native pointer)
[<Struct>]
type GbmDevice = { Handle: nativeint }

module GbmDevice =
    /// Create a GBM device from a DRM file descriptor
    let create drmFd =
        let handle = Native.gbm_create_device(drmFd)
        if handle = 0n then None
        else Some { Handle = handle }

    /// Destroy a GBM device
    let destroy (dev: GbmDevice) =
        Native.gbm_device_destroy(dev.Handle)

    /// Get the DRM fd associated with this device
    let getFd (dev: GbmDevice) =
        Native.gbm_device_get_fd(dev.Handle)

    /// Get backend name (e.g., "drm")
    let getBackendName (dev: GbmDevice) =
        let ptr = Native.gbm_device_get_backend_name(dev.Handle)
        if ptr = 0n then "" else Marshal.PtrToStringAnsi(ptr)

    /// Check if a format/usage combination is supported
    let isFormatSupported (dev: GbmDevice) format usage =
        Native.gbm_device_is_format_supported(dev.Handle, format, usage) <> 0

// ============================================================================
// GBM Buffer Object
// ============================================================================

/// GBM buffer object handle
[<Struct>]
type GbmBo = { Handle: nativeint }

/// Information about a GBM buffer object
type GbmBoInfo = {
    Width: int
    Height: int
    Format: uint32
    Modifier: uint64
    PlaneCount: int
    /// Per-plane strides
    Strides: int[]
    /// Per-plane offsets
    Offsets: int[]
    /// Per-plane handles
    Handles: uint32[]
}

module GbmBo =
    /// Create a buffer object with specific dimensions and format
    let create (dev: GbmDevice) (width: int) (height: int) (format: uint32) (usage: int) =
        let handle = Native.gbm_bo_create(dev.Handle, uint32 width, uint32 height, format, uint32 usage)
        if handle = 0n then None
        else Some { Handle = handle }

    /// Create a buffer object with explicit modifiers
    let createWithModifiers (dev: GbmDevice) (width: int) (height: int) (format: uint32) (modifiers: uint64[]) (usage: int) =
        let handle = Native.gbm_bo_create_with_modifiers2(dev.Handle, uint32 width, uint32 height, format, modifiers, uint32 modifiers.Length, uint32 usage)
        if handle = 0n then None
        else Some { Handle = handle }

    /// Import a buffer from DMA-BUF file descriptor
    let importFd (dev: GbmDevice) fd width height stride format =
        let mutable data = GbmImportFdData()
        data.fd <- fd
        data.width <- uint32 width
        data.height <- uint32 height
        data.stride <- uint32 stride
        data.format <- format

        use pin = fixed &data
        let handle = Native.gbm_bo_import(dev.Handle, Native.GBM_BO_IMPORT_FD, NativePtr.toNativeInt pin, uint32 GbmUsage.Scanout)
        if handle = 0n then None
        else Some { Handle = handle }

    /// Destroy a buffer object
    let destroy (bo: GbmBo) =
        Native.gbm_bo_destroy(bo.Handle)

    /// Get buffer info
    let getInfo (bo: GbmBo) : GbmBoInfo =
        let planeCount = Native.gbm_bo_get_plane_count(bo.Handle) |> int
        let planeCount = max 1 planeCount
        {
            Width = Native.gbm_bo_get_width(bo.Handle) |> int
            Height = Native.gbm_bo_get_height(bo.Handle) |> int
            Format = Native.gbm_bo_get_format(bo.Handle)
            Modifier = Native.gbm_bo_get_modifier(bo.Handle)
            PlaneCount = planeCount
            Strides = [| for i in 0..planeCount-1 -> Native.gbm_bo_get_stride_for_plane(bo.Handle, i) |> int |]
            Offsets = [| for i in 0..planeCount-1 -> Native.gbm_bo_get_offset(bo.Handle, i) |> int |]
            Handles = [| for i in 0..planeCount-1 -> Native.gbm_bo_get_handle_for_plane(bo.Handle, i).u32 |]
        }

    /// Get DMA-BUF file descriptor for a plane
    let getDmaBufFd (bo: GbmBo) plane =
        let fd = Native.gbm_bo_get_fd_for_plane(bo.Handle, plane)
        if fd < 0 then None else Some fd

    /// Get DMA-BUF fd for the first plane (most common case)
    let getDmaBufFd0 bo = getDmaBufFd bo 0

    /// Get the device this buffer belongs to
    let getDevice (bo: GbmBo) =
        { GbmDevice.Handle = Native.gbm_bo_get_device(bo.Handle) }

    /// Map buffer for CPU access
    let map (bo: GbmBo) (x: int) (y: int) (width: int) (height: int) (transfer: int) =
        let mutable mapData = 0n
        let mutable stride = 0u
        let ptr = Native.gbm_bo_map(bo.Handle, uint32 x, uint32 y, uint32 width, uint32 height, uint32 transfer, &stride, &mapData)
        if ptr = 0n then None
        else Some (ptr, int stride, mapData)

    /// Unmap buffer
    let unmap (bo: GbmBo) mapData =
        Native.gbm_bo_unmap(bo.Handle, mapData)

// ============================================================================
// GBM Surface (Swapchain)
// ============================================================================

/// GBM surface handle (for double/triple buffering)
[<Struct>]
type GbmSurface = { Handle: nativeint }

module GbmSurface =
    /// Create a surface for rendering
    let create (dev: GbmDevice) (width: int) (height: int) (format: uint32) (usage: int) =
        let handle = Native.gbm_surface_create(dev.Handle, uint32 width, uint32 height, format, uint32 usage)
        if handle = 0n then None
        else Some { Handle = handle }

    /// Create a surface with explicit modifiers
    let createWithModifiers (dev: GbmDevice) width height format (modifiers: uint64[]) =
        let handle = Native.gbm_surface_create_with_modifiers2(dev.Handle, uint32 width, uint32 height, format, modifiers, uint32 modifiers.Length, uint32 (GbmUsage.Scanout ||| GbmUsage.Rendering))
        if handle = 0n then None
        else Some { Handle = handle }

    /// Destroy a surface
    let destroy (surf: GbmSurface) =
        Native.gbm_surface_destroy(surf.Handle)

    /// Lock the front buffer after rendering
    /// Returns a buffer object that can be scanned out
    let lockFrontBuffer (surf: GbmSurface) =
        let handle = Native.gbm_surface_lock_front_buffer(surf.Handle)
        if handle = 0n then None
        else Some { GbmBo.Handle = handle }

    /// Release a buffer back to the surface
    let releaseBuffer (surf: GbmSurface) (bo: GbmBo) =
        Native.gbm_surface_release_buffer(surf.Handle, bo.Handle)

    /// Check if there's a free buffer available
    let hasFreeBuffers (surf: GbmSurface) =
        Native.gbm_surface_has_free_buffers(surf.Handle) <> 0

// ============================================================================
// High-Level Helpers
// ============================================================================

/// Create a scanout buffer for a specific mode
let createScanoutBuffer (dev: GbmDevice) (width: int) (height: int) =
    GbmBo.create dev width height Drm.DrmFormat.XRGB8888 (int (GbmUsage.Scanout ||| GbmUsage.Rendering))

/// Import a GBM buffer to DRM as a framebuffer
let importToKms (drmFd: int) (bo: GbmBo) =
    let info = GbmBo.getInfo bo
    let mutable fbId = 0u

    // Prepare arrays for up to 4 planes
    let handles = Array.zeroCreate<uint32> 4
    let strides = Array.zeroCreate<uint32> 4
    let offsets = Array.zeroCreate<uint32> 4
    let modifiers = Array.create 4 info.Modifier

    for i in 0..info.PlaneCount-1 do
        handles.[i] <- info.Handles.[i]
        strides.[i] <- uint32 info.Strides.[i]
        offsets.[i] <- uint32 info.Offsets.[i]

    let flags = if info.Modifier <> Drm.DrmModifier.INVALID then 0x02u else 0u  // DRM_MODE_FB_MODIFIERS

    let ret = Drm.Native.drmModeAddFB2WithModifiers(
        drmFd, uint32 info.Width, uint32 info.Height, info.Format,
        handles, strides, offsets, modifiers, &fbId, flags)

    if ret = 0 then
        Some ({
            Id = fbId
            Width = info.Width
            Height = info.Height
            Format = info.Format
            Modifier = info.Modifier
            Handles = handles
            Strides = strides
            Offsets = offsets
        } : Drm.DrmFramebuffer)
    else None

// ============================================================================
// Summary Documentation
// ============================================================================

/// # GBM Architecture Summary
///
/// ## Why GBM?
///
/// GBM solves the problem of allocating GPU buffers that work for both:
/// - **Rendering**: OpenGL/Vulkan need specific memory layouts
/// - **Display**: KMS needs buffers in scanout-compatible formats
///
/// Without GBM, you'd need GPU-specific code for each driver.
///
/// ## Buffer Lifecycle
///
/// ```
/// ┌─────────────┐     ┌─────────────┐     ┌─────────────┐
/// │   Allocate  │ ──► │   Render    │ ──► │   Display   │
/// │  (gbm_bo)   │     │ (EGL/GL)    │     │  (KMS FB)   │
/// └─────────────┘     └─────────────┘     └─────────────┘
///        │                   │                   │
///        ▼                   ▼                   ▼
///    GPU memory          Draw calls         Page flip
/// ```
///
/// ## Key Concepts
///
/// **Modifiers**: Describe memory layout (linear, tiled, compressed)
/// - LINEAR (0): Simple row-by-row layout, always works
/// - Tiled: GPU-specific patterns for better cache performance
/// - Compressed: AMD/Intel compression for bandwidth savings
///
/// **Multi-plane formats**: YUV, NV12, etc. have separate Y and UV planes
/// - Each plane has its own stride, offset, DMA-BUF fd
///
/// **DMA-BUF**: Kernel mechanism for sharing buffers between devices
/// - Export: Get fd from GBM buffer
/// - Import: Create GBM buffer from fd
/// - Zero-copy sharing between GPU and display
module _GbmDocumentation = ()
