/// Transient notifications and retained notification-center history.
/// The compositor's event-loop thread owns notification state and drawing.
module Composit.Applets.Toasts

open Wisp.Layout
open Wisp.Reactive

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
let private ageTick = signal (nowMs () / 60000L)
let tickClock () = ageTick.Value <- nowMs () / 60000L

/// Do-not-disturb: when on, `push` still records to history but shows no toast.
let dnd = signal false
/// Bumped whenever the history set changes, so views re-render. Public so the
/// panel badge can subscribe to the count.
let revision = signal 0

/// Notifies the host of new visible toasts even before an overlay exists.
let mutable onActiveChanged: unit -> unit = ignore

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
    revision.Value <- revision.Peek() + 1
    if not dnd.Value then
        active.Add t
        while active.Count > maxVisible do active.RemoveAt 0
        onActiveChanged ()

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
    if history.Count > 0 then
        history.Clear()
        revision.Value <- revision.Peek() + 1

let private agoText (atMs: int64) =
    ageTick.Value |> ignore
    let secs = (nowMs () - atMs) / 1000L
    if secs < 60L then "just now"
    elif secs < 3600L then sprintf "%dm ago" (secs / 60L)
    elif secs < 86400L then sprintf "%dh ago" (secs / 3600L)
    else sprintf "%dd ago" (secs / 86400L)

/// One toast, in native theme style (raised panel, bold summary + dim body).
let view (t: Toast) =
    dyn Toolkit.theme (fun () ->
        let title = if System.String.IsNullOrWhiteSpace t.Summary then t.AppName else t.Summary
        Toolkit.width (float width)
            (Toolkit.frame true (Toolkit.theme ()).PanelBg
                (padding 10.0
                    (Toolkit.vstack 3.0
                        [ yield Toolkit.paragraphBold title
                          if not (System.String.IsNullOrWhiteSpace t.Body) then yield Toolkit.paragraphDim t.Body ]))))

/// One history row in the notification center (app · time, summary, body).
let private historyRow (t: Toast) =
    let title = if System.String.IsNullOrWhiteSpace t.Summary then t.AppName else t.Summary
    let dim = (Toolkit.theme ()).TextDimColor
    Toolkit.frame true (Toolkit.theme ()).PanelBg
        (padding 8.0
            (Toolkit.vstack 2.0
                [ yield Toolkit.textf 11.0 dim false (fun () -> sprintf "%s · %s" t.AppName (agoText t.AtMs))
                  yield Toolkit.paragraphBold title
                  if not (System.String.IsNullOrWhiteSpace t.Body) then yield Toolkit.paragraphDim t.Body ]))

let private centerScroll = signal 0.0

/// The notification center: persistent keyed rows below the DND and clear actions.
let centerView () =
    let hasHistory () = revision.Value |> ignore; history.Count > 0
    let items () = revision.Value |> ignore; List.ofSeq history
    let rows =
        Toolkit.vstack 0.0
            [ show (fun () -> not (hasHistory ())) (fun () -> padding 12.0 (Toolkit.dim "No notifications"))
              forEachCol 4.0 CStretch items (fun t -> t.Id) historyRow ]
    Toolkit.vstack 4.0
        [ Toolkit.hstack 8.0
              [ Toolkit.labelBold "Notifications"
                Toolkit.toolButton (Toolkit.labelf (fun () -> if dnd.Value then "DND on" else "DND off")) toggleDnd
                Toolkit.toolButton (Toolkit.dim "Clear") (fun () -> centerScroll.Value <- 0.0; clearHistory ()) ]
          Toolkit.separator ()
          expanded 1 (Toolkit.scroll centerScroll rows) ]
