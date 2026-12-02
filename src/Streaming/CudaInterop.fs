/// CUDA Driver API P/Invoke bindings for GPU encoding pipeline
module Composit.CudaInterop

open System
open System.Runtime.InteropServices

#nowarn "9"

// ============================================================================
// CUDA Types
// ============================================================================

type CUresult = int
type CUdevice = int
type CUcontext = nativeint
type CUmodule = nativeint
type CUfunction = nativeint
type CUdeviceptr = nativeint
type CUarray = nativeint
type CUgraphicsResource = nativeint

// ============================================================================
// CUDA Constants
// ============================================================================

[<Literal>]
let CUDA_SUCCESS = 0

/// CU_GRAPHICS_REGISTER_FLAGS_SURFACE_LDST - allow surface read/write
[<Literal>]
let CU_GRAPHICS_REGISTER_FLAGS_SURFACE_LDST = 0x08u

/// GL_TEXTURE_2D
[<Literal>]
let GL_TEXTURE_2D = 0x0DE1u

// ============================================================================
// CUDA Driver API P/Invoke
// ============================================================================

module Cuda =
    let [<Literal>] Lib = "libcuda.so.1"

    // Initialization
    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuInit(uint32 flags)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuDeviceGet(CUdevice& device, int ordinal)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuCtxCreate(CUcontext& ctx, uint32 flags, CUdevice device)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuCtxDestroy(CUcontext ctx)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuCtxPushCurrent(CUcontext ctx)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuCtxPopCurrent(CUcontext& ctx)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuCtxSetCurrent(CUcontext ctx)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuCtxGetCurrent(CUcontext& ctx)

    // Module/kernel loading
    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuModuleLoad(CUmodule& modul, string fname)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuModuleGetFunction(CUfunction& func, CUmodule modul, string name)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuModuleUnload(CUmodule modul)

    // Memory allocation
    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuMemAllocPitch(CUdeviceptr& dptr, unativeint& pitch, unativeint widthInBytes, unativeint height, uint32 elementSizeBytes)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuMemFree(CUdeviceptr dptr)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuMemAlloc(CUdeviceptr& dptr, unativeint bytesize)

    // Simple linear memory copy
    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuMemcpyHtoD(CUdeviceptr dstDevice, nativeint srcHost, unativeint byteCount)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuMemcpyDtoH(nativeint dstHost, CUdeviceptr srcDevice, unativeint byteCount)

    // Kernel launch
    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuLaunchKernel(
        CUfunction f,
        uint32 gridDimX, uint32 gridDimY, uint32 gridDimZ,
        uint32 blockDimX, uint32 blockDimY, uint32 blockDimZ,
        uint32 sharedMemBytes, nativeint hStream,
        nativeint[] kernelParams, nativeint[] extra)

    // GL interop
    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuGraphicsGLRegisterImage(CUgraphicsResource& resource, uint32 image, uint32 target, uint32 flags)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuGraphicsMapResources(uint32 count, CUgraphicsResource[] resources, nativeint hStream)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuGraphicsUnmapResources(uint32 count, CUgraphicsResource[] resources, nativeint hStream)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuGraphicsSubResourceGetMappedArray(CUarray& array, CUgraphicsResource resource, uint32 arrayIndex, uint32 mipLevel)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuGraphicsUnregisterResource(CUgraphicsResource resource)

    // Memory copy
    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuMemcpy2D(nativeint pCopy)

    // Synchronization
    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuCtxSynchronize()

    // Primary context (required for GL interop)
    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuDevicePrimaryCtxRetain(CUcontext& ctx, CUdevice dev)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuDevicePrimaryCtxRelease(CUdevice dev)

    // Surface objects
    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuSurfObjectCreate(uint64& surfObj, nativeint pResDesc)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern CUresult cuSurfObjectDestroy(uint64 surfObj)

// ============================================================================
// CUDA Context Wrapper
// ============================================================================

type CudaContext = {
    Device: CUdevice
    Context: CUcontext
}

