/// H.264/H.265 video encoder using FFmpeg (NVENC hardware or software fallback)
module Composit.Encoder

open System
open System.Runtime.InteropServices
open FSharp.NativeInterop

#nowarn "9"

// ============================================================================
// FFmpeg Constants
// ============================================================================

[<Literal>]
let AV_PIX_FMT_YUV420P = 0

[<Literal>]
let AV_PIX_FMT_NV12 = 23

[<Literal>]
let AV_PIX_FMT_BGRA = 28

[<Literal>]
let SWS_BILINEAR = 2

[<Literal>]
let AV_PKT_FLAG_KEY = 1

[<Literal>]
let AV_PICTURE_TYPE_NONE = 0

[<Literal>]
let AV_PICTURE_TYPE_I = 1

// AVERROR(EAGAIN) on Linux = -11
[<Literal>]
let AVERROR_EAGAIN = -11

// AVERROR_EOF = -(ord('E') | ord('O')<<8 | ord('F')<<16 | 32<<24)
let AVERROR_EOF = -(int 'E' ||| (int 'O' <<< 8) ||| (int 'F' <<< 16) ||| (32 <<< 24))

// ============================================================================
// Native Library Resolver
// ============================================================================

module LibResolver =
    let private tryLoadVersioned (baseName: string) (versions: int list) =
        let mutable handle = 0n
        if NativeLibrary.TryLoad(baseName + ".so", &handle) then handle
        else
            versions
            |> List.tryPick (fun v ->
                let mutable h = 0n
                if NativeLibrary.TryLoad(sprintf "%s.so.%d" baseName v, &h) then Some h
                else None)
            |> Option.defaultValue 0n

    let mutable private initialized = false

    /// Resolver for all FFmpeg-related natives. Shared by Encoder and VaapiEncoder;
    /// only one DllImportResolver may be registered per assembly, so whichever
    /// module initializes first wins and the second registration is a no-op.
    let resolve (name: string) : nativeint =
        match name with
        | "libavcodec" -> tryLoadVersioned "libavcodec" [62; 61; 60; 59; 58]
        | "libavutil" -> tryLoadVersioned "libavutil" [60; 59; 58; 57; 56]
        | "libswscale" -> tryLoadVersioned "libswscale" [9; 8; 7; 6; 5]
        | "libcomposit_ffmpeg" ->
            let mutable h = 0n
            // Next to the binary first, then CWD, then standard paths
            if NativeLibrary.TryLoad(System.IO.Path.Combine(System.AppContext.BaseDirectory, "libcomposit_ffmpeg.so"), &h) then h
            elif NativeLibrary.TryLoad("./libcomposit_ffmpeg.so", &h) then h
            elif NativeLibrary.TryLoad("libcomposit_ffmpeg.so", &h) then h
            elif NativeLibrary.TryLoad("libcomposit_ffmpeg", &h) then h
            else 0n
        | _ -> 0n

    let init () =
        if not initialized then
            initialized <- true
            try
                NativeLibrary.SetDllImportResolver(
                    System.Reflection.Assembly.GetExecutingAssembly(),
                    DllImportResolver(fun name _assembly _path -> resolve name))
            with :? InvalidOperationException ->
                // Another module (VaapiEncoder) registered the same resolver already
                ()

// ============================================================================
// FFmpeg P/Invoke Bindings
// ============================================================================

