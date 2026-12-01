/// Audio volume applet — a thin wrapper over `pactl` for the default sink.
/// State lives here (no render deps); the panel/quick-settings/Sound pane read it
/// and call up/down/toggleMute. Runs pactl synchronously (it's fast) on the
/// compositor's event-loop thread, same as the rest of the applets.
module Composit.Applets.Volume

open System.Diagnostics
open Wisp.Reactive

let percent = signal 0
let muted = signal false

let private run (args: string) : string =
    try
        let psi = ProcessStartInfo("pactl", args)
        psi.RedirectStandardOutput <- true
        psi.UseShellExecute <- false
        use p = Process.Start psi
        let out = p.StandardOutput.ReadToEnd()
        p.WaitForExit(500) |> ignore
        out
    with _ -> ""

/// Re-read the default sink's volume + mute from pactl.
let refresh () =
    let vol = run "get-sink-volume @DEFAULT_SINK@"
    let m = System.Text.RegularExpressions.Regex.Match(vol, @"(\d+)%")
    let isMuted = (run "get-sink-mute @DEFAULT_SINK@").Contains "yes"
    batch (fun () ->
        if m.Success then percent.Value <- int m.Groups.[1].Value
        muted.Value <- isMuted)

let private apply (args: string) = run args |> ignore; refresh ()
let up () = apply "set-sink-volume @DEFAULT_SINK@ +5%"
let down () = apply "set-sink-volume @DEFAULT_SINK@ -5%"
let setPercent (p: int) = apply (sprintf "set-sink-volume @DEFAULT_SINK@ %d%%" (max 0 (min 150 p)))
let toggleMute () = run "set-sink-mute @DEFAULT_SINK@ toggle" |> ignore; refresh ()

/// Compact panel label, e.g. "mute" / "42%".
let label () = if muted.Value then "mute" else sprintf "%d%%" percent.Value