/// Initialize CUDA and create a context on device 0.
let createCudaContext () : CudaContext =
    let r = Cuda.cuInit(0u)
    if r <> CUDA_SUCCESS then failwithf "cuInit failed: %d" r

    let mutable device = 0
    let r = Cuda.cuDeviceGet(&device, 0)
    if r <> CUDA_SUCCESS then failwithf "cuDeviceGet failed: %d" r

    let mutable ctx = 0n
    let r = Cuda.cuCtxCreate(&ctx, 0u, device)
    if r <> CUDA_SUCCESS then failwithf "cuCtxCreate failed: %d" r

    { Device = device; Context = ctx }

/// Destroy CUDA context
let destroyCudaContext (c: CudaContext) =
    Cuda.cuCtxDestroy(c.Context) |> ignore

// ============================================================================
// GL Texture Registration
// ============================================================================

/// Register a GL texture for CUDA access
let registerGlTexture (glTexId: int) : CUgraphicsResource =
    let mutable resource = 0n
    let r = Cuda.cuGraphicsGLRegisterImage(&resource, uint32 glTexId, GL_TEXTURE_2D, CU_GRAPHICS_REGISTER_FLAGS_SURFACE_LDST)
    if r <> CUDA_SUCCESS then failwithf "cuGraphicsGLRegisterImage failed: %d" r
    resource

/// Map a registered resource for CUDA access, get the CUDA array
let mapAndGetArray (resource: CUgraphicsResource) : CUarray =
    let resources = [| resource |]
    let r = Cuda.cuGraphicsMapResources(1u, resources, 0n)
    if r <> CUDA_SUCCESS then failwithf "cuGraphicsMapResources failed: %d" r

    let mutable arr = 0n
    let r = Cuda.cuGraphicsSubResourceGetMappedArray(&arr, resource, 0u, 0u)
    if r <> CUDA_SUCCESS then failwithf "cuGraphicsSubResourceGetMappedArray failed: %d" r
    arr

/// Unmap a registered resource
let unmapResource (resource: CUgraphicsResource) =
    let resources = [| resource |]
    Cuda.cuGraphicsUnmapResources(1u, resources, 0n) |> ignore

/// Unregister a GL texture resource
let unregisterResource (resource: CUgraphicsResource) =
    Cuda.cuGraphicsUnregisterResource(resource) |> ignore

// ============================================================================
// CUDA Array → Linear Memory Copy
// ============================================================================

/// CUmemorytype enum values
[<Literal>]
let CU_MEMORYTYPE_DEVICE = 0x02u
[<Literal>]
let CU_MEMORYTYPE_ARRAY = 0x03u

/// Copy from a CUDA array (e.g. mapped GL texture) to linear device memory.
/// CUDA_MEMCPY2D struct is 128 bytes on 64-bit:
///   0:  srcXInBytes (size_t=8), 8: srcY (8), 16: srcMemoryType (4+4pad),
///   24: srcHost (8), 32: srcDevice (8), 40: srcArray (8), 48: srcPitch (8),
///   56: dstXInBytes (8), 64: dstY (8), 72: dstMemoryType (4+4pad),
///   80: dstHost (8), 88: dstDevice (8), 96: dstArray (8), 104: dstPitch (8),
///   112: WidthInBytes (8), 120: Height (8)
let copyArrayToDevice (srcArray: CUarray) (dstPtr: CUdeviceptr) (dstPitch: int) (widthBytes: int) (height: int) =
    let copyParams = Marshal.AllocHGlobal(128)
    try
        // Zero the struct
        let zeros = Array.zeroCreate<byte> 128
        Marshal.Copy(zeros, 0, copyParams, 128)

        // Source: CUDA array
        Marshal.WriteInt32(copyParams, 16, int CU_MEMORYTYPE_ARRAY) // srcMemoryType
        Marshal.WriteIntPtr(copyParams, 40, srcArray)                // srcArray

        // Destination: device memory
        Marshal.WriteInt32(copyParams, 72, int CU_MEMORYTYPE_DEVICE) // dstMemoryType
        Marshal.WriteIntPtr(copyParams, 88, dstPtr)                   // dstDevice
        // dstPitch as size_t (8 bytes)
        if IntPtr.Size = 8 then
            Marshal.WriteInt64(copyParams, 104, int64 dstPitch)
        else
            Marshal.WriteInt32(copyParams, 104, dstPitch)

        // Dimensions
        if IntPtr.Size = 8 then
            Marshal.WriteInt64(copyParams, 112, int64 widthBytes)  // WidthInBytes
            Marshal.WriteInt64(copyParams, 120, int64 height)       // Height
        else
            Marshal.WriteInt32(copyParams, 112, widthBytes)
            Marshal.WriteInt32(copyParams, 120, height)

        let r = Cuda.cuMemcpy2D(copyParams)
        if r <> CUDA_SUCCESS then failwithf "cuMemcpy2D (array→device) failed: %d" r
    finally
        Marshal.FreeHGlobal(copyParams)

