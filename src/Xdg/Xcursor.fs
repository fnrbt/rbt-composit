/// Xcursor theme loading — locate a named cursor in an icon/cursor theme
/// (honouring index.theme Inherits) and parse the binary Xcursor file format
/// into ARGB images/animation frames. Lets the compositor honour the user's
/// system cursor theme instead of a single built-in pointer.
module Composit.Xdg.Xcursor

open System
open System.IO
open System.Collections.Generic

type CursorImage =
    { Width: int
      Height: int
      XHot: int
      YHot: int
      DelayMs: int
      NominalSize: int
      /// ARGB32, premultiplied, little-endian byte order (B,G,R,A) — matches
      /// Wayland/Cairo ARGB8888 and the tray's iconFromArgb input.
      Pixels: byte[] }

let private IMAGE_TYPE = 0xfffd0002u

// Common cursor-name aliases (CSS cursor names ↔ classic X names). If a theme
// lacks the requested name we try these before giving up.
let private aliases =
    dict [
        "default", [ "left_ptr"; "arrow" ]
        "left_ptr", [ "default"; "arrow" ]
        "pointer", [ "hand2"; "hand1"; "hand" ]
        "text", [ "xterm"; "ibeam" ]
        "wait", [ "watch" ]
        "help", [ "question_arrow"; "whats_this" ]
        "crosshair", [ "cross" ]
        "ns-resize", [ "sb_v_double_arrow"; "size_ver" ]
        "ew-resize", [ "sb_h_double_arrow"; "size_hor" ]
        "grab", [ "hand1"; "openhand" ]
        "grabbing", [ "closedhand" ]
        "not-allowed", [ "crossed_circle"; "forbidden" ] ]

let private baseDirs () =
    [ Path.Combine(Dirs.home (), ".icons")
      yield! Dirs.dataSearch () |> List.map (fun d -> Path.Combine(d, "icons"))
      "/usr/share/icons" ]
    |> List.distinct

let private inheritsOf (themeBase: string) =
    try
        let ip = Path.Combine(themeBase, "index.theme")
        if File.Exists ip then
            File.ReadAllLines ip
            |> Array.tryPick (fun l ->
                let t = l.Trim()
                if t.StartsWith "Inherits" && t.Contains "=" then
                    Some(t.Substring(t.IndexOf '=' + 1).Split(',', ';')
                         |> Array.map (fun s -> s.Trim()) |> Array.filter (fun s -> s <> "") |> Array.toList)
                else None)
            |> Option.defaultValue []
        else []
    with _ -> []

let private candidateNames (name: string) =
    name :: (match aliases.TryGetValue name with true, a -> a | _ -> []) |> List.distinct

/// Locate the cursor file for `name` in `theme`, walking Inherits then falling
/// back to "default"/"Adwaita"/"hicolor".
let find (theme: string) (name: string) : string option =
    let visited = HashSet<string>()
    let rec search themeName =
        if not (visited.Add themeName) then None
        else
            let found =
                baseDirs () |> List.tryPick (fun b ->
                    let themeBase = Path.Combine(b, themeName)
                    candidateNames name |> List.tryPick (fun n ->
                        let p = Path.Combine(themeBase, "cursors", n)
                        if File.Exists p then Some p else None))
            match found with
            | Some _ -> found
            | None ->
                // gather Inherits from any base that has this theme's index.theme
                let parents =
                    baseDirs ()
                    |> List.collect (fun b -> inheritsOf (Path.Combine(b, themeName)))
                    |> List.distinct
                parents |> List.tryPick search
    [ theme; "default"; "Adwaita"; "hicolor" ] |> List.distinct |> List.tryPick search

let private u32 (b: byte[]) off = BitConverter.ToUInt32(b, off)

/// Parse an Xcursor file's bytes into its image chunks (all sizes/frames).
let parse (bytes: byte[]) : CursorImage list =
    try
        if bytes.Length < 16 || bytes[0] <> 0x58uy || bytes[1] <> 0x63uy
           || bytes[2] <> 0x75uy || bytes[3] <> 0x72uy then []   // not "Xcur"
        else
            let headerSize = int (u32 bytes 4)
            let ntoc = int (u32 bytes 12)
            let images = ResizeArray<CursorImage>()
            for i in 0 .. ntoc - 1 do
                let e = headerSize + i * 12
                if e + 12 <= bytes.Length then
                    let typ = u32 bytes e
                    let subtype = u32 bytes (e + 4)
                    let pos = int (u32 bytes (e + 8))
                    if typ = IMAGE_TYPE && pos + 36 <= bytes.Length then
                        // image chunk header: size,type,subtype,version,width,height,xhot,yhot,delay
                        let width = int (u32 bytes (pos + 16))
                        let height = int (u32 bytes (pos + 20))
                        let xhot = int (u32 bytes (pos + 24))
                        let yhot = int (u32 bytes (pos + 28))
                        let delay = int (u32 bytes (pos + 32))
                        let pixelStart = pos + 36
                        let count = width * height * 4
                        if width > 0 && height > 0 && pixelStart + count <= bytes.Length then
                            images.Add
                                { Width = width; Height = height; XHot = xhot; YHot = yhot
                                  DelayMs = delay; NominalSize = int subtype
                                  Pixels = bytes[pixelStart .. pixelStart + count - 1] }
            List.ofSeq images
    with _ -> []

/// Load `name` from `theme` and return the frames at the nominal size closest
/// to `size` (a single image for static cursors, several for animated ones).
let load (theme: string) (name: string) (size: int) : CursorImage list option =
    match find theme name with
    | None -> None
    | Some path ->
        match parse (File.ReadAllBytes path) with
        | [] -> None
        | all ->
            let bestNominal =
                all |> List.map (fun i -> i.NominalSize) |> List.distinct
                |> List.minBy (fun n -> abs (n - size))
            Some(all |> List.filter (fun i -> i.NominalSize = bestNominal))
