/// A builtin file-chooser dialog for the xdg-desktop-portal FileChooser backend.
/// Shown as an on-demand AppWindow (so it gets clicks through the normal path);
/// the session opens it with a continuation that receives the picked file:// URIs
/// (None = cancelled). Click a folder to enter it, a file to select it, then Open.
module Composit.Applets.FileChooser

open System
open System.IO
open Composit.Ui.Widget
open Composit.Ui.Reactive

let mutable Visible = false
let mutable private title = "Open File"
let mutable private saveMode = false
let mutable private suggestedName = "untitled"
let private home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
let private cwd = signal home
let private selected = signal ""
let private scroll = signal 0.0
let mutable private onResult : string list option -> unit = ignore

/// The dialog isn't in the per-frame redraw set, so state changes mark it dirty
/// through this hook (set by the compositor when it creates the host window).
let mutable private markDirty : unit -> unit = ignore

/// Open the dialog. `save` switches the action button to "Save"; `name` is the
/// suggested filename for save mode. `cont` gets the chosen URIs (None = cancel).
let openDialog (titl: string) (save: bool) (name: string) (cont: string list option -> unit) =
    title <- titl
    saveMode <- save
    suggestedName <- (if String.IsNullOrEmpty name then "untitled" else name)
    onResult <- cont
    selected.Value <- ""
    cwd.Value <- home
    Visible <- true
    markDirty ()

let setDirtyHook (f: unit -> unit) = markDirty <- f

let private finish (result: string list option) =
    Visible <- false
    let cb = onResult
    onResult <- ignore
    markDirty ()
    cb result

let private toUri (path: string) = "file://" + Uri.EscapeDataString(path).Replace("%2F", "/")

let private confirm () =
    if saveMode then finish (Some [ toUri (Path.Combine(cwd.Value, suggestedName)) ])
    elif selected.Value <> "" then finish (Some [ toUri selected.Value ])
    else ()

let private navigate (path: string) = cwd.Value <- path; selected.Value <- ""; markDirty ()

let private entries () : (string * bool) list =
    try
        let dirs = Directory.GetDirectories cwd.Value |> Array.sort |> Array.map (fun d -> d, true)
        let files = Directory.GetFiles cwd.Value |> Array.sort |> Array.map (fun f -> f, false)
        Array.append dirs files |> Array.toList
    with _ -> []

let view () : Widget =
    dynamic (fun () ->
        let t = Toolkit.theme ()
        let parent = try Some(Directory.GetParent(cwd.Value).FullName) with _ -> None
        let row (path: string, isDir: bool) =
            let name = Path.GetFileName path + (if isDir then "/" else "")
            let isSel = (not isDir) && selected.Value = path
            let label = if isSel then Toolkit.labelBold name else Toolkit.label name
            clickable (fun () -> if isDir then navigate path else (selected.Value <- path; markDirty ())) label
        Toolkit.frame true t.PanelBg
            (pad 10.0 (sizedW 460.0
                (Toolkit.vstack 6.0
                    [ Toolkit.heading title
                      Toolkit.dim cwd.Value
                      Toolkit.separator
                      sizedH 280.0
                          (scrollWith false true (signal 0.0) scroll
                              (Toolkit.vstack 1.0
                                  [ match parent with
                                    | Some p -> yield clickable (fun () -> navigate p) (Toolkit.label "../")
                                    | None -> ()
                                    yield! (entries () |> List.map row) ]))
                      Toolkit.separator
                      (if saveMode then Toolkit.infoRow "Name" suggestedName
                       else Toolkit.infoRow "Selected" (if selected.Value = "" then "—" else Path.GetFileName selected.Value))
                      Toolkit.hstack 8.0
                          [ Toolkit.button "Cancel" (fun () -> finish None)
                            Toolkit.buttonAccent (if saveMode then "Save" else "Open") confirm ] ]))))