/// Copy from device memory to host memory (pitched).
/// Uses CUDA_MEMCPY2D with srcMemoryType=DEVICE, dstMemoryType=HOST.
[<Literal>]
let CU_MEMORYTYPE_HOST = 0x01u

let copyDeviceToHost (srcPtr: CUdeviceptr) (srcPitch: int) (dstPtr: nativeint) (dstPitch: int) (widthBytes: int) (height: int) =
    let copyParams = Marshal.AllocHGlobal(128)
    try
        let zeros = Array.zeroCreate<byte> 128
        Marshal.Copy(zeros, 0, copyParams, 128)

        // Source: device memory
        Marshal.WriteInt32(copyParams, 16, int CU_MEMORYTYPE_DEVICE)  // srcMemoryType
        Marshal.WriteIntPtr(copyParams, 32, srcPtr)                    // srcDevice
        if IntPtr.Size = 8 then
            Marshal.WriteInt64(copyParams, 48, int64 srcPitch)         // srcPitch
        else
            Marshal.WriteInt32(copyParams, 48, srcPitch)

        // Destination: host memory
        Marshal.WriteInt32(copyParams, 72, int CU_MEMORYTYPE_HOST)    // dstMemoryType
        Marshal.WriteIntPtr(copyParams, 80, dstPtr)                    // dstHost
        if IntPtr.Size = 8 then
            Marshal.WriteInt64(copyParams, 104, int64 dstPitch)        // dstPitch
        else
            Marshal.WriteInt32(copyParams, 104, dstPitch)

        // Dimensions
        if IntPtr.Size = 8 then
            Marshal.WriteInt64(copyParams, 112, int64 widthBytes)
            Marshal.WriteInt64(copyParams, 120, int64 height)
        else
            Marshal.WriteInt32(copyParams, 112, widthBytes)
            Marshal.WriteInt32(copyParams, 120, height)

        let r = Cuda.cuMemcpy2D(copyParams)
        if r <> CUDA_SUCCESS then failwithf "cuMemcpy2D (device→host) failed: %d" r
    finally
        Marshal.FreeHGlobal(copyParams)

/// Copy from host memory to device memory (pitched).
/// Uses CUDA_MEMCPY2D with srcMemoryType=HOST, dstMemoryType=DEVICE.
let copyHostToDevice (srcPtr: nativeint) (srcPitch: int) (dstPtr: CUdeviceptr) (dstPitch: int) (widthBytes: int) (height: int) =
    let copyParams = Marshal.AllocHGlobal(128)
    try
        let zeros = Array.zeroCreate<byte> 128
        Marshal.Copy(zeros, 0, copyParams, 128)

        // Source: host memory
        Marshal.WriteInt32(copyParams, 16, int CU_MEMORYTYPE_HOST)   // srcMemoryType
        Marshal.WriteIntPtr(copyParams, 24, srcPtr)                   // srcHost
        if IntPtr.Size = 8 then
            Marshal.WriteInt64(copyParams, 48, int64 srcPitch)        // srcPitch
        else
            Marshal.WriteInt32(copyParams, 48, srcPitch)

        // Destination: device memory
        Marshal.WriteInt32(copyParams, 72, int CU_MEMORYTYPE_DEVICE) // dstMemoryType
        Marshal.WriteIntPtr(copyParams, 88, dstPtr)                   // dstDevice
        if IntPtr.Size = 8 then
            Marshal.WriteInt64(copyParams, 104, int64 dstPitch)       // dstPitch
        else
            Marshal.WriteInt32(copyParams, 104, dstPitch)

        // Dimensions
        if IntPtr.Size = 8 then
            Marshal.WriteInt64(copyParams, 112, int64 widthBytes)
            Marshal.WriteInt64(copyParams, 120, int64 height)
        else
            Marshal.WriteInt32(copyParams, 112, widthBytes)
            Marshal.WriteInt32(copyParams, 120, height)

        let r = Cuda.cuMemcpy2D(copyParams)
        if r <> CUDA_SUCCESS then failwithf "cuMemcpy2D (host→device) failed: %d" r
    finally
        Marshal.FreeHGlobal(copyParams)

