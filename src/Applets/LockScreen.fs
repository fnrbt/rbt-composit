/// Builtin themed lock screen + auto-lock. A privacy curtain drawn by the
/// compositor itself (independent of the client-driven ext-session-lock path):
/// a full-screen overlay with a large clock, date, and an optional numeric PIN.
///
/// This is NOT PAM authentication — for the remote/web desktop the real auth
/// boundary is the web gateway (Wand token). The lock is a screen curtain that
/// hides the desktop and gates local input until unlocked. Unlock:
///   * COMPOSIT_LOCK_PIN set   → type the PIN (digit keys) then Enter.
///   * COMPOSIT_LOCK_PIN unset → press Enter (curtain mode).
/// Auto-lock after COMPOSIT_AUTOLOCK_SECONDS of input idle (0/unset disables).
///
/// State lives here (no render deps); Program.fs draws `view` full-screen when
/// `Locked`, feeds locked keystrokes to `feedKey`, and calls `tickAutoLock`.
module Composit.Applets.LockScreen

open Rbt.Renderer
open Wisp.Layout
open Wisp.Reactive

let mutable Locked = false
let private entry = System.Text.StringBuilder()
let private rev = signal 0
let mutable private wrong = false
let private localMinute () =
    let now = System.DateTime.Now
    now.AddTicks(-(now.Ticks % System.TimeSpan.TicksPerMinute))
let private clock = signal (localMinute ())
let tickClock () = clock.Value <- localMinute ()

/// Active screensaver/power inhibitors (org.freedesktop.ScreenSaver etc.). While
/// > 0, auto-lock and idle dimming are suppressed ("keep the screen awake").
let mutable InhibitCount = 0
let inhibited () = InhibitCount > 0

let private envInt (name: string) =
    match System.Environment.GetEnvironmentVariable name with
    | null | "" -> 0L
    | s -> match System.Int64.TryParse s with | true, v when v > 0L -> v | _ -> 0L

/// Idle threshold before auto-lock, in ms (0 = disabled).
let private autoLockMs = envInt "COMPOSIT_AUTOLOCK_SECONDS" * 1000L

let private pin () =
    match System.Environment.GetEnvironmentVariable "COMPOSIT_LOCK_PIN" with
    | null | "" -> None
    | s -> Some s

let lock () =
    if not Locked then
        Locked <- true
        tickClock ()
        entry.Clear() |> ignore
        wrong <- false
        rev.Value <- rev.Value + 1

let unlock () =
    if Locked then
        Locked <- false
        entry.Clear() |> ignore
        wrong <- false
        rev.Value <- rev.Value + 1

/// evdev top-row digit scancodes → characters (2..11 = 1..9,0).
let private digitOf (kc: uint32) =
    match kc with
    | 2u -> Some '1' | 3u -> Some '2' | 4u -> Some '3' | 5u -> Some '4' | 6u -> Some '5'
    | 7u -> Some '6' | 8u -> Some '7' | 9u -> Some '8' | 10u -> Some '9' | 11u -> Some '0'
    // numpad 0..9 (KP_7..KP_9=71..73, KP_4..6=75..77, KP_1..3=79..81, KP_0=82)
    | 82u -> Some '0' | 79u -> Some '1' | 80u -> Some '2' | 81u -> Some '3'
    | 75u -> Some '4' | 76u -> Some '5' | 77u -> Some '6'
    | 71u -> Some '7' | 72u -> Some '8' | 73u -> Some '9'
    | _ -> None

/// Feed an evdev keycode while locked (press events only). Always "consumes".
let feedKey (kc: uint32) : unit =
    if not Locked then () else
    match kc with
    | 28u | 96u ->  // Enter / KP-Enter → submit
        match pin () with
        | None -> unlock ()
        | Some p ->
            if entry.ToString() = p then unlock ()
            else
                wrong <- true
                entry.Clear() |> ignore
                rev.Value <- rev.Value + 1
    | 1u ->  // Escape → clear the entry
        entry.Clear() |> ignore
        wrong <- false
        rev.Value <- rev.Value + 1
    | 14u ->  // Backspace
        if entry.Length > 0 then
            entry.Remove(entry.Length - 1, 1) |> ignore
            rev.Value <- rev.Value + 1
    | _ ->
        match digitOf kc with
        | Some c ->
            wrong <- false
            entry.Append c |> ignore
            rev.Value <- rev.Value + 1
        | None -> ()

/// Lock automatically once input has been idle past the threshold.
let tickAutoLock (nowMs: int64) (lastInputMs: int64) =
    if not Locked && autoLockMs > 0L && InhibitCount = 0 && nowMs - lastInputMs >= autoLockMs then lock ()

// Fixed light palette: the curtain background is always dark (set in renderScene),
// so the lock text must stay readable regardless of the active desktop theme.
let private fg = Color.rgb 236uy 238uy 245uy
let private fgDim = Color.rgb 150uy 156uy 168uy
let private fgMid = Color.rgb 205uy 208uy 218uy
let private errColor = Color.rgb 224uy 108uy 108uy

/// The retained full-screen lock overlay (clock, date, PIN field, hint).
let view () =
    let hint () =
        rev.Value |> ignore
        match pin () with
        | None -> false, "Press Enter to unlock"
        | Some _ when wrong -> true, "Wrong PIN — try again"
        | Some _ -> false, "Enter PIN, then Enter"
    center
        (columnA MStart CCenter 14.0
            [ Toolkit.textf 76.0 fg true (fun () -> clock.Value.ToString("HH:mm"))
              Toolkit.textf 22.0 fgDim false (fun () -> clock.Value.ToString("dddd, MMMM d"))
              Toolkit.text 20.0 fgMid "Locked"
              Toolkit.textf 28.0 fg false (fun () ->
                  rev.Value |> ignore
                  if entry.Length = 0 then " " else String.replicate entry.Length "•")
              switchBy hint id (fun (failed, message) -> Toolkit.text 15.0 (if failed then errColor else fgDim) message) ])
