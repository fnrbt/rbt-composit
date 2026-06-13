/// Notifications — transient toasts (top-right overlay) PLUS a persistent
/// notification center and a do-not-disturb mode. State lives here (no render
/// deps); Program.fs draws the active toasts into the scene each frame, the
/// shell hangs `centerView` off a panel popup, and Composit.Session pushes
/// notifications in via `push` (on the compositor's event-loop thread, same
/// thread as the render tick — so no locking is needed).
module Composit.Applets.Toasts

open Composit.Ui.Widget
open Composit.Ui.Reactive

type Toast =
    { Id: int
      AppName: string
      Summary: string
      Body: string
      AtMs: int64        // when it arrived (history timestamp)
      ExpiresAtMs: int64 }

let private active = System.Collections.Generic.List<Toast>()
let private history = System.Collections.Generic.List<Toast>()  // newest first
let mutable private nextId = 1
let private ttlMs = 5000L
let private maxVisible = 5
let private maxHistory = 50

/// Toast width in px (height is measured from content).
let width = 320

let private nowMs () = System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()

/// Do-not-disturb: when on, `push` still records to history but shows no toast.
let dnd = signal false
/// Bumped whenever the history set changes, so views re-render. Public so the
/// panel badge can subscribe to the count.
let revision = signal 0
let private historyRev = revision

/// Fired when DND is toggled by the user (so the session can persist it).
let mutable onDndChanged : bool -> unit = ignore
let toggleDnd () = dnd.Value <- not dnd.Value; onDndChanged dnd.Value
/// Set DND without firing onDndChanged (used when restoring saved settings).
let setDnd (v: bool) = dnd.Value <- v

/// Enqueue a notification: always logged to history; shown as a toast unless DND.
let push (appName: string) (summary: string) (body: string) =
    let id = nextId
    nextId <- nextId + 1
    let now = nowMs ()
    let t = { Id = id; AppName = appName; Summary = summary; Body = body; AtMs = now; ExpiresAtMs = now + ttlMs }
    history.Insert(0, t)
    while history.Count > maxHistory do history.RemoveAt(history.Count - 1)
    historyRev.Value <- historyRev.Value + 1
    if not dnd.Value then
        active.Add t
        while active.Count > maxVisible do active.RemoveAt 0

/// Drop expired toasts; returns true if the set changed.
let tick () : bool =
    let now = nowMs ()
    let before = active.Count
    let mutable i = 0
    while i < active.Count do
        if active.[i].ExpiresAtMs <= now then active.RemoveAt i else i <- i + 1
    active.Count <> before

let isEmpty () = active.Count = 0
let activeToasts () = List.ofSeq active

/// Notification-center state.
let historyCount () = history.Count
let clearHistory () =
    history.Clear()
    historyRev.Value <- historyRev.Value + 1

let private agoText (atMs: int64) =
    let secs = (nowMs () - atMs) / 1000L
    if secs < 60L then "just now"
    elif secs < 3600L then sprintf "%dm ago" (secs / 60L)
    elif secs < 86400L then sprintf "%dh ago" (secs / 3600L)
    else sprintf "%dd ago" (secs / 86400L)

/// One toast, in native theme style (raised panel, bold summary + dim body).
let view (t: Toast) : Widget =
    let title = if System.String.IsNullOrWhiteSpace t.Summary then t.AppName else t.Summary
    sizedW (float width)
        (Toolkit.frame true (Toolkit.theme ()).PanelBg
            (pad 10.0
                (Toolkit.vstack 3.0
                    [ yield Toolkit.labelBold title
                      if not (System.String.IsNullOrWhiteSpace t.Body) then yield Toolkit.dim t.Body ])))

/// One history row in the notification center (app · time, summary, body).
let private historyRow (t: Toast) : Widget =
    let title = if System.String.IsNullOrWhiteSpace t.Summary then t.AppName else t.Summary
    Toolkit.frame true (Toolkit.theme ()).PanelBg
        (pad 8.0
            (Toolkit.vstack 2.0
                [ yield Toolkit.caption (sprintf "%s · %s" t.AppName (agoText t.AtMs))
                  yield Toolkit.labelBold title
                  if not (System.String.IsNullOrWhiteSpace t.Body) then yield Toolkit.dim t.Body ]))

let private centerScroll = signal 0.0

/// The notification center: header (DND toggle + clear) over the history list.
/// Hung off a panel popup window by the shell.
let centerView () : Widget =
    dynamic (fun () ->
        historyRev.Value |> ignore  // re-render when the history changes
        let items =
            if history.Count = 0 then [ pad 12.0 (Toolkit.dim "No notifications") ]
            else [ for t in history -> historyRow t ]
        Toolkit.vstack 4.0
            [ rowSpaced 8.0
                  [ Toolkit.labelBold "Notifications"
                    Toolkit.toolButton "dnd"
                        ((if dnd.Value then Toolkit.label else Toolkit.dim) (if dnd.Value then "DND on" else "DND off"))
                        toggleDnd
                    Toolkit.toolButton "clr" (Toolkit.dim "Clear") clearHistory ]
              Toolkit.separator
              sizedH 320.0
                  (scrollWith false true (signal 0.0) centerScroll (Toolkit.vstack 4.0 items)) ])
