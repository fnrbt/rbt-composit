/// A modal password prompt the compositor floats over the desktop (rendered by
/// renderScene like the lock curtain). Used by the polkit authentication agent:
/// the session calls `show` with a message + a continuation; the user types a
/// password (masked); Enter submits, Esc cancels, and the continuation runs.
module Composit.Applets.AuthPrompt

open Composit.Ui.Widget
open Composit.Ui.Reactive

let mutable Visible = false
let mutable private message = ""
let private entry = System.Text.StringBuilder()
let private rev = signal 0
let mutable private onSubmit : string option -> unit = ignore

/// Show the prompt with `msg`; `cont` receives the password (None = cancelled).
let show (msg: string) (cont: string option -> unit) =
    message <- msg
    entry.Clear() |> ignore
    onSubmit <- cont
    Visible <- true
    rev.Value <- rev.Value + 1

let private finish (result: string option) =
    Visible <- false
    let cb = onSubmit
    onSubmit <- ignore
    entry.Clear() |> ignore
    rev.Value <- rev.Value + 1
    cb result

/// US-QWERTY evdev scancode → character (incl. shifted symbols are ignored;
/// passwords here are lower/upper-agnostic best-effort for the common case).
let private charOf (kc: uint32) : char option =
    match kc with
    | 16u -> Some 'q' | 17u -> Some 'w' | 18u -> Some 'e' | 19u -> Some 'r' | 20u -> Some 't'
    | 21u -> Some 'y' | 22u -> Some 'u' | 23u -> Some 'i' | 24u -> Some 'o' | 25u -> Some 'p'
    | 30u -> Some 'a' | 31u -> Some 's' | 32u -> Some 'd' | 33u -> Some 'f' | 34u -> Some 'g'
    | 35u -> Some 'h' | 36u -> Some 'j' | 37u -> Some 'k' | 38u -> Some 'l'
    | 44u -> Some 'z' | 45u -> Some 'x' | 46u -> Some 'c' | 47u -> Some 'v' | 48u -> Some 'b'
    | 49u -> Some 'n' | 50u -> Some 'm' | 57u -> Some ' '
    | 2u -> Some '1' | 3u -> Some '2' | 4u -> Some '3' | 5u -> Some '4' | 6u -> Some '5'
    | 7u -> Some '6' | 8u -> Some '7' | 9u -> Some '8' | 10u -> Some '9' | 11u -> Some '0'
    | 12u -> Some '-' | 13u -> Some '=' | 51u -> Some ',' | 52u -> Some '.' | 53u -> Some '/'
    | _ -> None

/// Feed an evdev keycode while the prompt is up (press events). Always consumes.
let feedKey (kc: uint32) : unit =
    if not Visible then () else
    match kc with
    | 28u | 96u -> finish (Some(entry.ToString()))        // Enter
    | 1u -> finish None                                     // Esc → cancel
    | 14u -> if entry.Length > 0 then entry.Remove(entry.Length - 1, 1) |> ignore; rev.Value <- rev.Value + 1
    | _ ->
        match charOf kc with
        | Some c -> entry.Append c |> ignore; rev.Value <- rev.Value + 1
        | None -> ()

/// Full-screen widget with a centered prompt card (built at output size like the
/// lock screen; `center` places it).
let view () : Widget =
    rev.Value |> ignore
    let t = Toolkit.theme ()
    let dots = String.replicate entry.Length "•"
    center
        (Toolkit.frame true t.PanelBg
            (pad 18.0 (sizedW 420.0
                (Toolkit.vstack 10.0
                    [ Toolkit.heading "Authentication Required"
                      Toolkit.separator
                      Toolkit.label message
                      Toolkit.frame true t.PanelBg (pad 8.0 (sizedW 380.0 (Toolkit.label (if dots = "" then "Password…" else dots + "|"))))
                      Toolkit.caption "Enter to confirm · Esc to cancel" ]))))
