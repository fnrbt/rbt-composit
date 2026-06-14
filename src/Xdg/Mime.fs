/// MIME type detection (shared-mime-info: glob-by-name + magic-by-content) and
/// default-application resolution (mimeapps.list). Native fallbacks so the DE
/// works even when no system MIME database / xdg-mime tool is present.
module Composit.Xdg.Mime

open System
open System.IO
open System.Text

// --- name-based detection (globs) -------------------------------------------

/// Built-in extension → MIME table. Used when the system globs2 DB is absent
/// and as a fast path for common types.
let private builtinGlobs =
    dict [
        "txt", "text/plain"; "md", "text/markdown"; "log", "text/plain"
        "html", "text/html"; "htm", "text/html"; "xml", "application/xml"
        "css", "text/css"; "js", "text/javascript"; "json", "application/json"
        "c", "text/x-csrc"; "h", "text/x-chdr"; "cpp", "text/x-c++src"
        "py", "text/x-python"; "sh", "application/x-shellscript"; "rs", "text/rust"
        "fs", "text/plain"; "go", "text/x-go"; "toml", "application/toml"
        "yaml", "application/yaml"; "yml", "application/yaml"; "ini", "text/plain"
        "pdf", "application/pdf"; "ps", "application/postscript"
        "png", "image/png"; "jpg", "image/jpeg"; "jpeg", "image/jpeg"
        "gif", "image/gif"; "webp", "image/webp"; "svg", "image/svg+xml"
        "bmp", "image/bmp"; "ico", "image/vnd.microsoft.icon"; "tiff", "image/tiff"
        "mp3", "audio/mpeg"; "flac", "audio/flac"; "ogg", "audio/ogg"
        "wav", "audio/x-wav"; "opus", "audio/opus"; "m4a", "audio/mp4"
        "mp4", "video/mp4"; "mkv", "video/x-matroska"; "webm", "video/webm"
        "mov", "video/quicktime"; "avi", "video/x-msvideo"
        "zip", "application/zip"; "gz", "application/gzip"; "bz2", "application/x-bzip2"
        "xz", "application/x-xz"; "tar", "application/x-tar"; "7z", "application/x-7z-compressed"
        "rar", "application/vnd.rar"; "deb", "application/vnd.debian.binary-package"
        "rpm", "application/x-rpm"; "iso", "application/x-cd-image"
        "desktop", "application/x-desktop"; "ttf", "font/ttf"; "otf", "font/otf"
        "doc", "application/msword"; "odt", "application/vnd.oasis.opendocument.text"
        "csv", "text/csv" ]

/// Parsed from /usr/share/mime/globs2 if present:  weight:mime:*.ext
let private systemGlobs =
    lazy (
        let map = System.Collections.Generic.Dictionary<string, string * int>()
        try
            let f =
                Dirs.dataSearch ()
                |> List.map (fun d -> Path.Combine(d, "mime/globs2"))
                |> List.tryFind File.Exists
            match f with
            | Some path ->
                for raw in File.ReadAllLines path do
                    if not (raw.StartsWith "#") then
                        let parts = raw.Split(':')
                        if parts.Length >= 3 then
                            let weight = match Int32.TryParse parts[0] with true, w -> w | _ -> 50
                            let mime = parts[1]
                            let glob = parts[2]
                            if glob.StartsWith "*." then
                                let ext = glob.Substring(2).ToLowerInvariant()
                                match map.TryGetValue ext with
                                | true, (_, w) when w >= weight -> ()
                                | _ -> map[ext] <- (mime, weight)
            | None -> ()
        with _ -> ()
        map)

/// Detect by filename extension only. Returns None if no glob matches.
let detectByName (path: string) : string option =
    let name = Path.GetFileName path
    let ext = (Path.GetExtension name).TrimStart('.').ToLowerInvariant()
    if ext = "" then None
    else
        match systemGlobs.Value.TryGetValue ext with
        | true, (mime, _) -> Some mime
        | _ -> match builtinGlobs.TryGetValue ext with true, m -> Some m | _ -> None

