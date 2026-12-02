/// The in-process remote-desktop host: owns the video encoder, the WebSocket /
/// WebRTC / direct-UDP transports and desktop audio, and presents them to the
/// compositor core as a Composit.RemoteDesktop.IStreamingSink.
///
/// Streaming is enabled by `--ws-port N` (WebSocket viewer + WebRTC) and/or
/// `--stream-port N` (direct UDP viewers). Without either, `create` returns None
/// before touching any encoder module, so FFmpeg/CUDA/NVENC/libopus are never
/// loaded for the run.
module Composit.StreamingHost

open System
open Composit.RemoteDesktop

type private EncoderBackend =
    | GlNvenc of Composit.NvencEncoder.GlNvencPipeline
    | GpuNvenc of Composit.NvencEncoder.GpuEncoderPipeline
    | IntelVaapi of Composit.VaapiEncoder.VaapiEncoder
    | CpuFfmpeg of Composit.Encoder.VideoEncoder

/// Streaming switches read from the command line.
type StreamingOptions =
    { WsPort: int option
      StreamPort: int option
      /// `--software-encode`: force the CPU FFmpeg encoder (software codecs only).
      SoftwareEncode: bool
      /// `--audio`: desktop audio → Opus → WebRTC audio track.
      Audio: bool }

let private portArg (argv: string[]) (name: string) =
    argv |> Array.tryFindIndex ((=) name)
    |> Option.bind (fun i -> if i + 1 < argv.Length then Some (int argv.[i + 1]) else None)

let parseOptions (argv: string[]) =
    { WsPort = portArg argv "--ws-port"
      StreamPort = portArg argv "--stream-port"
      SoftwareEncode = argv |> Array.contains "--software-encode"
      Audio = argv |> Array.contains "--audio" }

let private encoderControls enc =
    match enc with
    | GlNvenc p -> (fun bps -> p.Encoder.SetBitrate bps), (fun () -> p.Encoder.RequestKeyframe())
    | GpuNvenc p -> (fun bps -> p.Encoder.SetBitrate bps), (fun () -> p.Encoder.RequestKeyframe())
    | IntelVaapi e -> (fun bps -> e.SetBitrate bps), (fun () -> e.RequestKeyframe())
    | CpuFfmpeg e -> (fun (_: int) -> ()), (fun () -> e.RequestKeyframe())

let private destroyEncoder enc =
    match enc with
    | GlNvenc pipeline -> Composit.NvencEncoder.destroyGlNvencPipeline pipeline
    | GpuNvenc pipeline -> Composit.NvencEncoder.destroyGpuPipeline pipeline
    | IntelVaapi e -> (e :> IDisposable).Dispose()
    | CpuFfmpeg e -> (e :> IDisposable).Dispose()

