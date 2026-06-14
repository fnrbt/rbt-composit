/// XDG Base Directory + user-dirs resolution (freedesktop.org Base Directory
/// Specification + xdg-user-dirs). Pure logic, no compositor coupling — the
/// foundation every other src/Xdg/* module builds on.
module Composit.Xdg.Dirs

open System
open System.IO

[<System.Runtime.InteropServices.DllImport("libc")>]
extern int private getuid()

let private env name =
    match Environment.GetEnvironmentVariable name with
    | null | "" -> None
    | v -> Some v

/// The user's home directory.
let home () =
    match env "HOME" with
    | Some h -> h
    | None -> Environment.GetFolderPath Environment.SpecialFolder.UserProfile

let private under sub fallback =
    match env sub with
    | Some d when d.StartsWith "/" -> d
    | _ -> Path.Combine(home (), fallback)

/// $XDG_DATA_HOME (default ~/.local/share)
let dataHome () = under "XDG_DATA_HOME" ".local/share"
/// $XDG_CONFIG_HOME (default ~/.config)
let configHome () = under "XDG_CONFIG_HOME" ".config"
/// $XDG_CACHE_HOME (default ~/.cache)
let cacheHome () = under "XDG_CACHE_HOME" ".cache"
/// $XDG_STATE_HOME (default ~/.local/state)
let stateHome () = under "XDG_STATE_HOME" ".local/state"

/// $XDG_RUNTIME_DIR (default /run/user/<uid>)
let runtimeDir () =
    match env "XDG_RUNTIME_DIR" with
    | Some d -> d
    | None -> sprintf "/run/user/%d" (getuid ())

/// $XDG_DATA_DIRS, split (default /usr/local/share:/usr/share)
let dataDirs () =
    (match env "XDG_DATA_DIRS" with Some d -> d | None -> "/usr/local/share:/usr/share")
        .Split(':') |> Array.filter (fun s -> s <> "") |> Array.toList

/// $XDG_CONFIG_DIRS, split (default /etc/xdg)
let configDirs () =
    (match env "XDG_CONFIG_DIRS" with Some d -> d | None -> "/etc/xdg")
        .Split(':') |> Array.filter (fun s -> s <> "") |> Array.toList

/// Data search path: $XDG_DATA_HOME first, then $XDG_DATA_DIRS (the spec's
/// precedence order — user data wins over system data).
let dataSearch () = dataHome () :: dataDirs ()
/// Config search path: $XDG_CONFIG_HOME then $XDG_CONFIG_DIRS.
let configSearch () = configHome () :: configDirs ()

/// First existing match for `rel` across the data search path (e.g.
/// "applications/firefox.desktop"), or None.
let findData (rel: string) =
    dataSearch () |> List.tryPick (fun d ->
        let p = Path.Combine(d, rel)
        if File.Exists p || Directory.Exists p then Some p else None)

/// Make sure `dir` exists; returns it. Swallows errors (callers fall back).
let ensureDir (dir: string) =
    try if not (Directory.Exists dir) then Directory.CreateDirectory dir |> ignore with _ -> ()
    dir

// --- xdg-user-dirs (~/.config/user-dirs.dirs) -------------------------------
// Lines look like:  XDG_DESKTOP_DIR="$HOME/Desktop"
// Values are shell-quoted and may start with $HOME or be absolute.

let private parseUserDirs () =
    let path = Path.Combine(configHome (), "user-dirs.dirs")
    let map = System.Collections.Generic.Dictionary<string, string>()
    try
        if File.Exists path then
            for raw in File.ReadAllLines path do
                let l = raw.Trim()
                if not (l.StartsWith "#") && l.StartsWith "XDG_" then
                    let i = l.IndexOf '='
                    if i > 0 then
                        let k = l.Substring(0, i).Trim()
                        let mutable v = l.Substring(i + 1).Trim()
                        if v.StartsWith "\"" && v.EndsWith "\"" && v.Length >= 2 then
                            v <- v.Substring(1, v.Length - 2)
                        v <- v.Replace("$HOME", home ()).Replace("${HOME}", home ())
                        if v <> "" then map[k] <- v
    with _ -> ()
    map

let private userDirCache = lazy (parseUserDirs ())

/// Look up a user dir by its XDG key (e.g. "XDG_DOWNLOAD_DIR"), falling back to
/// the spec default under $HOME when the key is absent.
let userDir (key: string) =
    match userDirCache.Value.TryGetValue key with
    | true, v -> v
    | _ ->
        let fallback =
            match key with
            | "XDG_DESKTOP_DIR" -> "Desktop"
            | "XDG_DOWNLOAD_DIR" -> "Downloads"
            | "XDG_DOCUMENTS_DIR" -> "Documents"
            | "XDG_MUSIC_DIR" -> "Music"
            | "XDG_PICTURES_DIR" -> "Pictures"
            | "XDG_VIDEOS_DIR" -> "Videos"
            | "XDG_TEMPLATES_DIR" -> "Templates"
            | "XDG_PUBLICSHARE_DIR" -> "Public"
            | _ -> ""
        if fallback = "" then home () else Path.Combine(home (), fallback)

let desktopDir () = userDir "XDG_DESKTOP_DIR"
let downloadDir () = userDir "XDG_DOWNLOAD_DIR"
let documentsDir () = userDir "XDG_DOCUMENTS_DIR"
let picturesDir () = userDir "XDG_PICTURES_DIR"
let videosDir () = userDir "XDG_VIDEOS_DIR"
let musicDir () = userDir "XDG_MUSIC_DIR"