// --- content-based detection (magic) ----------------------------------------

let private startsWith (buf: byte[]) (n: int) (pat: byte[]) =
    n >= pat.Length && Array.forall2 (=) pat buf[0 .. pat.Length - 1]

let private b (s: string) = Encoding.ASCII.GetBytes s

let private magicRules : (byte[] * string) list =
    [ [| 0x89uy; 0x50uy; 0x4Euy; 0x47uy; 0x0Duy; 0x0Auy; 0x1Auy; 0x0Auy |], "image/png"
      [| 0xFFuy; 0xD8uy; 0xFFuy |], "image/jpeg"
      b "GIF87a", "image/gif"
      b "GIF89a", "image/gif"
      b "%PDF", "application/pdf"
      b "%!PS", "application/postscript"
      [| 0x7Fuy; 0x45uy; 0x4Cuy; 0x46uy |], "application/x-executable"
      [| 0x50uy; 0x4Buy; 0x03uy; 0x04uy |], "application/zip"
      [| 0x1Fuy; 0x8Buy |], "application/gzip"
      b "BZh", "application/x-bzip2"
      [| 0xFDuy; 0x37uy; 0x7Auy; 0x58uy; 0x5Auy; 0x00uy |], "application/x-xz"
      [| 0x37uy; 0x7Auy; 0xBCuy; 0xAFuy; 0x27uy; 0x1Cuy |], "application/x-7z-compressed"
      b "Rar!", "application/vnd.rar"
      b "OggS", "audio/ogg"
      b "fLaC", "audio/flac"
      b "ID3", "audio/mpeg"
      [| 0x1Auy; 0x45uy; 0xDFuy; 0xA3uy |], "video/x-matroska"
      b "SQLite format 3\000", "application/vnd.sqlite3"
      [| 0x42uy; 0x4Duy |], "image/bmp"
      [| 0x4Duy; 0x5Auy |], "application/x-dosexec"
      b "<?xml", "application/xml"
      b "#!", "application/x-shellscript" ]

let private looksLikeText (buf: byte[]) (n: int) =
    if n = 0 then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let c = buf[i]
            // printable ASCII, common whitespace, or high-bit (likely UTF-8)
            if c < 0x09uy || (c > 0x0Duy && c < 0x20uy) then ok <- false
            i <- i + 1
        ok

/// Sniff the first bytes of a file. Returns None when nothing recognisable.
let detectByContent (path: string) : string option =
    try
        if Directory.Exists path then Some "inode/directory"
        else
            use fs = File.OpenRead path
            let buf = Array.zeroCreate 512
            let n = fs.Read(buf, 0, buf.Length)
            // RIFF containers carry the real type at offset 8
            let riff =
                if n >= 12 && startsWith buf n (b "RIFF") then
                    match Encoding.ASCII.GetString(buf, 8, 4) with
                    | "WEBP" -> Some "image/webp"
                    | "WAVE" -> Some "audio/x-wav"
                    | "AVI " -> Some "video/x-msvideo"
                    | _ -> None
                else None
            let ftyp =
                if n >= 12 && Encoding.ASCII.GetString(buf, 4, 4) = "ftyp" then Some "video/mp4" else None
            match riff |> Option.orElse ftyp with
            | Some m -> Some m
            | None ->
                match magicRules |> List.tryFind (fun (pat, _) -> startsWith buf n pat) with
                | Some (_, mime) -> Some mime
                | None -> if looksLikeText buf n then Some "text/plain" else None
    with _ -> None

/// Best-effort MIME type: name globs first (cheap, and what the desktop trusts
/// for "open with"), content sniff as a fallback, finally octet-stream.
let detect (path: string) : string =
    if Directory.Exists path then "inode/directory"
    else
        match detectByName path with
        | Some m -> m
        | None ->
            match detectByContent path with
            | Some m -> m
            | None -> "application/octet-stream"

// --- default-application resolution (mimeapps.list) -------------------------

