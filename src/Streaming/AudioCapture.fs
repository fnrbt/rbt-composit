/// Desktop audio capture → Opus, for the WebRTC audio track. Captures the
/// default sink's monitor via pw-record (s16le 48k stereo) and Opus-encodes
/// 20ms frames via libopus, handing each Opus frame to a callback (which the
/// WebRTC sender packetizes as an audio RTP track alongside the video track).
module Composit.AudioCapture

open System
open System.Diagnostics
open System.Runtime.InteropServices

module private Opus =
    [<DllImport("libopus.so.0")>]
    extern IntPtr opus_encoder_create(int Fs, int channels, int application, int& error)
    [<DllImport("libopus.so.0")>]
    extern int opus_encode(IntPtr st, int16[] pcm, int frame_size, byte[] data, int max_data_bytes)
    [<DllImport("libopus.so.0")>]
    extern void opus_encoder_destroy(IntPtr st)

let [<Literal>] SampleRate = 48000
let [<Literal>] Channels = 2
let [<Literal>] private FrameSamples = 960            // 20ms @ 48kHz per channel
let [<Literal>] private OPUS_APPLICATION_AUDIO = 2049

let mutable private proc: Process option = None
let mutable private enc: IntPtr = IntPtr.Zero
let mutable Running = false

/// The default sink's monitor source name (what "desktop audio" comes from).
let defaultMonitor () =
    try
        let psi = ProcessStartInfo("pactl", "get-default-sink")
        psi.RedirectStandardOutput <- true
        psi.UseShellExecute <- false
        use p = Process.Start psi
        let sink = p.StandardOutput.ReadToEnd().Trim()
        p.WaitForExit()
        if String.IsNullOrWhiteSpace sink || sink.StartsWith "@" then "auto_null.monitor"
        else sink + ".monitor"
    with _ -> "auto_null.monitor"

/// Start capturing desktop audio and feeding 20ms Opus frames to `onFrame`.
let start (onFrame: byte[] -> unit) : bool =
    try
        let mutable err = 0
        enc <- Opus.opus_encoder_create(SampleRate, Channels, OPUS_APPLICATION_AUDIO, &err)
        if err <> 0 || enc = IntPtr.Zero then failwithf "opus_encoder_create err=%d" err
        let target = defaultMonitor ()
        let psi = ProcessStartInfo("pw-record")
        psi.ArgumentList.Add "--rate"; psi.ArgumentList.Add(string SampleRate)
        psi.ArgumentList.Add "--channels"; psi.ArgumentList.Add(string Channels)
        psi.ArgumentList.Add "--format"; psi.ArgumentList.Add "s16"
        psi.ArgumentList.Add "--target"; psi.ArgumentList.Add target
        psi.ArgumentList.Add "-"                       // stdout
        psi.RedirectStandardOutput <- true
        psi.UseShellExecute <- false
        let p = Process.Start psi
        proc <- Some p
        Running <- true
        let stream = p.StandardOutput.BaseStream
        let frameBytes = FrameSamples * Channels * 2   // 3840
        let t =
            System.Threading.Thread(fun () ->
                let buf = Array.zeroCreate<byte> frameBytes
                let pcm = Array.zeroCreate<int16> (FrameSamples * Channels)
                let outBuf = Array.zeroCreate<byte> 4000
                while Running do
                    let mutable off = 0
                    let mutable ok = true
                    while ok && off < frameBytes do
                        let n = stream.Read(buf, off, frameBytes - off)
                        if n <= 0 then ok <- false else off <- off + n
                    if not ok then Running <- false
                    else
                        Buffer.BlockCopy(buf, 0, pcm, 0, frameBytes)
                        let n = Opus.opus_encode(enc, pcm, FrameSamples, outBuf, outBuf.Length)
                        if n > 0 then
                            try onFrame (Array.sub outBuf 0 n) with _ -> ())
        t.IsBackground <- true
        t.Start()
        printfn "[audio] capturing %s → Opus 48k/2ch/20ms" target
        true
    with ex ->
        printfn "[audio] capture failed: %s" ex.Message
        false

let stop () =
    Running <- false
    proc |> Option.iter (fun p -> try p.Kill() with _ -> ())
    proc <- None
    if enc <> IntPtr.Zero then
        Opus.opus_encoder_destroy enc
        enc <- IntPtr.Zero
