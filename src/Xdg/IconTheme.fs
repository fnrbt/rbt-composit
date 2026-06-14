/// freedesktop Icon Theme Specification lookup — resolve an icon *name* (as it
/// appears in a .desktop Icon= field or a StatusNotifierItem) to a file path,
/// honouring theme `index.theme` directory sizing and `Inherits` chains, with
/// hicolor + /usr/share/pixmaps fallbacks. Returns paths only; decoding is the
/// caller's job (the renderer loads PNG/SVG).
module Composit.Xdg.IconTheme

open System
open System.IO
open System.Collections.Generic

type private DirInfo =
    { Dir: string
      Size: int
      Scale: int
      MinSize: int
      MaxSize: int
      Threshold: int
      Type: string }   // "Threshold" | "Fixed" | "Scalable"

type private ThemeInfo =
    { Name: string
      BaseDirs: string list      // every <base>/<theme> that exists
      Dirs: DirInfo list
      Inherits: string list }

let private exts = [ ".png"; ".svg"; ".xpm" ]

/// Base directories searched for themes, in spec precedence.
let private baseDirs () =
    [ Path.Combine(Dirs.home (), ".icons")
      yield! Dirs.dataSearch () |> List.map (fun d -> Path.Combine(d, "icons")) ]

/// The user's configured icon theme. Overridable by the shell; defaults walk
/// the common system themes.
let mutable preferredTheme = "hicolor"

let private parseIndex (themeName: string) : ThemeInfo option =
    let bases = baseDirs () |> List.map (fun b -> Path.Combine(b, themeName)) |> List.filter Directory.Exists
    match bases with
    | [] -> None
    | _ ->
        let indexPath = bases |> List.map (fun b -> Path.Combine(b, "index.theme")) |> List.tryFind File.Exists
        let dirs = ResizeArray<DirInfo>()
        let mutable inherits = []
        match indexPath with
        | Some ip ->
            try
                let mutable section = ""
                let props = Dictionary<string, Dictionary<string, string>>()
                for raw in File.ReadAllLines ip do
                    let l = raw.Trim()
                    if l.StartsWith "[" && l.EndsWith "]" then
                        section <- l.Trim('[', ']')
                        if not (props.ContainsKey section) then props[section] <- Dictionary()
                    elif section <> "" && l.Contains "=" then
                        let i = l.IndexOf '='
                        props[section].[l.Substring(0, i).Trim()] <- l.Substring(i + 1).Trim()
                let get (d: Dictionary<string, string>) k dflt =
                    match d.TryGetValue k with true, v -> v | _ -> dflt
                let getInt d k dflt = match Int32.TryParse (get d k (string dflt)) with true, v -> v | _ -> dflt
                match props.TryGetValue "Icon Theme" with
                | true, it ->
                    inherits <- (get it "Inherits" "").Split(',') |> Array.map (fun s -> s.Trim())
                                |> Array.filter (fun s -> s <> "") |> Array.toList
                    let dirList = (get it "Directories" "").Split(',') |> Array.map (fun s -> s.Trim())
                                  |> Array.filter (fun s -> s <> "")
                    for d in dirList do
                        match props.TryGetValue d with
                        | true, dp ->
                            let size = getInt dp "Size" 0
                            dirs.Add
                                { Dir = d
                                  Size = size
                                  Scale = getInt dp "Scale" 1
                                  MinSize = getInt dp "MinSize" size
                                  MaxSize = getInt dp "MaxSize" size
                                  Threshold = getInt dp "Threshold" 2
                                  Type = get dp "Type" "Threshold" }
                        | _ -> ()
                | _ -> ()
            with _ -> ()
        | None -> ()
        Some { Name = themeName; BaseDirs = bases; Dirs = List.ofSeq dirs; Inherits = inherits }

let private themeCache = Dictionary<string, ThemeInfo option>()
let private theme name =
    match themeCache.TryGetValue name with
    | true, t -> t
    | _ -> let t = parseIndex name in themeCache[name] <- t; t

let private dirMatchesSize (d: DirInfo) (size: int) (scale: int) =
    if d.Scale <> scale then false
    else
        match d.Type with
        | "Fixed" -> d.Size = size
        | "Scalable" -> d.MinSize <= size && size <= d.MaxSize
        | _ -> d.Size - d.Threshold <= size && size <= d.Size + d.Threshold

let private dirSizeDistance (d: DirInfo) (size: int) (scale: int) =
    let s = size * scale
    match d.Type with
    | "Fixed" -> abs (d.Size * d.Scale - s)
    | "Scalable" ->
        if s < d.MinSize * d.Scale then d.MinSize * d.Scale - s
        elif s > d.MaxSize * d.Scale then s - d.MaxSize * d.Scale
        else 0
    | _ ->
        if s < (d.Size - d.Threshold) * d.Scale then (d.Size - d.Threshold) * d.Scale - s
        elif s > (d.Size + d.Threshold) * d.Scale then s - (d.Size + d.Threshold) * d.Scale
        else 0

let private fileInDir baseDir subdir name =
    exts |> List.tryPick (fun e ->
        let p = Path.Combine(baseDir, subdir, name + e)
        if File.Exists p then Some p else None)

/// Look up `name` within a single theme (no inheritance), per the spec: an
/// exact size/scale directory match wins; otherwise the closest by distance.
let private lookupInTheme (t: ThemeInfo) (name: string) (size: int) (scale: int) =
    let exact =
        t.Dirs |> List.filter (fun d -> dirMatchesSize d size scale)
        |> List.tryPick (fun d -> t.BaseDirs |> List.tryPick (fun b -> fileInDir b d.Dir name))
    match exact with
    | Some _ -> exact
    | None ->
        t.Dirs
        |> List.choose (fun d ->
            t.BaseDirs |> List.tryPick (fun b -> fileInDir b d.Dir name)
            |> Option.map (fun p -> dirSizeDistance d size scale, p))
        |> function [] -> None | xs -> xs |> List.minBy fst |> snd |> Some

/// Walk a theme plus its Inherits parents (breadth, deduped), then hicolor.
let rec private lookupWithInherits (visited: HashSet<string>) (name: string) (size: int) (scale: int) (themeName: string) =
    if not (visited.Add themeName) then None
    else
        match theme themeName with
        | None -> None
        | Some t ->
            match lookupInTheme t name size scale with
            | Some p -> Some p
            | None -> t.Inherits |> List.tryPick (lookupWithInherits visited name size scale)

/// Search /usr/share/pixmaps and theme roots for an unthemed icon file.
let private lookupFallback (name: string) =
    [ yield! baseDirs (); yield "/usr/share/pixmaps" ]
    |> List.tryPick (fun b -> exts |> List.tryPick (fun e ->
        let p = Path.Combine(b, name + e)
        if File.Exists p then Some p else None))

/// Resolve `name` at the requested pixel `size` (scale 1). Absolute paths that
/// exist pass straight through. Returns None when nothing matches anywhere.
let find (name: string) (size: int) : string option =
    if String.IsNullOrEmpty name then None
    elif name.StartsWith "/" then (if File.Exists name then Some name else None)
    else
        let order =
            [ preferredTheme; "hicolor" ]
            |> List.distinct
        order
        |> List.tryPick (fun th -> lookupWithInherits (HashSet()) name size 1 th)
        |> Option.orElseWith (fun () -> lookupFallback name)

/// Convenience: resolve at 48px (a common launcher/menu size).
let findDefault (name: string) = find name 48

/// Drop cached index.theme parses (call after the user changes icon theme).
let invalidate () =
    themeCache.Clear()
