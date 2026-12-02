/// Recording output: an encoder session of its own (constant quality, a
/// keyframe every ~2 s, constant frame rate), separate from the live stream's
/// low-latency CBR encoder, so the two never disturb each other's settings.
///
/// The compositor thread only copies the (cropped) frame when one is due; a
/// worker thread converts, encodes and appends Annex B to `<path>.h264`. At
/// stop the encoder is flushed and the stream is remuxed into MP4 (faststart)
/// with `ffmpeg -c copy`. Frame n is presented at n / fps: on every tick the
/// recorder emits all frame slots that are due by the wall clock, re-using the
/// last captured image when nothing was composited, so the video plays at the
/// real speed even though damage-driven compositing skips idle frames.
module Composit.Recorder

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open FSharp.NativeInterop
open Composit.RemoteDesktop

#nowarn "9"

module private Native =
    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint composit_rec_open(string codec, string device, int width, int height, int fps, int gop, int quality)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern int composit_rec_send(nativeint enc, nativeint bgra, int bgraStride, int64 pts)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern int composit_rec_receive(nativeint enc, nativeint& outData, int& outSize, int& outIsKey)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern void composit_rec_release_packet(nativeint enc)

    [<DllImport("libcomposit_ffmpeg", CallingConvention = CallingConvention.Cdecl)>]
    extern void composit_rec_close(nativeint enc)

/// Open a recording encoder in the live stream's preference order: NVENC →
/// VAAPI → x264. COMPOSIT_ENCODER=nvenc|vaapi|cpu skips the hardware ones not
/// named. Frames come from system memory, so NVENC here is FFmpeg's h264_nvenc
/// session (not the zero-copy GL pipeline, which is bound to the full output).
let private openEncoder (width: int) (height: int) (fps: int) (quality: int) =
    Composit.Encoder.LibResolver.init ()
    let preferred =
        match Environment.GetEnvironmentVariable("COMPOSIT_ENCODER") with
        | null -> ""
        | s -> s.ToLowerInvariant()
    let allowed name = preferred = "" || preferred = name
    let gop = max 1 (fps * 2)
    let attempt codec device =
        let e = Native.composit_rec_open(codec, device, width, height, fps, gop, quality)
        if e = 0n then
            printfn "[record] %s%s unavailable" codec (if isNull device then "" else " on " + device)
            None
        else Some (e, (if isNull device then codec else sprintf "%s (%s)" codec device))
    let vaapiDevices () =
        match Environment.GetEnvironmentVariable("COMPOSIT_VAAPI_DEVICE") with
        | null | "" -> [ for i in 128..131 -> sprintf "/dev/dri/renderD%d" i ]
        | dev -> [ dev ]
        |> List.filter File.Exists
    [ if allowed "nvenc" then yield fun () -> attempt "h264_nvenc" null
      if allowed "vaapi" then
          for dev in vaapiDevices () do yield fun () -> attempt "h264_vaapi" dev
      yield fun () -> attempt "libx264" null ]
    |> List.tryPick (fun tryOpen -> tryOpen ())

type private Job =
    | Frame of pixels: byte[] * pts: int64

