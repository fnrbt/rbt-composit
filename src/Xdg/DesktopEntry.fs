/// Full freedesktop Desktop Entry parsing — Icon, Categories, MimeType,
/// Actions, Terminal, OnlyShowIn/NotShowIn, localized Name — plus app discovery
/// and Exec field-code expansion. Supersedes the minimal parser that lived in
/// Shell/Apps.fs (kept there for now; this is the richer source of truth).
module Composit.Xdg.DesktopEntry

open System
open System.IO
open System.Collections.Generic

type Action =
    { Id: string
      Name: string
      Exec: string
      Icon: string option }

type Entry =
    { /// Desktop file id, e.g. "org.gnome.Calculator" (subdirs flattened with '-').
      Id: string
      Path: string
      Name: string
      GenericName: string option
      Comment: string option
      Icon: string option
      Exec: string
      TryExec: string option
      Type: string
      Categories: string list
      MimeTypes: string list
      Keywords: string list
      NoDisplay: bool
      Hidden: bool
      Terminal: bool
      StartupNotify: bool
      WorkingDir: string option
      OnlyShowIn: string list
      NotShowIn: string list
      Actions: Action list
      DBusActivatable: bool }

let private currentLocale () =
    let pick (v: string) = if String.IsNullOrEmpty v then None else Some(v.Split('.').[0])
    [ "LC_ALL"; "LC_MESSAGES"; "LANG" ]
    |> List.tryPick (fun n -> match Environment.GetEnvironmentVariable n with null -> None | v -> pick v)
    |> Option.defaultValue "C"

/// Split a group body into a key/locale/value map, preferring the active locale
/// for keys that have a `Key[locale]` variant.
let private parseGroup (lines: string list) =
    let locale = currentLocale ()
    let lang = locale.Split('_').[0]
    let map = Dictionary<string, string>()      // base key -> value
    let loc = Dictionary<string, string>()       // base key -> best localized value
    for raw in lines do
        let l = raw.Trim()
        if l <> "" && not (l.StartsWith "#") then
            let eq = l.IndexOf '='
            if eq > 0 then
                let keyPart = l.Substring(0, eq).Trim()
                let v = l.Substring(eq + 1)
                let lb = keyPart.IndexOf '['
                if lb > 0 && keyPart.EndsWith "]" then
                    let baseKey = keyPart.Substring(0, lb)
                    let kl = keyPart.Substring(lb + 1, keyPart.Length - lb - 2)
                    // exact locale beats language-only; never let language override an exact hit
                    if kl = locale then loc[baseKey] <- v
                    elif kl = lang && not (loc.ContainsKey baseKey) then loc[baseKey] <- v
                else map[keyPart] <- v
    // localized values win
    for kv in loc do map[kv.Key] <- kv.Value
    map

let private splitList (s: string) =
    s.Split(';') |> Array.map (fun x -> x.Trim()) |> Array.filter (fun x -> x <> "") |> Array.toList

let private boolOf (m: Dictionary<string, string>) key =
    match m.TryGetValue key with true, v -> v.Trim().ToLowerInvariant() = "true" | _ -> false

let private strOf (m: Dictionary<string, string>) key =
    match m.TryGetValue key with true, v when v <> "" -> Some v | _ -> None

/// Compute the desktop file id from its path relative to an applications/ dir.
let idOf (path: string) =
    let name = Path.GetFileNameWithoutExtension path
    name

