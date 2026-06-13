/// Intel VAAPI H.264 encoder.
///
/// The heavy lifting (hwdevice/hwframes contexts, BGRA→NV12 conversion, VA
/// surface upload) lives in libcomposit_ffmpeg.so (src/ffmpeg_helpers.c);
/// this wrapper moves BGRA frames in and Annex B NAL data out.
///
/// VAAPI can't change bitrate mid-stream, so SetBitrate stores the request
/// and Encode() transparently reopens the encoder (rate-limited, and only on
/// a meaningful change) on the render thread.
module Composit.VaapiEncoder

open System
open System.Runtime.InteropServices
open System.Threading
open FSharp.NativeInterop

#nowarn "9"

module private Native =
    /// Same resolver as the FFmpeg encoder (one DllImportResolver per assembly)
    let init () = Composit.Encoder.LibResolver.init ()

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint composit_vaapi_open(string device, int width, int height, int64 bitrate, int fps)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern int composit_vaapi_encode(nativeint enc, nativeint bgra, int bgraStride, int forceKey,
                                     nativeint& outData, int& outSize, int& outIsKey)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern void composit_vaapi_release_packet(nativeint enc)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern void composit_vaapi_close(nativeint enc)

type VaapiEncoder(device: string, width: int, height: int, initialBitrate: int64) =
    do Native.init()

    let mutable enc =
        let e = Native.composit_vaapi_open(device, width, height, initialBitrate, 60)
        if e = 0n then failwithf "h264_vaapi unavailable on %s" device
        e

    let mutable disposed = false
    let mutable forceKeyframe = false
    let mutable lastFrameWasKeyframe = false
    let mutable currentBitrate = initialBitrate
    // Written from WebRTC congestion-control callbacks (other threads)
    let mutable pendingBitrate = initialBitrate
    let mutable lastReconfigureTicks = DateTime.UtcNow.Ticks

    /// Reopen the encoder when congestion control wants a meaningfully different
    /// bitrate. Runs on the encode thread; at most every 2s and only on >15% change.
    let maybeReconfigure () =
        let pending = Interlocked.Read(&pendingBitrate)
        if pending <> currentBitrate then
            let now = DateTime.UtcNow.Ticks
            let delta = abs (pending - currentBitrate)
            if delta * 100L > currentBitrate * 15L && now - lastReconfigureTicks > TimeSpan.TicksPerSecond * 2L then
                let newEnc = Native.composit_vaapi_open(device, width, height, pending, 60)
                if newEnc <> 0n then
                    Native.composit_vaapi_close(enc)
                    enc <- newEnc
                    currentBitrate <- pending
                    lastReconfigureTicks <- now
                    forceKeyframe <- true   // new stream state, decoders need an IDR
                    printfn "[vaapi] Reconfigured to %d kbps" (pending / 1000L)
                else
                    // Keep the old encoder; stop retrying this target
                    Interlocked.Exchange(&pendingBitrate, currentBitrate) |> ignore

    member _.Width = width
    member _.Height = height
    member _.CodecName = "h264_vaapi"
    member _.Device = device
    member _.LastFrameWasKeyframe = lastFrameWasKeyframe

    /// Request that the next frame be encoded as a keyframe (IDR)
    member _.RequestKeyframe() =
        forceKeyframe <- true

    /// Set the encoder bitrate (bits per second); applied on the next Encode
    member _.SetBitrate(bps: int) =
        let clamped = max 500_000L (min 50_000_000L (int64 bps))
        Interlocked.Exchange(&pendingBitrate, clamped) |> ignore

    member _.GetBitrate() = currentBitrate

    /// Encode a BGRA framebuffer. Returns Annex B NAL data, or empty if no output.
    member _.Encode(bgraFramebuffer: byte[]) : byte[] =
        if disposed then Array.empty
        else
            maybeReconfigure ()
            use bgraHandle = fixed bgraFramebuffer
            let bgraPtr = NativePtr.toNativeInt bgraHandle
            let mutable data = 0n
            let mutable size = 0
            let mutable isKey = 0
            let ret = Native.composit_vaapi_encode(enc, bgraPtr, width * 4,
                                                   (if forceKeyframe then 1 else 0),
                                                   &data, &size, &isKey)
            if ret > 0 then
                forceKeyframe <- false
                lastFrameWasKeyframe <- isKey <> 0
                let nalData = Array.zeroCreate<byte> size
                Marshal.Copy(data, nalData, 0, size)
                Native.composit_vaapi_release_packet(enc)
                nalData
            elif ret = 0 then
                Array.empty
            else
                printfn "[vaapi] encode failed: %d" ret
                Array.empty

    interface IDisposable with
        member _.Dispose() =
            if not disposed then
                disposed <- true
                Native.composit_vaapi_close(enc)
                enc <- 0n
                printfn "[vaapi] Disposed"

/// Probe for a VAAPI-capable render node. COMPOSIT_VAAPI_DEVICE overrides;
/// otherwise each /dev/dri/renderD12x is tried until h264_vaapi opens.
let tryCreate (width: int) (height: int) (bitrate: int64) : VaapiEncoder option =
    let devices =
        match Environment.GetEnvironmentVariable("COMPOSIT_VAAPI_DEVICE") with
        | null | "" -> [ for i in 128..131 -> sprintf "/dev/dri/renderD%d" i ]
        | dev -> [ dev ]
    devices
    |> List.filter IO.File.Exists
    |> List.tryPick (fun dev ->
        try
            let e = new VaapiEncoder(dev, width, height, bitrate)
            printfn "[vaapi] h264_vaapi encoder on %s (%dx%d)" dev width height
            Some e
        with ex ->
            printfn "[vaapi] %s: %s" dev ex.Message
            None)