/// Try encoders in order: GL-direct NVENC (zero-copy) → CUDA NVENC → VAAPI → CPU FFmpeg.
/// COMPOSIT_ENCODER=nvenc|vaapi|cpu skips the others (testing/override).
let private createEncoder (options: StreamingOptions) (frames: IFrameSource) =
    let screenW, screenH = frames.Width, frames.Height
    if options.SoftwareEncode then
        // Force CPU FFmpeg encoder (--software-encode flag)
        try
            let encoder = new Composit.Encoder.VideoEncoder(screenW, screenH, 10_000_000L, true)
            printfn "[init] CPU encoder (FFmpeg, software-only) initialized (%dx%d)" screenW screenH
            Some (CpuFfmpeg encoder)
        with ex ->
            printfn "[init] Failed to initialize encoder: %s (streaming will be disabled)" ex.Message
            None
    else
        let preferredEncoder =
            match Environment.GetEnvironmentVariable("COMPOSIT_ENCODER") with
            | null -> ""
            | s -> s.ToLowerInvariant()
        let allowed name = preferredEncoder = "" || preferredEncoder = name
        let mutable result = None
        // 1. Try GL-direct NVENC (zero-copy, no CUDA)
        match (if allowed "nvenc" then frames.AcquireGlTexture() else None) with
        | Some texId ->
            try
                // Register the Y-flipped texture (GL FBO is bottom-up, NVENC reads top-down)
                let pipeline = Composit.NvencEncoder.createGlNvencPipeline screenW screenH 10_000_000 texId
                result <- Some (GlNvenc pipeline)
                printfn "[init] GL-direct NVENC encoder initialized (zero-copy, %dx%d)" screenW screenH
            with ex ->
                printfn "[init] GL-direct NVENC unavailable: %s, trying CUDA path..." ex.Message
        | None -> ()
        // 2. Fall back to CUDA NVENC
        if result.IsNone && allowed "nvenc" then
            try
                let pipeline = Composit.NvencEncoder.createGpuPipeline screenW screenH 10_000_000
                result <- Some (GpuNvenc pipeline)
                printfn "[init] GPU encoder (NVENC/CUDA) initialized (%dx%d)" screenW screenH
            with ex ->
                printfn "[init] NVENC unavailable: %s, trying FFmpeg..." ex.Message
        // 3. Try Intel VAAPI (hardware H.264 on the iGPU)
        if result.IsNone && allowed "vaapi" then
            match Composit.VaapiEncoder.tryCreate screenW screenH 10_000_000L with
            | Some encoder ->
                result <- Some (IntelVaapi encoder)
                printfn "[init] Intel VAAPI encoder initialized (%dx%d)" screenW screenH
            | None ->
                printfn "[init] VAAPI unavailable, trying CPU FFmpeg..."
        // 4. Fall back to CPU FFmpeg
        if result.IsNone then
            try
                let encoder = new Composit.Encoder.VideoEncoder(screenW, screenH, 10_000_000L, false)
                result <- Some (CpuFfmpeg encoder)
                printfn "[init] CPU encoder (FFmpeg) initialized (%dx%d)" screenW screenH
            with ex ->
                printfn "[init] Failed to initialize encoder: %s (streaming will be disabled)" ex.Message
        result

