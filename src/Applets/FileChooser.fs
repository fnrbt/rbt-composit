/// A builtin file-chooser dialog for the xdg-desktop-portal FileChooser backend.
/// Shown as an on-demand AppWindow (so it gets clicks through the normal path);
/// the session opens it with a continuation that receives the picked file:// URIs
/// (None = cancelled). Click a folder to enter it, a file to select it, then Open.
module Composit.Applets.FileChooser

open System
open System.IO
open Wisp.Layout
open Wisp.Reactive

let mutable Visible = false
let private title = signal "Open File"
let private saveMode = signal false
let private suggestedName = signal "untitled"
let private home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
let private cwd = signal home
let private selected = signal ""
let private scroll = signal 0.0
type private Entry = { Path: string; Name: string; IsDirectory: bool }
let private listing = signal ([]: Entry list)
let mutable private onResult : string list option -> unit = ignore

// The host owns window visibility; Wisp invalidates the retained dialog content.
let mutable private markDirty : unit -> unit = ignore

let private entries path =
    try
        [ match Directory.GetParent path with
          | null -> ()
          | parent -> yield { Path = parent.FullName; Name = "../"; IsDirectory = true }
          for dir in Directory.GetDirectories path |> Array.sort do
              yield { Path = dir; Name = Path.GetFileName dir + "/"; IsDirectory = true }
          for file in Directory.GetFiles path |> Array.sort do
              yield { Path = file; Name = Path.GetFileName file; IsDirectory = false } ]
    with
    | :? IOException | :? UnauthorizedAccessException -> []

let private navigate path =
    batch (fun () ->
        cwd.Value <- path
        selected.Value <- ""
        scroll.Value <- 0.0
        listing.Value <- entries path)

/// Open the dialog with a continuation for the picked file URIs.
let openDialog (titl: string) (save: bool) (name: string) (cont: string list option -> unit) =
    onResult <- cont
    batch (fun () ->
        title.Value <- titl
        saveMode.Value <- save
        suggestedName.Value <- if String.IsNullOrEmpty name then "untitled" else name
        navigate home)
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
    if saveMode.Peek() then finish (Some [ toUri (Path.Combine(cwd.Peek(), suggestedName.Peek())) ])
    elif selected.Peek() <> "" then finish (Some [ toUri (selected.Peek()) ])

let view () =
    let row entry =
        Toolkit.menuItem (fun () -> not entry.IsDirectory && selected.Value = entry.Path) entry.Name
            (fun () -> if entry.IsDirectory then navigate entry.Path else selected.Value <- entry.Path)
    let list = forEachCol 1.0 CStretch (fun () -> listing.Value) id row
    let selection =
        switchBy (fun () -> saveMode.Value) id (fun save ->
            if save then Toolkit.infoRowf "Name" (fun () -> suggestedName.Value)
            else Toolkit.infoRowf "Selected" (fun () ->
                let path = selected.Value
                if path = "" then "—" else Path.GetFileName path))
    Toolkit.panel
        (Toolkit.vstack 6.0
            [ Toolkit.headingf (fun () -> title.Value)
              Toolkit.dimf (fun () -> cwd.Value)
              Toolkit.separator ()
              expanded 1 (Toolkit.scroll scroll list)
              Toolkit.separator ()
              selection
              Toolkit.hstack 8.0
                  [ Toolkit.button "Cancel" (fun () -> finish None)
                    Toolkit.buttonAccentf (fun () -> if saveMode.Value then "Save" else "Open") confirm ] ])
