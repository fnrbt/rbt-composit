/// Entry point for the Rbt.Composit desktop session (the runnable exe).
/// It injects the desktop services into Composit.Program.run; only the
/// executable references freedesktop. Rbt.Composit.Core uses D-Bus for logind.
/// Remote-desktop streaming (Rbt.Composit.Streaming) is injected the same way:
/// the core only sees Composit.RemoteDesktop.
module Composit.Main

open Rbt.EventLoop.EventLoop

[<EntryPoint>]
let main argv =
    // `--session` brings up the in-process desktop session (D-Bus notifications
    // + logind) on the compositor's own event loop. Off by default; standalone
    // runs pass `ignore` and the Composit.Desktop.Ports defaults apply.
    let sessionInit (loop: IoUringEventLoop) =
        if argv |> Array.contains "--session" then
            Composit.Session.init loop
                { OnNotification = fun n ->
                    printfn "[session] notification from '%s': %s — %s" n.AppName n.Summary n.Body
                    Composit.Applets.Toasts.push n.AppName n.Summary n.Body
                  OnLock = fun () ->
                    printfn "[session] lock requested (loginctl lock-session)"
                    Composit.Applets.LockScreen.lock ()
                  OnUnlock = fun () ->
                    printfn "[session] unlock requested"
                    Composit.Applets.LockScreen.unlock ()
                  OnPrepareForSleep = fun before ->
                    printfn "[session] prepare-for-sleep: %b" before
                    if before then Composit.Applets.LockScreen.lock () }

    Composit.Program.run argv sessionInit Composit.StreamingHost.services
