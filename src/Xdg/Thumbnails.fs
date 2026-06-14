/// freedesktop Thumbnail Managing Standard — the shared cache under
/// $XDG_CACHE_HOME/thumbnails/{normal,large,x-large,xx-large}. Path derivation
/// (MD5 of the file URI), validity check (Thumb::MTime), and storing a PNG with
/// the required text chunks. Generation itself (decoding images) is the
/// caller's job; this manages the cache + can locate per-MIME .thumbnailer
/// programs to drive it.
module Composit.Xdg.Thumbnails

open System
open System.IO
open System.Text
open System.Security.Cryptography

type Size =
    | Normal    // 128px
    | Large     // 256px
    | XLarge    // 512px
    | XXLarge   // 1024px

let dirName =
    function Normal -> "normal" | Large -> "large" | XLarge -> "x-large" | XXLarge -> "xx-large"

let pixels = function Normal -> 128 | Large -> 256 | XLarge -> 512 | XXLarge -> 1024

let private cacheRoot () = Path.Combine(Dirs.cacheHome (), "thumbnails")

let private md5Hex (s: string) =
    use md5 = MD5.Create()
    md5.ComputeHash(Encoding.UTF8.GetBytes s) |> Array.map (sprintf "%02x") |> String.concat ""

let private uriOf (path: string) = Uri(Path.GetFullPath path).AbsoluteUri

/// Cache path where a thumbnail for `filePath` at `size` would live.
let thumbnailPath (filePath: string) (size: Size) : string =
    Path.Combine(cacheRoot (), dirName size, md5Hex (uriOf filePath) + ".png")

let private fileMTimeUnix (path: string) =
    try int64 (File.GetLastWriteTimeUtc(path) - DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds
    with _ -> 0L

// --- PNG tEXt chunk reading/writing (Thumb::URI, Thumb::MTime) ---------------

let private crcTable =
    lazy (
        Array.init 256 (fun n ->
            let mutable c = uint32 n
            for _ in 0 .. 7 do
                c <- if c &&& 1u <> 0u then 0xEDB88320u ^^^ (c >>> 1) else c >>> 1
            c))

let private crc32 (data: byte[]) =
    let t = crcTable.Value
    let mutable c = 0xFFFFFFFFu
    for x in data do c <- t[int ((c ^^^ uint32 x) &&& 0xFFu)] ^^^ (c >>> 8)
    c ^^^ 0xFFFFFFFFu

let private beBytes (v: uint32) =
    [| byte (v >>> 24); byte (v >>> 16); byte (v >>> 8); byte v |]

let private textChunk (key: string) (value: string) =
    let data = Array.concat [ Encoding.Latin1.GetBytes key; [| 0uy |]; Encoding.Latin1.GetBytes value ]
    let typ = Encoding.ASCII.GetBytes "tEXt"
    let body = Array.append typ data
    Array.concat [ beBytes (uint32 data.Length); body; beBytes (crc32 body) ]

/// Read a tEXt value (e.g. "Thumb::MTime") from a PNG, if present.
let private readText (png: byte[]) (key: string) : string option =
    try
        let mutable off = 8   // skip signature
        let mutable result = None
        while off + 8 <= png.Length && result.IsNone do
            let len = (int png[off] <<< 24) ||| (int png[off+1] <<< 16) ||| (int png[off+2] <<< 8) ||| int png[off+3]
            let typ = Encoding.ASCII.GetString(png, off + 4, 4)
            if typ = "tEXt" then
                let data = png[off + 8 .. off + 8 + len - 1]
                let z = Array.IndexOf(data, 0uy)
                if z > 0 then
                    let k = Encoding.Latin1.GetString(data, 0, z)
                    if k = key then result <- Some (Encoding.Latin1.GetString(data, z + 1, data.Length - z - 1))
            off <- off + 12 + len   // length(4)+type(4)+data+crc(4)
        result
    with _ -> None

/// Is there a valid (up-to-date) cached thumbnail for `filePath`?
let lookup (filePath: string) (size: Size) : string option =
    let tp = thumbnailPath filePath size
    if not (File.Exists tp) then None
    else
        try
            let png = File.ReadAllBytes tp
            match readText png "Thumb::MTime" with
            | Some mt when (match Int64.TryParse mt with true, v -> v = fileMTimeUnix filePath | _ -> false) -> Some tp
            | Some _ -> None                 // stale
            | None -> Some tp                // no metadata; trust presence
        with _ -> None

/// Store thumbnail PNG bytes for `filePath`, injecting the required
/// Thumb::URI / Thumb::MTime text chunks so other apps accept it as valid.
let store (filePath: string) (size: Size) (pngBytes: byte[]) : Result<string, string> =
    try
        let dir = Dirs.ensureDir (Path.Combine(cacheRoot (), dirName size))
        let tp = Path.Combine(dir, md5Hex (uriOf filePath) + ".png")
        // Insert tEXt chunks just after the IHDR chunk (offset 8 + 25).
        let withMeta =
            if pngBytes.Length > 33 && Encoding.ASCII.GetString(pngBytes, 12, 4) = "IHDR" then
                let ihdrEnd = 8 + 8 + 13 + 4   // sig + len/type + IHDR data + crc
                let chunks = Array.concat [ textChunk "Thumb::URI" (uriOf filePath)
                                            textChunk "Thumb::MTime" (string (fileMTimeUnix filePath)) ]
                Array.concat [ pngBytes[0 .. ihdrEnd - 1]; chunks; pngBytes[ihdrEnd ..] ]
            else pngBytes
        // Atomic-ish write.
        let tmp = tp + ".tmp"
        File.WriteAllBytes(tmp, withMeta)
        File.Move(tmp, tp, true)
        Ok tp
    with ex -> Error ex.Message

/// Record that `filePath` could not be thumbnailed (fail/ marker per spec).
let markFailed (filePath: string) =
    try
        let dir = Dirs.ensureDir (Path.Combine(cacheRoot (), "fail", "composit"))
        let tp = Path.Combine(dir, md5Hex (uriOf filePath) + ".png")
        if not (File.Exists tp) then File.WriteAllBytes(tp, [||])
    with _ -> ()

// --- thumbnailer discovery (*.thumbnailer in data dirs) ---------------------

/// Find the Exec template of a thumbnailer that handles `mime`. Substitute
/// %i (input), %o (output), %s (size) before running.
let findThumbnailer (mime: string) : string option =
    Dirs.dataSearch ()
    |> List.collect (fun d ->
        let dir = Path.Combine(d, "thumbnailers")
        try if Directory.Exists dir then List.ofArray (Directory.GetFiles(dir, "*.thumbnailer")) else []
        with _ -> [])
    |> List.tryPick (fun f ->
        try
            let lines = File.ReadAllLines f
            let get k = lines |> Array.tryPick (fun l -> if l.StartsWith (k + "=") then Some (l.Substring(k.Length + 1)) else None)
            let mimes = (get "MimeType" |> Option.defaultValue "").Split(';')
            if Array.contains mime mimes then get "Exec" else None
        with _ -> None)