// ============================================================================
// NV12 Device Memory
// ============================================================================

type Nv12DeviceBuffer = {
    /// Y plane device pointer
    YPtr: CUdeviceptr
    /// UV plane device pointer
    UvPtr: CUdeviceptr
    /// Y plane pitch (bytes per row)
    YPitch: int
    /// UV plane pitch (bytes per row)
    UvPitch: int
    Width: int
    Height: int
}

/// Allocate NV12 device memory as a single contiguous buffer.
/// NVENC requires Y and UV planes in one allocation: UV at YPtr + pitch * height.
let allocNv12 (width: int) (height: int) : Nv12DeviceBuffer =
    let mutable ptr = 0n
    let mutable pitch = 0un
    // Allocate Y + UV contiguously: total rows = height (Y) + height/2 (UV)
    let totalHeight = height + height / 2
    let r = Cuda.cuMemAllocPitch(&ptr, &pitch, unativeint width, unativeint totalHeight, 4u)
    if r <> CUDA_SUCCESS then failwithf "cuMemAllocPitch (NV12) failed: %d" r

    let yPtr = ptr
    let uvPtr = ptr + nativeint (int pitch * height)
    let p = int pitch

    { YPtr = yPtr; UvPtr = uvPtr; YPitch = p; UvPitch = p; Width = width; Height = height }

/// Free NV12 device memory (single contiguous allocation)
let freeNv12 (buf: Nv12DeviceBuffer) =
    Cuda.cuMemFree(buf.YPtr) |> ignore

// ============================================================================
// Surface Objects (for CUDA kernel access to mapped GL textures)
// ============================================================================

/// Create a CUDA surface object from a CUDA array (e.g. mapped GL texture).
/// CUDA_RESOURCE_DESC layout (64-bit):
///   offset 0: resType (CU_RESOURCE_TYPE_ARRAY = 0), 4 bytes + 4 padding
///   offset 8: res.array.hArray (nativeint, 8 bytes)
///   offset 16..47: union padding (largest member is pitch2D, 40 bytes total from offset 8)
///   offset 48: flags (uint32)
let createSurfaceObject (cuArray: CUarray) : uint64 =
    let resDescSize = 64 // generous allocation
    let resDescPtr = Marshal.AllocHGlobal(resDescSize)
    try
        let zeros = Array.zeroCreate<byte> resDescSize
        Marshal.Copy(zeros, 0, resDescPtr, resDescSize)
        // resType = CU_RESOURCE_TYPE_ARRAY (0)
        Marshal.WriteInt32(resDescPtr, 0, 0)
        // res.array.hArray
        Marshal.WriteIntPtr(resDescPtr, 8, cuArray)
        // flags = 0
        Marshal.WriteInt32(resDescPtr, 48, 0)

        let mutable surfObj = 0UL
        let r = Cuda.cuSurfObjectCreate(&surfObj, resDescPtr)
        if r <> CUDA_SUCCESS then failwithf "cuSurfObjectCreate failed: %d" r
        surfObj
    finally
        Marshal.FreeHGlobal(resDescPtr)

/// Destroy a CUDA surface object
let destroySurfaceObject (surfObj: uint64) =
    Cuda.cuSurfObjectDestroy(surfObj) |> ignore
