/// freedesktop.org Trash specification — the home trash at
/// $XDG_DATA_HOME/Trash (files/ + info/*.trashinfo). Move-to-trash, list,
/// restore, delete, empty. (Top-directory trashes on other mounts are out of
/// scope; cross-device trashing copies into the home trash.)
module Composit.Xdg.Trash

open System
open System.IO

type TrashItem =
    { /// Name within Trash/files (and the basename of its .trashinfo).
      Name: string
      /// Absolute original path it was deleted from.
      OriginalPath: string
      DeletionDate: DateTime
      FilesPath: string
      InfoPath: string }

let private trashRoot () = Path.Combine(Dirs.dataHome (), "Trash")
let private filesDir () = Dirs.ensureDir (Path.Combine(trashRoot (), "files"))
let private infoDir () = Dirs.ensureDir (Path.Combine(trashRoot (), "info"))

/// Percent-encode a path for the trashinfo Path= field (RFC 2396; '/' kept).
let private encodePath (p: string) =
    p.Split('/') |> Array.map Uri.EscapeDataString |> String.concat "/"

let private decodePath (p: string) = Uri.UnescapeDataString p

/// Pick a name in Trash/files not already taken (append " (n)" before the ext).
let private uniqueName (baseName: string) =
    let files = filesDir ()
    let info = infoDir ()
    let taken n = File.Exists(Path.Combine(files, n)) || File.Exists(Path.Combine(info, n + ".trashinfo"))
    if not (taken baseName) then baseName
    else
        let stem = Path.GetFileNameWithoutExtension baseName
        let ext = Path.GetExtension baseName
        let mutable i = 1
        let mutable cand = sprintf "%s %d%s" stem i ext
        while taken cand do i <- i + 1; cand <- sprintf "%s %d%s" stem i ext
        cand

/// Move `path` to the trash. Returns the trashed name on success.
let trash (path: string) : Result<string, string> =
    try
        let full = Path.GetFullPath path
        if not (File.Exists full || Directory.Exists full) then Error "no such file"
        else
            let name = uniqueName (Path.GetFileName full)
            let dest = Path.Combine(filesDir (), name)
            let infoPath = Path.Combine(infoDir (), name + ".trashinfo")
            // Write info first (spec: must exist before the file is moved in).
            let info =
                sprintf "[Trash Info]\nPath=%s\nDeletionDate=%s\n"
                    (encodePath full) (DateTime.Now.ToString "yyyy-MM-ddTHH:mm:ss")
            File.WriteAllText(infoPath, info)
            (if Directory.Exists full then Directory.Move(full, dest) else File.Move(full, dest))
            Ok name
    with ex -> Error ex.Message

let private parseInfo (infoPath: string) (name: string) : TrashItem option =
    try
        let mutable orig = ""
        let mutable date = DateTime.MinValue
        for raw in File.ReadAllLines infoPath do
            let l = raw.Trim()
            if l.StartsWith "Path=" then orig <- decodePath (l.Substring 5)
            elif l.StartsWith "DeletionDate=" then
                match DateTime.TryParse(l.Substring 13) with true, d -> date <- d | _ -> ()
        if orig = "" then None
        else Some { Name = name; OriginalPath = orig; DeletionDate = date
                    FilesPath = Path.Combine(filesDir (), name); InfoPath = infoPath }
    with _ -> None

/// Everything currently in the trash, newest deletion first.
let list () : TrashItem list =
    try
        let info = infoDir ()
        if not (Directory.Exists info) then []
        else
            Directory.GetFiles(info, "*.trashinfo")
            |> Array.toList
            |> List.choose (fun ip ->
                let name = Path.GetFileNameWithoutExtension ip   // strips ".trashinfo"
                parseInfo ip name)
            |> List.sortByDescending (fun i -> i.DeletionDate)
    with _ -> []

/// Restore a trashed item to its original location.
let restore (name: string) : Result<unit, string> =
    try
        let ip = Path.Combine(infoDir (), name + ".trashinfo")
        match parseInfo ip name with
        | None -> Error "no trashinfo"
        | Some item ->
            Dirs.ensureDir (Path.GetDirectoryName item.OriginalPath) |> ignore
            if Directory.Exists item.FilesPath then Directory.Move(item.FilesPath, item.OriginalPath)
            else File.Move(item.FilesPath, item.OriginalPath)
            File.Delete ip
            Ok ()
    with ex -> Error ex.Message

/// Permanently delete one trashed item.
let remove (name: string) : Result<unit, string> =
    try
        let fp = Path.Combine(filesDir (), name)
        let ip = Path.Combine(infoDir (), name + ".trashinfo")
        if Directory.Exists fp then Directory.Delete(fp, true) elif File.Exists fp then File.Delete fp
        if File.Exists ip then File.Delete ip
        Ok ()
    with ex -> Error ex.Message

/// Empty the trash entirely.
let empty () : Result<int, string> =
    try
        let items = list ()
        for i in items do remove i.Name |> ignore
        Ok items.Length
    with ex -> Error ex.Message