type private Recording(request: RecordingRequest, frames: IFrameSource) =
    let fps = request.Fps
    let even v = v &&& ~~~1
    let cropX, cropY, width, height =
        let ow, oh = frames.Width, frames.Height
        let x, y, w, h = defaultArg request.Crop (0, 0, ow, oh)
        let x = max 0 (min x (ow - 2))
        let y = max 0 (min y (oh - 2))
        let w = even (max 2 (min w (ow - x)))
        let h = even (max 2 (min h (oh - y)))
        x, y, w, h

    do
        if frames.AcquireCpuFrame().IsNone then
            failwith "no CPU framebuffer to record from (headless output required)"

    let finalPath = Path.GetFullPath request.Path
    let rawOnly =
        let ext = Path.GetExtension(finalPath).ToLowerInvariant()
        ext = ".h264" || ext = ".264"
    let rawPath = if rawOnly then finalPath else finalPath + ".h264"
    do Path.GetDirectoryName finalPath |> Directory.CreateDirectory |> ignore

    let encoder, codecName =
        match openEncoder width height fps request.Quality with
        | Some found -> found
        | None -> failwith "no H.264 encoder available for recording"

    let output =
        try new FileStream(rawPath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 <<< 20)
        with _ -> Native.composit_rec_close encoder; reraise ()

    // Bounded: if encoding falls behind by ~2 s the compositor waits for it
    // rather than dropping frames from a constant-rate file.
    let queue = new BlockingCollection<Job>(boundedCapacity = max 2 (fps * 2))
    let mutable failure : string option = None
    let mutable packets = 0L

    let drain () =
        let mutable data = 0n
        let mutable size = 0
        let mutable isKey = 0
        let mutable go = true
        while go do
            let r = Native.composit_rec_receive(encoder, &data, &size, &isKey)
            if r > 0 then
                let bytes = Array.zeroCreate<byte> size
                Marshal.Copy(data, bytes, 0, size)
                Native.composit_rec_release_packet encoder
                output.Write(bytes, 0, bytes.Length)
                packets <- packets + 1L
            else
                if r < 0 && failure.IsNone then failure <- Some (sprintf "encoder receive failed (%d)" r)
                go <- false

    let worker =
        let run () =
            try
                for Frame(pixels, pts) in queue.GetConsumingEnumerable() do
                    if failure.IsNone then
                        use h = fixed pixels
                        let r = Native.composit_rec_send(encoder, NativePtr.toNativeInt h, width * 4, pts)
                        if r < 0 then failure <- Some (sprintf "encoder send failed (%d)" r)
                        else drain ()
                if failure.IsNone then
                    let r = Native.composit_rec_send(encoder, 0n, 0, 0L)
                    if r < 0 then failure <- Some (sprintf "encoder flush failed (%d)" r)
                    drain ()
            with ex -> failure <- Some ex.Message
        let t = Thread(run, IsBackground = true, Name = "composit-record")
        t.Start()
        t

    let clock = Stopwatch.StartNew()
    let mutable emitted = 0L
    let mutable dirty = true
    let mutable last : byte[] = null
    let mutable stopped = false

    /// Copy the crop region of the current frame (top-down BGRA).
    let capture () =
        let pixels = Array.zeroCreate<byte> (width * height * 4)
        match frames.AcquireCpuFrame() with
        | Some fb ->
            let ow, oh = frames.Width, frames.Height
            let rowBytes = (max 0 (min width (ow - cropX))) * 4
            if rowBytes > 0 then
                for row in 0 .. (min height (oh - cropY)) - 1 do
                    let src = ((cropY + row) * ow + cropX) * 4
                    if src + rowBytes <= fb.Length then
                        Buffer.BlockCopy(fb, src, pixels, row * width * 4, rowBytes)
        | None -> ()
        pixels

    let remux () =
        let psi = ProcessStartInfo("ffmpeg")
        for a in [ "-nostdin"; "-y"; "-v"; "error"; "-fflags"; "+genpts"; "-f"; "h264"
                   "-framerate"; string fps; "-i"; rawPath; "-c"; "copy"
                   "-movflags"; "+faststart"; finalPath ] do
            psi.ArgumentList.Add a
        psi.RedirectStandardError <- true
        psi.UseShellExecute <- false
        use p = Process.Start psi
        let err = p.StandardError.ReadToEnd()
        p.WaitForExit()
        if p.ExitCode <> 0 then failwithf "ffmpeg remux failed (%d): %s" p.ExitCode (err.Trim())

    do printfn "[record] %s: %dx%d at (%d,%d), %d fps, quality %d → %s"
            codecName width height cropX cropY fps request.Quality finalPath

    interface IRecording with
        member _.Fps = fps

        member _.Tick(composited) =
            if not stopped then
                if composited then dirty <- true
                // Frame slots 0..due-1 have started by now.
                let due = clock.ElapsedTicks * int64 fps / Stopwatch.Frequency + 1L
                while emitted < due do
                    if dirty || isNull last then
                        last <- capture ()
                        dirty <- false
                    queue.Add(Frame(last, emitted))
                    emitted <- emitted + 1L

        member _.Stop() =
            if stopped then Task.FromException<RecordingResult>(InvalidOperationException "recording already stopped")
            else
            stopped <- true
            queue.CompleteAdding()
            let frameCount = emitted
            Task.Run(fun () ->
                try
                    worker.Join()
                    output.Dispose()
                    Native.composit_rec_close encoder
                    queue.Dispose()
                    match failure with
                    | Some e -> failwithf "recording failed: %s" e
                    | None -> ()
                    if not rawOnly then
                        remux ()
                        File.Delete rawPath
                    let result =
                        { Path = finalPath
                          Frames = frameCount
                          DurationMs = frameCount * 1000L / int64 fps }
                    printfn "[record] finalized %s (%d frames, %d packets, %d ms)" finalPath frameCount packets result.DurationMs
                    result
                with ex ->
                    printfn "[record] %s" ex.Message
                    reraise ())

/// The RecorderFactory: validates the request and starts encoding right away.
let start : RecorderFactory = fun request frames ->
    if String.IsNullOrWhiteSpace request.Path then invalidArg "path" "path is required"
    if request.Fps < 1 || request.Fps > 240 then invalidArg "fps" "fps must be 1..240"
    if request.Quality < 0 || request.Quality > 51 then invalidArg "quality" "quality must be 0..51"
    match request.Crop with
    | Some (_, _, w, h) when w < 2 || h < 2 -> invalidArg "width" "crop width/height must be at least 2"
    | _ -> ()
    new Recording(request, frames) :> IRecording
