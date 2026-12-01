/// A centered keyboard-shortcut cheat sheet, toggled with Super+/. Lives in Core
/// (plain widgets, no D-Bus); rendered over the desktop by the compositor's
/// renderScene when Visible, the same way the lock curtain is.
module Composit.Applets.HelpOverlay

open Wisp.Layout

let mutable Visible = false

let toggle () = Visible <- not Visible
let hide () = Visible <- false

/// One "keys → action" line.
let private shortcut (keys: string) (desc: string) =
    Toolkit.hstack 10.0
        [ Toolkit.width 180.0 (Toolkit.label keys)
          Toolkit.dim desc ]

/// Retained full-screen overlay with a centered native card.
let view () =
    dyn Toolkit.theme (fun () ->
        let t = Toolkit.theme ()
        center
            (Toolkit.frame true t.PanelBg
                (padding 18.0 (Toolkit.width 470.0
                    (Toolkit.vstack 7.0
                        [ Toolkit.heading "Keyboard Shortcuts"
                          Toolkit.separator ()
                          shortcut "Super + 1..4" "Switch workspace"
                          shortcut "Super + Shift + 1..4" "Move window to workspace"
                          shortcut "Super + Left / Right" "Tile window to half"
                          shortcut "Super + Up / Down" "Maximize / restore"
                          shortcut "Drag to edge" "Snap window to that half / top"
                          shortcut "Alt + Tab" "Cycle windows (Shift reverses)"
                          shortcut "Super + Q" "Close focused window"
                          shortcut "Super + E" "App launcher"
                          shortcut "Super + L" "Lock screen"
                          shortcut "PrintScreen" "Screenshot to ~/Pictures"
                          shortcut "Super + /" "Toggle this help"
                          shortcut "Esc" "Close this help"
                          Toolkit.separator ()
                          shortcut "Ctrl + Alt + F1..F12" "Exit (local DRM seat)" ])))))
