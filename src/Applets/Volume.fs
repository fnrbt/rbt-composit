/// Audio volume applet — a thin wrapper over `pactl` for the default sink.
/// State lives here (no render deps); the panel/quick-settings/Sound pane read it
/// and call up/down/toggleMute. Runs pactl synchronously (it's fast) on the
/// compositor's event-loop thread, same as the rest of the applets.
module Composit.Applets.Volume

open System.Diagnostics
open Composit.Ui.Reactive

let mutable Percent = 0
let mutable Muted = false
/// Bumped on any change so reactive views (panel badge, popup) re-render.
let revision = signal 0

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
    if m.Success then Percent <- int m.Groups.[1].Value
    Muted <- (run "get-sink-mute @DEFAULT_SINK@").Contains "yes"
    revision.Value <- revision.Value + 1

let private apply (args: string) = run args |> ignore; refresh ()
let up () = apply "set-sink-volume @DEFAULT_SINK@ +5%"
let down () = apply "set-sink-volume @DEFAULT_SINK@ -5%"
let setPercent (p: int) = apply (sprintf "set-sink-volume @DEFAULT_SINK@ %d%%" (max 0 (min 150 p)))
let toggleMute () = run "set-sink-mute @DEFAULT_SINK@ toggle" |> ignore; refresh ()

/// Compact panel label, e.g. "mute" / "42%".
let label () = if Muted then "mute" else sprintf "%d%%" Percent