module FFmpeg =
    // ---- libavcodec ----
    [<DllImport("libavcodec", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint avcodec_find_encoder_by_name(string name)

    [<DllImport("libavcodec", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint avcodec_alloc_context3(nativeint codec)

    [<DllImport("libavcodec", CallingConvention = CallingConvention.Cdecl)>]
    extern int avcodec_open2(nativeint ctx, nativeint codec, nativeint& options)

    [<DllImport("libavcodec", CallingConvention = CallingConvention.Cdecl)>]
    extern int avcodec_send_frame(nativeint ctx, nativeint frame)

    [<DllImport("libavcodec", CallingConvention = CallingConvention.Cdecl)>]
    extern int avcodec_receive_packet(nativeint ctx, nativeint pkt)

    [<DllImport("libavcodec", CallingConvention = CallingConvention.Cdecl)>]
    extern void avcodec_free_context(nativeint& ctx)

    [<DllImport("libavcodec", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint av_packet_alloc()

    [<DllImport("libavcodec", CallingConvention = CallingConvention.Cdecl)>]
    extern void av_packet_free(nativeint& pkt)

    [<DllImport("libavcodec", CallingConvention = CallingConvention.Cdecl)>]
    extern void av_packet_unref(nativeint pkt)

    // ---- libavutil ----
    [<DllImport("libavutil", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint av_frame_alloc()

    [<DllImport("libavutil", CallingConvention = CallingConvention.Cdecl)>]
    extern void av_frame_free(nativeint& frame)

    [<DllImport("libavutil", CallingConvention = CallingConvention.Cdecl)>]
    extern int av_frame_get_buffer(nativeint frame, int align)

    [<DllImport("libavutil", CallingConvention = CallingConvention.Cdecl)>]
    extern int av_frame_make_writable(nativeint frame)

    [<DllImport("libavutil", CallingConvention = CallingConvention.Cdecl)>]
    extern int av_opt_set(nativeint obj, string name, string value, int search_flags)

    [<DllImport("libavutil", CallingConvention = CallingConvention.Cdecl)>]
    extern int av_opt_set_int(nativeint obj, string name, int64 value, int search_flags)

    [<DllImport("libavutil", CallingConvention = CallingConvention.Cdecl)>]
    extern int av_dict_set(nativeint& dict, string key, string value, int flags)

    [<DllImport("libavutil", CallingConvention = CallingConvention.Cdecl)>]
    extern void av_dict_free(nativeint& dict)

    [<DllImport("libavutil", CallingConvention = CallingConvention.Cdecl)>]
    extern void av_log_set_level(int level)

    // ---- libswscale ----
    [<DllImport("libswscale", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint sws_getContext(int srcW, int srcH, int srcFormat,
                                     int dstW, int dstH, int dstFormat,
                                     int flags, nativeint srcFilter, nativeint dstFilter, nativeint param)

    [<DllImport("libswscale", CallingConvention = CallingConvention.Cdecl)>]
    extern void sws_freeContext(nativeint ctx)

    // ---- Helper library (libcomposit_ffmpeg.so) ----
    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern void composit_set_ctx_width(nativeint ctx, int width)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern void composit_set_ctx_height(nativeint ctx, int height)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern void composit_set_ctx_pix_fmt(nativeint ctx, int fmt)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern void composit_set_ctx_time_base(nativeint ctx, int num, int den)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern void composit_set_ctx_framerate(nativeint ctx, int num, int den)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern void composit_set_ctx_bit_rate(nativeint ctx, int64 bitrate)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern int64 composit_get_ctx_bit_rate(nativeint ctx)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern void composit_set_ctx_gop_size(nativeint ctx, int gop)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern void composit_set_ctx_max_b_frames(nativeint ctx, int bf)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern void composit_set_frame_width(nativeint frame, int width)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern void composit_set_frame_height(nativeint frame, int height)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern void composit_set_frame_format(nativeint frame, int fmt)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern void composit_set_frame_pts(nativeint frame, int64 pts)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint composit_get_frame_data(nativeint frame, int plane)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern int composit_get_frame_linesize(nativeint frame, int plane)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern void composit_set_frame_pict_type(nativeint frame, int pictType)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint composit_get_pkt_data(nativeint pkt)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern int composit_get_pkt_size(nativeint pkt)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern int composit_get_pkt_flags(nativeint pkt)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern int composit_scale_bgra_to_nv12(nativeint sws, nativeint bgraData, int bgraStride,
                                            int height, nativeint nv12Frame)

// ============================================================================
// H.265 Encoder
// ============================================================================

/// Try to open an encoder by name. Returns (codec, codecCtx, name) or None.
let private tryOpenEncoder (name: string) (width: int) (height: int) (bitrate: int64) =
    let codec = FFmpeg.avcodec_find_encoder_by_name(name)
    if codec = 0n then None
    else
        let mutable ctx = FFmpeg.avcodec_alloc_context3(codec)
        if ctx = 0n then None
        else
            // NVENC uses NV12, software encoders use YUV420P
            let pixFmt = if name.Contains("nvenc") then AV_PIX_FMT_NV12 else AV_PIX_FMT_YUV420P
            FFmpeg.composit_set_ctx_width(ctx, width)
            FFmpeg.composit_set_ctx_height(ctx, height)
            FFmpeg.composit_set_ctx_pix_fmt(ctx, pixFmt)
            FFmpeg.composit_set_ctx_time_base(ctx, 1, 60)
            FFmpeg.composit_set_ctx_framerate(ctx, 60, 1)
            FFmpeg.composit_set_ctx_bit_rate(ctx, bitrate)
            FFmpeg.composit_set_ctx_gop_size(ctx, 60)
            FFmpeg.composit_set_ctx_max_b_frames(ctx, 0)

            let mutable opts = 0n
            if name.Contains("nvenc") then
                FFmpeg.av_dict_set(&opts, "preset", "p1", 0) |> ignore
                FFmpeg.av_dict_set(&opts, "tune", "ull", 0) |> ignore
                FFmpeg.av_dict_set(&opts, "rc", "cbr", 0) |> ignore
                FFmpeg.av_dict_set(&opts, "zerolatency", "1", 0) |> ignore
                FFmpeg.av_dict_set(&opts, "delay", "0", 0) |> ignore
                FFmpeg.av_dict_set(&opts, "profile", "high", 0) |> ignore
            elif name = "libx264" then
                FFmpeg.av_dict_set(&opts, "preset", "ultrafast", 0) |> ignore
                FFmpeg.av_dict_set(&opts, "tune", "zerolatency", 0) |> ignore
                FFmpeg.av_dict_set(&opts, "profile", "high", 0) |> ignore
            else // libx265
                FFmpeg.av_dict_set(&opts, "preset", "ultrafast", 0) |> ignore
                FFmpeg.av_dict_set(&opts, "tune", "zerolatency", 0) |> ignore
                FFmpeg.av_dict_set(&opts, "x265-params", "bframes=0:rc-lookahead=0:scenecut=0", 0) |> ignore

            let ret = FFmpeg.avcodec_open2(ctx, codec, &opts)
            FFmpeg.av_dict_free(&opts)
            if ret < 0 then
                FFmpeg.avcodec_free_context(&ctx)
                printfn "[encoder] %s: avcodec_open2 failed (%d)" name ret
                None
            else
                Some (ctx, name, pixFmt)

type VideoEncoder(width: int, height: int, initialBitrate: int64, softwareOnly: bool) =
    let mutable codecCtx = 0n
    let mutable frame = 0n
    let mutable packet = 0n
    let mutable swsCtx = 0n
    let mutable frameCount = 0L
    let mutable disposed = false
    let mutable forceKeyframe = false
    let mutable lastFrameWasKeyframe = false
    let mutable codecName = ""
    let mutable pixFmt = AV_PIX_FMT_NV12

    do
        LibResolver.init()

        // Set FFmpeg log level to warning
        FFmpeg.av_log_set_level(24) // AV_LOG_WARNING

        // Try encoders in preference order
        let encoderNames =
            if softwareOnly then
                ["libx264"; "libx265"]
            else
                ["h264_nvenc"; "libx264"; "hevc_nvenc"; "libx265"]
        let opened =
            encoderNames |> List.tryPick (fun name ->
                printfn "[encoder] Trying %s..." name
                tryOpenEncoder name width height initialBitrate)

        match opened with
        | None -> failwith "No encoder available (tried h264_nvenc, libx264, hevc_nvenc, libx265)"
        | Some (ctx, name, fmt) ->
            codecCtx <- ctx
            codecName <- name
            pixFmt <- fmt

        printfn "[encoder] Using %s encoder (%dx%d, %d kbps, %s)" codecName width height (initialBitrate / 1000L)
            (if pixFmt = AV_PIX_FMT_NV12 then "NV12" else "YUV420P")

        // Allocate frame for encoder input
        frame <- FFmpeg.av_frame_alloc()
        if frame = 0n then failwith "Failed to allocate frame"
        FFmpeg.composit_set_frame_width(frame, width)
        FFmpeg.composit_set_frame_height(frame, height)
        FFmpeg.composit_set_frame_format(frame, pixFmt)
        let ret = FFmpeg.av_frame_get_buffer(frame, 0)
        if ret < 0 then failwithf "Failed to allocate frame buffer: %d" ret

        // Allocate packet
        packet <- FFmpeg.av_packet_alloc()
        if packet = 0n then failwith "Failed to allocate packet"

        // Create BGRA → encoder pixel format scaler
        swsCtx <- FFmpeg.sws_getContext(
            width, height, AV_PIX_FMT_BGRA,
            width, height, pixFmt,
            SWS_BILINEAR, 0n, 0n, 0n)
        if swsCtx = 0n then failwith "Failed to create sws context"

        printfn "[encoder] Initialized successfully"

    member _.Width = width
    member _.Height = height
    member _.CodecName = codecName
    member _.LastFrameWasKeyframe = lastFrameWasKeyframe

    /// Request that the next frame be encoded as a keyframe (IDR)
    member _.RequestKeyframe() =
        forceKeyframe <- true

    /// Set the encoder bitrate dynamically (bits per second)
    member _.SetBitrate(bps: int64) =
        let clamped = max 500_000L (min 50_000_000L bps)
        FFmpeg.composit_set_ctx_bit_rate(codecCtx, clamped)

    /// Get current bitrate
    member _.GetBitrate() =
        FFmpeg.composit_get_ctx_bit_rate(codecCtx)

    /// Encode a BGRA framebuffer. Returns H.265 NAL unit data, or empty array if no output.
    member _.Encode(bgraFramebuffer: byte[]) : byte[] =
        if disposed then Array.empty
        else
            // Make frame writable
            let ret = FFmpeg.av_frame_make_writable(frame)
            if ret < 0 then
                printfn "[encoder] av_frame_make_writable failed: %d" ret
                Array.empty
            else

            // Convert BGRA → NV12
            use bgraHandle = fixed bgraFramebuffer
            let bgraPtr = NativePtr.toNativeInt bgraHandle
            let scaleRet = FFmpeg.composit_scale_bgra_to_nv12(swsCtx, bgraPtr, width * 4, height, frame)
            if scaleRet <= 0 then
                printfn "[encoder] sws_scale failed: %d" scaleRet
                Array.empty
            else

            // Set PTS
            FFmpeg.composit_set_frame_pts(frame, frameCount)
            frameCount <- frameCount + 1L

            // Force keyframe if requested
            if forceKeyframe then
                FFmpeg.composit_set_frame_pict_type(frame, AV_PICTURE_TYPE_I)
                forceKeyframe <- false
            else
                FFmpeg.composit_set_frame_pict_type(frame, AV_PICTURE_TYPE_NONE)

            // Send frame to encoder
            let sendRet = FFmpeg.avcodec_send_frame(codecCtx, frame)
            if sendRet < 0 then
                if sendRet <> AVERROR_EAGAIN then
                    printfn "[encoder] avcodec_send_frame failed: %d" sendRet
                Array.empty
            else

            // Receive encoded packet
            let recvRet = FFmpeg.avcodec_receive_packet(codecCtx, packet)
            if recvRet < 0 then
                // EAGAIN means encoder needs more input - normal for first frames
                if recvRet <> AVERROR_EAGAIN && recvRet <> AVERROR_EOF then
                    printfn "[encoder] avcodec_receive_packet failed: %d" recvRet
                Array.empty
            else

            // Extract NAL data from packet
            let dataPtr = FFmpeg.composit_get_pkt_data(packet)
            let size = FFmpeg.composit_get_pkt_size(packet)
            let flags = FFmpeg.composit_get_pkt_flags(packet)
            lastFrameWasKeyframe <- (flags &&& AV_PKT_FLAG_KEY) <> 0

            let nalData = Array.zeroCreate<byte> size
            Marshal.Copy(dataPtr, nalData, 0, size)

            // Unref packet for reuse
            FFmpeg.av_packet_unref(packet)

            nalData

    interface IDisposable with
        member _.Dispose() =
            if not disposed then
                disposed <- true
                if swsCtx <> 0n then FFmpeg.sws_freeContext(swsCtx)
                if packet <> 0n then FFmpeg.av_packet_free(&packet)
                if frame <> 0n then FFmpeg.av_frame_free(&frame)
                if codecCtx <> 0n then FFmpeg.avcodec_free_context(&codecCtx)
                printfn "[encoder] Disposed"