/// All mimeapps.list locations in precedence order ($XDG_CONFIG_HOME first,
/// then desktop-specific, then config/data dirs).
let private mimeappsFiles () =
    let cur =
        match Environment.GetEnvironmentVariable "XDG_CURRENT_DESKTOP" with
        | null | "" -> []
        | d -> d.Split(':') |> Array.toList |> List.map (fun de -> de.ToLowerInvariant())
    [ for dir in Dirs.configSearch () do
        for de in cur do yield Path.Combine(dir, sprintf "%s-mimeapps.list" de)
        yield Path.Combine(dir, "mimeapps.list")
      for dir in Dirs.dataSearch () do
        yield Path.Combine(dir, "applications/mimeapps.list") ]

/// section -> (mime -> desktop-id list). We only need Default/Added/Removed.
let private readAssociations (path: string) =
    let defaults = System.Collections.Generic.Dictionary<string, string list>()
    let added = System.Collections.Generic.Dictionary<string, string list>()
    let removed = System.Collections.Generic.Dictionary<string, string list>()
    try
        let mutable section = ""
        for raw in File.ReadAllLines path do
            let l = raw.Trim()
            if l.StartsWith "[" && l.EndsWith "]" then section <- l.Trim('[', ']')
            else
                let i = l.IndexOf '='
                if i > 0 then
                    let mime = l.Substring(0, i).Trim()
                    let ids =
                        l.Substring(i + 1).Split(';')
                        |> Array.map (fun s -> s.Trim()) |> Array.filter (fun s -> s <> "")
                        |> Array.toList
                    match section with
                    | "Default Applications" -> defaults[mime] <- ids
                    | "Added Associations" -> added[mime] <- ids
                    | "Removed Associations" -> removed[mime] <- ids
                    | _ -> ()
    with _ -> ()
    defaults, added, removed

/// The preferred .desktop id for a MIME type, honouring Default then Added
/// associations across the mimeapps precedence chain, skipping Removed ones.
let defaultApp (mime: string) : string option =
    let files = mimeappsFiles ()
    let pick (sel: System.Collections.Generic.Dictionary<string, string list>
                   * System.Collections.Generic.Dictionary<string, string list>
                   -> System.Collections.Generic.Dictionary<string, string list>) =
        files |> List.tryPick (fun f ->
            if File.Exists f then
                let d, a, r = readAssociations f
                let removed = match r.TryGetValue mime with true, ids -> Set.ofList ids | _ -> Set.empty
                let chosen = sel (d, a)
                let candidates =
                    match chosen.TryGetValue mime with
                    | true, ids -> ids |> List.filter (fun id -> not (removed.Contains id))
                    | _ -> []
                List.tryHead candidates
            else None)
    pick fst |> Option.orElse (pick snd)

/// Record `desktopId` as the default handler for `mime` in the user
/// mimeapps.list (a minimal append/update — enough for `xdg-mime default`).
let setDefaultApp (mime: string) (desktopId: string) =
    try
        let path = Path.Combine(Dirs.ensureDir (Dirs.configHome ()), "mimeapps.list")
        let lines = if File.Exists path then File.ReadAllLines path |> Array.toList else []
        // Rebuild the [Default Applications] section with our entry on top.
        let mutable section = ""
        let kept =
            [ for raw in lines do
                let l = raw.Trim()
                if l.StartsWith "[" then section <- l
                let isOurs = section = "[Default Applications]" && l.StartsWith(mime + "=")
                if not isOurs then yield raw ]
        let hasSection = kept |> List.exists (fun l -> l.Trim() = "[Default Applications]")
        let out =
            if hasSection then
                kept |> List.collect (fun raw ->
                    if raw.Trim() = "[Default Applications]" then [ raw; sprintf "%s=%s" mime desktopId ]
                    else [ raw ])
            else kept @ [ "[Default Applications]"; sprintf "%s=%s" mime desktopId ]
        File.WriteAllLines(path, out)
    with ex -> printfn "[mime] setDefaultApp failed: %s" ex.Message
