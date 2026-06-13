/// Entry point for the Composit desktop session (the runnable exe).
///
/// This is the ONLY place the compositor binary touches D-Bus: it injects a
/// session hook into Composit.Core's `run`. The core (Composit.Program.run)
/// never references D-Bus — that boundary is now enforced by the assembly
/// split (Composit.Core.fsproj has no ../dbus / ../freedesktop reference).
module Composit.Main

open Composit.EventLoop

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
                  OnPrepareForSleep = fun before -> printfn "[session] prepare-for-sleep: %b" before }

    Composit.Program.run argv sessionInit
