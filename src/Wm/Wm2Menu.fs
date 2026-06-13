/// WM-policy layer: the wm2 root-menu model + pure geometry. Extracted from
/// Program.fs so window-management policy has a named home (Composit.Wm) distinct
/// from the compositor mechanism. The Server-coupled open/run/draw operations stay
/// in Program.fs and build on these pure pieces.
module Composit.Wm.Wm2Menu

type Wm2MenuAction =
    | Wm2MenuNew
    | Wm2MenuRestoreWindow of id: int
    | Wm2MenuExit

type Wm2MenuItem =
    { Label: string
      Action: Wm2MenuAction
      AlignRight: bool }

type Wm2MenuState =
    { X: int
      Y: int
      Width: int
      EntryHeight: int
      Items: Wm2MenuItem list }

let wm2MenuHeight (menu: Wm2MenuState) =
    menu.EntryHeight * menu.Items.Length + 13

let wm2MenuSelectedIndex (menu: Wm2MenuState) (px: int) (py: int) =
    let localX = px - menu.X
    let localY = py - menu.Y - 9
    if localX < 4 || localX > menu.Width - 4 || localY < 0 then
        None
    else
        let index = localY / menu.EntryHeight
        if index >= 0 && index < menu.Items.Length then Some index else None