type private StreamingSink
    (options: StreamingOptions,
     frames: IFrameSource,
     ws: Composit.WebSocketServer.WsServer option,
     webRtc: Composit.WebRtcSender option,
     stream: Composit.Streaming.StreamingServer option) =

    let mutable encoder : EncoderBackend option = None
    /// Unix-ms of the last video frame encoded+sent — caps the stream to ~60fps. The render
    /// loop can run much faster; sending every iteration floods the browser's WebCodecs
    /// decoder (1080p H.264 can't keep up) and backs it up to ~1fps.
    let mutable lastVideoSendMs = 0L
    let mutable bitmapSentAt = 0L
    // Last cursor sent to web viewers (255 = never, 254 = an image was sent last)
    let mutable lastSentCursorShape = 255uy
    let mutable lastCursorSig = ""

    /// Wire WebRTC congestion control + keyframe requests to the live encoder.
    let wireWebRtc () =
        match webRtc, encoder with
        | Some sender, Some enc ->
            let setBitrate, reqKeyframe = encoderControls enc
            sender.SetBitrate <- setBitrate
            sender.RequestKeyframe <- reqKeyframe
        | _ -> ()

    let hasConsumer () =
        (webRtc |> Option.exists (fun s -> s.HasConnectedViewer)) ||
        (stream |> Option.exists (fun s -> s.ClientCount > 0)) ||
        (ws |> Option.exists (fun w -> w.HasClients))

    let sendVideo (ts: uint32) (nalData: byte[]) (isKey: bool) =
        match ws with
        | Some ws -> ws.SendFrame(nalData, isKey, ts)
        | None -> ()
        match stream with
        | Some stream when stream.ClientCount > 0 -> stream.SendFrame(nalData, isKey, ts)
        | _ -> ()
        match webRtc with
        | Some sender -> sender.SendVideoFrame(nalData, isKey)
        | None -> ()

    /// Encode the most recent composited frame at the viewer cadence.
    let encodeFrame () =
        match encoder with
        | Some encoderBackend ->
            let videoNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            // Only run the encoder when something is actually watching (the loop
            // ticks at 60Hz, so without this it would encode for nobody).
            if frames.FrameCount = 0UL || not (hasConsumer ()) || videoNowMs - lastVideoSendMs < 16L then () else
            lastVideoSendMs <- videoNowMs
            let ts = uint32 (videoNowMs &&& 0xFFFFFFFFL)
            let sendVideo = sendVideo ts
            let keyframeRequest () =
                let requestedKeyframe = ws |> Option.exists (fun ws -> ws.ConsumeKeyframeRequest())
                let allKeyframes = ws |> Option.exists (fun ws -> ws.NeedsAllKeyframes)
                requestedKeyframe, allKeyframes
            match encoderBackend with
            | GlNvenc pipeline ->
                let requestedKeyframe, allKeyframes = keyframeRequest ()
                if requestedKeyframe then
                    printfn "[encode] Keyframe requested for new client"
                if requestedKeyframe || allKeyframes then
                    pipeline.Encoder.RequestKeyframe()
                // Blit main FBO → flipped texture (Y-flip for NVENC)
                frames.AcquireGlTexture() |> ignore
                let nalData = Composit.NvencEncoder.encodeGlDirect pipeline
                if nalData.Length > 0 then
                    let isKey = pipeline.Encoder.LastFrameWasKeyframe
                    if isKey && (requestedKeyframe || not allKeyframes) then
                        printfn "[encode] IDR frame sent (%d bytes)" nalData.Length
                    sendVideo nalData isKey
            | GpuNvenc pipeline ->
                let requestedKeyframe, allKeyframes = keyframeRequest ()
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
                    match frames.AcquireCpuFrame() with
                    | Some fb ->
                        let nalData = Composit.NvencEncoder.encodeWithCuda pipeline fb
                        if nalData.Length > 0 then
                            sendVideo nalData pipeline.Encoder.LastFrameWasKeyframe
                    | None -> ()
            | IntelVaapi encoder ->
                // Intel hardware path: BGRA from framebuffer → VA surface → H.264
                match frames.AcquireCpuFrame() with
                | Some fb ->
                    let requestedKeyframe, allKeyframes = keyframeRequest ()
                    if requestedKeyframe || allKeyframes then
                        encoder.RequestKeyframe()
                    let nalData = encoder.Encode(fb)
                    if nalData.Length > 0 then
                        sendVideo nalData encoder.LastFrameWasKeyframe
                | None -> ()
            | CpuFfmpeg encoder ->
                // CPU path: encode from headless framebuffer
                match frames.AcquireCpuFrame() with
                | Some fb ->
                    let requestedKeyframe, allKeyframes = keyframeRequest ()
                    if requestedKeyframe || allKeyframes then
                        encoder.RequestKeyframe()
                    let nalData = encoder.Encode(fb)
                    if nalData.Length > 0 then
                        sendVideo nalData encoder.LastFrameWasKeyframe
                | None -> ()
        | None -> ()

    /// Raw-bitmap fallback for web viewers without an H.264 decoder.
    let sendBitmapFallback () =
        match ws with
        | Some ws when ws.NeedsBitmapFallback && Environment.TickCount64 - bitmapSentAt >= 100L ->
            bitmapSentAt <- Environment.TickCount64
            let ts = uint32 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&& 0xFFFFFFFFL)
            match frames.AcquireCpuFrame() with
            | Some fb -> ws.SendBitmapFrame(fb, frames.Width, frames.Height, ts)
            | None -> ()
        | _ -> ()

    member _.Start() =
        if options.WsPort.IsSome || options.StreamPort.IsSome then
            encoder <- createEncoder options frames
        wireWebRtc ()

    interface IStreamingSink with
        member _.HasConsumer = hasConsumer ()
        member _.ServesWebViewers = ws.IsSome
        member _.EncodesFromGpu =
            match encoder with
            | Some (GlNvenc _) -> true
            | Some (GpuNvenc p) -> p.GlResource.IsSome
            | _ -> false

        member _.FrameReady(_damage) =
            encodeFrame ()
            sendBitmapFallback ()

        member _.BeginOutputResize() =
            // GlNvenc registered the old FBO's flipped texture; the GL backend is
            // about to be rebuilt, so drop it now and recreate in OutputResized.
            match encoder with
            | Some (GlNvenc p) -> Composit.NvencEncoder.destroyGlNvencPipeline p
            | _ -> ()

        /// Dispose the current encoder and recreate it at (w, h) — same backend
        /// type — then re-wire WebRTC bitrate/keyframe control. Best-effort.
        member _.OutputResized(w, h) =
            let kind = encoder
            (match kind with
             | Some (GpuNvenc p) -> (try Composit.NvencEncoder.destroyGpuPipeline p with _ -> ())
             | Some (IntelVaapi e) -> (try (e :> IDisposable).Dispose() with _ -> ())
             | Some (CpuFfmpeg e) -> (try (e :> IDisposable).Dispose() with _ -> ())
             | Some (GlNvenc _) | None -> ())   // GlNvenc reads the GL FBO texture; recreate below
            let newEnc =
                match kind with
                | Some (GlNvenc _) ->
                    (match frames.AcquireGlTexture() with
                     | Some texId -> (try Some (GlNvenc(Composit.NvencEncoder.createGlNvencPipeline w h 10_000_000 texId)) with ex -> printfn "[resize] GL-NVENC recreate failed: %s" ex.Message; None)
                     | None -> None)
                | Some (GpuNvenc _) -> (try Some (GpuNvenc(Composit.NvencEncoder.createGpuPipeline w h 10_000_000)) with _ -> None)
                | Some (IntelVaapi _) -> Composit.VaapiEncoder.tryCreate w h 10_000_000L |> Option.map IntelVaapi
                | Some (CpuFfmpeg _) -> (try Some (CpuFfmpeg(new Composit.Encoder.VideoEncoder(w, h, 10_000_000L, false))) with _ -> None)
                | None -> None
            encoder <- newEnc
            wireWebRtc ()

        member _.UpdateCursor(cursor) =
            match ws with
            | Some ws ->
                let wrtcResend = match webRtc with Some s -> s.ConsumeCursorResend() | None -> false
                if ws.ConsumeCursorResend() || wrtcResend then lastSentCursorShape <- 254uy; lastCursorSig <- ""
                match cursor with
                | CursorShape b ->
                    if b <> lastSentCursorShape then
                        ws.SendCursorShape(b)
                        webRtc |> Option.iter (fun s -> s.SendCursorShape(b))
                        lastSentCursorShape <- b; lastCursorSig <- ""
                | CursorImage(width, height, hotX, hotY, rgba) ->
                    // Dedup on the actual pixels, not buffer ids: object ids are per-client
                    // (so they collide when moving between windows) and get reused for
                    // in-place cursor redraws - a content-blind key drops those changes.
                    let mutable h = 2166136261u
                    for b in rgba do h <- (h ^^^ uint32 b) * 16777619u
                    let sg = sprintf "%dx%d:%d,%d:%08x" width height hotX hotY h
                    if sg <> lastCursorSig then
                        ws.SendCursorImage(width, height, hotX, hotY, rgba)
                        webRtc |> Option.iter (fun s -> s.SendCursorImage(width, height, hotX, hotY, rgba))
                        lastCursorSig <- sg
                        lastSentCursorShape <- 254uy
            | None -> ()

        member _.PointerWarped(x, y) =
            match ws with
            | Some ws -> ws.SendPointerWarp(x, y)
            | None -> ()

        member _.ClipboardChanged(text) =
            match ws with
            | Some ws -> ws.SendClipboard text
            | None -> ()

        member _.PollInput() =
            let fromWs = match ws with Some ws -> ws.PollInput() | None -> []
            let fromStream =
                match stream with
                | Some stream ->
                    let messages = stream.PollInput()
                    stream.PruneClients()
                    messages
                | None -> []
            if fromStream.IsEmpty then fromWs else fromWs @ fromStream

        member _.Summary =
            match options.WsPort with
            | Some port ->
                [ yield sprintf "WebSocket server on port %d" port
                  match encoder with
                  | Some (GlNvenc _) -> yield "Video encoder: NVENC (GL-direct, zero-copy)"
                  | Some (GpuNvenc _) -> yield "Video encoder: NVENC (CUDA)"
                  | Some (IntelVaapi enc) -> yield sprintf "Video encoder: h264_vaapi (Intel, %s)" enc.Device
                  | Some (CpuFfmpeg enc) -> yield sprintf "Video encoder: %s (CPU)" enc.CodecName
                  | None -> () ]
            | None -> []

        member _.Dispose() =
            match ws with
            | Some ws -> (ws :> IDisposable).Dispose()
            | None -> ()
            match stream with
            | Some stream -> (stream :> IDisposable).Dispose()
            | None -> ()
            match encoder with
            | Some enc -> destroyEncoder enc; encoder <- None
            | None -> ()