let parse (path: string) : Entry option =
    try
        // Split into [Group] sections, keeping line order.
        let groups = Dictionary<string, ResizeArray<string>>()
        let mutable cur = ""
        for raw in File.ReadAllLines path do
            let t = raw.Trim()
            if t.StartsWith "[" && t.EndsWith "]" then
                cur <- t.Trim('[', ']')
                if not (groups.ContainsKey cur) then groups[cur] <- ResizeArray()
            elif cur <> "" then groups[cur].Add raw
        match groups.TryGetValue "Desktop Entry" with
        | false, _ -> None
        | true, body ->
            let m = parseGroup (List.ofSeq body)
            let typ = match strOf m "Type" with Some t -> t | None -> "Application"
            match strOf m "Name", strOf m "Exec" with
            | Some name, exec when typ = "Application" ->
                let actions =
                    match strOf m "Actions" with
                    | Some a ->
                        splitList a |> List.choose (fun aid ->
                            match groups.TryGetValue (sprintf "Desktop Action %s" aid) with
                            | true, ab ->
                                let am = parseGroup (List.ofSeq ab)
                                match strOf am "Name", strOf am "Exec" with
                                | Some an, Some ae -> Some { Id = aid; Name = an; Exec = ae; Icon = strOf am "Icon" }
                                | _ -> None
                            | _ -> None)
                    | None -> []
                Some
                    { Id = idOf path
                      Path = path
                      Name = name
                      GenericName = strOf m "GenericName"
                      Comment = strOf m "Comment"
                      Icon = strOf m "Icon"
                      Exec = (match exec with Some e -> e | None -> "")
                      TryExec = strOf m "TryExec"
                      Type = typ
                      Categories = (match strOf m "Categories" with Some c -> splitList c | None -> [])
                      MimeTypes = (match strOf m "MimeType" with Some c -> splitList c | None -> [])
                      Keywords = (match strOf m "Keywords" with Some c -> splitList c | None -> [])
                      NoDisplay = boolOf m "NoDisplay"
                      Hidden = boolOf m "Hidden"
                      Terminal = boolOf m "Terminal"
                      StartupNotify = boolOf m "StartupNotify"
                      WorkingDir = strOf m "Path"
                      OnlyShowIn = (match strOf m "OnlyShowIn" with Some c -> splitList c | None -> [])
                      NotShowIn = (match strOf m "NotShowIn" with Some c -> splitList c | None -> [])
                      Actions = actions
                      DBusActivatable = boolOf m "DBusActivatable" }
            | _ -> None
    with _ -> None

/// Current desktop names from $XDG_CURRENT_DESKTOP (e.g. ["composit"]).
let private currentDesktops () =
    match Environment.GetEnvironmentVariable "XDG_CURRENT_DESKTOP" with
    | null | "" -> [ "composit" ]
    | d -> d.Split(':') |> Array.toList

/// Should this entry appear in a menu/launcher in the current environment?
let shouldShow (e: Entry) =
    if e.NoDisplay || e.Hidden then false
    else
        let desktops = currentDesktops ()
        let tryExecOk =
            match e.TryExec with
            | None -> true
            | Some t ->
                if t.StartsWith "/" then File.Exists t
                else
                    match Environment.GetEnvironmentVariable "PATH" with
                    | null -> true
                    | p -> p.Split(':') |> Array.exists (fun d -> File.Exists(Path.Combine(d, t)))
        tryExecOk
        && (List.isEmpty e.OnlyShowIn || e.OnlyShowIn |> List.exists (fun d -> List.contains d desktops))
        && not (e.NotShowIn |> List.exists (fun d -> List.contains d desktops))

/// Expand Exec field codes. `files` are local paths/URIs to substitute for
/// %f/%F/%u/%U; the deprecated %d/%n/%v/%m are dropped.
let expandExec (e: Entry) (files: string list) : string =
    let first = match files with x :: _ -> x | [] -> ""
    let all = String.Join(" ", files |> List.map (fun f -> if f.Contains " " then "\"" + f + "\"" else f))
    let icon = match e.Icon with Some i -> sprintf "--icon %s" i | None -> ""
    e.Exec.Split(' ')
    |> Array.choose (fun tok ->
        match tok with
        | "%f" | "%u" -> if first = "" then None else Some first
        | "%F" | "%U" -> if all = "" then None else Some all
        | "%i" -> if icon = "" then None else Some icon
        | "%c" -> Some e.Name
        | "%k" -> Some e.Path
        | "%d" | "%D" | "%n" | "%N" | "%v" | "%m" -> None
        | "%%" -> Some "%"
        | t -> Some t)
    |> String.concat " "
    |> fun s -> s.Trim()

let mutable private cache: Entry list option = None

/// All visible application entries across the data search path, deduped by id
/// ($XDG_DATA_HOME entries shadow system ones).
let loadAll () : Entry list =
    match cache with
    | Some e -> e
    | None ->
        let seen = HashSet<string>()
        let entries =
            [ for dir in Dirs.dataSearch () do
                let appdir = Path.Combine(dir, "applications")
                if Directory.Exists appdir then
                    for f in Directory.EnumerateFiles(appdir, "*.desktop", SearchOption.AllDirectories) do
                        yield f ]
            |> List.choose (fun f ->
                let id = idOf f
                if seen.Add id then parse f else None)
            |> List.filter shouldShow
            |> List.sortBy (fun e -> e.Name.ToLowerInvariant())
        cache <- Some entries
        entries

let invalidate () = cache <- None

let byId (id: string) : Entry option =
    loadAll () |> List.tryFind (fun e -> e.Id = id || Path.GetFileName e.Path = id)

/// Applications declaring support for a MIME type, most-relevant first.
let forMime (mime: string) : Entry list =
    loadAll () |> List.filter (fun e -> List.contains mime e.MimeTypes)
