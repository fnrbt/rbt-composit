/// Direct NVENC SDK encoder — zero-copy GPU encoding via CUDA-GL interop
module Composit.NvencEncoder

open System
open System.Runtime.InteropServices
open Composit.CudaInterop

#nowarn "9"

// ============================================================================
// NVENC Constants
// ============================================================================

[<Literal>]
let NV_ENC_SUCCESS = 0

[<Literal>]
let NV_ENC_DEVICE_TYPE_CUDA = 0x1u

[<Literal>]
let NV_ENC_INPUT_RESOURCE_TYPE_CUDADEVICEPTR = 0x1u

[<Literal>]
let NV_ENC_BUFFER_FORMAT_NV12 = 0x1u

[<Literal>]
let NV_ENC_PARAMS_RC_CBR = 0x2u

[<Literal>]
let NV_ENC_PARAMS_RC_CQP = 0x0u

[<Literal>]
let NV_ENC_PIC_STRUCT_FRAME = 0x01u

[<Literal>]
let NV_ENC_PIC_FLAG_FORCEIDR = 0x2u

[<Literal>]
let NV_ENC_PIC_FLAG_OUTPUT_SPSPPS = 0x4u

[<Literal>]
let NV_ENC_PIC_FLAG_EOS = 0x8u

[<Literal>]
let NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY = 3u

[<Literal>]
let NV_ENC_INPUT_IMAGE = 0x0u

// H.264 entropy coding: CABAC
[<Literal>]
let NV_ENC_H264_ENTROPY_CODING_MODE_CABAC = 2u

// GL-direct NVENC constants (bypass CUDA entirely)
[<Literal>]
let NV_ENC_DEVICE_TYPE_OPENGL = 0x2u

[<Literal>]
let NV_ENC_INPUT_RESOURCE_TYPE_OPENGL_TEX = 0x3u

[<Literal>]
let NV_ENC_BUFFER_FORMAT_ABGR = 0x10000000u

// ============================================================================
// P/Invoke — NvEncodeAPI entry points
// ============================================================================

[<DllImport("libnvidia-encode.so.1", CallingConvention = CallingConvention.Cdecl)>]
extern int NvEncodeAPICreateInstance(nativeint functionList)

[<DllImport("libnvidia-encode.so.1", CallingConvention = CallingConvention.Cdecl)>]
extern int NvEncodeAPIGetMaxSupportedVersion(uint32& version)

// ============================================================================
// NVENC Version Macros
// ============================================================================

// Query the driver's max supported API version at first use
// NvEncodeAPIGetMaxSupportedVersion returns (major << 4) | minor
// But NVENCAPI_VERSION used in structs is major | (minor << 24)
let mutable private cachedApiVersion = 0u

let private getApiVersion () =
    if cachedApiVersion <> 0u then cachedApiVersion
    else
        let mutable rawVer = 0u
        let r = NvEncodeAPIGetMaxSupportedVersion(&rawVer)
        if r <> 0 then
            eprintfn "[nvenc] NvEncodeAPIGetMaxSupportedVersion failed: %d, using SDK 12.2" r
            cachedApiVersion <- 12u ||| (2u <<< 24)
        else
            // Decode: (major << 4) | minor
            let major = rawVer >>> 4
            let minor = rawVer &&& 0xFu
            printfn "[nvenc] Driver max API version: %d.%d" major minor
            // Re-encode for struct versioning: major | (minor << 24)
            cachedApiVersion <- major ||| (minor <<< 24)
        cachedApiVersion

let private structVersion ver =
    getApiVersion() ||| (uint32 ver <<< 16) ||| (0x7u <<< 28)

let private structVersionEx ver =
    structVersion ver ||| (1u <<< 31)

// Struct version functions — called lazily when first used
// Version numbers from SDK 12.2 (nvEncodeAPI.h tag n12.2.72.0)
let private NV_ENCODE_API_FUNCTION_LIST_VER() = structVersion 2
let private NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER() = structVersion 1
let private NV_ENC_INITIALIZE_PARAMS_VER() = structVersionEx 7
let private NV_ENC_CONFIG_VER() = structVersionEx 9
let private NV_ENC_PIC_PARAMS_VER() = structVersionEx 7
let private NV_ENC_LOCK_BITSTREAM_VER() = structVersionEx 2
let private NV_ENC_REGISTER_RESOURCE_VER() = structVersion 5
let private NV_ENC_MAP_INPUT_RESOURCE_VER() = structVersion 4
let private NV_ENC_CREATE_BITSTREAM_BUFFER_VER() = structVersion 1
let private NV_ENC_PRESET_CONFIG_VER() = structVersionEx 5

// ============================================================================
// GUIDs
// ============================================================================

let private NV_ENC_CODEC_H264_GUID =
    Guid(0x6bc82762, 0x4e63s, 0x4ca4s, 0xaauy, 0x85uy, 0x1euy, 0x50uy, 0xf3uy, 0x21uy, 0xf6uy, 0xbfuy)

let private NV_ENC_H264_PROFILE_HIGH_GUID =
    Guid(0xe7cbc309, 0x4f7as, 0x4b89s, 0xafuy, 0x2auy, 0xd5uy, 0x37uy, 0xc9uy, 0x2buy, 0xe3uy, 0x10uy)

let private NV_ENC_H264_PROFILE_MAIN_GUID =
    Guid(0x60b5c1d4, 0x67fes, 0x4790s, 0x94uy, 0xd5uy, 0xc4uy, 0x72uy, 0x6duy, 0x7buy, 0x6euy, 0x6duy)

let private NV_ENC_PRESET_P1_GUID =
    Guid(0xfc0a8d3e, 0x45f8s, 0x4cf8s, 0x80uy, 0xc7uy, 0x29uy, 0x88uy, 0x71uy, 0x59uy, 0x0euy, 0xbfuy)

// ============================================================================
// Function List — raw byte buffer with function pointers at known offsets
// ============================================================================

// NV_ENCODE_API_FUNCTION_LIST offsets (64-bit):
//   0: version (uint32), 4: reserved (uint32)
//   8+: function pointers (nativeint each = 8 bytes)
// Key offsets:
//   nvEncOpenEncodeSessionEx = offset 240
//   nvEncInitializeEncoder   = offset 96
//   nvEncCreateBitstreamBuffer = offset 120
//   nvEncDestroyBitstreamBuffer = offset 128
//   nvEncEncodePicture       = offset 136
//   nvEncLockBitstream       = offset 144
//   nvEncUnlockBitstream     = offset 152
//   nvEncRegisterResource    = offset 248
//   nvEncUnregisterResource  = offset 256
//   nvEncMapInputResource    = offset 208
//   nvEncUnmapInputResource  = offset 216
//   nvEncDestroyEncoder      = offset 224
//   nvEncGetEncodePresetConfigEx = offset 320
//   nvEncReconfigureEncoder  = offset 264

let private FUNCLIST_SIZE = 2560 // large enough for all fields + reserved

/// Read a function pointer from the function list at a given byte offset
let private readFuncPtr (fl: nativeint) (offset: int) : nativeint =
    Marshal.ReadIntPtr(fl, offset)

// ============================================================================
// Delegate types for NVENC functions
// ============================================================================

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private NvEncOpenEncodeSessionExDelegate =
    delegate of sessionParams: nativeint * encoder: nativeint -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private NvEncInitializeEncoderDelegate =
    delegate of encoder: nativeint * initParams: nativeint -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private NvEncCreateBitstreamBufferDelegate =
    delegate of encoder: nativeint * createParams: nativeint -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private NvEncDestroyBitstreamBufferDelegate =
    delegate of encoder: nativeint * bitstreamBuffer: nativeint -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private NvEncEncodePictureDelegate =
    delegate of encoder: nativeint * picParams: nativeint -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private NvEncLockBitstreamDelegate =
    delegate of encoder: nativeint * lockParams: nativeint -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private NvEncUnlockBitstreamDelegate =
    delegate of encoder: nativeint * outputBitstream: nativeint -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private NvEncRegisterResourceDelegate =
    delegate of encoder: nativeint * registerParams: nativeint -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private NvEncUnregisterResourceDelegate =
    delegate of encoder: nativeint * registeredResource: nativeint -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private NvEncMapInputResourceDelegate =
    delegate of encoder: nativeint * mapParams: nativeint -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private NvEncUnmapInputResourceDelegate =
    delegate of encoder: nativeint * mappedResource: nativeint -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private NvEncDestroyEncoderDelegate =
    delegate of encoder: nativeint -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private NvEncGetEncodePresetConfigExDelegate =
    delegate of encoder: nativeint * encodeGuid: Guid * presetGuid: Guid * tuningInfo: uint32 * presetConfig: nativeint -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private NvEncReconfigureEncoderDelegate =
    delegate of encoder: nativeint * reInitParams: nativeint -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private NvEncCreateInputBufferDelegate =
    delegate of encoder: nativeint * createInputBufferParams: nativeint -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private NvEncDestroyInputBufferDelegate =
    delegate of encoder: nativeint * inputBuffer: nativeint -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private NvEncLockInputBufferDelegate =
    delegate of encoder: nativeint * lockInputBufferParams: nativeint -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private NvEncUnlockInputBufferDelegate =
    delegate of encoder: nativeint * inputBuffer: nativeint -> int

// NV_ENC_CREATE_INPUT_BUFFER_VER
let private NV_ENC_CREATE_INPUT_BUFFER_VER() = structVersion 2
// NV_ENC_LOCK_INPUT_BUFFER struct version
let private NV_ENC_LOCK_INPUT_BUFFER_VER() = structVersion 1

// ============================================================================
// Helper: write a GUID into unmanaged memory
// ============================================================================

let private writeGuid (ptr: nativeint) (offset: int) (guid: Guid) =
    let bytes = guid.ToByteArray()
    Marshal.Copy(bytes, 0, ptr + nativeint offset, 16)

let private sizeofGuid = 16

// ============================================================================
// NvencEncoder class
// ============================================================================