let private startWebSocket (options: StreamingOptions) (port: int) =
    try
        let webHtmlPath = IO.Path.Combine(AppContext.BaseDirectory, "web", "index.html")
        let webContent =
            if IO.File.Exists(webHtmlPath) then
                IO.File.ReadAllText(webHtmlPath)
            else
                printfn "[ws] WARNING: web/index.html not found at %s" webHtmlPath
                "<html><body>Composit - no web client found</body></html>"
        let ws = new Composit.WebSocketServer.WsServer(port, webContent)
        ws.Start()
        printfn "[init] WebSocket server on port %d" port

        // WebRTC sender: media on UDP (COMPOSIT_WEBRTC_PORT, default 29951),
        // signaling over this same WS. Encoder hooks are wired once the
        // pipeline exists. COMPOSIT_PUBLIC_IP is advertised for off-LAN viewers.
        let webRtc =
            try
                let webrtcPort =
                    match Environment.GetEnvironmentVariable("COMPOSIT_WEBRTC_PORT") with
                    | null | "" -> 29951
                    | s -> match Int32.TryParse s with | true, v -> v | _ -> 29951
                let publicIp =
                    match Environment.GetEnvironmentVariable("COMPOSIT_PUBLIC_IP") with
                    | null | "" -> None
                    | s -> Some s
                let sender =
                    match Environment.GetEnvironmentVariable("COMPOSIT_WEBRTC_IP") with
                    | null | "" -> Composit.WebRtcSender(webrtcPort, publicIp)
                    | ip -> Composit.WebRtcSender(webrtcPort, publicIp, ip)
                sender.Start()
                ws.OnSignal <- sender.HandleSignal          // WS signaling (legacy/fallback)
                ws.OnWhep <- sender.HandleOfferSdp           // WHEP signaling (no-WS path)
                sender.OnInput <- ws.InjectInput             // viewer input via DataChannel
                printfn "[init] WebRTC sender on UDP port %d" webrtcPort
                // Desktop audio → Opus → WebRTC audio track (opt-in). Capture+
                // encode is validated; delivery needs the SDP audio m-line.
                if options.Audio then
                    Composit.AudioCapture.start (fun opus -> sender.SendAudioFrame opus) |> ignore
                Some sender
            with ex ->
                printfn "[init] Failed to start WebRTC sender: %s" ex.Message
                None
        Some ws, webRtc
    with ex ->
        printfn "[init] Failed to start WebSocket server: %s" ex.Message
        None, None

let private startDirectStream (port: int) =
    try
        let stream = new Composit.Streaming.StreamingServer(port)
        stream.Start()
        printfn "[init] Direct UDP stream server on port %d" port
        Some stream
    with ex ->
        printfn "[init] Failed to start direct UDP stream server: %s" ex.Message
        None

/// The StreamingFactory for Composit.Program.run. Returns None (loading nothing
/// native) unless `--ws-port` or `--stream-port` is given.
let create : StreamingFactory = fun ctx ->
    let options = parseOptions ctx.Argv
    if options.WsPort.IsNone && options.StreamPort.IsNone then None
    else
        let ws, webRtc =
            match options.WsPort with
            | Some port -> startWebSocket options port
            | None -> None, None
        let stream = options.StreamPort |> Option.bind startDirectStream
        let sink = new StreamingSink(options, ctx.Frames, ws, webRtc, stream)
        sink.Start()
        Some (sink :> IStreamingSink)

/// What the entry executable passes to Composit.Program.run: the live stream
/// (only with --ws-port/--stream-port) and on-demand recording (test-control
/// startrecord). Neither loads a native library until it is actually used.
let services : RemoteDesktopServices =
    { CreateStream = create
      StartRecording = Composit.Recorder.start }