type NvencEncoder(cudaCtx: CudaContext, width: int, height: int, initialBitrate: int) =
    let mutable encoder: nativeint = 0n
    let mutable bitstreamBuffer: nativeint = 0n
    let mutable registeredResource: nativeint = 0n
    let mutable disposed = false
    let mutable frameCount = 0UL
    let mutable forceKeyframe = false
    let mutable lastFrameWasKeyframe = false
    let mutable currentBitrate = initialBitrate

    // Function pointers from NVENC
    let mutable fnInitializeEncoder: NvEncInitializeEncoderDelegate = null
    let mutable fnCreateBitstreamBuffer: NvEncCreateBitstreamBufferDelegate = null
    let mutable fnDestroyBitstreamBuffer: NvEncDestroyBitstreamBufferDelegate = null
    let mutable fnEncodePicture: NvEncEncodePictureDelegate = null
    let mutable fnLockBitstream: NvEncLockBitstreamDelegate = null
    let mutable fnUnlockBitstream: NvEncUnlockBitstreamDelegate = null
    let mutable fnRegisterResource: NvEncRegisterResourceDelegate = null
    let mutable fnUnregisterResource: NvEncUnregisterResourceDelegate = null
    let mutable fnMapInputResource: NvEncMapInputResourceDelegate = null
    let mutable fnUnmapInputResource: NvEncUnmapInputResourceDelegate = null
    let mutable fnDestroyEncoder: NvEncDestroyEncoderDelegate = null
    let mutable fnReconfigureEncoder: NvEncReconfigureEncoderDelegate = null
    let mutable fnGetPresetConfigEx: NvEncGetEncodePresetConfigExDelegate = null
    let mutable fnCreateInputBuffer: NvEncCreateInputBufferDelegate = null
    let mutable fnDestroyInputBuffer: NvEncDestroyInputBufferDelegate = null
    let mutable fnLockInputBuffer: NvEncLockInputBufferDelegate = null
    let mutable fnUnlockInputBuffer: NvEncUnlockInputBufferDelegate = null

    // NVENC-managed input buffer (alternative to CUDA resource registration)
    let mutable nvencInputBuffer: nativeint = 0n

    // Pinned NV12 buffer info
    let mutable nv12Buffer: Nv12DeviceBuffer option = None

    // Use 8KB buffers — NVENC structs can be very large (NV_ENC_CONFIG alone is ~4KB)
    let STRUCT_BUF_SIZE = 8192

    // Persistent struct memory (allocated once, reused per frame)
    let picParamsPtr = Marshal.AllocHGlobal(STRUCT_BUF_SIZE)
    let lockBitstreamPtr = Marshal.AllocHGlobal(STRUCT_BUF_SIZE)
    let mapResourcePtr = Marshal.AllocHGlobal(STRUCT_BUF_SIZE)

    // Keep config alive for reconfigure
    let configPtr = Marshal.AllocHGlobal(STRUCT_BUF_SIZE)
    let initParamsPtr = Marshal.AllocHGlobal(STRUCT_BUF_SIZE)

    let check (name: string) (r: int) =
        if r <> NV_ENC_SUCCESS then
            failwithf "NVENC %s failed: %d" name r

    /// Zero a buffer
    let zeroMem (ptr: nativeint) (size: int) =
        let zeroBlock = Array.zeroCreate<byte> size
        Marshal.Copy(zeroBlock, 0, ptr, size)

    do
        // Push CUDA context
        let r = Cuda.cuCtxPushCurrent(cudaCtx.Context)
        if r <> CUDA_SUCCESS then failwithf "cuCtxPushCurrent failed: %d" r

        // 1. Get function list
        let funcListPtr = Marshal.AllocHGlobal(FUNCLIST_SIZE)
        try
            zeroMem funcListPtr FUNCLIST_SIZE
            Marshal.WriteInt32(funcListPtr, 0, int (NV_ENCODE_API_FUNCTION_LIST_VER()))

            let r = NvEncodeAPICreateInstance(funcListPtr)
            check "NvEncodeAPICreateInstance" r

            // Extract function pointers
            let getFuncPtr offset =
                let ptr = readFuncPtr funcListPtr offset
                if ptr = 0n then failwithf "NVENC function at offset %d is null" offset
                ptr

            let fnOpenSessionEx = Marshal.GetDelegateForFunctionPointer<NvEncOpenEncodeSessionExDelegate>(getFuncPtr 240)
            fnInitializeEncoder <- Marshal.GetDelegateForFunctionPointer<NvEncInitializeEncoderDelegate>(getFuncPtr 96)
            fnCreateBitstreamBuffer <- Marshal.GetDelegateForFunctionPointer<NvEncCreateBitstreamBufferDelegate>(getFuncPtr 120)
            fnDestroyBitstreamBuffer <- Marshal.GetDelegateForFunctionPointer<NvEncDestroyBitstreamBufferDelegate>(getFuncPtr 128)
            fnEncodePicture <- Marshal.GetDelegateForFunctionPointer<NvEncEncodePictureDelegate>(getFuncPtr 136)
            fnLockBitstream <- Marshal.GetDelegateForFunctionPointer<NvEncLockBitstreamDelegate>(getFuncPtr 144)
            fnUnlockBitstream <- Marshal.GetDelegateForFunctionPointer<NvEncUnlockBitstreamDelegate>(getFuncPtr 152)
            fnRegisterResource <- Marshal.GetDelegateForFunctionPointer<NvEncRegisterResourceDelegate>(getFuncPtr 248)
            fnUnregisterResource <- Marshal.GetDelegateForFunctionPointer<NvEncUnregisterResourceDelegate>(getFuncPtr 256)
            fnMapInputResource <- Marshal.GetDelegateForFunctionPointer<NvEncMapInputResourceDelegate>(getFuncPtr 208)
            fnUnmapInputResource <- Marshal.GetDelegateForFunctionPointer<NvEncUnmapInputResourceDelegate>(getFuncPtr 216)
            fnDestroyEncoder <- Marshal.GetDelegateForFunctionPointer<NvEncDestroyEncoderDelegate>(getFuncPtr 224)
            fnReconfigureEncoder <- Marshal.GetDelegateForFunctionPointer<NvEncReconfigureEncoderDelegate>(getFuncPtr 264)
            fnGetPresetConfigEx <- Marshal.GetDelegateForFunctionPointer<NvEncGetEncodePresetConfigExDelegate>(getFuncPtr 320)
            fnCreateInputBuffer <- Marshal.GetDelegateForFunctionPointer<NvEncCreateInputBufferDelegate>(getFuncPtr 104)
            fnDestroyInputBuffer <- Marshal.GetDelegateForFunctionPointer<NvEncDestroyInputBufferDelegate>(getFuncPtr 112)
            fnLockInputBuffer <- Marshal.GetDelegateForFunctionPointer<NvEncLockInputBufferDelegate>(getFuncPtr 160)
            fnUnlockInputBuffer <- Marshal.GetDelegateForFunctionPointer<NvEncUnlockInputBufferDelegate>(getFuncPtr 168)

            // 2. Open encode session
            let sessionParamsPtr = Marshal.AllocHGlobal(STRUCT_BUF_SIZE)
            try
                zeroMem sessionParamsPtr STRUCT_BUF_SIZE
                Marshal.WriteInt32(sessionParamsPtr, 0, int (NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER())) // version
                Marshal.WriteInt32(sessionParamsPtr, 4, int NV_ENC_DEVICE_TYPE_CUDA)                  // deviceType
                Marshal.WriteIntPtr(sessionParamsPtr, 8, cudaCtx.Context)                             // device
                Marshal.WriteInt32(sessionParamsPtr, 24, int (getApiVersion()))                        // apiVersion

                let encoderPtr = Marshal.AllocHGlobal(8)
                try
                    Marshal.WriteIntPtr(encoderPtr, 0, 0n)
                    let r = fnOpenSessionEx.Invoke(sessionParamsPtr, encoderPtr)
                    check "nvEncOpenEncodeSessionEx" r
                    encoder <- Marshal.ReadIntPtr(encoderPtr, 0)
                    printfn "[nvenc] Session opened"
                finally
                    Marshal.FreeHGlobal(encoderPtr)
            finally
                Marshal.FreeHGlobal(sessionParamsPtr)

            // 3. Get preset config from driver — this gives us a fully valid NV_ENC_CONFIG
            //    NV_ENC_PRESET_CONFIG layout (SDK 12.2):
            //      offset 0: version (uint32)
            //      offset 4: reserved (uint32)
            //      offset 8: presetCfg (NV_ENC_CONFIG, 3072 bytes)
            //      offset 3080: reserved1[256] (1024 bytes)
            //      offset 4104: reserved2[64] (512 bytes)
            //    Total: ~4616 bytes
            let presetConfigBufSize = 16384 // very generous
            let presetConfigPtr = Marshal.AllocHGlobal(presetConfigBufSize)
            try
                zeroMem presetConfigPtr presetConfigBufSize
                Marshal.WriteInt32(presetConfigPtr, 0, int (NV_ENC_PRESET_CONFIG_VER()))
                // Set NV_ENC_CONFIG version inside presetCfg (at offset 8, after reserved field)
                Marshal.WriteInt32(presetConfigPtr, 8, int (NV_ENC_CONFIG_VER()))

                let r = fnGetPresetConfigEx.Invoke(
                    encoder, NV_ENC_CODEC_H264_GUID, NV_ENC_PRESET_P1_GUID,
                    NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY, presetConfigPtr)
                check "nvEncGetEncodePresetConfigEx" r
                printfn "[nvenc] Got preset config from driver"

                // Copy the NV_ENC_CONFIG from presetCfg (offset 8) into our persistent configPtr
                // NV_ENC_CONFIG is ~3072 bytes
                let configSize = 3072
                let src = Array.zeroCreate<byte> configSize
                Marshal.Copy(presetConfigPtr + 8n, src, 0, configSize)
                Marshal.Copy(src, 0, configPtr, configSize)
            finally
                Marshal.FreeHGlobal(presetConfigPtr)

            // 4. Modify the config for our needs
            // NV_ENC_CONFIG layout:
            //   0: version (uint32)
            //   4: profileGUID (16 bytes)
            //   20: gopLength (uint32)
            //   24: frameIntervalP (int32)
            //   ...
            //   40: rcParams (starts here)
            //     40: rcParams.version
            //     44: rcParams.rateControlMode
            //     48: rcParams.constQP (12 bytes: qpInterP, qpInterB, qpIntra)
            //     60: rcParams.averageBitRate
            //     64: rcParams.maxBitRate
            //     68: rcParams.vbvBufferSize
            //     72: rcParams.vbvInitialDelay
            writeGuid configPtr 4 NV_ENC_H264_PROFILE_MAIN_GUID  // profileGUID
            Marshal.WriteInt32(configPtr, 20, 60)                 // gopLength
            Marshal.WriteInt32(configPtr, 24, 1)                  // frameIntervalP (IPP, no B-frames)

            // Use CQP (constant quality) for consistent visual quality without rate control oscillation
            Marshal.WriteInt32(configPtr, 44, int NV_ENC_PARAMS_RC_CQP)
            // constQP: 12 bytes at offset 48 (qpInterP, qpInterB, qpIntra) - each uint32
            Marshal.WriteInt32(configPtr, 48, 23)  // qpInterP - lower = higher quality
            Marshal.WriteInt32(configPtr, 52, 23)  // qpInterB
            Marshal.WriteInt32(configPtr, 56, 20)  // qpIntra - slightly better quality for keyframes

            // encodeCodecConfig starts at offset 168 in NV_ENC_CONFIG
            // First uint32 of NV_ENC_CONFIG_H264 has bitfield flags
            // Bit 12 = repeatSPSPPS — prepend SPS/PPS to every IDR automatically
            let h264Flags = Marshal.ReadInt32(configPtr, 168)
            Marshal.WriteInt32(configPtr, 168, h264Flags ||| 0x1000) // set bit 12

            printfn "[nvenc] Config modified: CQP (qp=%d/%d), GOP 60, Main profile, repeatSPSPPS=1" 23 20

            // 5. Build NV_ENC_INITIALIZE_PARAMS
            zeroMem initParamsPtr STRUCT_BUF_SIZE
            Marshal.WriteInt32(initParamsPtr, 0, int (NV_ENC_INITIALIZE_PARAMS_VER()))  // version
            writeGuid initParamsPtr 4 NV_ENC_CODEC_H264_GUID                       // encodeGUID
            writeGuid initParamsPtr 20 NV_ENC_PRESET_P1_GUID                        // presetGUID
            Marshal.WriteInt32(initParamsPtr, 36, width)                            // encodeWidth
            Marshal.WriteInt32(initParamsPtr, 40, height)                           // encodeHeight
            Marshal.WriteInt32(initParamsPtr, 44, width)                            // darWidth
            Marshal.WriteInt32(initParamsPtr, 48, height)                           // darHeight
            Marshal.WriteInt32(initParamsPtr, 52, 60)                               // frameRateNum
            Marshal.WriteInt32(initParamsPtr, 56, 1)                                // frameRateDen
            Marshal.WriteInt32(initParamsPtr, 60, 0)                                // enableEncodeAsync = 0
            Marshal.WriteInt32(initParamsPtr, 64, 1)                                // enablePTD = 1
            Marshal.WriteIntPtr(initParamsPtr, 88, configPtr)                       // encodeConfig ptr
            Marshal.WriteInt32(initParamsPtr, 96, width)                            // maxEncodeWidth
            Marshal.WriteInt32(initParamsPtr, 100, height)                          // maxEncodeHeight
            // tuningInfo at offset 136, bufferFormat at offset 140 (new in SDK 12.2)
            Marshal.WriteInt32(initParamsPtr, 136, int NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY)
            Marshal.WriteInt32(initParamsPtr, 140, int NV_ENC_BUFFER_FORMAT_NV12) // bufferFormat

            let r = fnInitializeEncoder.Invoke(encoder, initParamsPtr)
            check "nvEncInitializeEncoder" r
            printfn "[nvenc] Encoder initialized"

            // 6. Create output bitstream buffer
            let createBufPtr = Marshal.AllocHGlobal(STRUCT_BUF_SIZE)
            try
                zeroMem createBufPtr STRUCT_BUF_SIZE
                Marshal.WriteInt32(createBufPtr, 0, int (NV_ENC_CREATE_BITSTREAM_BUFFER_VER()))

                let r = fnCreateBitstreamBuffer.Invoke(encoder, createBufPtr)
                check "nvEncCreateBitstreamBuffer" r
                // NV_ENC_CREATE_BITSTREAM_BUFFER layout: version(4) + size(4) + memoryHeap(4) + pad(4) + bitstreamBuffer(8)
                bitstreamBuffer <- Marshal.ReadIntPtr(createBufPtr, 16)
            finally
                Marshal.FreeHGlobal(createBufPtr)

            // 7. Allocate NV12 device memory (for CUDA kernel output)
            nv12Buffer <- Some (allocNv12 width height)

            // 8. Create NVENC-managed input buffer
            //    NV_ENC_CREATE_INPUT_BUFFER layout:
            //      0: version (uint32), 4: width (uint32), 8: height (uint32),
            //      12: memoryHeap (uint32, deprecated=0), 16: bufferFmt (uint32),
            //      20: reserved (uint32), 24: inputBuffer [out] (ptr), 32: pSysMemBuffer (ptr)
            let createInpPtr = Marshal.AllocHGlobal(STRUCT_BUF_SIZE)
            try
                zeroMem createInpPtr STRUCT_BUF_SIZE
                Marshal.WriteInt32(createInpPtr, 0, int (NV_ENC_CREATE_INPUT_BUFFER_VER()))
                Marshal.WriteInt32(createInpPtr, 4, width)                               // width
                Marshal.WriteInt32(createInpPtr, 8, height)                              // height
                Marshal.WriteInt32(createInpPtr, 16, int NV_ENC_BUFFER_FORMAT_NV12)      // bufferFmt

                let r = fnCreateInputBuffer.Invoke(encoder, createInpPtr)
                check "nvEncCreateInputBuffer" r
                nvencInputBuffer <- Marshal.ReadIntPtr(createInpPtr, 24)                 // inputBuffer [out]
                printfn "[nvenc] Created NVENC input buffer: %A" nvencInputBuffer
            finally
                Marshal.FreeHGlobal(createInpPtr)

            // Also register CUDA resource for zero-copy path (keep for later)
            let regPtr = Marshal.AllocHGlobal(STRUCT_BUF_SIZE)
            try
                zeroMem regPtr STRUCT_BUF_SIZE
                Marshal.WriteInt32(regPtr, 0, int (NV_ENC_REGISTER_RESOURCE_VER()))
                Marshal.WriteInt32(regPtr, 4, int NV_ENC_INPUT_RESOURCE_TYPE_CUDADEVICEPTR)
                Marshal.WriteInt32(regPtr, 8, width)
                Marshal.WriteInt32(regPtr, 12, height)
                let buf = nv12Buffer.Value
                Marshal.WriteInt32(regPtr, 16, buf.YPitch)
                Marshal.WriteIntPtr(regPtr, 24, buf.YPtr)
                Marshal.WriteInt32(regPtr, 40, int NV_ENC_BUFFER_FORMAT_NV12)
                Marshal.WriteInt32(regPtr, 44, int NV_ENC_INPUT_IMAGE)

                let r = fnRegisterResource.Invoke(encoder, regPtr)
                check "nvEncRegisterResource" r
                registeredResource <- Marshal.ReadIntPtr(regPtr, 32)
            finally
                Marshal.FreeHGlobal(regPtr)

            printfn "[nvenc] Encoder ready: %dx%d, H.264 High, %d kbps, ultra-low-latency" width height (initialBitrate / 1000)
        finally
            Marshal.FreeHGlobal(funcListPtr)

        // Pop CUDA context
        let mutable poppedCtx = 0n
        Cuda.cuCtxPopCurrent(&poppedCtx) |> ignore

    member _.Width = width
    member _.Height = height
    member _.LastFrameWasKeyframe = lastFrameWasKeyframe

    member _.RequestKeyframe() =
        forceKeyframe <- true

    /// Override keyframe flag (used by NAL-based detection which is more reliable than pipeline-delayed metadata)
    member _.SetKeyframeFlag(isKeyframe: bool) =
        lastFrameWasKeyframe <- isKeyframe

    member _.SetBitrate(bps: int) =
        currentBitrate <- max 500_000 (min 50_000_000 bps)
        // Update rcParams in the config and reconfigure
        Marshal.WriteInt32(configPtr, 60, currentBitrate)  // averageBitRate
        Marshal.WriteInt32(configPtr, 64, currentBitrate)  // maxBitRate
        Marshal.WriteInt32(configPtr, 68, currentBitrate / 60) // vbvBufferSize
        // Build reconfigure params (same as initParams but with updated config)
        let r = fnReconfigureEncoder.Invoke(encoder, initParamsPtr)
        if r <> NV_ENC_SUCCESS then
            eprintfn "[nvenc] ReconfigureEncoder failed: %d (bitrate change ignored)" r

    member _.GetBitrate() = int64 currentBitrate

    /// Encode NV12 data already in the device buffer via registered CUDA resource.
    /// Maps the registered resource → encodes → unmaps. Stays entirely on GPU.
    /// CUDA context must be pushed by the caller. Call cuCtxSynchronize before this
    /// to ensure any CUDA kernel writing to the NV12 buffer has completed.
    member _.EncodeDeviceNv12() : byte[] =
        if disposed then Array.empty
        else
            // Map the registered resource
            zeroMem mapResourcePtr STRUCT_BUF_SIZE
            Marshal.WriteInt32(mapResourcePtr, 0, int (NV_ENC_MAP_INPUT_RESOURCE_VER()))
            Marshal.WriteIntPtr(mapResourcePtr, 16, registeredResource)

            let r = fnMapInputResource.Invoke(encoder, mapResourcePtr)
            if r <> NV_ENC_SUCCESS then
                eprintfn "[nvenc] MapInputResource failed: %d" r
                Array.empty
            else

            let mappedResource = Marshal.ReadIntPtr(mapResourcePtr, 24)
            try
                zeroMem picParamsPtr STRUCT_BUF_SIZE
                Marshal.WriteInt32(picParamsPtr, 0, int (NV_ENC_PIC_PARAMS_VER()))
                Marshal.WriteInt32(picParamsPtr, 4, width)
                Marshal.WriteInt32(picParamsPtr, 8, height)
                let buf = nv12Buffer.Value
                Marshal.WriteInt32(picParamsPtr, 12, buf.YPitch)

                let mutable flags = 0u
                if forceKeyframe || frameCount = 0UL then
                    flags <- flags ||| NV_ENC_PIC_FLAG_FORCEIDR
                    forceKeyframe <- false
                Marshal.WriteInt32(picParamsPtr, 16, int flags)

                Marshal.WriteInt32(picParamsPtr, 20, int frameCount)
                Marshal.WriteInt64(picParamsPtr, 24, int64 frameCount)
                Marshal.WriteIntPtr(picParamsPtr, 40, mappedResource)
                Marshal.WriteIntPtr(picParamsPtr, 48, bitstreamBuffer)
                Marshal.WriteInt32(picParamsPtr, 64, int NV_ENC_BUFFER_FORMAT_NV12)
                Marshal.WriteInt32(picParamsPtr, 68, int NV_ENC_PIC_STRUCT_FRAME)

                frameCount <- frameCount + 1UL

                let r = fnEncodePicture.Invoke(encoder, picParamsPtr)
                if r <> NV_ENC_SUCCESS then
                    eprintfn "[nvenc] EncodePicture (registered) failed: %d" r
                    Array.empty
                else

                zeroMem lockBitstreamPtr STRUCT_BUF_SIZE
                Marshal.WriteInt32(lockBitstreamPtr, 0, int (NV_ENC_LOCK_BITSTREAM_VER()))
                Marshal.WriteInt32(lockBitstreamPtr, 4, 1)
                Marshal.WriteIntPtr(lockBitstreamPtr, 8, bitstreamBuffer)

                let r = fnLockBitstream.Invoke(encoder, lockBitstreamPtr)
                if r <> NV_ENC_SUCCESS then
                    eprintfn "[nvenc] LockBitstream failed: %d" r
                    Array.empty
                else

                try
                    let size = Marshal.ReadInt32(lockBitstreamPtr, 36)
                    let dataPtr = Marshal.ReadIntPtr(lockBitstreamPtr, 56)
                    let pictureType = Marshal.ReadInt32(lockBitstreamPtr, 64)
                    lastFrameWasKeyframe <- (pictureType = 3)

                    if size > 0 then
                        let nalData = Array.zeroCreate<byte> size
                        Marshal.Copy(dataPtr, nalData, 0, size)
                        nalData
                    else
                        Array.empty
                finally
                    fnUnlockBitstream.Invoke(encoder, bitstreamBuffer) |> ignore
            finally
                fnUnmapInputResource.Invoke(encoder, mappedResource) |> ignore

    /// Get the NV12 device buffer for writing converted pixels into
    member _.GetNv12Buffer() = nv12Buffer.Value

    /// Encode NV12 data from device memory by copying through a host staging buffer
    /// to the NVENC-managed input buffer. CUDA context must be pushed by the caller.
    member _.EncodeFromDeviceNv12(srcBuf: Nv12DeviceBuffer) : byte[] =
        if disposed || nvencInputBuffer = 0n then Array.empty
        else
            // Lock NVENC input buffer to get host pointer and pitch
            let lockInpPtr = Marshal.AllocHGlobal(STRUCT_BUF_SIZE)
            try
                zeroMem lockInpPtr STRUCT_BUF_SIZE
                Marshal.WriteInt32(lockInpPtr, 0, int (NV_ENC_LOCK_INPUT_BUFFER_VER()))
                Marshal.WriteIntPtr(lockInpPtr, 8, nvencInputBuffer)

                let r = fnLockInputBuffer.Invoke(encoder, lockInpPtr)
                if r <> NV_ENC_SUCCESS then
                    eprintfn "[nvenc] EncodeFromDeviceNv12: LockInputBuffer failed: %d" r
                    Array.empty
                else
                let bufferDataPtr = Marshal.ReadIntPtr(lockInpPtr, 16)
                let dstPitch = Marshal.ReadInt32(lockInpPtr, 24)

                // Copy NV12 device → NVENC buffer directly via cuMemcpyDtoH
                // NV12 is contiguous on device: Y plane (YPitch * H) + UV plane (UvPitch * H/2)
                if srcBuf.YPitch = dstPitch then
                    // Pitches match — single bulk transfer directly into NVENC buffer
                    let totalBytes = dstPitch * (srcBuf.Height + srcBuf.Height / 2)
                    let r = Cuda.cuMemcpyDtoH(bufferDataPtr, srcBuf.YPtr, unativeint totalBytes)
                    if r <> CUDA_SUCCESS then eprintfn "[nvenc] cuMemcpyDtoH NV12 direct failed: %d" r
                else
                    // Pitches differ — bulk DtoH then rearrange in managed memory
                    let srcTotalRows = srcBuf.Height + srcBuf.Height / 2
                    let srcTotalBytes = srcBuf.YPitch * srcTotalRows
                    let srcBuf' = Array.zeroCreate<byte> srcTotalBytes
                    let srcHandle = GCHandle.Alloc(srcBuf', GCHandleType.Pinned)
                    try
                        Cuda.cuMemcpyDtoH(srcHandle.AddrOfPinnedObject(), srcBuf.YPtr, unativeint srcTotalBytes) |> ignore
                        let dstTotalSize = dstPitch * srcTotalRows
                        let dst = Array.zeroCreate<byte> dstTotalSize
                        let copyWidth = min srcBuf.Width (min srcBuf.YPitch dstPitch)
                        for row in 0..srcBuf.Height-1 do
                            Buffer.BlockCopy(srcBuf', row * srcBuf.YPitch, dst, row * dstPitch, copyWidth)
                        let srcUvOff = srcBuf.YPitch * srcBuf.Height
                        let dstUvOff = dstPitch * srcBuf.Height
                        for row in 0..srcBuf.Height/2-1 do
                            Buffer.BlockCopy(srcBuf', srcUvOff + row * srcBuf.UvPitch, dst, dstUvOff + row * dstPitch, copyWidth)
                        Marshal.Copy(dst, 0, bufferDataPtr, dstTotalSize)
                    finally
                        srcHandle.Free()

                fnUnlockInputBuffer.Invoke(encoder, nvencInputBuffer) |> ignore

                // Encode
                zeroMem picParamsPtr STRUCT_BUF_SIZE
                Marshal.WriteInt32(picParamsPtr, 0, int (NV_ENC_PIC_PARAMS_VER()))
                Marshal.WriteInt32(picParamsPtr, 4, width)
                Marshal.WriteInt32(picParamsPtr, 8, height)
                Marshal.WriteInt32(picParamsPtr, 12, dstPitch)

                let mutable flags = 0u
                if forceKeyframe || frameCount = 0UL then
                    flags <- flags ||| NV_ENC_PIC_FLAG_FORCEIDR
                    forceKeyframe <- false
                Marshal.WriteInt32(picParamsPtr, 16, int flags)

                Marshal.WriteInt32(picParamsPtr, 20, int frameCount)
                Marshal.WriteInt64(picParamsPtr, 24, int64 frameCount)
                Marshal.WriteIntPtr(picParamsPtr, 40, nvencInputBuffer)
                Marshal.WriteIntPtr(picParamsPtr, 48, bitstreamBuffer)
                Marshal.WriteInt32(picParamsPtr, 64, int NV_ENC_BUFFER_FORMAT_NV12)
                Marshal.WriteInt32(picParamsPtr, 68, int NV_ENC_PIC_STRUCT_FRAME)

                frameCount <- frameCount + 1UL

                let r = fnEncodePicture.Invoke(encoder, picParamsPtr)
                if r <> NV_ENC_SUCCESS then
                    eprintfn "[nvenc] EncodeFromDeviceNv12: EncodePicture failed: %d" r
                    Array.empty
                else

                // Lock bitstream
                zeroMem lockBitstreamPtr STRUCT_BUF_SIZE
                Marshal.WriteInt32(lockBitstreamPtr, 0, int (NV_ENC_LOCK_BITSTREAM_VER()))
                Marshal.WriteInt32(lockBitstreamPtr, 4, 1) // doNotWait = 1
                Marshal.WriteIntPtr(lockBitstreamPtr, 8, bitstreamBuffer)

                let r = fnLockBitstream.Invoke(encoder, lockBitstreamPtr)
                if r <> NV_ENC_SUCCESS then
                    eprintfn "[nvenc] EncodeFromDeviceNv12: LockBitstream failed: %d" r
                    Array.empty
                else

                try
                    let size = Marshal.ReadInt32(lockBitstreamPtr, 36)
                    let dataPtr = Marshal.ReadIntPtr(lockBitstreamPtr, 56)
                    let pictureType = Marshal.ReadInt32(lockBitstreamPtr, 64)
                    lastFrameWasKeyframe <- (pictureType = 3)

                    if size > 0 then
                        let nalData = Array.zeroCreate<byte> size
                        Marshal.Copy(dataPtr, nalData, 0, size)
                        nalData
                    else
                        Array.empty
                finally
                    fnUnlockBitstream.Invoke(encoder, bitstreamBuffer) |> ignore
            finally
                Marshal.FreeHGlobal(lockInpPtr)

    /// Encode a BGRA framebuffer via NVENC. Converts BGRA→NV12 on CPU, writes to NVENC input buffer.
    /// CUDA context must be pushed by the caller.
    member _.EncodeBGRA(bgra: byte[], srcWidth: int, srcHeight: int) : byte[] =
        if disposed || nvencInputBuffer = 0n then Array.empty
        else
            // Lock NVENC input buffer
            let lockInpPtr = Marshal.AllocHGlobal(STRUCT_BUF_SIZE)
            try
                zeroMem lockInpPtr STRUCT_BUF_SIZE
                Marshal.WriteInt32(lockInpPtr, 0, int (NV_ENC_LOCK_INPUT_BUFFER_VER()))
                Marshal.WriteIntPtr(lockInpPtr, 8, nvencInputBuffer)

                let r = fnLockInputBuffer.Invoke(encoder, lockInpPtr)
                if r <> NV_ENC_SUCCESS then
                    eprintfn "[nvenc] EncodeBGRA: LockInputBuffer failed: %d" r
                    Array.empty
                else
                let bufferDataPtr = Marshal.ReadIntPtr(lockInpPtr, 16)
                let pitch = Marshal.ReadInt32(lockInpPtr, 24)

                // Convert BGRA → NV12 (BT.601) and write to locked buffer
                // Y plane: pitch * height bytes, UV plane: pitch * height/2 bytes
                let ySize = pitch * srcHeight
                let uvSize = pitch * (srcHeight / 2)
                let nv12 = Array.zeroCreate<byte> (ySize + uvSize)

                // Y plane: BT.601 Y = 0.299*R + 0.587*G + 0.114*B (offset 16, scale to 16-235)
                for y in 0..srcHeight-1 do
                    let srcRow = y * srcWidth * 4
                    let dstRow = y * pitch
                    for x in 0..srcWidth-1 do
                        let si = srcRow + x * 4
                        let b = int bgra.[si]
                        let g = int bgra.[si + 1]
                        let r = int bgra.[si + 2]
                        // Y = ((66*R + 129*G + 25*B + 128) >> 8) + 16
                        nv12.[dstRow + x] <- byte (min 235 (max 16 (((66 * r + 129 * g + 25 * b + 128) >>> 8) + 16)))

                // UV plane: 4:2:0 subsampled, interleaved U,V
                for y in 0..2..srcHeight-2 do
                    let srcRow = y * srcWidth * 4
                    let dstRow = ySize + (y / 2) * pitch
                    for x in 0..2..srcWidth-2 do
                        // Average 2x2 block
                        let si00 = srcRow + x * 4
                        let si10 = srcRow + (x + 1) * 4
                        let si01 = srcRow + srcWidth * 4 + x * 4
                        let si11 = srcRow + srcWidth * 4 + (x + 1) * 4
                        let b = (int bgra.[si00] + int bgra.[si10] + int bgra.[si01] + int bgra.[si11]) / 4
                        let g = (int bgra.[si00 + 1] + int bgra.[si10 + 1] + int bgra.[si01 + 1] + int bgra.[si11 + 1]) / 4
                        let r = (int bgra.[si00 + 2] + int bgra.[si10 + 2] + int bgra.[si01 + 2] + int bgra.[si11 + 2]) / 4
                        // U = ((-38*R - 74*G + 112*B + 128) >> 8) + 128
                        // V = ((112*R - 94*G - 18*B + 128) >> 8) + 128
                        let u = min 240 (max 16 (((-38 * r - 74 * g + 112 * b + 128) >>> 8) + 128))
                        let v = min 240 (max 16 (((112 * r - 94 * g - 18 * b + 128) >>> 8) + 128))
                        nv12.[dstRow + x] <- byte u
                        nv12.[dstRow + x + 1] <- byte v

                Marshal.Copy(nv12, 0, bufferDataPtr, ySize + uvSize)
                fnUnlockInputBuffer.Invoke(encoder, nvencInputBuffer) |> ignore

                // Encode
                zeroMem picParamsPtr STRUCT_BUF_SIZE
                Marshal.WriteInt32(picParamsPtr, 0, int (NV_ENC_PIC_PARAMS_VER()))
                Marshal.WriteInt32(picParamsPtr, 4, srcWidth)
                Marshal.WriteInt32(picParamsPtr, 8, srcHeight)
                Marshal.WriteInt32(picParamsPtr, 12, pitch)

                let mutable flags = 0u
                if forceKeyframe || frameCount = 0UL then
                    flags <- flags ||| NV_ENC_PIC_FLAG_FORCEIDR
                    forceKeyframe <- false
                Marshal.WriteInt32(picParamsPtr, 16, int flags)

                Marshal.WriteInt32(picParamsPtr, 20, int frameCount)
                Marshal.WriteInt64(picParamsPtr, 24, int64 frameCount)
                Marshal.WriteIntPtr(picParamsPtr, 40, nvencInputBuffer)
                Marshal.WriteIntPtr(picParamsPtr, 48, bitstreamBuffer)
                Marshal.WriteInt32(picParamsPtr, 64, int NV_ENC_BUFFER_FORMAT_NV12)
                Marshal.WriteInt32(picParamsPtr, 68, int NV_ENC_PIC_STRUCT_FRAME)

                frameCount <- frameCount + 1UL

                let r = fnEncodePicture.Invoke(encoder, picParamsPtr)
                if r <> NV_ENC_SUCCESS then
                    eprintfn "[nvenc] EncodeBGRA: EncodePicture failed: %d" r
                    Array.empty
                else

                // Lock bitstream
                zeroMem lockBitstreamPtr STRUCT_BUF_SIZE
                Marshal.WriteInt32(lockBitstreamPtr, 0, int (NV_ENC_LOCK_BITSTREAM_VER()))
                Marshal.WriteInt32(lockBitstreamPtr, 4, 1) // doNotWait = 1
                Marshal.WriteIntPtr(lockBitstreamPtr, 8, bitstreamBuffer)

                let r = fnLockBitstream.Invoke(encoder, lockBitstreamPtr)
                if r <> NV_ENC_SUCCESS then
                    eprintfn "[nvenc] EncodeBGRA: LockBitstream failed: %d" r
                    Array.empty
                else

                try
                    let size = Marshal.ReadInt32(lockBitstreamPtr, 36)
                    let dataPtr = Marshal.ReadIntPtr(lockBitstreamPtr, 56)
                    let pictureType = Marshal.ReadInt32(lockBitstreamPtr, 64)
                    lastFrameWasKeyframe <- (pictureType = 3)

                    if size > 0 then
                        let nalData = Array.zeroCreate<byte> size
                        Marshal.Copy(dataPtr, nalData, 0, size)
                        nalData
                    else
                        Array.empty
                finally
                    fnUnlockBitstream.Invoke(encoder, bitstreamBuffer) |> ignore
            finally
                Marshal.FreeHGlobal(lockInpPtr)

    interface IDisposable with
        member _.Dispose() =
            if not disposed then
                disposed <- true
                Cuda.cuCtxPushCurrent(cudaCtx.Context) |> ignore

                if registeredResource <> 0n then
                    fnUnregisterResource.Invoke(encoder, registeredResource) |> ignore
                if nvencInputBuffer <> 0n then
                    fnDestroyInputBuffer.Invoke(encoder, nvencInputBuffer) |> ignore
                if bitstreamBuffer <> 0n then
                    fnDestroyBitstreamBuffer.Invoke(encoder, bitstreamBuffer) |> ignore
                match nv12Buffer with
                | Some buf -> freeNv12 buf
                | None -> ()
                if encoder <> 0n then
                    fnDestroyEncoder.Invoke(encoder) |> ignore

                Marshal.FreeHGlobal(picParamsPtr)
                Marshal.FreeHGlobal(lockBitstreamPtr)
                Marshal.FreeHGlobal(mapResourcePtr)
                Marshal.FreeHGlobal(configPtr)
                Marshal.FreeHGlobal(initParamsPtr)

                let mutable poppedCtx = 0n
                Cuda.cuCtxPopCurrent(&poppedCtx) |> ignore
                printfn "[nvenc] Encoder disposed"

// ============================================================================
// GPU Encoder Pipeline — ties together CUDA interop + NVENC
// ============================================================================

type GpuEncoderPipeline = {
    CudaCtx: CudaContext
    Encoder: NvencEncoder
    /// CUDA module for BGRA→NV12 kernel
    KernelModule: CUmodule
    /// BGRA→NV12 kernel function (linear memory variant)
    KernelFunc: CUfunction
    /// RGBA linear→NV12 kernel with Y-flip (for GL interop via array→linear copy)
    FlipKernelFunc: CUfunction
    /// BGRA device buffer for CUDA upload + kernel input
    BgraDevicePtr: CUdeviceptr
    /// BGRA device buffer pitch (bytes per row)
    BgraDevicePitch: int
    /// Registered GL texture for zero-copy CUDA access (None = use CPU readback path)
    mutable GlResource: CUgraphicsResource option
}

/// Create the GPU encoding pipeline (CUDA kernel for BGRA→NV12, NVENC for H.264)
let createGpuPipeline (width: int) (height: int) (bitrate: int) : GpuEncoderPipeline =
    let cudaCtx = createCudaContext()

    // Push CUDA context for setup
    Cuda.cuCtxPushCurrent(cudaCtx.Context) |> ignore

    // Load BGRA→NV12 kernel
    let mutable cuModule = 0n
    let ptxPath = System.IO.Path.Combine(AppContext.BaseDirectory, "cuda_bgra_to_nv12.ptx")
    let r = Cuda.cuModuleLoad(&cuModule, ptxPath)
    if r <> CUDA_SUCCESS then failwithf "cuModuleLoad failed: %d (looking for %s)" r ptxPath

    let mutable cuFunc = 0n
    let r = Cuda.cuModuleGetFunction(&cuFunc, cuModule, "bgra_to_nv12")
    if r <> CUDA_SUCCESS then failwithf "cuModuleGetFunction failed: %d" r

    let mutable flipFunc = 0n
    let r = Cuda.cuModuleGetFunction(&flipFunc, cuModule, "rgba_to_nv12_flip")
    if r <> CUDA_SUCCESS then failwithf "cuModuleGetFunction (rgba_to_nv12_flip) failed: %d" r

    // Allocate BGRA device buffer for host upload + kernel input
    let mutable bgraPtr = 0n
    let mutable bgraPitch = 0un
    let r = Cuda.cuMemAllocPitch(&bgraPtr, &bgraPitch, unativeint (width * 4), unativeint height, 4u)
    if r <> CUDA_SUCCESS then failwithf "cuMemAllocPitch (BGRA) failed: %d" r
    printfn "[gpu-pipeline] BGRA device buffer: ptr=%A pitch=%d" bgraPtr (int bgraPitch)

    let mutable poppedCtx = 0n
    Cuda.cuCtxPopCurrent(&poppedCtx) |> ignore

    // Create NVENC encoder (does its own context push/pop)
    let encoder = new NvencEncoder(cudaCtx, width, height, bitrate)

    printfn "[gpu-pipeline] Created: %dx%d" width height

    {
        CudaCtx = cudaCtx
        Encoder = encoder
        KernelModule = cuModule
        KernelFunc = cuFunc
        FlipKernelFunc = flipFunc
        BgraDevicePtr = bgraPtr
        BgraDevicePitch = int bgraPitch
        GlResource = None
    }

/// Scan H.264 Annex B NAL data for slice types.
/// Returns (hasSlice, hasIDR) — hasSlice if NAL type 1 or 5 present, hasIDR if type 5.
let scanNalTypes (data: byte[]) =
    let len = data.Length
    let mutable i = 0
    let mutable hasSlice = false
    let mutable hasIDR = false
    while i < len - 4 do
        if data.[i] = 0uy && data.[i+1] = 0uy && data.[i+2] = 0uy && data.[i+3] = 1uy then
            let nalType = int data.[i+4] &&& 0x1F
            if nalType = 5 then
                hasIDR <- true
                hasSlice <- true
            elif nalType = 1 then
                hasSlice <- true
            i <- i + 4
        else
            i <- i + 1
    (hasSlice, hasIDR)

/// Encode BGRA pixels using GPU-accelerated BGRA→NV12 conversion + NVENC hardware encode.
/// Uploads BGRA to CUDA device memory, runs kernel, downloads NV12, feeds NVENC.
let mutable private gpuEncodeLogCount = 0
let encodeWithCuda (pipeline: GpuEncoderPipeline) (bgra: byte[]) : byte[] =
    let enc = pipeline.Encoder
    let nv12 = enc.GetNv12Buffer()
    let w = enc.Width
    let h = enc.Height

    Cuda.cuCtxPushCurrent(pipeline.CudaCtx.Context) |> ignore

    try
        let doLog = gpuEncodeLogCount < 3
        if doLog then gpuEncodeLogCount <- gpuEncodeLogCount + 1

        // 1. Upload BGRA from host → CUDA device memory
        let bgraHandle = GCHandle.Alloc(bgra, GCHandleType.Pinned)
        try
            let byteCount = unativeint (w * 4 * h)
            let r = Cuda.cuMemcpyHtoD(pipeline.BgraDevicePtr, bgraHandle.AddrOfPinnedObject(), byteCount)
            if r <> CUDA_SUCCESS then failwithf "cuMemcpyHtoD failed: %d" r
        finally
            bgraHandle.Free()

        // 2. Launch BGRA→NV12 CUDA kernel
        let p0 = Marshal.AllocHGlobal(8)
        let p1 = Marshal.AllocHGlobal(8)
        let p2 = Marshal.AllocHGlobal(8)
        let p3 = Marshal.AllocHGlobal(4)
        let p4 = Marshal.AllocHGlobal(4)
        let p5 = Marshal.AllocHGlobal(4)
        let p6 = Marshal.AllocHGlobal(4)
        let p7 = Marshal.AllocHGlobal(4)
        try
            Marshal.WriteIntPtr(p0, pipeline.BgraDevicePtr)
            Marshal.WriteIntPtr(p1, nv12.YPtr)
            Marshal.WriteIntPtr(p2, nv12.UvPtr)
            Marshal.WriteInt32(p3, w)
            Marshal.WriteInt32(p4, h)
            Marshal.WriteInt32(p5, pipeline.BgraDevicePitch)
            Marshal.WriteInt32(p6, nv12.YPitch)
            Marshal.WriteInt32(p7, nv12.UvPitch)

            let kernelParams = [| p0; p1; p2; p3; p4; p5; p6; p7 |]
            let blockDim = 16u
            let gridX = (uint32 w + blockDim - 1u) / blockDim
            let gridY = (uint32 h + blockDim - 1u) / blockDim

            let r = Cuda.cuLaunchKernel(
                pipeline.KernelFunc,
                gridX, gridY, 1u,
                blockDim, blockDim, 1u,
                0u, 0n, kernelParams, null)
            if r <> CUDA_SUCCESS then failwithf "cuLaunchKernel (bgra_to_nv12) failed: %d" r
            // No explicit sync needed — cuMemcpyDtoH in EncodeFromDeviceNv12 implicitly waits
        finally
            Marshal.FreeHGlobal(p0); Marshal.FreeHGlobal(p1); Marshal.FreeHGlobal(p2)
            Marshal.FreeHGlobal(p3); Marshal.FreeHGlobal(p4); Marshal.FreeHGlobal(p5)
            Marshal.FreeHGlobal(p6); Marshal.FreeHGlobal(p7)

        // 3. Copy NV12 from device and encode via NVENC managed buffer
        let nalData = enc.EncodeFromDeviceNv12(nv12)

        let mutable poppedCtx = 0n
        Cuda.cuCtxPopCurrent(&poppedCtx) |> ignore

        // Detect keyframes from actual NAL content
        if nalData.Length > 0 then
            let (hasSlice, hasIDR) = scanNalTypes nalData
            if hasSlice then
                enc.SetKeyframeFlag(hasIDR)
                nalData
            else
                Array.empty
        else
            Array.empty
    with ex ->
        let mutable poppedCtx = 0n
        try Cuda.cuCtxPopCurrent(&poppedCtx) |> ignore with _ -> ()
        if gpuEncodeLogCount < 10 then
            eprintfn "[gpu-pipeline] encodeWithCuda error: %s" ex.Message
        Array.empty

/// Register a GL texture for zero-copy CUDA access on the pipeline.
/// Must be called while the EGL context is current.
/// NOTE: GL interop via cuMemcpy2D from CUarray is currently disabled due to
/// cuCtxSynchronize hanging after the copy (cuCtxCreate context vs GL primary context issue).
/// The readback path (glReadPixels + cuMemcpyHtoD) is used instead.
let registerGlTextureForPipeline (pipeline: GpuEncoderPipeline) (glTexId: int) =
    // Disabled: GL interop causes cuCtxSynchronize to hang after cuMemcpy2D
    printfn "[gpu-pipeline] GL interop disabled (cuMemcpy2D hang), using readback path"
    pipeline.GlResource <- None

/// Encode directly from the GL FBO texture via CUDA-GL interop.
/// Maps GL texture → copies CUarray to linear device memory (GPU→GPU) → RGBA→NV12 kernel with Y-flip → NVENC.
/// NOTE: Currently disabled due to cuMemcpy2D from CUarray hanging on cuCtxSynchronize.
/// The cuCtxCreate context doesn't properly interop with GL's memory for 2D copies.
let mutable private glEncodeLogCount = 0
let encodeFromGlTexture (pipeline: GpuEncoderPipeline) : byte[] =
    let enc = pipeline.Encoder
    let nv12 = enc.GetNv12Buffer()
    let w = enc.Width
    let h = enc.Height

    Cuda.cuCtxPushCurrent(pipeline.CudaCtx.Context) |> ignore

    try
        let resource = pipeline.GlResource.Value
        let resources = [| resource |]

        // 1. Map GL texture → CUDA
        let r = Cuda.cuGraphicsMapResources(1u, resources, 0n)
        if r <> CUDA_SUCCESS then failwithf "cuGraphicsMapResources failed: %d" r

        try
            // 2. Get CUarray from mapped resource
            let mutable cuArr = 0n
            let r = Cuda.cuGraphicsSubResourceGetMappedArray(&cuArr, resource, 0u, 0u)
            if r <> CUDA_SUCCESS then failwithf "cuGraphicsSubResourceGetMappedArray failed: %d" r

            // 3. Copy CUarray → linear device memory (GPU→GPU)
            copyArrayToDevice cuArr pipeline.BgraDevicePtr pipeline.BgraDevicePitch (w * 4) h
        finally
            Cuda.cuGraphicsUnmapResources(1u, resources, 0n) |> ignore

        // 4. Launch RGBA→NV12 kernel with Y-flip
        let p0 = Marshal.AllocHGlobal(8)
        let p1 = Marshal.AllocHGlobal(8)
        let p2 = Marshal.AllocHGlobal(8)
        let p3 = Marshal.AllocHGlobal(4)
        let p4 = Marshal.AllocHGlobal(4)
        let p5 = Marshal.AllocHGlobal(4)
        let p6 = Marshal.AllocHGlobal(4)
        let p7 = Marshal.AllocHGlobal(4)
        try
            Marshal.WriteIntPtr(p0, pipeline.BgraDevicePtr)
            Marshal.WriteIntPtr(p1, nv12.YPtr)
            Marshal.WriteIntPtr(p2, nv12.UvPtr)
            Marshal.WriteInt32(p3, w)
            Marshal.WriteInt32(p4, h)
            Marshal.WriteInt32(p5, pipeline.BgraDevicePitch)
            Marshal.WriteInt32(p6, nv12.YPitch)
            Marshal.WriteInt32(p7, nv12.UvPitch)

            let kernelParams = [| p0; p1; p2; p3; p4; p5; p6; p7 |]
            let blockDim = 16u
            let gridX = (uint32 w + blockDim - 1u) / blockDim
            let gridY = (uint32 h + blockDim - 1u) / blockDim

            let r = Cuda.cuLaunchKernel(
                pipeline.FlipKernelFunc,
                gridX, gridY, 1u,
                blockDim, blockDim, 1u,
                0u, 0n, kernelParams, null)
            if r <> CUDA_SUCCESS then failwithf "cuLaunchKernel (rgba_to_nv12_flip) failed: %d" r
        finally
            Marshal.FreeHGlobal(p0); Marshal.FreeHGlobal(p1); Marshal.FreeHGlobal(p2)
            Marshal.FreeHGlobal(p3); Marshal.FreeHGlobal(p4); Marshal.FreeHGlobal(p5)
            Marshal.FreeHGlobal(p6); Marshal.FreeHGlobal(p7)

        // 5. Sync + encode
        Cuda.cuCtxSynchronize() |> ignore
        let nalData = enc.EncodeDeviceNv12()

        let mutable poppedCtx = 0n
        Cuda.cuCtxPopCurrent(&poppedCtx) |> ignore

        if nalData.Length > 0 then
            let (hasSlice, hasIDR) = scanNalTypes nalData
            if hasSlice then
                enc.SetKeyframeFlag(hasIDR)
                nalData
            else Array.empty
        else Array.empty
    with ex ->
        let mutable poppedCtx = 0n
        try Cuda.cuCtxPopCurrent(&poppedCtx) |> ignore with _ -> ()
        if glEncodeLogCount < 10 then
            glEncodeLogCount <- glEncodeLogCount + 1
            eprintfn "[gpu-pipeline] encodeFromGlTexture error: %s — disabling GL interop" ex.Message
        pipeline.GlResource <- None
        Array.empty

/// Encode a BGRA framebuffer using the NVENC pipeline (CPU conversion fallback). Returns H.264 NAL data.
let mutable private encodeLogCount = 0
let encodeFrame (pipeline: GpuEncoderPipeline) (bgra: byte[]) : byte[] =
    let enc = pipeline.Encoder

    // Push CUDA context — NVENC requires it for all API calls
    Cuda.cuCtxPushCurrent(pipeline.CudaCtx.Context) |> ignore

    try
        let nalData = enc.EncodeBGRA(bgra, enc.Width, enc.Height)

        let mutable poppedCtx = 0n
        Cuda.cuCtxPopCurrent(&poppedCtx) |> ignore

        // Detect keyframes from actual NAL content (more reliable than pipeline-delayed metadata)
        if nalData.Length > 0 then
            let (hasSlice, hasIDR) = scanNalTypes nalData
            if hasSlice then
                enc.SetKeyframeFlag(hasIDR)
                nalData
            else
                Array.empty // SPS/PPS only, no coded slice
        else
            Array.empty
    with ex ->
        let mutable poppedCtx = 0n
        try Cuda.cuCtxPopCurrent(&poppedCtx) |> ignore with _ -> ()
        if encodeLogCount < 5 then
            eprintfn "[gpu-pipeline] encodeFrame error: %s" ex.Message
        encodeLogCount <- encodeLogCount + 1
        Array.empty

/// Destroy the GPU encoding pipeline
let destroyGpuPipeline (pipeline: GpuEncoderPipeline) =
    (pipeline.Encoder :> IDisposable).Dispose()

    Cuda.cuCtxPushCurrent(pipeline.CudaCtx.Context) |> ignore
    match pipeline.GlResource with
    | Some res -> unregisterResource res
    | None -> ()
    Cuda.cuMemFree(pipeline.BgraDevicePtr) |> ignore
    Cuda.cuModuleUnload(pipeline.KernelModule) |> ignore
    let mutable poppedCtx = 0n
    Cuda.cuCtxPopCurrent(&poppedCtx) |> ignore

    destroyCudaContext pipeline.CudaCtx
    printfn "[gpu-pipeline] Destroyed"

// ============================================================================
// GL-direct NVENC Encoder — zero-copy, no CUDA, uses NV_ENC_DEVICE_TYPE_OPENGL
// ============================================================================

/// NVENC encoder that opens a session with NV_ENC_DEVICE_TYPE_OPENGL,
/// registers a GL texture directly as input, and encodes RGBA→H.264
/// with no CUDA context, no CUDA kernels, and no memory copies.
/// EGL context must be current when constructing and when calling Encode().
type GlNvencEncoder(width: int, height: int, initialBitrate: int) =
    let mutable encoder: nativeint = 0n
    let mutable bitstreamBuffer: nativeint = 0n
    let mutable registeredResource: nativeint = 0n
    let mutable disposed = false
    let mutable frameCount = 0UL
    let mutable forceKeyframe = false
    let mutable lastFrameWasKeyframe = false
    let mutable currentBitrate = initialBitrate

    // Function pointers from NVENC
    let mutable fnInitializeEncoder: NvEncInitializeEncoderDelegate = null
    let mutable fnCreateBitstreamBuffer: NvEncCreateBitstreamBufferDelegate = null
    let mutable fnDestroyBitstreamBuffer: NvEncDestroyBitstreamBufferDelegate = null
    let mutable fnEncodePicture: NvEncEncodePictureDelegate = null
    let mutable fnLockBitstream: NvEncLockBitstreamDelegate = null
    let mutable fnUnlockBitstream: NvEncUnlockBitstreamDelegate = null
    let mutable fnRegisterResource: NvEncRegisterResourceDelegate = null
    let mutable fnUnregisterResource: NvEncUnregisterResourceDelegate = null
    let mutable fnMapInputResource: NvEncMapInputResourceDelegate = null
    let mutable fnUnmapInputResource: NvEncUnmapInputResourceDelegate = null
    let mutable fnDestroyEncoder: NvEncDestroyEncoderDelegate = null
    let mutable fnReconfigureEncoder: NvEncReconfigureEncoderDelegate = null
    let mutable fnGetPresetConfigEx: NvEncGetEncodePresetConfigExDelegate = null

    // GL texture resource struct pointer (kept alive for lifetime of registration)
    let mutable glTexResource: nativeint = 0n

    let STRUCT_BUF_SIZE = 8192

    // Persistent struct memory (allocated once, reused per frame)
    let picParamsPtr = Marshal.AllocHGlobal(STRUCT_BUF_SIZE)
    let lockBitstreamPtr = Marshal.AllocHGlobal(STRUCT_BUF_SIZE)
    let mapResourcePtr = Marshal.AllocHGlobal(STRUCT_BUF_SIZE)

    // Keep config alive for reconfigure
    let configPtr = Marshal.AllocHGlobal(STRUCT_BUF_SIZE)
    let initParamsPtr = Marshal.AllocHGlobal(STRUCT_BUF_SIZE)

    let check (name: string) (r: int) =
        if r <> NV_ENC_SUCCESS then
            failwithf "NVENC %s failed: %d" name r

    let zeroMem (ptr: nativeint) (size: int) =
        let zeroBlock = Array.zeroCreate<byte> size
        Marshal.Copy(zeroBlock, 0, ptr, size)

    do
        // No CUDA context push — we use the current EGL context

        // 1. Get function list
        let funcListPtr = Marshal.AllocHGlobal(FUNCLIST_SIZE)
        try
            zeroMem funcListPtr FUNCLIST_SIZE
            Marshal.WriteInt32(funcListPtr, 0, int (NV_ENCODE_API_FUNCTION_LIST_VER()))

            let r = NvEncodeAPICreateInstance(funcListPtr)
            check "NvEncodeAPICreateInstance" r

            let getFuncPtr offset =
                let ptr = readFuncPtr funcListPtr offset
                if ptr = 0n then failwithf "NVENC function at offset %d is null" offset
                ptr

            let fnOpenSessionEx = Marshal.GetDelegateForFunctionPointer<NvEncOpenEncodeSessionExDelegate>(getFuncPtr 240)
            fnInitializeEncoder <- Marshal.GetDelegateForFunctionPointer<NvEncInitializeEncoderDelegate>(getFuncPtr 96)
            fnCreateBitstreamBuffer <- Marshal.GetDelegateForFunctionPointer<NvEncCreateBitstreamBufferDelegate>(getFuncPtr 120)
            fnDestroyBitstreamBuffer <- Marshal.GetDelegateForFunctionPointer<NvEncDestroyBitstreamBufferDelegate>(getFuncPtr 128)
            fnEncodePicture <- Marshal.GetDelegateForFunctionPointer<NvEncEncodePictureDelegate>(getFuncPtr 136)
            fnLockBitstream <- Marshal.GetDelegateForFunctionPointer<NvEncLockBitstreamDelegate>(getFuncPtr 144)
            fnUnlockBitstream <- Marshal.GetDelegateForFunctionPointer<NvEncUnlockBitstreamDelegate>(getFuncPtr 152)
            fnRegisterResource <- Marshal.GetDelegateForFunctionPointer<NvEncRegisterResourceDelegate>(getFuncPtr 248)
            fnUnregisterResource <- Marshal.GetDelegateForFunctionPointer<NvEncUnregisterResourceDelegate>(getFuncPtr 256)
            fnMapInputResource <- Marshal.GetDelegateForFunctionPointer<NvEncMapInputResourceDelegate>(getFuncPtr 208)
            fnUnmapInputResource <- Marshal.GetDelegateForFunctionPointer<NvEncUnmapInputResourceDelegate>(getFuncPtr 216)
            fnDestroyEncoder <- Marshal.GetDelegateForFunctionPointer<NvEncDestroyEncoderDelegate>(getFuncPtr 224)
            fnReconfigureEncoder <- Marshal.GetDelegateForFunctionPointer<NvEncReconfigureEncoderDelegate>(getFuncPtr 264)
            fnGetPresetConfigEx <- Marshal.GetDelegateForFunctionPointer<NvEncGetEncodePresetConfigExDelegate>(getFuncPtr 320)

            // 2. Open encode session with OpenGL device type
            let sessionParamsPtr = Marshal.AllocHGlobal(STRUCT_BUF_SIZE)
            try
                zeroMem sessionParamsPtr STRUCT_BUF_SIZE
                Marshal.WriteInt32(sessionParamsPtr, 0, int (NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER()))
                Marshal.WriteInt32(sessionParamsPtr, 4, int NV_ENC_DEVICE_TYPE_OPENGL)  // OpenGL, not CUDA
                Marshal.WriteIntPtr(sessionParamsPtr, 8, 0n)                            // device = NULL (use current EGL context)
                Marshal.WriteInt32(sessionParamsPtr, 24, int (getApiVersion()))

                let encoderPtr = Marshal.AllocHGlobal(8)
                try
                    Marshal.WriteIntPtr(encoderPtr, 0, 0n)
                    let r = fnOpenSessionEx.Invoke(sessionParamsPtr, encoderPtr)
                    check "nvEncOpenEncodeSessionEx (GL)" r
                    encoder <- Marshal.ReadIntPtr(encoderPtr, 0)
                    printfn "[gl-nvenc] Session opened with OpenGL device type"
                finally
                    Marshal.FreeHGlobal(encoderPtr)
            finally
                Marshal.FreeHGlobal(sessionParamsPtr)

            // 3. Get preset config
            let presetConfigBufSize = 16384
            let presetConfigPtr = Marshal.AllocHGlobal(presetConfigBufSize)
            try
                zeroMem presetConfigPtr presetConfigBufSize
                Marshal.WriteInt32(presetConfigPtr, 0, int (NV_ENC_PRESET_CONFIG_VER()))
                Marshal.WriteInt32(presetConfigPtr, 8, int (NV_ENC_CONFIG_VER()))

                let r = fnGetPresetConfigEx.Invoke(
                    encoder, NV_ENC_CODEC_H264_GUID, NV_ENC_PRESET_P1_GUID,
                    NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY, presetConfigPtr)
                check "nvEncGetEncodePresetConfigEx (GL)" r

                let configSize = 3072
                let src = Array.zeroCreate<byte> configSize
                Marshal.Copy(presetConfigPtr + 8n, src, 0, configSize)
                Marshal.Copy(src, 0, configPtr, configSize)
            finally
                Marshal.FreeHGlobal(presetConfigPtr)

            // 4. Modify config (same as CUDA path)
            writeGuid configPtr 4 NV_ENC_H264_PROFILE_MAIN_GUID
            Marshal.WriteInt32(configPtr, 20, 60)    // gopLength
            Marshal.WriteInt32(configPtr, 24, 1)     // frameIntervalP

            // Capped VBR (not bare CQP): a maxBitRate + VBV buffer bound every frame's size so
            // no single frame — notably a full-screen scene change (e.g. closing a window) — can
            // balloon past the advertised H.264 level. Hardware decoders enforce level/HRD limits
            // and reject oversized frames (then can't resync until the next IDR → stuck ~1fps);
            // software decoders ignore the limits, which is why headless decoded fine. maxBitRate
            // 15Mbps is well under level 4.2's ~50Mbps; VBV ~0.5s bounds the per-frame spike.
            Marshal.WriteInt32(configPtr, 44, 1)            // rateControlMode = NV_ENC_PARAMS_RC_VBR (capped)
            Marshal.WriteInt32(configPtr, 60, 10_000_000)   // averageBitRate 10 Mbps
            Marshal.WriteInt32(configPtr, 64, 15_000_000)   // maxBitRate 15 Mbps
            Marshal.WriteInt32(configPtr, 68, 7_500_000)    // vbvBufferSize ~0.5s @ maxrate (caps per-frame size)
            Marshal.WriteInt32(configPtr, 72, 7_500_000)    // vbvInitialDelay

            let h264Flags = Marshal.ReadInt32(configPtr, 168)
            Marshal.WriteInt32(configPtr, 168, h264Flags ||| 0x1000)

            printfn "[gl-nvenc] Config: VBR (avg 10M / max 15M, vbv 0.5s), GOP 60, Main profile, repeatSPSPPS"

            // 5. Initialize encoder with ABGR buffer format
            zeroMem initParamsPtr STRUCT_BUF_SIZE
            Marshal.WriteInt32(initParamsPtr, 0, int (NV_ENC_INITIALIZE_PARAMS_VER()))
            writeGuid initParamsPtr 4 NV_ENC_CODEC_H264_GUID
            writeGuid initParamsPtr 20 NV_ENC_PRESET_P1_GUID
            Marshal.WriteInt32(initParamsPtr, 36, width)
            Marshal.WriteInt32(initParamsPtr, 40, height)
            Marshal.WriteInt32(initParamsPtr, 44, width)
            Marshal.WriteInt32(initParamsPtr, 48, height)
            Marshal.WriteInt32(initParamsPtr, 52, 60)   // frameRateNum
            Marshal.WriteInt32(initParamsPtr, 56, 1)    // frameRateDen
            Marshal.WriteInt32(initParamsPtr, 60, 0)    // enableEncodeAsync
            Marshal.WriteInt32(initParamsPtr, 64, 1)    // enablePTD
            Marshal.WriteIntPtr(initParamsPtr, 88, configPtr)
            Marshal.WriteInt32(initParamsPtr, 96, width)
            Marshal.WriteInt32(initParamsPtr, 100, height)
            Marshal.WriteInt32(initParamsPtr, 136, int NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY)
            Marshal.WriteInt32(initParamsPtr, 140, int NV_ENC_BUFFER_FORMAT_ABGR)  // ABGR, not NV12

            let r = fnInitializeEncoder.Invoke(encoder, initParamsPtr)
            check "nvEncInitializeEncoder (GL)" r
            printfn "[gl-nvenc] Encoder initialized (%dx%d, ABGR)" width height

            // 6. Create output bitstream buffer
            let createBufPtr = Marshal.AllocHGlobal(STRUCT_BUF_SIZE)
            try
                zeroMem createBufPtr STRUCT_BUF_SIZE
                Marshal.WriteInt32(createBufPtr, 0, int (NV_ENC_CREATE_BITSTREAM_BUFFER_VER()))

                let r = fnCreateBitstreamBuffer.Invoke(encoder, createBufPtr)
                check "nvEncCreateBitstreamBuffer (GL)" r
                bitstreamBuffer <- Marshal.ReadIntPtr(createBufPtr, 16)
            finally
                Marshal.FreeHGlobal(createBufPtr)

            // No NV12 buffer, no NVENC input buffer, no CUDA resource registration
            printfn "[gl-nvenc] Encoder ready: %dx%d, zero-copy GL path" width height
        finally
            Marshal.FreeHGlobal(funcListPtr)

    member _.Width = width
    member _.Height = height
    member _.LastFrameWasKeyframe = lastFrameWasKeyframe

    member _.RequestKeyframe() =
        forceKeyframe <- true

    member _.SetKeyframeFlag(isKeyframe: bool) =
        lastFrameWasKeyframe <- isKeyframe

    member _.SetBitrate(bps: int) =
        currentBitrate <- max 500_000 (min 50_000_000 bps)
        Marshal.WriteInt32(configPtr, 60, currentBitrate)
        Marshal.WriteInt32(configPtr, 64, currentBitrate)
        Marshal.WriteInt32(configPtr, 68, currentBitrate / 60)
        let r = fnReconfigureEncoder.Invoke(encoder, initParamsPtr)
        if r <> NV_ENC_SUCCESS then
            eprintfn "[gl-nvenc] ReconfigureEncoder failed: %d (bitrate change ignored)" r

    member _.GetBitrate() = int64 currentBitrate

    /// Register a GL texture (GL_TEXTURE_2D, GL_RGBA8) as NVENC input resource.
    /// Must be called once after construction, with EGL context current.
    member _.RegisterTexture(glTexId: int) =
        // NV_ENC_INPUT_RESOURCE_OPENGL_TEX: { uint32 texture, uint32 target }
        // resourceToRegister must point to this struct, not the texture ID directly
        glTexResource <- Marshal.AllocHGlobal(8)
        Marshal.WriteInt32(glTexResource, 0, glTexId)    // texture name
        Marshal.WriteInt32(glTexResource, 4, 0x0DE1)     // GL_TEXTURE_2D

        let regPtr = Marshal.AllocHGlobal(STRUCT_BUF_SIZE)
        try
            zeroMem regPtr STRUCT_BUF_SIZE
            Marshal.WriteInt32(regPtr, 0, int (NV_ENC_REGISTER_RESOURCE_VER()))
            Marshal.WriteInt32(regPtr, 4, int NV_ENC_INPUT_RESOURCE_TYPE_OPENGL_TEX)
            Marshal.WriteInt32(regPtr, 8, width)
            Marshal.WriteInt32(regPtr, 12, height)
            Marshal.WriteInt32(regPtr, 16, width * 4)                     // pitch = RGBA stride
            Marshal.WriteInt32(regPtr, 20, 0)                             // subResourceIndex = 0
            Marshal.WriteIntPtr(regPtr, 24, glTexResource)                // ptr to NV_ENC_INPUT_RESOURCE_OPENGL_TEX
            Marshal.WriteInt32(regPtr, 40, int NV_ENC_BUFFER_FORMAT_ABGR) // ABGR
            Marshal.WriteInt32(regPtr, 44, int NV_ENC_INPUT_IMAGE)

            let r = fnRegisterResource.Invoke(encoder, regPtr)
            check "nvEncRegisterResource (GL texture)" r
            registeredResource <- Marshal.ReadIntPtr(regPtr, 32)
            printfn "[gl-nvenc] Registered GL texture %d (GL_TEXTURE_2D) as NVENC input" glTexId
        finally
            Marshal.FreeHGlobal(regPtr)

    /// Encode the current FBO content via the registered GL texture.
    /// EGL context must be current. Returns H.264 NAL data.
    member _.Encode() : byte[] =
        if disposed then Array.empty
        else
            // Map the registered GL resource
            zeroMem mapResourcePtr STRUCT_BUF_SIZE
            Marshal.WriteInt32(mapResourcePtr, 0, int (NV_ENC_MAP_INPUT_RESOURCE_VER()))
            Marshal.WriteIntPtr(mapResourcePtr, 16, registeredResource)

            let r = fnMapInputResource.Invoke(encoder, mapResourcePtr)
            if r <> NV_ENC_SUCCESS then
                eprintfn "[gl-nvenc] MapInputResource failed: %d" r
                Array.empty
            else

            let mappedResource = Marshal.ReadIntPtr(mapResourcePtr, 24)
            try
                zeroMem picParamsPtr STRUCT_BUF_SIZE
                Marshal.WriteInt32(picParamsPtr, 0, int (NV_ENC_PIC_PARAMS_VER()))
                Marshal.WriteInt32(picParamsPtr, 4, width)
                Marshal.WriteInt32(picParamsPtr, 8, height)
                Marshal.WriteInt32(picParamsPtr, 12, width * 4)  // pitch = RGBA stride

                let mutable flags = 0u
                if forceKeyframe || frameCount = 0UL then
                    flags <- flags ||| NV_ENC_PIC_FLAG_FORCEIDR
                    forceKeyframe <- false
                Marshal.WriteInt32(picParamsPtr, 16, int flags)

                Marshal.WriteInt32(picParamsPtr, 20, int frameCount)
                Marshal.WriteInt64(picParamsPtr, 24, int64 frameCount)
                Marshal.WriteIntPtr(picParamsPtr, 40, mappedResource)
                Marshal.WriteIntPtr(picParamsPtr, 48, bitstreamBuffer)
                Marshal.WriteInt32(picParamsPtr, 64, int NV_ENC_BUFFER_FORMAT_ABGR)
                Marshal.WriteInt32(picParamsPtr, 68, int NV_ENC_PIC_STRUCT_FRAME)

                frameCount <- frameCount + 1UL

                let r = fnEncodePicture.Invoke(encoder, picParamsPtr)
                if r <> NV_ENC_SUCCESS then
                    eprintfn "[gl-nvenc] EncodePicture failed: %d" r
                    Array.empty
                else

                zeroMem lockBitstreamPtr STRUCT_BUF_SIZE
                Marshal.WriteInt32(lockBitstreamPtr, 0, int (NV_ENC_LOCK_BITSTREAM_VER()))
                Marshal.WriteInt32(lockBitstreamPtr, 4, 1)  // doNotWait
                Marshal.WriteIntPtr(lockBitstreamPtr, 8, bitstreamBuffer)

                let r = fnLockBitstream.Invoke(encoder, lockBitstreamPtr)
                if r <> NV_ENC_SUCCESS then
                    eprintfn "[gl-nvenc] LockBitstream failed: %d" r
                    Array.empty
                else

                try
                    let size = Marshal.ReadInt32(lockBitstreamPtr, 36)
                    let dataPtr = Marshal.ReadIntPtr(lockBitstreamPtr, 56)
                    let pictureType = Marshal.ReadInt32(lockBitstreamPtr, 64)
                    lastFrameWasKeyframe <- (pictureType = 3)

                    if size > 0 then
                        let nalData = Array.zeroCreate<byte> size
                        Marshal.Copy(dataPtr, nalData, 0, size)
                        nalData
                    else
                        Array.empty
                finally
                    fnUnlockBitstream.Invoke(encoder, bitstreamBuffer) |> ignore
            finally
                fnUnmapInputResource.Invoke(encoder, mappedResource) |> ignore

    interface IDisposable with
        member _.Dispose() =
            if not disposed then
                disposed <- true
                if registeredResource <> 0n then
                    fnUnregisterResource.Invoke(encoder, registeredResource) |> ignore
                if bitstreamBuffer <> 0n then
                    fnDestroyBitstreamBuffer.Invoke(encoder, bitstreamBuffer) |> ignore
                if encoder <> 0n then
                    fnDestroyEncoder.Invoke(encoder) |> ignore

                Marshal.FreeHGlobal(picParamsPtr)
                Marshal.FreeHGlobal(lockBitstreamPtr)
                Marshal.FreeHGlobal(mapResourcePtr)
                Marshal.FreeHGlobal(configPtr)
                Marshal.FreeHGlobal(initParamsPtr)
                if glTexResource <> 0n then
                    Marshal.FreeHGlobal(glTexResource)
                printfn "[gl-nvenc] Encoder disposed"

// ============================================================================
// GL-direct NVENC Pipeline
// ============================================================================

type GlNvencPipeline = {
    Encoder: GlNvencEncoder
    GlTexId: int
}

/// Create GL-direct NVENC pipeline. EGL context must be current.
let createGlNvencPipeline (width: int) (height: int) (bitrate: int) (glTexId: int) : GlNvencPipeline =
    let encoder = new GlNvencEncoder(width, height, bitrate)
    encoder.RegisterTexture(glTexId)
    { Encoder = encoder; GlTexId = glTexId }

/// Encode from GL texture via GL-direct NVENC. Returns H.264 NAL data.
let encodeGlDirect (pipeline: GlNvencPipeline) : byte[] =
    let nalData = pipeline.Encoder.Encode()
    if nalData.Length > 0 then
        let (hasSlice, hasIDR) = scanNalTypes nalData
        if hasSlice then
            pipeline.Encoder.SetKeyframeFlag(hasIDR)
            nalData
        else Array.empty
    else Array.empty

/// Destroy GL-direct NVENC pipeline.
let destroyGlNvencPipeline (pipeline: GlNvencPipeline) =
    (pipeline.Encoder :> IDisposable).Dispose()
    printfn "[gl-nvenc-pipeline] Destroyed"
